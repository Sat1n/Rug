#nullable enable
using System.Collections.Immutable;

namespace Rug.UI.Core.Models;

public sealed record InspectionIdentity(string PluginId, Guid InstanceId, long RunGeneration, Guid? TargetBindingId)
{
    internal static InspectionIdentity From(RunIdentity id) =>
        new(id.PluginId, id.InstanceId, id.RunGeneration, id.TargetBindingId);
}
public sealed record InspectionRunGrant(PluginInstallation Installation, InspectionIdentity Identity);

/// <summary>Trusted host-supplied scope. No wildcard and no connection-derived access.</summary>
public sealed class InspectionAccess
{
    public InspectionAccess(IEnumerable<PluginInstallation>? installations = null, IEnumerable<InspectionRunGrant>? runs = null)
    {
        var pluginGrants = (installations ?? []).Take(1025).ToArray();
        var runGrants = (runs ?? []).Take(1025).ToArray();
        if (pluginGrants.Length > 1024 || runGrants.Length > 1024)
            throw new ArgumentException("Inspection scope exceeds its grant limit.");
        Installations = pluginGrants.ToImmutableHashSet();
        Runs = runGrants.ToImmutableHashSet();
    }

    public ImmutableHashSet<PluginInstallation> Installations { get; }
    public ImmutableHashSet<InspectionRunGrant> Runs { get; }
    public bool AllowsRun(PluginInstallation installation, InspectionIdentity identity) =>
        Installations.Contains(installation) || Runs.Contains(new(installation, identity));
}

public sealed record InspectionPlugin(string PluginId, string Name, string Version);
public sealed record InspectionRecovery(Guid RecoveryId, long Generation, RecoveryPhase Phase, RecoveryStatus Status, RecoveryError Error);
public sealed record InspectionRun(InspectionIdentity Identity, AutomationTaskStatus Status, long Revision,
    bool PauseRequested, bool ResumeRequested, bool HasFailure, InspectionRecovery? Recovery);
public sealed record InspectionPluginEntry(PluginInstallation Installation, InspectionPlugin Plugin);
public sealed record InspectionRunEntry(PluginInstallation Installation, InspectionRun Run);
public sealed record InspectionSnapshot(ImmutableArray<InspectionPluginEntry> Plugins, ImmutableArray<InspectionRunEntry> Runs);

public interface IRugInspectionSource
{
    const int MaxVisible = 1024;
    /// <summary>Return detached, bounded data for the given host scope; never mutate the host.</summary>
    ValueTask<InspectionSnapshot> CaptureAsync(InspectionAccess access, CancellationToken cancellationToken);
}

public sealed class InspectionCapacityException : Exception;
