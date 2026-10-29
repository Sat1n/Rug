using System.Text.Json;
using System.Text.Json.Serialization;
using Rug.UI.Core.Models;

namespace Rug.Agent;

/// <summary>Local trusted file only. No credentials/endpoints, service queries or implicit application.
/// @shape configuration: <=64KiB, <=64 exact provider/model entries, depth<=12.
/// @source schema: docs/phase4/vlm-images.example.json</summary>
public static class VlmImageConfiguration
{
    public const int MaxFileBytes = 64 * 1024;
    private sealed record Document(int SchemaVersion, IReadOnlyList<VlmImagePolicyDefinition> Entries);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    public static IReadOnlyList<VlmImagePolicyDefinition> Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[MaxFileBytes + 1]; int total = 0;
        while (total < buffer.Length) { int n = stream.Read(buffer, total, buffer.Length - total); if (n == 0) break; total += n; }
        return Parse(buffer.AsSpan(0, total));
    }
    public static IReadOnlyList<VlmImagePolicyDefinition> Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 2 or > MaxFileBytes) throw new InvalidDataException("Image configuration size limit.");
        using var doc = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
        Unique(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v)) throw new InvalidDataException("Missing/invalid image configuration version.");
        if (v != 1) throw new NotSupportedException("Unsupported image configuration version.");
        var parsed = JsonSerializer.Deserialize<Document>(bytes, Options) ?? throw new InvalidDataException("Missing image configuration.");
        if (parsed.Entries is null) throw new InvalidDataException("Missing image entries.");
        // Validate every entry before returning/publishing any. Reconstruct detached read-only lists.
        var catalog = new VlmImagePolicyCatalog(parsed.Entries);
        return Array.AsReadOnly(parsed.Entries.Select(d =>
        {
            var p = catalog.Select(d.ProviderId, d.ModelId);
            return new VlmImagePolicyDefinition(p.ProviderId, p.ModelId, p.PolicyId, p.Revision, p.Host, p.ProviderLimits, p.VisualProcessing);
        }).ToArray());
    }
    private static void Unique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in element.EnumerateObject())
            { if (!seen.Add(p.Name)) throw new InvalidDataException("Duplicate image configuration field."); Unique(p.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) Unique(child);
    }
    /// <summary>Explicit information-only association. No hard limit or capability promotion, no network.</summary>
    public static VlmImagePolicyDefinition AssociateLlamaDiscovery(VlmImagePolicyDefinition definition, string providerId,
        VlmDiscoveredModel model, VlmRuntimeInfo? runtime = null)
    {
        if (definition.ProviderId != providerId || definition.ModelId != model.Id || runtime is not null && runtime.ModelId != model.Id)
            throw new ArgumentException("Discovery policy scope mismatch.");
        var facts = (definition.VisualProcessing ?? []).ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var f in (runtime?.VisualProcessing ?? []).Concat(model.VisualProcessing ?? []))
            if (!facts.TryGetValue(f.Name, out var current) || current.State != ImageFactState.Known && f.State == ImageFactState.Known)
                facts[f.Name] = f;
        var result = definition with { VisualProcessing = Array.AsReadOnly(facts.Values.ToArray()) };
        _ = new VlmImagePolicyCatalog([result]);
        return result;
    }
}
