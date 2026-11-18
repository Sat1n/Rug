#nullable enable
using System.Security.Cryptography;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

public sealed partial class SemanticTargetPreviewComposition
{
    private const int MaxTemplateBytes = 16 * 1024 * 1024;
    private const int ExecutionRecordCapacity = 128;
    private readonly object _recordGate = new();
    private readonly Queue<SemanticExecutionRecord> _records = new();

    public IReadOnlyList<SemanticExecutionRecord> GetExecutionRecords()
    { lock (_recordGate) return Array.AsReadOnly(_records.ToArray()); }

    private static Dictionary<(PluginInstallation, string, string), SemanticRecoveryExecutionPermission>
        ValidateExecutionPermissions(IEnumerable<SemanticRecoveryExecutionPermission>? permissions)
    {
        var result = new Dictionary<(PluginInstallation, string, string), SemanticRecoveryExecutionPermission>();
        foreach (var permission in permissions ?? [])
        {
            if (result.Count >= 128 || permission.Installation is null ||
                permission.Scenario is not { Length: > 0 and <= 256 } || permission.TargetId is not { Length: > 0 and <= 64 } ||
                permission.ObservedClickPolicyId is not { Length: > 0 and <= 64 } || permission.MaxAgeMs is < 1 or > 1000 ||
                !result.TryAdd((permission.Installation, permission.Scenario, permission.TargetId), permission))
                throw new ArgumentException("Invalid or duplicate semantic execution permission.", nameof(permissions));
        }
        return result;
    }

    internal SemanticRecoveryExecutionPermission? PermissionFor(SemanticTargetRegistry.Registration registration, string? targetId)
        => targetId is null ? null : _execution.GetValueOrDefault((registration.Installation, registration.Scenario, targetId));

    private static FileStream OpenTemplate(string path)
    {
        var read = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (read.Length is > 0 and <= MaxTemplateBytes) return read;
        read.Dispose();
        throw new InvalidDataException("Executable template exceeds its byte budget or is empty.");
    }

    private static string HashTemplate(FileStream stream) => Convert.ToHexString(SHA256.HashData(stream));

    internal sealed class Execution(SemanticTargetPreviewComposition owner, RecoveryRequest request,
        SemanticCandidateSnapshot snapshot, Guid requestId, Guid candidateId, SemanticTargetDefinition target,
        string templateHash, SemanticRecoveryExecutionPermission permission)
    {
        private readonly object _gate = new();
        private ObservationEnvelope? _relocation;
        private bool _started;
        private bool _completed;
        private bool _cancelled;
        private int _running;
        private QpcReading? _clickCompletedAt;
        internal SemanticTargetDefinition Target => target;
        internal string TemplateHash => templateHash;
        internal SemanticRecoveryExecutionPermission Permission => permission;
        internal bool TryBegin() => Interlocked.Exchange(ref _running, 1) == 0;

        internal void CompleteClick(QpcReading timestamp)
        {
            _clickCompletedAt = timestamp;
            Record(SemanticExecutionStage.ClickCompleted);
        }

        internal bool IsPostClickEvidence(CapturedFrame frame)
        {
            var now = owner._clicks.Environment.ReadQpc();
            return _clickCompletedAt is { Ticks: > 0, Frequency: > 0, Domain: "Windows boot QPC" } completed &&
                frame.CaptureFacts?.NativeTime is { AgeAtNativeSample: not null } rendered &&
                rendered.AgeAt(now.Ticks, now.Frequency, now.Domain) is not null &&
                rendered.QpcFrequency == completed.Frequency && rendered.ClockDomain == completed.Domain &&
                (Int128)rendered.SystemRelative100ns * completed.Frequency > (Int128)completed.Ticks * TimeSpan.TicksPerSecond;
        }

        internal void Record(SemanticExecutionStage stage, string? reason = null, ObservationEnvelope? relocated = null)
        {
            try
            {
                lock (_gate)
                {
                    if (_cancelled && stage is not (SemanticExecutionStage.Failed or SemanticExecutionStage.LuaReleased)) return;
                    if (relocated is not null) _relocation = relocated;
                    if (stage == SemanticExecutionStage.InputStarted && _started) return;
                    if (stage == SemanticExecutionStage.InputStarted) _started = true;
                    if (stage == SemanticExecutionStage.ClickCompleted) _completed = true;
                    if (stage == SemanticExecutionStage.Cancelled) _cancelled = true;
                    var record = new SemanticExecutionRecord(stage, request.InstanceId, request.RunGeneration,
                        snapshot.TargetBindingId, request.RecoveryId, request.RecoveryGeneration, request.IncidentId,
                        request.TraceId, requestId, snapshot.RegistrationVersion, snapshot.RegistrationFingerprint,
                        snapshot.SnapshotId, candidateId, target.TargetId, snapshot.FrameId, _relocation?.FrameId, reason,
                        _started && !_completed, _relocation?.ObservationId, _relocation?.Time.NativeTime);
                    lock (owner._recordGate)
                    {
                        if (owner._records.Count == ExecutionRecordCapacity) owner._records.Dequeue();
                        owner._records.Enqueue(record);
                    }
                }
            }
            catch { /* Execution records never change recovery or release. */ }
        }
    }

