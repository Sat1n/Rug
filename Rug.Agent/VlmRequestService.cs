using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.Agent;

/// <summary>Fail-fast admission, zero wait queue. Logical cancellation never frees actual work early.</summary>
public sealed class VlmRequestService : IVlmRequestService
{
    private sealed class Work
    {
        public readonly CancellationTokenSource ProviderCancellation = new();
        public readonly TaskCompletionSource<VlmError> Interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private bool _cancelIssued, _finishing;
        private Task _callbacks = Task.CompletedTask;
        public void Interrupt(VlmError error)
        {
            Interrupted.TrySetResult(error);
            lock (_gate)
            {
                if (_finishing || _cancelIssued) return;
                _cancelIssued = true;
                // CancelAsync dispatches arbitrary callbacks outside the control/closing thread.
                _callbacks = ProviderCancellation.CancelAsync();
            }
        }
        public async Task<bool> FinishAsync()
        {
            Task callbacks;
            lock (_gate) { _finishing = true; callbacks = _callbacks; }
            try { await callbacks.ConfigureAwait(false); return true; }
            catch { return false; } // Observed, sanitized into ProviderFailure by actual-work owner.
            finally { ProviderCancellation.Dispose(); }
        }
    }
    private readonly object _gate = new();
    private readonly Dictionary<string, IVlmProvider> _providers;
    private readonly Dictionary<string, IReadOnlyList<VlmModel>> _models;
    private readonly HashSet<Work> _active = [];
    private readonly Queue<VlmCallRecord> _calls = new();
    private readonly VlmLimits _limits;
    private readonly VlmImagePolicyCatalog? _imagePolicies;
    private readonly int _configuredImageCeiling;
    private readonly Guid _clockId = Guid.NewGuid();
    private readonly TimeProvider _clock;
    private readonly Channel<VlmCallRecord>? _diagnostics;
    private long _drops, _failures;
    private bool _closed;

