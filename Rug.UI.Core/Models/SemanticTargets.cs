#nullable enable
namespace Rug.UI.Core.Models;

public enum SemanticTargetAction { Click }
public sealed record SemanticTargetDefinition(string TargetId, string Name, string Description, string TemplateResource,
    float Threshold, SemanticTargetAction Action = SemanticTargetAction.Click);

public enum SemanticTargetMatchStatus { Unique, NoMatch, BelowThreshold, Ambiguous, Incomplete }
public sealed record SemanticTargetCandidate(Guid CandidateId, string TargetId, string Name, string Description);
public sealed record SemanticTargetMatch(string TargetId, SemanticTargetMatchStatus Status, double? Score = null);
public sealed record SemanticCandidateSnapshot(Guid SnapshotId, PluginInstallation Installation, string Scenario,
    long RegistrationVersion, string RegistrationFingerprint, Guid InstanceId, long RunGeneration, Guid TargetBindingId,
    Guid RecoveryId, long RecoveryGeneration, Guid ObservationId, Guid FrameId,
    IReadOnlyList<SemanticTargetCandidate> Candidates, IReadOnlyList<SemanticTargetMatch> Matches)
{
    internal IReadOnlyDictionary<Guid, TemplateMatchResult>? Positions { get; init; }
    internal IReadOnlyDictionary<Guid, string>? TemplateHashes { get; init; }
}

public enum SemanticPreviewStatus { Selected, NeedsHuman, NoCandidates, Rejected, Busy, Superseded, Cancelled }
public sealed record SemanticTargetPreview(SemanticPreviewStatus Status, Guid? RequestId = null,
    SemanticCandidateSnapshot? Snapshot = null, Guid? CandidateId = null, string? TargetId = null,
    string? Summary = null, VlmError Error = VlmError.None, TimeSpan? SourceAge = null);

/// <summary>Detached projection. Coordinates and template resources stay in the host.</summary>
public sealed record SemanticSelectionInput(VlmImage Image, VlmSource Source, VlmImagePolicy? ImagePolicy,
    Guid SnapshotId, string TrustedInstructions, string Context, IReadOnlyList<SemanticTargetCandidate> Candidates);
public sealed record SemanticSelectionReply(SemanticPreviewStatus Status, Guid? RequestId, Guid? CandidateId = null,
    string? Summary = null, VlmError Error = VlmError.None);

/// <summary>Explicit trusted permit for one left PostMessage click. Target metadata alone is not permission.</summary>
public sealed record SemanticRecoveryExecutionPermission(PluginInstallation Installation, string Scenario,
    string TargetId, string ObservedClickPolicyId = "roi-consistency-v1", int? MaxAgeMs = null);

public enum SemanticExecutionStage
{
    Selected, Relocated, InputStarted, ClickCompleted, Rejected, Cancelled, Failed,
    ValidationRejected, ValidationPassed, LuaReleased
}
public sealed record SemanticExecutionRecord(SemanticExecutionStage Stage, Guid InstanceId, long RunGeneration,
    Guid TargetBindingId, Guid RecoveryId, long RecoveryGeneration, Guid? IncidentId, Guid? TraceId,
    Guid RequestId, long RegistrationVersion, string RegistrationFingerprint, Guid SnapshotId, Guid CandidateId,
    string TargetId, Guid PreviewFrameId, Guid? RelocationFrameId, string? Reason, bool OutcomeUncertain,
    Guid? RelocationObservationId = null, NativeFrameTime? RelocationTime = null);
