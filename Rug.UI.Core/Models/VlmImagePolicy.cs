#nullable enable
namespace Rug.UI.Core.Models;

public enum ImageFactState { Unknown, Known, NotApplicable }
public enum ImageFactSource { HostConfiguration, ServiceResponse, OfficialManual }
/// <summary>Scoped information. Processing facts are never input hard limits.</summary>
public sealed record VlmImageFact(string Name, ImageFactState State, long? Number, string? Text,
    string Unit, ImageFactSource Source, string VersionScope, string Reference);
public sealed record VlmHostImageBudget(int MaxEncodedBytes = VlmImage.AbsoluteMaxBytes,
    int MaxRequestBodyBytes = VlmImagePolicy.AbsoluteMaxRequestBodyBytes,
    long MaxRawFrameBytes = VlmImagePolicy.AbsoluteMaxRawFrameBytes,
    int? MaxWidth = null, int? MaxHeight = null, long? MaxPixels = null);
public sealed record VlmImagePolicyDefinition(string ProviderId, string ModelId, string PolicyId, long Revision,
    VlmHostImageBudget Host, IReadOnlyList<VlmImageFact>? ProviderLimits = null,
    IReadOnlyList<VlmImageFact>? VisualProcessing = null, string Mode = "original");
public enum ImageBudgetOrigin { Host, Provider, Service, Absolute }
public sealed record VlmImageRejection(string Rule, ImageBudgetOrigin Origin, long? Actual, long? Limit,
    int? Width, int? Height, string? PolicyId, long? Revision);
public sealed class VlmImageBudgetException(VlmImageRejection rejection) : InvalidOperationException("VLM image budget rejected: " + rejection.Rule)
{ public VlmImageRejection Rejection { get; } = rejection; }
public sealed record VlmImageTransfer(string PolicyId, long Revision, int OriginalWidth, int OriginalHeight,
    int SentWidth, int SentHeight, int EncodedBytes, string Mode = "original", string ServerTransform = "unknown", string? PolicyFingerprint = null);
public sealed record VlmEffectiveImageLimit(string Name, long Value, string Unit, ImageBudgetOrigin Origin);

