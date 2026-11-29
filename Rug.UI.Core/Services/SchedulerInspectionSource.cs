using System.Collections.Immutable;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Projects the host's existing catalog and scheduler without opening any control surface.</summary>
public sealed class SchedulerInspectionSource(ITaskScheduler scheduler, Func<CancellationToken, ValueTask<IEnumerable<PluginManifest>>> catalog)
    : IRugInspectionSource
{
    public SchedulerInspectionSource(ITaskScheduler scheduler, Func<IEnumerable<PluginManifest>> catalog)
        : this(scheduler, _ => ValueTask.FromResult(catalog())) { }

    public async ValueTask<InspectionSnapshot> CaptureAsync(InspectionAccess access, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runs = ImmutableArray.CreateBuilder<InspectionRunEntry>();
        var visible = access.Installations.ToBuilder();
        if (access.Installations.Count > 0 || access.Runs.Count > 0)
        {
            foreach (var context in scheduler.Instances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (context.RecoveryAuthorization?.Installation is not { } installation) continue;
                var snapshot = context.Snapshot;
                var identity = InspectionIdentity.From(snapshot.Identity);
                if (!access.AllowsRun(installation, identity)) continue;
                if (runs.Count == IRugInspectionSource.MaxVisible) throw new InspectionCapacityException();
                visible.Add(installation);
                var recovery = snapshot.Recovery;
                runs.Add(new(installation, new(identity, snapshot.Status, snapshot.Revision,
                    snapshot.PauseRequested, snapshot.ResumeRequested, snapshot.HasFailure,
                    recovery is null ? null : new(recovery.RecoveryId, recovery.Generation, recovery.Phase, recovery.Result.Status, recovery.Result.Error))));
            }
        }
        var plugins = ImmutableArray.CreateBuilder<InspectionPluginEntry>();
        if (visible.Count > 0)
        {
            foreach (var manifest in await catalog(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var installation = PluginInstallation.From(manifest);
                if (!visible.Contains(installation)) continue;
                if (plugins.Count == IRugInspectionSource.MaxVisible) throw new InspectionCapacityException();
                plugins.Add(new(installation, new(manifest.Id, manifest.Name, manifest.Version)));
            }
        }
        return new InspectionSnapshot(plugins.ToImmutable(), runs.ToImmutable());
    }
}
