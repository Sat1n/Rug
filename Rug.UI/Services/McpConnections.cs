using System.Text.Json;
using System.Runtime.Versioning;
using Rug.Mcp;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

namespace Rug.UI.Services;

internal sealed record McpScopeChoice(PluginInstallation Installation, InspectionIdentity? Run, string Label);
internal sealed record McpConnectionRow(Guid Id, string Scope, InspectionConnectionState State,
    InspectionConnectionIssue Issue, string? LaunchJson)
{
    public bool CanRevoke => State is InspectionConnectionState.Waiting or InspectionConnectionState.Connected;
}

/// <summary>Host ownership for explicitly issued grants, independent of settings navigation.</summary>
[SupportedOSPlatform("windows")]
internal sealed class McpConnections : IAsyncDisposable
{
    private readonly ITaskScheduler _scheduler;
    private readonly string _root, _relay;
    private readonly SchedulerInspectionSource _source;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _choicesLifetime = new();
    private readonly Dictionary<Guid, (string Label, string Descriptor)> _labels = [];
    private InspectionPipeHost? _bridge;
    private Creation? _creating;
    private Task? _closed;
    private Task<IReadOnlyList<McpScopeChoice>>? _readingChoices;
    private bool _revokingAll;

    private sealed class Creation
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<Guid> Work = null!;
        public Task? Cancellation;
        public bool HasDecision;
    }

    public McpConnections(ITaskScheduler scheduler, string descriptorRoot, string relay)
    {
        _scheduler = scheduler;
        _root = descriptorRoot;
        _relay = relay;
        _source = new SchedulerInspectionSource(scheduler, async token =>
            (await scheduler.GetPublishedPluginSnapshotsAsync(token).ConfigureAwait(false)).Select(p => p.Manifest));
    }

    public Guid? HostInstanceId { get { lock (_gate) return _bridge?.HostInstanceId; } }
    public bool IsClosed { get { lock (_gate) return _closed is not null; } }
    public bool IsCreating { get { lock (_gate) return _creating is not null; } }

    public Task<IReadOnlyList<McpScopeChoice>> ReadChoicesAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_closed is not null) throw new OperationCanceledException("HostClosed");
            token.ThrowIfCancellationRequested();
            if (_readingChoices is null || _readingChoices.IsCompleted)
            {
                var lifetime = _choicesLifetime.Token;
                _readingChoices = Task.Run(() => ReadChoicesCoreAsync(lifetime));
                _ = _readingChoices.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }
            return _readingChoices.WaitAsync(token);
        }
    }

    private async Task<IReadOnlyList<McpScopeChoice>> ReadChoicesCoreAsync(CancellationToken token)
    {
        var plugins = (await _scheduler.GetPublishedPluginSnapshotsAsync(token).ConfigureAwait(false))
            .Select(p => p.Manifest).ToDictionary(PluginInstallation.From);
        var snapshot = await _source.CaptureAsync(new(plugins.Keys), token).ConfigureAwait(false);
        var choices = new List<McpScopeChoice>();
        foreach (var (installation, manifest) in plugins.OrderBy(p => p.Key.PluginId, StringComparer.Ordinal))
            choices.Add(new(installation, null, $"{DisplayName(manifest)} · 插件安装"));
        foreach (var item in snapshot.Runs)
        {
            if (!plugins.TryGetValue(item.Installation, out var manifest) || !IsActive(item.Run.Status)) continue;
            var id = item.Run.Identity;
            choices.Add(new(item.Installation, id,
                $"{DisplayName(manifest)} · {id.InstanceId.ToString("N")[..8]} · g{id.RunGeneration} · {item.Run.Status}"));
        }
        token.ThrowIfCancellationRequested();
        return Array.AsReadOnly(choices.ToArray());
    }

    private static string DisplayName(PluginManifest manifest) =>
        $"{manifest.Name[..Math.Min(256, manifest.Name.Length)]} · {manifest.Version[..Math.Min(64, manifest.Version.Length)]}";

    private static bool IsActive(AutomationTaskStatus state) =>
        state is not (AutomationTaskStatus.Stopping or AutomationTaskStatus.Stopped or AutomationTaskStatus.Faulted);

    public Task<Guid> CreateAsync(McpScopeChoice scope)
    {
        lock (_gate)
        {
            if (_closed is not null) throw new InvalidOperationException("HostClosed");
            if (_creating is not null || _revokingAll) throw new InvalidOperationException("ConnectionBusy");
            var creation = _creating = new();
            return creation.Work = Task.Run(() => CreateCoreAsync(scope, creation));
        }
    }

    private async Task<Guid> CreateCoreAsync(McpScopeChoice scope, Creation creation)
    {
        InspectionPipeHost? bridge = null;
        Guid? issued = null;
        var token = creation.Stop.Token;
        try
        {
            var access = scope.Run is { } run
                ? new InspectionAccess(runs: [new(scope.Installation, run)])
                : new InspectionAccess(installations: [scope.Installation]);
            await ValidateAsync(scope, access, token).ConfigureAwait(false);
            if (!File.Exists(_relay)) throw new FileNotFoundException("MCP relay is unavailable.");
            Directory.CreateDirectory(_root);
            string path = Path.Combine(_root, $"{Guid.NewGuid():N}.json");
            Task<Guid> issuance;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_closed is not null) throw new OperationCanceledException(token);
                bridge = _bridge ??= new(_source);
                issuance = bridge.AuthorizeAsync(access, path, token);
            }
            issued = await issuance.ConfigureAwait(false);
            await ValidateAsync(scope, access, token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_closed is not null) throw new OperationCanceledException(token);
                _labels[issued.Value] = (scope.Label, path);
                Trim(bridge.Snapshot());
                creation.HasDecision = true;
                return issued.Value;
            }
        }
        catch
        {
            if (issued is { } id && bridge is not null) await bridge.RevokeAsync(id).ConfigureAwait(false);
            throw;
        }
        finally
        {
            Task? cancellation;
            lock (_gate)
            {
                creation.HasDecision = true;
                cancellation = creation.Cancellation;
            }
            try { if (cancellation is not null) await cancellation.ConfigureAwait(false); }
            finally
            {
                creation.Stop.Dispose();
                lock (_gate) _creating = null;
            }
        }
    }

    private async Task ValidateAsync(McpScopeChoice scope, InspectionAccess access, CancellationToken token)
    {
        var published = await _scheduler.GetPublishedPluginSnapshotsAsync(token).ConfigureAwait(false);
        if (!published.Any(p => PluginInstallation.From(p.Manifest) == scope.Installation))
            throw new InvalidOperationException("ScopeChanged");
        if (scope.Run is { } run)
        {
            var snapshot = await _source.CaptureAsync(access, token).ConfigureAwait(false);
            if (!snapshot.Runs.Any(e => e.Run.Identity == run && IsActive(e.Run.Status)))
                throw new InvalidOperationException("ScopeChanged");
        }
        token.ThrowIfCancellationRequested();
    }

    public IReadOnlyList<McpConnectionRow> Snapshot()
    {
        lock (_gate)
        {
            if (_bridge is null || _closed is not null) return [];
            var snapshot = _bridge.Snapshot();
            Trim(snapshot);
            return snapshot.Where(row => _labels.ContainsKey(row.Id)).Select(row =>
            {
                var (label, descriptor) = _labels[row.Id];
                var launch = row.State == InspectionConnectionState.Waiting ?
                    JsonSerializer.Serialize(new { command = _relay, args = new[] { descriptor } }) : null;
                return new McpConnectionRow(row.Id, label, row.State, row.Issue, launch);
            }).ToArray();
        }
    }

    private void Trim(IReadOnlyList<InspectionConnectionSnapshot> snapshot)
    {
        var ids = snapshot.Select(row => row.Id).ToHashSet();
        foreach (var id in _labels.Keys.Where(id => !ids.Contains(id)).ToArray()) _labels.Remove(id);
    }

    public Task CancelCreateAsync()
    {
        lock (_gate) return _closed ?? DrainCreationAsync(CancelCreatingLocked());
    }

    public Task RevokeAsync(Guid id)
    {
        lock (_gate) return _closed ?? _bridge?.RevokeAsync(id) ?? Task.CompletedTask;
    }

    public Task RevokeAllAsync()
    {
        lock (_gate)
        {
            if (_closed is not null) return _closed;
            if (_revokingAll) return _revokeAll!;
            _revokingAll = true;
            var creation = DrainCreationAsync(CancelCreatingLocked());
            var victims = _bridge?.Snapshot().Select(row => _bridge.RevokeAsync(row.Id)).ToArray() ?? [];
            return _revokeAll = Task.Run(async () =>
            {
                try { await Task.WhenAll([creation, .. victims]).ConfigureAwait(false); }
                finally { lock (_gate) _revokingAll = false; }
            });
        }
    }
    private Task? _revokeAll;

    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_closed is not null) return _closed;
            var creating = DrainCreationAsync(CancelCreatingLocked());
            var bridge = _bridge?.CloseAsync() ?? Task.CompletedTask;
            return _closed = Task.WhenAll(creating, bridge, _revokeAll ?? Task.CompletedTask,
                DrainChoicesAsync(_choicesLifetime.CancelAsync(), _readingChoices is { IsCompleted: false } ? _readingChoices : null));
        }
    }

    private async Task DrainChoicesAsync(Task cancellation, Task? read)
    {
        try { await cancellation.ConfigureAwait(false); }
        finally
        {
            try
            {
                if (read is not null) await read.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally { _choicesLifetime.Dispose(); }
        }
    }

    private Task<Guid>? CancelCreatingLocked()
    {
        if (_creating is not { } creation) return null;
        if (!creation.HasDecision) creation.Cancellation ??= creation.Stop.CancelAsync();
        return creation.Work;
    }

    private static async Task DrainCreationAsync(Task<Guid>? creation)
    {
        if (creation is null) return;
        try { await creation.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
    public ValueTask DisposeAsync() => new(CloseAsync());
}
