using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    internal sealed record InspectionFixture(
        IRugInspectionSource Source, PluginInstallation Installation, IAsyncDisposable Owner,
        Rug.UI.Core.Abstractions.ITaskScheduler Scheduler,
        Func<Task<InspectionIdentity>> Start, Func<Guid, Task> Stop);

    internal static async Task<InspectionFixture> OpenInspectionFixtureAsync()
    {
        var host = await Fixture.CreateAsync(Script(true), captureAllowed: false);
        var catalog = new PluginManager(NullLogger<PluginManager>.Instance);
        var source = new SchedulerInspectionSource(host.Scheduler, () => catalog.ScanPlugins(host.Root));
        async Task<InspectionIdentity> Start()
        {
            var id = await host.Scheduler.StartTaskAsync("recovery", 0);
            var context = host.Scheduler.Instances.Single(run => run.InstanceId == id);
            await Until(() => context.Snapshot.Status == AutomationTaskStatus.AwaitingHuman);
            return InspectionIdentity.From(context.Identity);
        }
        return new(source, host.Installation, host, host.Scheduler, Start, async id => { await host.Scheduler.StopTaskAsync(id); });
    }

    public static async Task RunSchedulerInspectionAsync()
    {
        await using var host = await Fixture.CreateAsync(Script(true), captureAllowed: false);
        var id = await host.Scheduler.StartTaskAsync("recovery", 0);
        var run = host.Scheduler.Instances.Single(c => c.InstanceId == id);
        await Until(() => run.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        var catalog = new PluginManager(NullLogger<PluginManager>.Instance);
        var source = new SchedulerInspectionSource(host.Scheduler, () => catalog.ScanPlugins(host.Root));
        var scope = new InspectionAccess(runs: [new(host.Installation, InspectionIdentity.From(run.Identity))]);
        var authorization = host.Auth.Query(host.Installation);
        var identity = InspectionIdentity.From(run.Identity);
        var result = (await source.CaptureAsync(scope, default)).Runs.Single().Run;
        Check(result.Status == AutomationTaskStatus.AwaitingHuman && result.Identity == identity &&
            result.Identity.TargetBindingId is null && result.Recovery?.RecoveryId == run.Snapshot.Recovery!.RecoveryId,
            "Windowless Lua run or recovery summary was not projected correctly.");
        Check(host.Scheduler.Instances.Count == 1 && authorization.Revision == host.Auth.Query(host.Installation).Revision &&
            host.Inputs.All(input => input.MoveCalls == 0 && input.MouseDownCalls == 0 && input.KeyDownCalls == 0),
            "Inspection caused changes or exposed internal recovery fields.");
        await host.Scheduler.StopTaskAsync(id);
        Check((await source.CaptureAsync(scope, default)).Runs.IsEmpty &&
            result.Status == AutomationTaskStatus.AwaitingHuman && host.Scheduler.Instances.Count == 0,
            "Detached result was mutated or the run was restarted.");
        Console.WriteLine("4B-01 real scheduler: windowless Lua recovery identity, detached state and removal PASS");
    }
}
