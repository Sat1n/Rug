using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.Agent;

/// <summary>Host-only configuration. BaseUri is an origin, never supplied by model/plugin output.</summary>
public sealed record LlamaCppRouterOptions(Uri BaseUri, IReadOnlyList<VlmModel> Models,
    string ProviderId = "llama.cpp", string? ApiKey = null, double Temperature = 0.2,
    VlmLimits? Limits = null, bool? EnableThinking = null, VlmImagePolicyCatalog? ImagePolicies = null)
{
    public override string ToString() => "LlamaCppRouterOptions (host configuration; credentials redacted)";
}

/// <summary>Nonstreaming, no redirects, retries, model management or tool execution.</summary>
public sealed partial class LlamaCppRouterProvider : IVlmProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _completion;
    private readonly string? _key;
    private readonly double _temperature;
    private readonly VlmLimits _limits;
    private readonly Uri _origin;
    private readonly bool? _enableThinking;
    private readonly VlmProbePermit? _probe;
    private readonly VlmImagePolicyCatalog? _imagePolicies;
    private readonly int _configuredImageCeiling;
    public string Id { get; }
    public IReadOnlyList<VlmModel> Models { get; }
    // Validation-only lifecycle observation; contains no request body or response content.
    internal Action<Guid, Task>? HttpStarted { get; set; }
    public LlamaCppRouterProvider(LlamaCppRouterOptions options) : this(options, new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 16,
        MaxConnectionsPerServer = 8
    }) { }

    // Only offline tests can supply a handler. Production always owns redirect-disabled transport.
    internal LlamaCppRouterProvider(LlamaCppRouterOptions options, VlmProbePermit probe)
        : this(options, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            MaxResponseHeadersLength = 16, MaxConnectionsPerServer = 8 }, probe) { }
    internal LlamaCppRouterProvider(LlamaCppRouterOptions options, HttpMessageHandler handler, VlmProbePermit? probe = null)
    {
        if (!options.BaseUri.IsAbsoluteUri || options.BaseUri.Scheme is not ("http" or "https") ||
            options.BaseUri.UserInfo.Length != 0 || options.BaseUri.Query.Length != 0 || options.BaseUri.Fragment.Length != 0 ||
            options.BaseUri.AbsolutePath != "/" || string.IsNullOrWhiteSpace(options.ProviderId) || options.ProviderId.Length > 256 ||
            !double.IsFinite(options.Temperature) || options.Temperature is < 0 or > 2 ||
            options.ApiKey?.Length > 4096 || options.ApiKey?.Any(c => c < 32 || c > 126) == true) throw new ArgumentException("Invalid host router options.");
        Models = Array.AsReadOnly(options.Models.Take(129).ToArray());
        if (Models.Count is < 1 or > 128 || Models.Any(m => string.IsNullOrWhiteSpace(m.Id) || m.Id.Length > 256 ||
            m.Id.Any(char.IsControl) || m.Capabilities is null) || Models.Select(m => m.Id).Distinct().Count() != Models.Count)
            throw new ArgumentException("Invalid host model registry.");
        _limits = options.Limits ?? new();
        _imagePolicies = options.ImagePolicies;
        _configuredImageCeiling = options.ImagePolicies is null ? _limits.MaxImageBytes : options.Limits?.MaxImageBytes ?? VlmImage.AbsoluteMaxBytes;
        if (_limits.MaxResponseBytes is < 1 or > 4 * 1024 * 1024 || _limits.MaxTextBytes is < 1 or > 1024 * 1024 ||
            _limits.MaxImageBytes is < 1 or > VlmImage.AbsoluteMaxBytes || _limits.MaxOutputTokens is < 1 or > 8192)
            throw new ArgumentException("Invalid host transport limits.");
        Id = options.ProviderId; _key = options.ApiKey; _temperature = options.Temperature;
        _origin = options.BaseUri; _enableThinking = options.EnableThinking; _probe = probe;
        _completion = new(options.BaseUri, "v1/chat/completions");
        _http = new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
    public VlmImagePolicy GetImagePolicy(string modelId, VlmImagePolicy? pinned = null)
    {
        var p = pinned ?? _imagePolicies?.Select(Id, modelId) ?? VlmImagePolicy.Legacy(Id, modelId, _limits.MaxImageBytes);
        if (_imagePolicies is not null ? !_imagePolicies.Owns(p, Id, modelId) : p.CatalogId != Guid.Empty || p.ProviderId != Id || p.ModelId != modelId)
            throw new VlmImageBudgetException(new("policy-owner", ImageBudgetOrigin.Service, null, null, null, null, p.PolicyId, p.Revision));
        return p.ConstrainEncodedBytes(_configuredImageCeiling);
    }

    /// <summary>@shape request: host-owned bounded data; HTTP: one nonstreaming chat request, <=body cap.
    /// @source protocol: https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md</summary>
    public async Task<VlmProviderResult> CompleteAsync(VlmRequest request, CancellationToken cancellationToken)
    {
        if (request.ProviderId != Id || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Text) ||
            Encoding.UTF8.GetByteCount(request.Text) > _limits.MaxTextBytes || request.MaxOutputTokens < 1 ||
            request.MaxOutputTokens > _limits.MaxOutputTokens ||
            !Enum.IsDefined(request.Format)) return new(Error: VlmError.InvalidRequest);
        var model = Models.SingleOrDefault(m => m.Id == request.ModelId);
        if (model is null) return new(Error: VlmError.UnknownModel);
        bool probing = _probe?.TryUse(request) == true;
        if (!probing && request.Image is not null && model.Capabilities.Images != VlmCapabilityState.Verified)
            return new(Error: model.Capabilities.Images == VlmCapabilityState.Unsupported ? VlmError.CapabilityUnsupported : VlmError.CapabilityUnknown);
        if (!probing && request.Format != VlmOutputFormat.Text && model.Capabilities.StructuredOutput != VlmCapabilityState.Verified)
            return new(Error: model.Capabilities.StructuredOutput == VlmCapabilityState.Unsupported ? VlmError.CapabilityUnsupported : VlmError.CapabilityUnknown);
        try
        {
            var policy = request.Image is not null || request.ImagePolicy is not null || _imagePolicies is not null ? GetImagePolicy(request.ModelId, request.ImagePolicy) : null;
            if (request.Image is {} image)
            {
                if (policy!.CheckEncoded(image) is {} rejection) return new(Error: VlmError.ImageBudgetExceeded, ImageRejection: rejection);
                if (policy.Check("requestBodyBytes", 4L * ((image.ByteCount + 2L) / 3) + Encoding.UTF8.GetByteCount(request.Text), image.Width, image.Height) is {} bodyRejection)
                    return new(Error: VlmError.ImageBudgetExceeded, ImageRejection: bodyRejection);
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, _completion);
            message.Headers.Add("X-Request-ID", request.RequestId.ToString("D"));
            if (!string.IsNullOrEmpty(_key)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
            message.Content = new ByteArrayContent(BuildBody(request, policy));
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            Task<HttpResponseMessage> sending = _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            try { HttpStarted?.Invoke(request.RequestId, sending); } catch { /* Observation cannot alter HTTP decisions. */ }
            using HttpResponseMessage response = await sending.ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400) return new(Error: VlmError.RedirectRejected);
            if (!response.IsSuccessStatusCode)
            {
                VlmError error = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => VlmError.AuthenticationFailed,
                    HttpStatusCode.TooManyRequests => VlmError.RateLimited,
                    HttpStatusCode.NotFound => VlmError.UnknownModel,
                    _ when (int)response.StatusCode >= 500 => VlmError.ServiceUnavailable,
                    _ => VlmError.InvalidRequest
                };
                // Never expose remote error bodies/reason phrases (may echo prompt, key or URL).
                TimeSpan? retry = response.Headers.RetryAfter?.Delta;
                if (retry is null && response.Headers.RetryAfter?.Date is { } date) retry = date - DateTimeOffset.UtcNow;
                if (retry < TimeSpan.Zero || retry > TimeSpan.FromDays(1)) retry = null;
                return new(Error: error, Retryable: error is VlmError.RateLimited or VlmError.ServiceUnavailable, RetryAfter: retry);
            }
            if (response.Content.Headers.ContentLength > _limits.MaxResponseBytes) return new(Error: VlmError.ResponseTooLarge);
            if (response.Content.Headers.ContentEncoding.Count != 0) return new(Error: VlmError.InvalidResponse);
            using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var bytes = new MemoryStream();
            byte[] buffer = new byte[8192];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length,
                    _limits.MaxResponseBytes + 1 - (int)bytes.Length)), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                bytes.Write(buffer, 0, read);
                if (bytes.Length > _limits.MaxResponseBytes) return new(Error: VlmError.ResponseTooLarge);
            }
            return Parse(bytes.ToArray(), request.Format);
        }
        catch (OperationCanceledException) { throw; }
        catch (VlmImageBudgetException e) { return new(Error: VlmError.ImageBudgetExceeded, ImageRejection: e.Rejection); }
        catch (HttpRequestException) { return new(Error: VlmError.ConnectionFailed, Retryable: true); }
        catch (IOException) { return new(Error: VlmError.ConnectionFailed, Retryable: true); }
        catch (JsonException) { return new(Error: VlmError.InvalidResponse); }
    }

    private byte[] BuildBody(VlmRequest r, VlmImagePolicy? policy)
    {
        using var output = new ImageBodyStream(policy, r.Image);
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject(); json.WriteString("model", r.ModelId); json.WriteBoolean("stream", false);
            json.WriteNumber("n", 1); json.WriteNumber("max_tokens", r.MaxOutputTokens); json.WriteNumber("temperature", _temperature);
            if (_enableThinking is { } thinking)
            { json.WriteStartObject("chat_template_kwargs"); json.WriteBoolean("enable_thinking", thinking); json.WriteEndObject(); }
            if (r.Format == VlmOutputFormat.JsonObject)
            { json.WriteStartObject("response_format"); json.WriteString("type", "json_object"); json.WriteEndObject(); }
            json.WriteStartArray("messages"); json.WriteStartObject(); json.WriteString("role", "user");
            if (r.Image is null) json.WriteString("content", r.Text);
            else
            {
                json.WriteStartArray("content"); json.WriteStartObject(); json.WriteString("type", "text");
                json.WriteString("text", r.Text); json.WriteEndObject();
                json.WriteStartObject(); json.WriteString("type", "image_url"); json.WriteStartObject("image_url");
                json.WriteString("url", $"data:{r.Image.MediaType};base64,{Convert.ToBase64String(r.Image.CopyEncoded())}");
                json.WriteEndObject(); json.WriteEndObject(); json.WriteEndArray();
            }
            json.WriteEndObject(); json.WriteEndArray(); json.WriteEndObject();
        }
        return output.ToArray();
    }

    private static VlmProviderResult Parse(byte[] bytes, VlmOutputFormat format)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1) return new(Error: VlmError.InvalidResponse);
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("finish_reason", out var finish) ||
            finish.ValueKind != JsonValueKind.String) return new(Error: VlmError.InvalidResponse);
        string? model = null;
        if (root.TryGetProperty("model", out var actual) && actual.ValueKind != JsonValueKind.Null)
        { if (actual.ValueKind != JsonValueKind.String || actual.GetString()!.Length > 256) return new(Error: VlmError.InvalidResponse); model = actual.GetString(); }
        VlmUsage? usage = null;
        if (root.TryGetProperty("usage", out var u) && u.ValueKind != JsonValueKind.Null)
        {
            if (u.ValueKind != JsonValueKind.Object || !Count(u, "prompt_tokens", out var input) ||
                !Count(u, "completion_tokens", out var output) || !Count(u, "total_tokens", out var total)) return new(Error: VlmError.InvalidResponse);
            usage = new(input, output, total); // No documented cost contract: unknown, never zero-filled.
        }
        if (finish.GetString() == "length") return new(ActualModel: model, Usage: usage, Error: VlmError.OutputTruncated, FinishReason: "length");
        if (finish.GetString() is not ("stop" or "tool_calls")) return new(Error: VlmError.InvalidResponse);
        string? text = null, tools = null;
        if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
        { if (content.ValueKind != JsonValueKind.String) return new(Error: VlmError.InvalidResponse); text = content.GetString(); }
        if (message.TryGetProperty("tool_calls", out var suggestions))
        { if (suggestions.ValueKind != JsonValueKind.Array) return new(Error: VlmError.InvalidResponse); if (suggestions.GetArrayLength() > 0) tools = suggestions.GetRawText(); }
        if (string.IsNullOrWhiteSpace(text) && tools is null) return new(Error: VlmError.EmptyResponse);
        string? structured = null;
        if (format == VlmOutputFormat.JsonObject)
        {
            if (string.IsNullOrWhiteSpace(text)) return new(Error: VlmError.InvalidResponse);
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) return new(Error: VlmError.InvalidResponse);
            structured = text;
        }
        return new(text, structured, model, usage, ToolSuggestionsJson: tools, FinishReason: finish.GetString());
    }
    private static bool Count(JsonElement u, string key, out long? result)
    {
        result = null;
        if (!u.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out long value) || value < 0) return false;
        result = value; return true;
    }
    public void Dispose() => _http.Dispose(); // Host must drain actual service work before disposing its transports.
}