    public VlmRequestService(IEnumerable<IVlmProvider> providers, VlmLimits? limits = null,
        TimeProvider? clock = null, IVlmDiagnostics? diagnostics = null, VlmImagePolicyCatalog? imagePolicies = null)
    {
        _limits = limits ?? new(); _clock = clock ?? TimeProvider.System;
        _imagePolicies = imagePolicies;
        _configuredImageCeiling = imagePolicies is null ? _limits.MaxImageBytes : limits?.MaxImageBytes ?? VlmImage.AbsoluteMaxBytes;
        if (_clock.TimestampFrequency <= 0) throw new ArgumentException("A monotonic clock is required.");
        ValidateLimits(_limits);
        _providers = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (_providers.Count > 16 || _providers.Keys.Any(p => !ValidId(p))) throw new ArgumentException("Invalid provider registry.");
        _models = _providers.ToDictionary(p => p.Key, p => (IReadOnlyList<VlmModel>)Array.AsReadOnly(p.Value.Models.Take(129).ToArray()));
        if (_models.Values.Any(m => m.Count > 128 || m.Any(x => !ValidId(x.Id) || x.Capabilities is null) ||
            m.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != m.Count)) throw new ArgumentException("Invalid model registry.");
        if (diagnostics is not null)
        {
            _diagnostics = Channel.CreateBounded<VlmCallRecord>(new BoundedChannelOptions(32)
                { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            // One worker; even a permanently blocked sink cannot allocate unbounded tasks or block Stop.
            var channel = _diagnostics;
            _ = Task.Run(async () =>
            {
                await foreach (var record in channel.Reader.ReadAllAsync())
                    try { diagnostics.Record(record); } catch { Interlocked.Increment(ref _failures); }
            });
        }
    }

    public VlmServiceHealth Health { get { lock (_gate) return new(_closed, _active.Count,
        Interlocked.Read(ref _drops), Interlocked.Read(ref _failures)); } }
    public IReadOnlyList<VlmCallRecord> GetCalls() { lock (_gate) return Array.AsReadOnly(_calls.ToArray()); }
    public VlmImagePolicy GetImagePolicy(string providerId, string modelId)
    {
        var policy = _imagePolicies?.Select(providerId, modelId) ?? VlmImagePolicy.Legacy(providerId, modelId, _limits.MaxImageBytes);
        if (_providers.TryGetValue(providerId, out var provider)) policy = provider.GetImagePolicy(modelId, policy) ?? policy;
        return policy.ConstrainEncodedBytes(_configuredImageCeiling);
    }

    /// <summary>@shape submission: bounded immutable text/image/provenance; return: one host-ID result.
    /// @source contract: Rug.UI.Core/Abstractions/IVlmProvider.cs#class:IVlmRequestService</summary>
    public Task<VlmResult> ExecuteAsync(VlmSubmission submission, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(submission, cancellationToken, null);

    // Only the explicitly invoked validation assembly/tests can obtain a one-shot probe permit.
    internal Task<VlmResult> ExecuteProbeAsync(VlmSubmission submission, VlmProbePermit permit,
        CancellationToken cancellationToken = default) => ExecuteCoreAsync(submission, cancellationToken, permit);

    private async Task<VlmResult> ExecuteCoreAsync(VlmSubmission submission, CancellationToken cancellationToken,
        VlmProbePermit? probe)
    {
        Guid id = Guid.NewGuid(); long started = _clock.GetTimestamp();
        DateTimeOffset admittedAt = _clock.GetUtcNow();
        string providerId = ValidId(submission.ProviderId) ? submission.ProviderId : "<invalid>",
            modelId = ValidId(submission.ModelId) ? submission.ModelId : "<invalid>";
        VlmImageTransfer? transfer = null;
        VlmResult Finish(VlmProviderResult response)
        {
            Record(id, providerId, modelId, VlmCallPhase.CallerReturned, response, started, submission.Source, transfer);
            return new(id, providerId, modelId, response, submission.Source, transfer);
        }
        if (Health.Closed) return Finish(new(Error: VlmError.Closed));
        bool probing = probe is not null && probe.TryBind(submission, id);
        if (probe is not null && !probing) return Finish(new(Error: VlmError.InvalidRequest));
        VlmError error = Validate(submission, probing);
        if (error != VlmError.None) return Finish(new(Error: error));
        if (submission.Image is null && _imagePolicies is not null)
        {
            try
            {
                var p = submission.ImagePolicy ?? GetImagePolicy(providerId, modelId);
                if (!_imagePolicies.Owns(p, providerId, modelId))
                    return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: new("policy-owner", ImageBudgetOrigin.Service, null, null, null, null, p.PolicyId, p.Revision)));
                if (p.Check("requestBodyBytes", Encoding.UTF8.GetByteCount(submission.Text)) is {} r)
                    return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: r));
                submission = submission with { ImagePolicy = p };
            }
            catch (VlmImageBudgetException e) { return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: e.Rejection)); }
        }
        if (submission.Image is {} image)
        {
            try
            {
                var policy = submission.ImagePolicy ?? GetImagePolicy(providerId, modelId);
                policy = _providers[providerId].GetImagePolicy(modelId, policy) ?? policy;
                policy = policy.ConstrainEncodedBytes(_configuredImageCeiling);
                if (_imagePolicies is not null ? !_imagePolicies.Owns(policy, providerId, modelId) :
                    policy.CatalogId != Guid.Empty || policy.ProviderId != providerId || policy.ModelId != modelId)
                    return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: new("policy-owner", ImageBudgetOrigin.Service, null, null, image.Width, image.Height, policy.PolicyId, policy.Revision)));
                if (policy.CheckEncoded(image) is {} rejection) return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: rejection));
                long lowerBodyBytes = 4L * ((image.ByteCount + 2L) / 3) + Encoding.UTF8.GetByteCount(submission.Text);
                if (policy.Check("requestBodyBytes", lowerBodyBytes, image.Width, image.Height) is {} bodyRejection)
                    return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: bodyRejection));
                transfer = policy.Transfer(image);
                submission = submission with { ImagePolicy = policy, Source = submission.Source is {} s ? s with { ImageTransfer = transfer } : null };
            }
            catch (VlmImageBudgetException e) { return Finish(new(Error: VlmError.ImageBudgetExceeded, ImageRejection: e.Rejection)); }
        }
        DateTimeOffset deadline = admittedAt + _limits.Timeout;
        if (submission.Deadline is { } earlier && earlier < deadline) deadline = earlier;
        TimeSpan budget = deadline - admittedAt;
        if (cancellationToken.IsCancellationRequested) return Finish(new(Error: VlmError.Cancelled));
        if (budget <= TimeSpan.Zero) return Finish(new(Error: VlmError.DeadlineExceeded));
        var request = new VlmRequest(id, providerId, modelId, submission.Text, deadline,
            _limits.MaxOutputTokens, submission.Image, submission.Source, submission.Format, submission.ImagePolicy);
        Work work;
        lock (_gate)
        {
            if (_closed) error = VlmError.Closed;
            else if (_active.Count >= _limits.MaxConcurrency) error = VlmError.Busy;
            else { work = new(); _active.Add(work); goto Admitted; }
        }
        return Finish(new(Error: error));
    Admitted:
        using var cancellation = cancellationToken.UnsafeRegister(_ => work.Interrupt(VlmError.Cancelled), null);
        TimeSpan remaining = budget - _clock.GetElapsedTime(started);
        using var timer = _clock.CreateTimer(_ => work.Interrupt(VlmError.DeadlineExceeded), null,
            remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        // The provider may block synchronously before returning its Task: it still owns exactly one slot.
        Task<VlmProviderResult> actual = Task.Run(async () =>
        {
            VlmProviderResult response;
            try
            {
                VlmError preflight;
                lock (_gate)
                    preflight = _closed ? VlmError.Closed : cancellationToken.IsCancellationRequested ? VlmError.Cancelled :
                        _clock.GetUtcNow() >= deadline || _clock.GetElapsedTime(started) >= budget ? VlmError.DeadlineExceeded : VlmError.None;
                if (preflight != VlmError.None) response = new(Error: preflight);
                else if (work.Interrupted.Task.IsCompleted) response = new(Error: await work.Interrupted.Task);
                else response = CheckResponse(await _providers[providerId].CompleteAsync(request, work.ProviderCancellation.Token), request.Format);
            }
            catch (OperationCanceledException) { response = new(Error: work.Interrupted.Task.IsCompleted ? await work.Interrupted.Task : VlmError.ProviderFailure); }
            catch { response = new(Error: VlmError.ProviderFailure); }
            if (!await work.FinishAsync().ConfigureAwait(false)) response = new(Error: VlmError.ProviderFailure);
            Record(id, providerId, modelId, VlmCallPhase.WorkCompleted, response, started, submission.Source, transfer);
            lock (_gate) _active.Remove(work);
            work.Completed.TrySetResult();
            return response;
        });
        await Task.WhenAny(actual, work.Interrupted.Task).ConfigureAwait(false);
        VlmProviderResult result;
        lock (_gate)
        {
            // Final delivery shares the close boundary and rechecks original cancellation/deadline.
            if (_closed) error = VlmError.Closed;
            else if (cancellationToken.IsCancellationRequested) error = VlmError.Cancelled;
            else if (_clock.GetUtcNow() >= deadline || _clock.GetElapsedTime(started) >= budget) error = VlmError.DeadlineExceeded;
            else if (work.Interrupted.Task.IsCompleted) error = work.Interrupted.Task.Result;
            else error = VlmError.None;
            result = error != VlmError.None ? new(Error: error) : actual.GetAwaiter().GetResult();
        }
        return Finish(result);
    }

    public Task<VlmServiceHealth> CloseAsync()
    {
        Work[] active;
        lock (_gate) { _closed = true; active = _active.ToArray(); }
        foreach (var work in active) work.Interrupt(VlmError.Closed);
        _diagnostics?.Writer.TryComplete();
        return Task.FromResult(Health);
    }
    public async Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(timeout));
        Task[] tasks; lock (_gate) tasks = _active.Select(w => w.Completed.Task).ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(timeout, _clock, cancellationToken).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }
    public async ValueTask DisposeAsync() { await CloseAsync().ConfigureAwait(false); }

    private VlmError Validate(VlmSubmission s, bool probing)
    {
        if (!ValidId(s.ProviderId) || !ValidId(s.ModelId) || string.IsNullOrWhiteSpace(s.Text) ||
            Encoding.UTF8.GetByteCount(s.Text) > _limits.MaxTextBytes || !Enum.IsDefined(s.Format)) return VlmError.InvalidRequest;
        if (s.Source is { } source && (source.InstanceId == Guid.Empty || source.RunGeneration < 1 ||
            source.TargetBindingId == Guid.Empty || source.ObservationId == Guid.Empty || source.FrameId == Guid.Empty ||
            source.RecoveryId == Guid.Empty || source.OriginalWidth is < 1 or > 32768 || source.OriginalHeight is < 1 or > 32768 ||
            source.ObservationTime is {} time && (time.TimeSource.Length > 128 || time.NativeTime is {} native && (native.ClockDomain.Length > 64 || native.Meaning.Length > 64)) ||
            source.ImageToClient is { } t && (t.SourceSpace.Length > 64 || t.TargetSpace.Length > 64 ||
                !double.IsFinite(t.ScaleX) || !double.IsFinite(t.ScaleY) || !double.IsFinite(t.OffsetX) || !double.IsFinite(t.OffsetY)))) return VlmError.InvalidRequest;
        if (!_providers.ContainsKey(s.ProviderId)) return VlmError.UnknownProvider;
        VlmModel? model = _models[s.ProviderId].SingleOrDefault(m => m.Id == s.ModelId);
        if (model is null) return VlmError.UnknownModel;
        if (!probing && s.Image is not null && model.Capabilities.Images != VlmCapabilityState.Verified)
            return model.Capabilities.Images == VlmCapabilityState.Unsupported ? VlmError.CapabilityUnsupported : VlmError.CapabilityUnknown;
        if (!probing && s.Format != VlmOutputFormat.Text && model.Capabilities.StructuredOutput != VlmCapabilityState.Verified)
            return model.Capabilities.StructuredOutput == VlmCapabilityState.Unsupported ? VlmError.CapabilityUnsupported : VlmError.CapabilityUnknown;
        return VlmError.None;
    }
    private VlmProviderResult CheckResponse(VlmProviderResult r, VlmOutputFormat format)
    {
        if (r is null || !Enum.IsDefined(r.Error)) return new(Error: VlmError.InvalidResponse);
        if (r.ImageRejection is {} rejection && (!Enum.IsDefined(rejection.Origin) || string.IsNullOrWhiteSpace(rejection.Rule) ||
            rejection.Rule.Length > 64 || rejection.PolicyId?.Length > 256 || rejection.Actual < 0 || rejection.Limit < 0 ||
            rejection.Width <= 0 || rejection.Height <= 0 || rejection.Revision <= 0)) return new(Error: VlmError.InvalidResponse);
        if (r.ActualModel?.Length > 256 || r.FinishReason?.Length > 32 || r.Usage?.Currency?.Length > 16 ||
            r.Usage is { } usage && (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 || usage.Cost < 0)) return new(Error: VlmError.InvalidResponse);
        if (r.Error != VlmError.None) return new(ActualModel: r.ActualModel, Usage: r.Usage, Error: r.Error,
            Retryable: r.Retryable, RetryAfter: r.RetryAfter is { } retry && retry >= TimeSpan.Zero && retry <= TimeSpan.FromDays(1) ? retry : null,
            FinishReason: r.FinishReason, ImageRejection: r.ImageRejection);
        if (r.Usage?.OutputTokens > _limits.MaxOutputTokens) return new(ActualModel: r.ActualModel, Usage: r.Usage, Error: VlmError.OutputTruncated);
        if (Encoding.UTF8.GetByteCount(r.Text ?? "") + Encoding.UTF8.GetByteCount(r.StructuredJson ?? "") +
            Encoding.UTF8.GetByteCount(r.ToolSuggestionsJson ?? "") > _limits.MaxResponseBytes) return new(Error: VlmError.ResponseTooLarge);
        if (string.IsNullOrWhiteSpace(r.Text) && string.IsNullOrWhiteSpace(r.StructuredJson) && string.IsNullOrWhiteSpace(r.ToolSuggestionsJson)) return new(Error: VlmError.EmptyResponse);
        if (format == VlmOutputFormat.JsonObject && r.StructuredJson is null) return new(Error: VlmError.InvalidResponse);
        if (r.StructuredJson is { } json)
            try { using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }); if (doc.RootElement.ValueKind != JsonValueKind.Object) return new(Error: VlmError.InvalidResponse); }
            catch (JsonException) { return new(Error: VlmError.InvalidResponse); }
        return r;
    }
    private void Record(Guid id, string provider, string model, VlmCallPhase phase, VlmProviderResult result,
        long started, VlmSource? source, VlmImageTransfer? transfer = null)
    {
        var record = new VlmCallRecord(id, provider, model, phase, result.Error, _clock.GetUtcNow(),
            _clock.GetTimestamp(), _clock.TimestampFrequency, _clock.GetElapsedTime(started), result.Usage,
            source is null ? null : source with { ImageToClient = null }, _clockId,
            ImageRejection: result.ImageRejection, ImageTransfer: transfer, ActualModel: result.ActualModel);
        lock (_gate) { if (_calls.Count == 256) _calls.Dequeue(); _calls.Enqueue(record); }
        if (_diagnostics is { } channel && !channel.Writer.TryWrite(record)) Interlocked.Increment(ref _drops);
    }
    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && !id.Any(char.IsControl);
    private static void ValidateLimits(VlmLimits l)
    {
        if (l.MaxConcurrency is < 1 or > 8 || l.MaxTextBytes is < 1 or > 1024 * 1024 ||
            l.MaxImageBytes is < 1 or > VlmImage.AbsoluteMaxBytes || l.MaxResponseBytes is < 1 or > 4 * 1024 * 1024 ||
            l.MaxOutputTokens is < 1 or > 8192 || l.Timeout <= TimeSpan.Zero || l.Timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Invalid VLM limits.");
    }
}
