using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.Agent;

/// <summary>Separate immutable discovery snapshots. Uses the same bounded service lifecycle, not inference.</summary>
public sealed class LlamaCppModelDiscovery : IVlmModelDiscovery
{
    private const string MetadataModel = "host-metadata";
    private readonly VlmRequestService _service;
    private readonly string _providerId;
    private sealed class Provider(LlamaCppRouterProvider router) : IVlmProvider
    {
        public string Id => router.Id;
        public IReadOnlyList<VlmModel> Models { get; } = Array.AsReadOnly(new[] { new VlmModel(MetadataModel, new()) });
        public Task<VlmProviderResult> CompleteAsync(VlmRequest request, CancellationToken ct)
            => router.ReadMetadataAsync(request.RequestId, request.Text == "list" ? null : request.Text, ct);
    }
    public LlamaCppModelDiscovery(LlamaCppRouterProvider router, VlmLimits? limits = null, TimeProvider? clock = null)
    { _providerId = router.Id; _service = new([new Provider(router)], limits, clock); }
    public VlmServiceHealth Health => _service.Health;
    public async Task<VlmDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default, DateTimeOffset? deadline = null)
    {
        var result = await _service.ExecuteAsync(new(_providerId, MetadataModel, "list", deadline), cancellationToken).ConfigureAwait(false);
        if (result.Response.Error != VlmError.None) return new(result.RequestId, result.Response.Error, null);
        var snapshot = JsonSerializer.Deserialize<VlmDiscoverySnapshot>(result.Response.StructuredJson!)!;
        return new(result.RequestId, VlmError.None, new(Array.AsReadOnly(snapshot.Models.Select(m => m with
        { InputModalities = m.InputModalities is null ? null : Array.AsReadOnly(m.InputModalities.ToArray()),
          OutputModalities = m.OutputModalities is null ? null : Array.AsReadOnly(m.OutputModalities.ToArray()),
          VisualProcessing = m.VisualProcessing is null ? null : Array.AsReadOnly(m.VisualProcessing.ToArray()) }).ToArray())));
    }
    public async Task<VlmRuntimeResult> ReadRuntimeAsync(string modelId, CancellationToken cancellationToken = default, DateTimeOffset? deadline = null)
    {
        if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || modelId == "list") return new(Guid.NewGuid(), VlmError.InvalidRequest, null);
        var result = await _service.ExecuteAsync(new(_providerId, MetadataModel, modelId, deadline), cancellationToken).ConfigureAwait(false);
        var info = result.Response.Error == VlmError.None ? JsonSerializer.Deserialize<VlmRuntimeInfo>(result.Response.StructuredJson!) : null;
        return new(result.RequestId, result.Response.Error, info is null ? null : info with
        { VisualProcessing = info.VisualProcessing is null ? null : Array.AsReadOnly(info.VisualProcessing.ToArray()) });
    }
    public Task<VlmServiceHealth> CloseAsync() => _service.CloseAsync();
    public Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => _service.DrainAsync(timeout, cancellationToken);
    public ValueTask DisposeAsync() => _service.DisposeAsync();
}

