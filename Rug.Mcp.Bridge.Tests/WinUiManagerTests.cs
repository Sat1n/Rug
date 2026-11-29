using System.Text.Json;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Services;

internal static partial class BridgeTests
{
    private static async Task WinUiManagerAsync(string root)
    {
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var fixture = await RecoveryTests.OpenInspectionFixtureAsync();
        await using var owner = fixture.Owner;
        var catalog = new CatalogBarrier(fixture.Scheduler);
        string directory = Path.Combine(root, "ui-manager");
        await using var manager = new McpConnections(catalog, directory, Environment.ProcessPath!);
        Check(manager.HostInstanceId is null && !Directory.Exists(directory), "Default created a bridge.");
        var initial = await catalog.GetPublishedPluginSnapshotsAsync(token);
        if (initial.Count == 0)
        {
            Check((await manager.ReadChoicesAsync(token)).Count == 0, "Opening settings initialized the disk catalog.");
            await fixture.Scheduler.GetPluginSnapshotsAsync(token);
        }
        var first = await fixture.Start();
        var second = await fixture.Start();
        var choices = await manager.ReadChoicesAsync(token);
        var install = choices.Single(choice => choice.Run is null);
        var exact = choices.Single(choice => choice.Run == first);
        Check(choices.Any(choice => choice.Run == second), "Second real instance missing from choice picker.");
        await File.WriteAllTextAsync(Path.Combine(install.Installation.Directory, "manifest.json"), "{broken", token);
        Check((await manager.ReadChoicesAsync(token)).Any(choice => choice == install), "UI read unpublished disk contents.");

        foreach (var forged in new[] { exact with { Run = first with { RunGeneration = first.RunGeneration + 1 } },
            exact with { Run = first with { TargetBindingId = Guid.NewGuid() } },
            exact with { Installation = new(first.PluginId, directory) } })
        {
            try { await manager.CreateAsync(forged); throw new Exception("Wrong scope issued a grant."); }
            catch (InvalidOperationException e) when (e.Message == "ScopeChanged") { }
        }
        Check(manager.HostInstanceId is null && !Directory.Exists(directory), "Invalid scopes allocated an endpoint.");
        var barrier = catalog.HoldOneRead();
        var creation = manager.CreateAsync(exact);
        try
        {
            await barrier.Entered.Task.WaitAsync(token);
            try { _ = manager.CreateAsync(install); throw new Exception("Concurrent creation admitted."); }
            catch (InvalidOperationException e) when (e.Message == "ConnectionBusy") { }
            var cancelled = manager.CancelCreateAsync();
            Check(!cancelled.IsCompleted, "Cancellation completed before the held read.");
            barrier.Release.TrySetResult();
            await cancelled.WaitAsync(token);
            try { await creation; throw new Exception("Cancelled creation completed."); }
            catch (OperationCanceledException) { }
        }
        finally { barrier.Release.TrySetResult(); }
        Check(manager.HostInstanceId is null && !Directory.Exists(directory), "Cancelled creation allocated a bridge.");

        string blockedRoot = Path.Combine(root, "unrelated-file");
        await File.WriteAllTextAsync(blockedRoot, "untouched", token);
        await using (var blocked = new McpConnections(catalog, blockedRoot, Environment.ProcessPath!))
        {
            try { await blocked.CreateAsync(install); throw new Exception("Invalid directory issued a grant."); }
            catch (IOException) { }
            Check(blocked.HostInstanceId is null && await File.ReadAllTextAsync(blockedRoot, token) == "untouched",
                "Failed creation changed an unrelated file or made an endpoint.");
        }
        var chosen = exact;
        var beforeSelectionChange = catalog.HoldOneRead();
        var frozen = manager.CreateAsync(chosen);
        await beforeSelectionChange.Entered.Task.WaitAsync(token);
        chosen = install;
        beforeSelectionChange.Release.TrySetResult();
        var granted = await frozen.WaitAsync(token);
        var row = manager.Snapshot().Single();
        Check(row.Id == granted && row.Scope == exact.Label && row.Scope != chosen.Label && row.LaunchJson is not null,
            "Creation did not freeze scope.");
        var launch = JsonSerializer.Deserialize<JsonElement>(row.LaunchJson!);
        string descriptor = launch.GetProperty("args")[0].GetString()!;
        Check(File.Exists(descriptor), "Manager did not produce a waiting descriptor.");
        await Task.WhenAll(manager.RevokeAsync(granted), manager.RevokeAsync(granted)).WaitAsync(token);
        Check(!File.Exists(descriptor) && manager.Snapshot().Single().State == Rug.Mcp.InspectionConnectionState.Ended,
            "Revocation did not clean the retained status row.");
        await fixture.Stop(first.InstanceId);
        try { await manager.CreateAsync(exact); throw new Exception("Stopped run was authorized."); }
        catch (InvalidOperationException e) when (e.Message == "ScopeChanged") { }

        var publication = catalog.HoldOneRead(skip: 1);
        var issuedButUnpublished = manager.CreateAsync(install);
        try
        {
            await publication.Entered.Task.WaitAsync(token);
            Check(Directory.EnumerateFiles(directory).Count() == 1, "Expected descriptor before final validation.");
            var revoking = manager.RevokeAllAsync();
            Check(!revoking.IsCompleted, "Revoke all missed a pending publication.");
            publication.Release.TrySetResult();
            await revoking.WaitAsync(token);
            try { await issuedButUnpublished; throw new Exception("Revoked creation published."); }
            catch (OperationCanceledException) { }
            Check(!Directory.EnumerateFiles(directory).Any(), "Revocation left an unpublished descriptor.");
        }
        finally { publication.Release.TrySetResult(); }

        var closingRead = catalog.HoldOneRead();
        var late = manager.CreateAsync(install);
        try
        {
            await closingRead.Entered.Task.WaitAsync(token);
            var close = manager.CloseAsync();
            Check(ReferenceEquals(close, manager.CloseAsync()) && !close.IsCompleted && manager.Snapshot().Count == 0,
                "Host closure did not fence a pending creation.");
            closingRead.Release.TrySetResult();
            await close.WaitAsync(token);
            try { await late; throw new Exception("Closed host published a late descriptor."); }
            catch (OperationCanceledException) { }
        }
        finally { closingRead.Release.TrySetResult(); }
        Check(!Directory.EnumerateFiles(directory).Any() && fixture.Scheduler.Instances.Any(run => run.Identity.InstanceId == second.InstanceId),
            "Manager changed task state or left a descriptor.");
        await using var reading = new McpConnections(catalog, directory, Environment.ProcessPath!);
        var pageRead = catalog.HoldOneRead();
        using var oldVisit = new CancellationTokenSource();
        var cancelledVisit = reading.ReadChoicesAsync(oldVisit.Token);
        try
        {
            await pageRead.Entered.Task.WaitAsync(token);
            oldVisit.Cancel();
            try { await cancelledVisit; throw new Exception("Departed visit received choices."); }
            catch (OperationCanceledException) { }
            var nextVisit = reading.ReadChoicesAsync(token);
            var close = reading.CloseAsync();
            Check(!close.IsCompleted, "Scheduler access was released before the last page read.");
            pageRead.Release.TrySetResult();
            await close.WaitAsync(token);
            try { await nextVisit; throw new Exception("Closed host published page options."); }
            catch (OperationCanceledException) { }
        }
        finally { pageRead.Release.TrySetResult(); }
        Console.WriteLine("4B-02B WinUI manager: default, published-only directory, frozen identity, concurrent/cancelled creation, revoke, shutdown and scheduler independence PASS");
    }

