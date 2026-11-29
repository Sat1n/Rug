#nullable enable
namespace Rug.UI.Core.Models;

/// <summary>Evidence, not inferred support. Only Verified permits optional request features.</summary>
public enum VlmCapabilityState { Unknown, Configured, ServiceDeclared, Verified, Unsupported }
public sealed record VlmCapabilities(VlmCapabilityState Images = VlmCapabilityState.Unknown,
    VlmCapabilityState StructuredOutput = VlmCapabilityState.Unknown,
    VlmCapabilityState Tools = VlmCapabilityState.Unknown);
public sealed record VlmModel(string Id, VlmCapabilities Capabilities);
public enum VlmOutputFormat { Text, JsonObject }
public enum VlmError
{
    None, InvalidRequest, UnknownProvider, UnknownModel, CapabilityUnknown, CapabilityUnsupported,
    Busy, Closed, Cancelled, DeadlineExceeded, AuthenticationFailed, RateLimited, ServiceUnavailable,
    ConnectionFailed, RedirectRejected, InvalidResponse, EmptyResponse, ResponseTooLarge,
    OutputTruncated, ProviderFailure, ImageBudgetExceeded
}

/// <summary>Detached host provenance; no handle, lease, execution authority or frozen frame age.</summary>
public sealed record VlmSource(Guid InstanceId, long RunGeneration, Guid? RecoveryId,
    Guid TargetBindingId, Guid ObservationId, Guid FrameId, int OriginalWidth, int OriginalHeight,
    PixelTransform? ImageToClient = null, long? RecoveryGeneration = null, Guid? IncidentId = null,
    Guid? TraceId = null, Guid? HostSessionId = null, VlmImageTransfer? ImageTransfer = null,
    ObservationTime? ObservationTime = null);

/// <summary>Owned immutable encoded image. No path/URL input; callers/providers only receive copies.</summary>
public sealed class VlmImage
{
    public const int AbsoluteMaxBytes = 16 * 1024 * 1024;
    private readonly byte[] _bytes;
    public string MediaType { get; }
    public int Width { get; }
    public int Height { get; }
    public int ByteCount => _bytes.Length;
    public VlmImage(ReadOnlySpan<byte> encoded, string mediaType, int width, int height)
    {
        if (encoded.Length is < 1 or > AbsoluteMaxBytes || width is < 1 or > 32768 || height is < 1 or > 32768 ||
            mediaType is not ("image/png" or "image/jpeg")) throw new ArgumentException("Invalid bounded image.");
        _bytes = encoded.ToArray(); MediaType = mediaType; Width = width; Height = height;
    }
    public byte[] CopyEncoded() => (byte[])_bytes.Clone();
}

/// <summary>Trusted host submission only; no plugin/Lua endpoint. RequestId is assigned by the service.</summary>
public sealed record VlmSubmission(string ProviderId, string ModelId, string Text,
    DateTimeOffset? Deadline = null, VlmImage? Image = null, VlmSource? Source = null,
    VlmOutputFormat Format = VlmOutputFormat.Text, VlmImagePolicy? ImagePolicy = null);
public sealed record VlmRequest(Guid RequestId, string ProviderId, string ModelId, string Text,
    DateTimeOffset Deadline, int MaxOutputTokens, VlmImage? Image, VlmSource? Source, VlmOutputFormat Format, VlmImagePolicy? ImagePolicy = null);
public sealed record VlmUsage(long? InputTokens = null, long? OutputTokens = null, long? TotalTokens = null,
    decimal? Cost = null, string? Currency = null);
public sealed record VlmProviderResult(string? Text = null, string? StructuredJson = null,
    string? ActualModel = null, VlmUsage? Usage = null, VlmError Error = VlmError.None,
    bool Retryable = false, TimeSpan? RetryAfter = null, string? ToolSuggestionsJson = null,
    string? FinishReason = null, VlmImageRejection? ImageRejection = null);
public sealed record VlmResult(Guid RequestId, string ProviderId, string ModelId, VlmProviderResult Response,
    VlmSource? Source = null, VlmImageTransfer? ImageTransfer = null);
public enum VlmCallPhase { CallerReturned, WorkCompleted }
public sealed record VlmCallRecord(Guid RequestId, string ProviderId, string ModelId, VlmCallPhase Phase,
    VlmError Error, DateTimeOffset Utc, long Timestamp, long TimestampFrequency, TimeSpan Elapsed,
    VlmUsage? Usage, VlmSource? Source, Guid ClockId,
    string ClockDomain = "VLM service TimeProvider monotonic domain (compare only identical ClockId)",
    VlmImageRejection? ImageRejection = null, VlmImageTransfer? ImageTransfer = null, string? ActualModel = null);
public sealed record VlmServiceHealth(bool Closed, int ActualOutstanding, long DiagnosticDrops,
    long DiagnosticFailures);
public sealed record VlmLimits(int MaxConcurrency = 1, int MaxTextBytes = 64 * 1024,
    int MaxImageBytes = 4 * 1024 * 1024, int MaxResponseBytes = 1024 * 1024,
    int MaxOutputTokens = 1024, TimeSpan? RequestTimeout = null)
{
    public TimeSpan Timeout => RequestTimeout ?? TimeSpan.FromSeconds(20);
}