/// <summary>Host-created immutable snapshot. No discovery response can promote capabilities or supply new destinations.
/// @shape limits: bounded per provider/model; no token-to-pixel conversion.
/// @source configuration: Rug.Agent/VlmImageConfiguration.cs#class:VlmImageConfiguration</summary>
public sealed class VlmImagePolicy
{
    public const int AbsoluteMaxRequestBodyBytes = 32 * 1024 * 1024;
    public const long AbsoluteMaxRawFrameBytes = 64L * 1024 * 1024;
    public Guid CatalogId { get; }
    public string ProviderId { get; }
    public string ModelId { get; }
    public string PolicyId { get; }
    public long Revision { get; }
    public string Fingerprint { get; }
    public int? ServiceEncodedCeiling { get; }
    public VlmHostImageBudget Host { get; }
    public IReadOnlyList<VlmImageFact> ProviderLimits { get; }
    public IReadOnlyList<VlmImageFact> VisualProcessing { get; }
    public IReadOnlyList<VlmImageFact> HostFacts => Array.AsReadOnly(new[]
    {
        HostFact("encodedBytes", Host.MaxEncodedBytes, "bytes"), HostFact("requestBodyBytes", Host.MaxRequestBodyBytes, "bytes"),
        HostFact("rawFrameBytes", Host.MaxRawFrameBytes, "bytes"), HostFact("width", Host.MaxWidth, "pixels"),
        HostFact("height", Host.MaxHeight, "pixels"), HostFact("pixels", Host.MaxPixels, "pixels")
    });
    private VlmImageFact HostFact(string name, long? value, string unit) => new(name, value is null ? ImageFactState.Unknown : ImageFactState.Known,
        value, null, unit, ImageFactSource.HostConfiguration, PolicyId + " revision " + Revision, "trusted host configuration; provider/model scope belongs to this policy");
    public string Mode => "original";
    internal VlmImagePolicy(Guid catalog, VlmImagePolicyDefinition d, int? serviceCeiling = null)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (!Id(d.ProviderId) || !Id(d.ModelId) || !Id(d.PolicyId) || d.Revision <= 0 || d.Mode != "original" || d.Host is null)
            throw new ArgumentException("Invalid image policy identity/mode.");
        var h = d.Host;
        if (h.MaxEncodedBytes is < 1 or > VlmImage.AbsoluteMaxBytes || h.MaxRequestBodyBytes is < 1 or > AbsoluteMaxRequestBodyBytes ||
            h.MaxRawFrameBytes is < 1 or > AbsoluteMaxRawFrameBytes || h.MaxWidth is <= 0 or > 32768 || h.MaxHeight is <= 0 or > 32768 ||
            h.MaxPixels is <= 0 or > 1073741824) throw new ArgumentException("Image host budget exceeds absolute bounds.");
        CatalogId = catalog; ProviderId = d.ProviderId; ModelId = d.ModelId; PolicyId = d.PolicyId; Revision = d.Revision; Host = h;
        ServiceEncodedCeiling = serviceCeiling;
        ProviderLimits = Facts(d.ProviderLimits, false); VisualProcessing = Facts(d.VisualProcessing, true);
        Fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { ProviderId, ModelId, PolicyId, Revision, Host, ProviderLimits, VisualProcessing, ServiceEncodedCeiling })));
    }
    private static bool Id(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 256 && !s.Any(char.IsControl);
    private static IReadOnlyList<VlmImageFact> Facts(IReadOnlyList<VlmImageFact>? input, bool processing)
    {
        var facts = input?.Take(33).ToArray() ?? [];
        if (facts.Any(f => f is null)) throw new ArgumentException("Null image fact.");
        if (facts.Length > 32 || facts.Select(f => f.Name).Distinct().Count() != facts.Length) throw new ArgumentException("Image fact capacity/duplicates.");
        foreach (var f in facts)
        {
            string? unit = f.Name switch
            {
                "encodedBytes" or "requestBodyBytes" when !processing => "bytes",
                "width" or "height" or "pixels" when !processing => "pixels",
                "formats" when !processing => "media-types",
                "imageMaxTokens" when processing => "tokens/image",
                "mtmdBatchMaxTokens" when processing => "tokens/batch",
                "encoderWidth" or "encoderHeight" or "recommendedWidth" or "recommendedHeight" when processing => "pixels",
                "serverResize" or "visionInput" when processing => "description", _ => null
            };
            bool textual = unit is "media-types" or "description";
            if (unit is null || f.Unit != unit || !Enum.IsDefined(f.State) || !Enum.IsDefined(f.Source) ||
                !Id(f.VersionScope) || !Id(f.Reference) || f.Text?.Length > 256 || f.Text?.Any(char.IsControl) == true ||
                (f.State == ImageFactState.Known ? textual ? string.IsNullOrWhiteSpace(f.Text) || f.Number is not null : f.Number is null or <= 0 || f.Text is not null
                    : f.Number is not null || f.Text is not null)) throw new ArgumentException("Invalid image fact.");
            if (f.Name == "formats" && f.State == ImageFactState.Known &&
                f.Text!.Split(',').Any(v => v is not ("image/png" or "image/jpeg"))) throw new ArgumentException("Unsupported configured media type.");
        }
        var result = facts.ToList();
        var expected = processing ? new[] { ("imageMaxTokens", "tokens/image"), ("mtmdBatchMaxTokens", "tokens/batch"),
            ("encoderWidth", "pixels"), ("encoderHeight", "pixels"), ("recommendedWidth", "pixels"), ("recommendedHeight", "pixels"), ("serverResize", "description"), ("visionInput", "description") } :
            new[] { ("encodedBytes", "bytes"), ("requestBodyBytes", "bytes"), ("width", "pixels"), ("height", "pixels"), ("pixels", "pixels"), ("formats", "media-types") };
        foreach (var (name, unit) in expected)
            if (!result.Any(f => f.Name == name)) result.Add(new(name, ImageFactState.Unknown, null, null, unit, ImageFactSource.HostConfiguration,
                "provider/model scope belongs to enclosing policy; version unknown", "not configured or exposed; not a zero/unlimited value"));
        return Array.AsReadOnly(result.ToArray());
    }
    public IReadOnlyList<VlmEffectiveImageLimit> EffectiveLimits => Array.AsReadOnly(new[]
    {
        Effective("encodedBytes", Host.MaxEncodedBytes, "bytes"), Effective("requestBodyBytes", Host.MaxRequestBodyBytes, "bytes"),
        new VlmEffectiveImageLimit("rawFrameBytes", Host.MaxRawFrameBytes, "bytes", ImageBudgetOrigin.Host),
        Effective("width", Host.MaxWidth ?? 32768, "pixels"), Effective("height", Host.MaxHeight ?? 32768, "pixels"),
        Effective("pixels", Host.MaxPixels ?? 1073741824, "pixels")
    });
    private VlmEffectiveImageLimit Effective(string name, long host, string unit)
    {
        var hard = ProviderLimits.FirstOrDefault(f => f.Name == name && f.State == ImageFactState.Known);
        bool absolute = name == "width" && Host.MaxWidth is null || name == "height" && Host.MaxHeight is null || name == "pixels" && Host.MaxPixels is null;
        var origin = absolute ? ImageBudgetOrigin.Absolute : CatalogId == Guid.Empty ? ImageBudgetOrigin.Service : ImageBudgetOrigin.Host;
        var effective = hard?.Number is {} n && n < host ? new(name, n, unit, ImageBudgetOrigin.Provider) : new VlmEffectiveImageLimit(name, host, unit, origin);
        return name == "encodedBytes" && ServiceEncodedCeiling is {} cap && cap < effective.Value ? new(name, cap, unit, ImageBudgetOrigin.Service) : effective;
    }
    public VlmImagePolicy ConstrainEncodedBytes(int cap)
    {
        if (cap is < 1 or > VlmImage.AbsoluteMaxBytes) throw new ArgumentOutOfRangeException(nameof(cap));
        if (cap >= Effective("encodedBytes", Host.MaxEncodedBytes, "bytes").Value) return this;
        return new(CatalogId, new(ProviderId, ModelId, PolicyId, Revision, Host, ProviderLimits, VisualProcessing), cap);
    }
    public VlmImageRejection? Check(string name, long actual, int? width = null, int? height = null)
    {
        var limit = EffectiveLimits.Single(l => l.Name == name);
        return actual > limit.Value ? new(name, limit.Origin, actual, limit.Value, width, height, PolicyId, Revision) : null;
    }
    public void RequireRaw(int width, int height, long rawBytes)
    {
        RequireDimensions(width, height);
        if (Check("rawFrameBytes", rawBytes, width, height) is {} r) throw new VlmImageBudgetException(r);
    }
    public void RequireDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new InvalidDataException("Invalid image dimensions.");
        foreach (var (name, value) in new[] { ("width", (long)width), ("height", (long)height), ("pixels", (long)width * height) })
            if (Check(name, value, width, height) is {} r) throw new VlmImageBudgetException(r);
    }
    public VlmImageRejection? CheckEncoded(VlmImage image)
    {
        try { RequireDimensions(image.Width, image.Height); } catch (VlmImageBudgetException e) { return e.Rejection; }
        return CheckMediaType(image.MediaType, image.Width, image.Height) ?? Check("encodedBytes", image.ByteCount, image.Width, image.Height);
    }
    public VlmImageRejection? CheckMediaType(string mediaType, int width, int height)
    {
        var formats = ProviderLimits.FirstOrDefault(f => f.Name == "formats" && f.State == ImageFactState.Known);
        return formats is not null && !formats.Text!.Split(',').Contains(mediaType)
            ? new("formats", ImageBudgetOrigin.Provider, null, null, width, height, PolicyId, Revision) : null;
    }
    public VlmImageTransfer Transfer(VlmImage image) => new(PolicyId, Revision, image.Width, image.Height, image.Width, image.Height, image.ByteCount, PolicyFingerprint: Fingerprint);
    public static VlmImagePolicy Legacy(string providerId, string modelId, int maxEncodedBytes) =>
        new(Guid.Empty, new(providerId, modelId, "legacy-host-budget", 1, new(MaxEncodedBytes: maxEncodedBytes)));
}