public sealed partial class LlamaCppRouterProvider
{
    /// <summary>@shape GET list: <=128 entries, <=16 modalities; props: bounded whitelisted scalars.
    /// @source protocol: server README models/props; args/preset are NEVER executed or used as paths.</summary>
    internal async Task<VlmProviderResult> ReadMetadataAsync(Guid id, string? runtimeModel, CancellationToken ct)
    {
        if (runtimeModel is not null && !Models.Any(m => m.Id == runtimeModel)) return new(Error: VlmError.UnknownModel);
        Uri uri = new(_origin, runtimeModel is null ? "v1/models" : "props?model=" + Uri.EscapeDataString(runtimeModel) + "&autoload=false");
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, uri);
            message.Headers.Add("X-Request-ID", id.ToString("D"));
            if (!string.IsNullOrEmpty(_key)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400) return new(Error: VlmError.RedirectRejected);
            if (!response.IsSuccessStatusCode) return new(Error: response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => VlmError.AuthenticationFailed,
                HttpStatusCode.TooManyRequests => VlmError.RateLimited,
                HttpStatusCode.NotFound => VlmError.UnknownModel,
                _ when (int)response.StatusCode >= 500 => VlmError.ServiceUnavailable,
                _ => VlmError.InvalidRequest
            });
            if (response.Content.Headers.ContentLength > _limits.MaxResponseBytes) return new(Error: VlmError.ResponseTooLarge);
            if (response.Content.Headers.ContentEncoding.Count != 0) return new(Error: VlmError.InvalidResponse);
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var bytes = new MemoryStream(); byte[] buffer = new byte[8192];
            while (true)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, _limits.MaxResponseBytes + 1 - (int)bytes.Length)), ct).ConfigureAwait(false);
                if (n == 0) break; bytes.Write(buffer, 0, n);
                if (bytes.Length > _limits.MaxResponseBytes) return new(Error: VlmError.ResponseTooLarge);
            }
            return runtimeModel is null ? ParseDiscovery(bytes.ToArray()) : ParseRuntime(bytes.ToArray(), runtimeModel);
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return new(Error: VlmError.ConnectionFailed); }
        catch (IOException) { return new(Error: VlmError.ConnectionFailed); }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        { return new(Error: VlmError.InvalidResponse); }
    }

    internal static VlmProviderResult ParseDiscovery(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 128) return new(Error: VlmError.InvalidResponse);
            List<VlmDiscoveredModel> models = [];
            foreach (var model in data.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object) throw new JsonException();
                string id = Text(model, "id", 256) ?? throw new JsonException();
                if (string.IsNullOrWhiteSpace(id) || models.Any(m => m.Id == id)) throw new JsonException();
                string? state = null; bool failed = false; int? context = null, parallel = null; string? file = null, projector = null, modelPath = null, projectorPath = null;
                var visual = new List<VlmImageFact>();
                if (Object(model, "status") is { } status)
                {
                    state = Text(status, "value", 48);
                    if(status.TryGetProperty("failed",out var failure) && failure.ValueKind!=JsonValueKind.Null)
                    {if(failure.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new JsonException();failed=failure.GetBoolean();}
                    if (status.TryGetProperty("args", out var args) && args.ValueKind != JsonValueKind.Null)
                    {
                        if (args.ValueKind != JsonValueKind.Array || args.GetArrayLength() > 256) throw new JsonException();
                        string[] items = args.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String && a.GetString()!.Length <= 4096
                            ? a.GetString()! : throw new JsonException()).ToArray();
                        for (int i = 0; i < items.Length; i++)
                        {
                            string flag = items[i].Split('=')[0];
                            if (flag is not ("--ctx-size" or "-c" or "--parallel" or "-np" or "--model" or "-m" or "--mmproj" or "--image-max-tokens" or "--mtmd-batch-max-tokens")) continue;
                            string value = items[i].Contains('=') ? items[i][(items[i].IndexOf('=') + 1)..] : ++i < items.Length ? items[i] : throw new JsonException();
                            if (flag is "--model" or "-m") {file = FileName(value);modelPath = PathFingerprint(value);}
                            else if (flag == "--mmproj") {projector = FileName(value);projectorPath = PathFingerprint(value);}
                            else if (flag is "--image-max-tokens" or "--mtmd-batch-max-tokens")
                            {
                                if (!int.TryParse(value, out int tokens) || tokens < -1) throw new JsonException();
                                string name = flag == "--image-max-tokens" ? "imageMaxTokens" : "mtmdBatchMaxTokens";
                                if (visual.Any(f => f.Name == name)) throw new JsonException();
                                visual.Add(new(name, tokens > 0 ? ImageFactState.Known : ImageFactState.Unknown, tokens > 0 ? tokens : null, null,
                                    flag == "--image-max-tokens" ? "tokens/image" : "tokens/batch", ImageFactSource.ServiceResponse,
                                    "llama.cpp listed configuration; build unknown", "/v1/models status.args " + flag));
                            }
                            else
                            {
                                if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) || n <= 0) throw new JsonException();
                                if (flag is "--ctx-size" or "-c") context = n; else parallel = n;
                            }
                        }
                    }
                }
                var architecture = Object(model, "architecture"); var meta = Object(model, "meta");
                long? declared = Integer(model, "context_length") ?? (meta is { } m ? Integer(m, "context_length") ?? Integer(m, "n_ctx_train") : null);
                models.Add(new(id, failed ? VlmModelLoadState.Failed : state switch { "unloaded" => VlmModelLoadState.Unloaded, "loading" => VlmModelLoadState.Loading,
                    "loaded" => VlmModelLoadState.Loaded, "sleeping" => VlmModelLoadState.Sleeping, "failed" => VlmModelLoadState.Failed,
                    _ => VlmModelLoadState.Unknown }, state,
                    architecture is { } a ? Modalities(a, "input_modalities") : null,
                    architecture is { } b ? Modalities(b, "output_modalities") : null,
                    declared, context, parallel, file, projector, modelPath, projectorPath, Visual(visual, architecture)));
            }
            return new(StructuredJson: JsonSerializer.Serialize(new VlmDiscoverySnapshot(Array.AsReadOnly(models.ToArray()))));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return new(Error: VlmError.InvalidResponse); }
    }
    private static IReadOnlyList<VlmImageFact> Visual(List<VlmImageFact> facts, JsonElement? architecture)
    {
        if (architecture is {} a && Modalities(a, "input_modalities") is {} modes)
            facts.Add(new("visionInput", ImageFactState.Known, null, modes.Contains("image") ? "service-declared image" : "service-declared no image",
                "description", ImageFactSource.ServiceResponse, "llama.cpp service response; build unknown", "/v1/models architecture.input_modalities"));
        foreach (var (name, unit) in new[] { ("imageMaxTokens", "tokens/image"), ("mtmdBatchMaxTokens", "tokens/batch"),
            ("encoderWidth", "pixels"), ("encoderHeight", "pixels"), ("recommendedWidth", "pixels"), ("recommendedHeight", "pixels"), ("serverResize", "description") })
            if (!facts.Any(f => f.Name == name)) facts.Add(new(name, ImageFactState.Unknown, null, null, unit, ImageFactSource.ServiceResponse,
                "llama.cpp service response; build unknown", "not exposed by selected discovery fields"));
        return Array.AsReadOnly(facts.ToArray());
    }
    private static VlmProviderResult ParseRuntime(byte[] bytes, string model)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement; if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        long? context = Object(root, "default_generation_settings") is { } generation ? Integer(generation, "n_ctx") : null;
        long? slots = Integer(root, "total_slots");
        if (context > int.MaxValue || slots > int.MaxValue) throw new JsonException();
        string? path = Text(root, "model_path", 4096);
        var visual = new List<VlmImageFact>();
        string scope = Text(root, "build_info", 256) ?? "llama.cpp runtime; build unknown";
        if (Object(root, "modalities") is {} modalities && modalities.TryGetProperty("vision", out var vision) && vision.ValueKind != JsonValueKind.Null)
        {
            if (vision.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
            visual.Add(new("visionInput", ImageFactState.Known, null, vision.GetBoolean() ? "service-declared image" : "service-declared no image",
                "description", ImageFactSource.ServiceResponse, scope, "/props modalities.vision"));
        }
        var processing = Visual(visual, null).Select(f => f with { VersionScope = scope }).ToArray();
        return new(StructuredJson: JsonSerializer.Serialize(new VlmRuntimeInfo(model, Text(root, "build_info", 256),
            (int?)context, (int?)slots, path is null ? null : FileName(path), path is null ? null : PathFingerprint(path), Array.AsReadOnly(processing))));
    }
    private static string? Text(JsonElement obj, string key, int limit)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > limit || value.GetString()!.Any(char.IsControl)) throw new JsonException();
        return value.GetString();
    }
    private static JsonElement? Object(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException(); return value;
    }
    private static long? Integer(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out long n) || n <= 0) throw new JsonException(); return n;
    }
    private static IReadOnlyList<string>? Modalities(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 16) throw new JsonException();
        return Array.AsReadOnly(value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String && v.GetString()!.Length is > 0 and <= 32 &&
            !v.GetString()!.Any(char.IsControl) ? v.GetString()! : throw new JsonException()).ToArray());
    }
    private static string FileName(string path)
    { string name = path.Replace('\\', '/').Split('/')[^1]; return name.Length <= 256 && !name.Any(char.IsControl) ? name : throw new JsonException(); }
    // Opaque path-string identity, NOT file access or a model-content hash. Case-fold only Windows paths.
    internal static string PathFingerprint(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.Replace('\\','/').ToUpperInvariant() : path)));
}