    private sealed class Barrier
    {
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal();
        public int Skip;
    }

    private sealed class CatalogBarrier(ITaskScheduler inner) : ITaskScheduler
    {
        private Barrier? _next;
        public Barrier HoldOneRead(int skip = 0) => _next = new() { Skip = skip };
        public async Task<IReadOnlyList<PluginSnapshot>> GetPublishedPluginSnapshotsAsync(CancellationToken token = default)
        {
            if (_next is { } hold && Interlocked.Decrement(ref hold.Skip) < 0 &&
                ReferenceEquals(Interlocked.CompareExchange(ref _next, null, hold), hold))
            {
                hold.Entered.TrySetResult();
                await hold.Release.Task;
            }
            return await inner.GetPublishedPluginSnapshotsAsync(token);
        }
        public IReadOnlyCollection<TaskExecutionContext> Instances => inner.Instances;
        public event EventHandler? InstancesChanged { add => inner.InstancesChanged += value; remove => inner.InstancesChanged -= value; }
        public Task<Guid> StartTaskAsync(string pluginId, nint hwnd, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> AcquirePluginReloadAsync(string pluginId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RefreshPluginsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool PauseTask(Guid instanceId) => throw new NotSupportedException();
        public bool ResumeTask(Guid instanceId) => throw new NotSupportedException();
        public Task StopTaskAsync(Guid instanceId) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => throw new NotSupportedException();
    }
}