    internal Execution? BindSelection(SemanticTargetRegistry.Registration registration, RecoveryRequest request,
        SemanticTargetPreview preview, SemanticRecoveryExecutionPermission permission)
    {
        if (preview is not { Status: SemanticPreviewStatus.Selected, Snapshot: { } snapshot,
            RequestId: { } requestId, CandidateId: { } candidateId, TargetId: { } targetId } ||
            requestId == Guid.Empty || candidateId == Guid.Empty ||
            permission != PermissionFor(registration, targetId) || snapshot.InstanceId != request.InstanceId ||
            snapshot.RunGeneration != request.RunGeneration || snapshot.TargetBindingId != request.TargetBindingId ||
            snapshot.RecoveryId != request.RecoveryId || snapshot.RecoveryGeneration != request.RecoveryGeneration ||
            snapshot.Installation != request.Installation || snapshot.Installation != registration.Installation ||
            snapshot.Scenario != request.Scenario || snapshot.Scenario != registration.Scenario ||
            snapshot.RegistrationVersion != registration.Version || snapshot.RegistrationFingerprint != registration.Fingerprint ||
            !snapshot.Candidates.Any(c => c.CandidateId == candidateId && c.TargetId == targetId) ||
            snapshot.TemplateHashes is null || !snapshot.TemplateHashes.TryGetValue(candidateId, out var hash))
            return null;
        var target = registration.Targets.Single(t => t.TargetId == targetId);
        return new(this, request, snapshot, requestId, candidateId, target, hash, permission);
    }

    /// <summary>@shape selected: an identity-bound claim with a pinned template hash; action: one left PostMessage transaction.
    /// @source frames: ObservationFramePool.cs#class:ObservationFramePool</summary>
    internal async Task<bool> RelocateAndClickAsync(Execution selected, SemanticTargetRegistry.Registration registration,
        TaskExecutionContext context, ObservationFramePool frames, Action check, Action<Action> commitCurrent, CancellationToken token)
    {
        if (!selected.TryBegin()) return false;
        check();
        var path = TemplateResourcePath.ResolveInside(registration.Installation.Directory, selected.Target.TemplateResource);
        using var pinned = OpenTemplate(path);
        if (HashTemplate(pinned) != selected.TemplateHash) { selected.Record(SemanticExecutionStage.Rejected, "TemplateChanged"); return false; }
        if (context.Runtime is not LuaRuntime runtime || !ReferenceEquals(runtime.ObservationFrames, frames))
        { selected.Record(SemanticExecutionStage.Rejected, "InputBridgeUnavailable"); return false; }
        if (!context.Capture.IsCapturing) throw new RecoveryFailedException(RecoveryError.ResourceUnavailable);

        // Private to this attempt. A normal publication in this one-use session
        // obtains the existing action eligibility and revision checks without exposing a Lua reference.
        using var owner = frames.Open(context.Identity);
        using var capture = frames.Capture(owner);
        check();
        var requestedUtc = frames.UtcNow;
        long requested = frames.Timestamp;
        var requestedQpc = _clicks.Environment.ReadQpc();
        var grabbed = await (context.Capture is IBoundedFrameCapture bounded
            ? bounded.GrabFrameBoundedAsync(frames.Limits.MaxFrameBytes, token)
            : context.Capture.GrabFrameAsync(token)).ConfigureAwait(false);
        check();
        if (grabbed is null) { selected.Record(SemanticExecutionStage.Rejected, "NoFreshFrame"); return false; }
        var receivedUtc = frames.UtcNow;
        long received = frames.Timestamp;
        var frame = capture.Detach(grabbed);
        if (frame.CaptureFacts?.NativeTime is not { } native || requestedQpc.Ticks <= 0 || requestedQpc.Frequency <= 0 ||
            native.AgeAtNativeSample is null || native.ClockDomain != requestedQpc.Domain ||
            native.QpcFrequency != requestedQpc.Frequency ||
            (Int128)native.SystemRelative100ns * requestedQpc.Frequency <= (Int128)requestedQpc.Ticks * TimeSpan.TicksPerSecond)
        { selected.Record(SemanticExecutionStage.Rejected, "NoFreshFrameTime"); return false; }
        var (status, match) = await MatchAsync(frame, selected.Target, path, check, token).ConfigureAwait(false);
        if (match is null) { selected.Record(SemanticExecutionStage.Rejected, status.ToString()); return false; }
        if (match.Width <= 0 || match.Height <= 0 ||
            (long)match.X + match.Width > frame.Width || (long)match.Y + match.Height > frame.Height)
        { selected.Record(SemanticExecutionStage.Rejected, "InvalidTemplateExtent"); return false; }
        check();
        ObservationEnvelope? published = null;
        commitCurrent(() => published = capture.Publish(frame, requestedUtc, requested, receivedUtc, received, token));
        var observation = published!;
        selected.Record(SemanticExecutionStage.Relocated, relocated: observation);
        var request = new ObservedClickRequest(observation.FrameReference, observation.ObservationId, observation.FrameId,
            context.RunGeneration, match.X + (match.Width - 1) / 2, match.Y + (match.Height - 1) / 2,
            "capture-image-pixels", MouseButton.Left, InputDeliveryMode.Win32PostMessage,
            selected.Permission.ObservedClickPolicyId, selected.Permission.MaxAgeMs ?? 1000);
        using var source = frames.ResolveAction(owner, request);
        using var click = new ObservedClickTransaction(frames, owner, source, context.Capture, context.Identity,
            _clicks, request, check, check, commitCurrent);
        var previous = InputExecutionBoundary.Started.Value;
        try
        {
            InputExecutionBoundary.Started.Value = () => selected.Record(SemanticExecutionStage.InputStarted);
            await runtime.ClickRecoveryObservedAsync(click, token, check).ConfigureAwait(false);
            selected.CompleteClick(_clicks.Environment.ReadQpc());
            check();
            return true;
        }
        finally { InputExecutionBoundary.Started.Value = previous; }
    }
}
