#nullable enable
namespace Rug.UI.Core.Models;

public enum VlmModelLoadState { Unknown, Unloaded, Loading, Loaded, Sleeping, Failed }
/// <summary>Read-only service declarations, never capability verification or new file access targets.</summary>
public sealed record VlmDiscoveredModel(string Id, VlmModelLoadState LoadState, string? ReportedState,
    IReadOnlyList<string>? InputModalities, IReadOnlyList<string>? OutputModalities,
    long? DeclaredContextLength, int? ListedContextSize, int? ListedParallelism,
    string? ModelFileName, string? ProjectorFileName,
    string? ModelPathFingerprint = null, string? ProjectorPathFingerprint = null,
    IReadOnlyList<VlmImageFact>? VisualProcessing = null);
public sealed record VlmDiscoverySnapshot(IReadOnlyList<VlmDiscoveredModel> Models);
public sealed record VlmDiscoveryResult(Guid RequestId, VlmError Error, VlmDiscoverySnapshot? Snapshot);
/// <summary>Runtime response facts, separate from GGUF context length and listed launch arguments.</summary>
public sealed record VlmRuntimeInfo(string ModelId, string? BuildInfo, int? RuntimeContextSize,
    int? RuntimeSlots, string? ModelFileName, string? ModelPathFingerprint = null,
    IReadOnlyList<VlmImageFact>? VisualProcessing = null);
public sealed record VlmRuntimeResult(Guid RequestId, VlmError Error, VlmRuntimeInfo? Info);