/// <summary>Explicit reload only, all-or-nothing. Old requests retain immutable snapshots; no version registry grows.</summary>
public sealed class VlmImagePolicyCatalog
{
    public Guid Id { get; } = Guid.NewGuid();
    private IReadOnlyDictionary<(string, string), VlmImagePolicy> _current = new Dictionary<(string, string), VlmImagePolicy>();
    public VlmImagePolicyCatalog(IEnumerable<VlmImagePolicyDefinition> definitions) => Replace(definitions);
    public void Replace(IEnumerable<VlmImagePolicyDefinition> definitions)
    {
        var values = definitions.Take(65).Select(d => new VlmImagePolicy(Id, d)).ToArray();
        if (values.Length is < 1 or > 64) throw new ArgumentException("Image configuration entry capacity.");
        var next = values.ToDictionary(v => (v.ProviderId, v.ModelId));
        Volatile.Write(ref _current, next);
    }
    public VlmImagePolicy Select(string providerId, string modelId) =>
        Volatile.Read(ref _current).TryGetValue((providerId, modelId), out var p) ? p :
            throw new VlmImageBudgetException(new("policy-unavailable", ImageBudgetOrigin.Host, null, null, null, null, null, null));
    public bool Owns(VlmImagePolicy policy, string providerId, string modelId) =>
        policy.CatalogId == Id && policy.ProviderId == providerId && policy.ModelId == modelId;
}
