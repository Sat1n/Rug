#nullable enable
using System.Collections.ObjectModel;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Optional trusted host composition. Uses one held recovery frame and never opens business admission.</summary>
public sealed partial class SemanticTargetPreviewComposition(
    SemanticTargetRegistry registry, ITemplateMatchService matcher, ISemanticTargetSelector selector,
    IEnumerable<SemanticRecoveryExecutionPermission>? execution = null, ObservedClickServices? observedClicks = null)
{
    internal SemanticTargetRegistry Registry { get; } = registry;
    private readonly Dictionary<(PluginInstallation, string, string), SemanticRecoveryExecutionPermission> _execution =
        ValidateExecutionPermissions(execution);
    private readonly ObservedClickServices _clicks = observedClicks ?? new();
    internal VlmImagePolicy? GetImagePolicy() => selector.GetImagePolicy();

    /// <summary>@shape frame: held original BGRA; result: detached candidates plus private image positions.
    /// @source observation: Services/RecoveryCoordinator.cs#class:RecoveryCoordinator</summary>
    internal async Task<SemanticCandidateSnapshot> LocateAsync(SemanticTargetRegistry.Registration registration,
        RecoveryRequest request, CapturedFrame frame, ObservationEnvelope observation, Action check,
        CancellationToken cancellationToken)
    {
        var candidates = new List<SemanticTargetCandidate>();
        var evidence = new List<SemanticTargetMatch>();
        var positions = new Dictionary<Guid, TemplateMatchResult>();
        var hashes = new Dictionary<Guid, string>();
        foreach (var target in registration.Targets)
        {
            check();
            var path = TemplateResourcePath.ResolveInside(registration.Installation.Directory, target.TemplateResource);
            using var pinned = PermissionFor(registration, target.TargetId) is null ? null : OpenTemplate(path);
            var hash = pinned is null ? null : HashTemplate(pinned);
            check();
            var (status, match) = await MatchAsync(frame, target, path, check, cancellationToken).ConfigureAwait(false);
            evidence.Add(new(target.TargetId, status, match?.Score));
            if (match is null) continue;
            var candidate = new SemanticTargetCandidate(Guid.NewGuid(), target.TargetId, target.Name, target.Description);
            positions.Add(candidate.CandidateId, match);
            if (hash is not null) hashes.Add(candidate.CandidateId, hash);
            candidates.Add(candidate);
        }
        return new(Guid.NewGuid(), registration.Installation, registration.Scenario, registration.Version,
            registration.Fingerprint, request.InstanceId, request.RunGeneration, request.TargetBindingId!.Value,
            request.RecoveryId, request.RecoveryGeneration, observation.ObservationId, observation.FrameId,
            candidates.AsReadOnly(), evidence.AsReadOnly())
        {
            Positions = new ReadOnlyDictionary<Guid, TemplateMatchResult>(positions),
            TemplateHashes = new ReadOnlyDictionary<Guid, string>(hashes)
        };
    }

    private async Task<(SemanticTargetMatchStatus Status, TemplateMatchResult? Match)> MatchAsync(CapturedFrame frame,
        SemanticTargetDefinition target, string path, Action check, CancellationToken cancellationToken)
    {
        var hits = await matcher.MatchFrameAsync(frame, path, target.Threshold, cancellationToken).ConfigureAwait(false);
        check();
        if (hits.Count >= ITemplateMatchService.ResultCapacity) return (SemanticTargetMatchStatus.Incomplete, null);
        TemplateMatchResult? match = null;
        int qualified = 0;
        foreach (var hit in hits)
        {
            if (hit is null || !double.IsFinite(hit.Score) || hit.Score is < -1 or > 1 ||
                hit.X < 0 || hit.X >= frame.Width || hit.Y < 0 || hit.Y >= frame.Height)
                throw new InvalidDataException("Template matcher returned invalid position or confidence.");
            if (hit.Score < target.Threshold) continue;
            qualified++;
            match = hit;
        }
        return qualified == 1 ? (SemanticTargetMatchStatus.Unique, match) :
            (qualified > 1 ? SemanticTargetMatchStatus.Ambiguous :
                hits.Count == 0 ? SemanticTargetMatchStatus.NoMatch : SemanticTargetMatchStatus.BelowThreshold, null);
    }

    internal async Task<SemanticTargetPreview> SelectAsync(SemanticTargetRegistry.Registration registration,
        RecoveryRequest request, RecoveryDiagnosticEvidence evidence, SemanticCandidateSnapshot snapshot,
        RecoveryAttemptBudget budget, CancellationToken token)
    {
        var observation = evidence.Observation;
        if (snapshot.Installation != registration.Installation || snapshot.Installation != request.Installation ||
            snapshot.Scenario != registration.Scenario || snapshot.Scenario != request.Scenario ||
            snapshot.RegistrationVersion != registration.Version || snapshot.RegistrationFingerprint != registration.Fingerprint ||
            snapshot.InstanceId != request.InstanceId || snapshot.RunGeneration != request.RunGeneration ||
            snapshot.TargetBindingId != request.TargetBindingId || snapshot.RecoveryId != request.RecoveryId ||
            snapshot.RecoveryGeneration != request.RecoveryGeneration ||
            observation.Run.PluginId != request.PluginId || observation.Run.InstanceId != snapshot.InstanceId ||
            observation.Run.RunGeneration != snapshot.RunGeneration || observation.Run.TargetBindingId != snapshot.TargetBindingId ||
            snapshot.ObservationId != observation.ObservationId || snapshot.FrameId != observation.FrameId ||
            observation.Image.Width != evidence.Image.Width || observation.Image.Height != evidence.Image.Height)
            return new(SemanticPreviewStatus.Rejected, Error: VlmError.InvalidRequest);
        if (snapshot.Candidates.Count == 0) return new(SemanticPreviewStatus.NoCandidates, Snapshot: snapshot);
        var source = new VlmSource(request.InstanceId, request.RunGeneration, request.RecoveryId, snapshot.TargetBindingId,
            snapshot.ObservationId, snapshot.FrameId, evidence.Image.Width, evidence.Image.Height,
            observation.Geometry.ImageToClient, request.RecoveryGeneration, request.IncidentId, request.TraceId,
            request.HostSessionId, ObservationTime: observation.Time);
        budget.Check(token);
        var reply = await selector.SelectAsync(new(evidence.Image, source, evidence.ImagePolicy, snapshot.SnapshotId,
            registration.Instructions, request.Context, snapshot.Candidates), budget, token).ConfigureAwait(false);
        budget.Check(token);
        var selected = reply.CandidateId is { } id ? snapshot.Candidates.SingleOrDefault(c => c.CandidateId == id) : null;
        if ((reply.Status == SemanticPreviewStatus.Selected && selected is null) ||
            (reply.Status != SemanticPreviewStatus.Selected && reply.CandidateId is not null) ||
            reply.Status is not (SemanticPreviewStatus.Selected or SemanticPreviewStatus.NeedsHuman or
                SemanticPreviewStatus.Busy or SemanticPreviewStatus.Rejected or SemanticPreviewStatus.Cancelled))
            return new(SemanticPreviewStatus.Rejected, reply.RequestId, snapshot, Error: VlmError.InvalidResponse);
        return new(reply.Status, reply.RequestId, snapshot, selected?.CandidateId, selected?.TargetId, reply.Summary, reply.Error);
    }
}
