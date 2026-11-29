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
    IReadOnlyList<VlmImageFact>? VisualProcessing = null)
{
    /// <summary>Compares independently read snapshots. Fact order is incidental, but missing facts differ from an empty list.</summary>
    public bool HasSameConfiguration(VlmRuntimeInfo? other) =>
        other is not null &&
        ModelId == other.ModelId &&
        BuildInfo == other.BuildInfo &&
        RuntimeContextSize == other.RuntimeContextSize &&
        RuntimeSlots == other.RuntimeSlots &&
        ModelFileName == other.ModelFileName &&
        ModelPathFingerprint == other.ModelPathFingerprint &&
        SameVisualFacts(VisualProcessing, other.VisualProcessing);

    public static bool SameVisualFacts(IReadOnlyList<VlmImageFact>? expected, IReadOnlyList<VlmImageFact>? actual)
    {
        if (expected is null || actual is null) return expected is null && actual is null;
        return expected.Count == actual.Count &&
            expected.OrderBy(f => f.Name, StringComparer.Ordinal)
                .SequenceEqual(actual.OrderBy(f => f.Name, StringComparer.Ordinal));
    }
}
public sealed record VlmRuntimeResult(Guid RequestId, VlmError Error, VlmRuntimeInfo? Info);
