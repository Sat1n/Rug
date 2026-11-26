#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Fixed-target webhook delivery for one notification event.
/// The endpoint is immutable; production accepts HTTPS only and redirects are never followed.
/// Logs contain only the fixed result code, HTTP status and incident ID.</summary>
public sealed class WebhookNotificationSink : INotificationSink, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Uri _endpoint;
    private readonly WebhookOptions _options;
    private readonly HttpClient _client;
    private readonly ILogger<WebhookNotificationSink> _logger;
    private readonly object _lastGate = new();
    private int _attempted, _succeeded, _httpRejected, _transportFailed, _timedOut, _hostCancelled, _invalid;
    private WebhookDeliveryOutcome? _lastOutcome;
    private int? _lastHttpStatus;
    private Guid? _lastIncidentId;
    private long _lastElapsedMilliseconds;

    public WebhookNotificationSink(Uri endpoint, WebhookOptions? options = null,
        ILogger<WebhookNotificationSink>? logger = null)
        : this(endpoint, options, allowInsecureLoopback: false, logger) { }

    /// <summary>Isolated loopback HTTP and TLS test trust are reachable only through this internal constructor.</summary>
    internal WebhookNotificationSink(Uri endpoint, WebhookOptions? options, bool allowInsecureLoopback,
        ILogger<WebhookNotificationSink>? logger = null, SocketsHttpHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _options = options ?? WebhookOptions.Default;
        if (_options.RequestTimeout <= TimeSpan.Zero || _options.RequestTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(options), "Webhook request timeout must be greater than zero and at most 30 seconds.");
        ValidateEndpoint(endpoint, allowInsecureLoopback);
        _endpoint = endpoint;
        _logger = logger ?? NullLogger<WebhookNotificationSink>.Instance;
        SocketsHttpHandler http = handler ?? new SocketsHttpHandler();
        http.AllowAutoRedirect = false;
        http.UseCookies = false;
        http.UseProxy = false;
        _client = new HttpClient(http, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public WebhookDeliverySnapshot Snapshot
    {
        get
        {
            lock (_lastGate)
                return new(
                    Volatile.Read(ref _attempted), Volatile.Read(ref _succeeded),
                    Volatile.Read(ref _httpRejected), Volatile.Read(ref _transportFailed),
                    Volatile.Read(ref _timedOut), Volatile.Read(ref _hostCancelled),
                    Volatile.Read(ref _invalid), _lastOutcome, _lastHttpStatus, _lastIncidentId,
                    _lastElapsedMilliseconds, _options.RequestTimeout);
        }
    }

    public async ValueTask DeliverAsync(NotificationEvent notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        Interlocked.Increment(ref _attempted);
        Guid? incidentId = notification.IncidentId;
        var watch = Stopwatch.StartNew();
        byte[] body;
        try { body = BuildPayload(notification); }
        catch (Exception error)
        {
            Complete(WebhookDeliveryOutcome.Invalid, null, incidentId, watch.Elapsed);
            throw new InvalidOperationException("Webhook notification payload is not supported.", error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            request.Headers.ExpectContinue = false;
            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Content = content;
            using HttpResponseMessage response = await _client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 200 and <= 299)
            {
                Complete(WebhookDeliveryOutcome.Success, status, incidentId, watch.Elapsed);
                return;
            }
            Complete(WebhookDeliveryOutcome.HttpRejected, status, incidentId, watch.Elapsed);
            throw new WebhookRejectedException(response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Complete(WebhookDeliveryOutcome.HostCancelled, null, incidentId, watch.Elapsed);
            throw;
        }
        catch (OperationCanceledException)
        {
            Complete(WebhookDeliveryOutcome.TimedOut, null, incidentId, watch.Elapsed);
            throw new TimeoutException("Webhook request timed out.");
        }
        catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
        {
            Complete(WebhookDeliveryOutcome.HostCancelled, null, incidentId, watch.Elapsed);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (HttpRequestException error) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Complete(WebhookDeliveryOutcome.TimedOut, null, incidentId, watch.Elapsed);
            throw new TimeoutException("Webhook request timed out.", error);
        }
        catch (HttpRequestException)
        {
            Complete(WebhookDeliveryOutcome.TransportFailed, null, incidentId, watch.Elapsed);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private void Complete(WebhookDeliveryOutcome outcome, int? status, Guid? incidentId, TimeSpan elapsed)
    {
        switch (outcome)
        {
            case WebhookDeliveryOutcome.Success: Interlocked.Increment(ref _succeeded); break;
            case WebhookDeliveryOutcome.HttpRejected: Interlocked.Increment(ref _httpRejected); break;
            case WebhookDeliveryOutcome.TransportFailed: Interlocked.Increment(ref _transportFailed); break;
            case WebhookDeliveryOutcome.TimedOut: Interlocked.Increment(ref _timedOut); break;
            case WebhookDeliveryOutcome.HostCancelled: Interlocked.Increment(ref _hostCancelled); break;
            case WebhookDeliveryOutcome.Invalid: Interlocked.Increment(ref _invalid); break;
        }
        lock (_lastGate)
        {
            _lastOutcome = outcome; _lastHttpStatus = status; _lastIncidentId = incidentId;
            _lastElapsedMilliseconds = (long)elapsed.TotalMilliseconds;
        }
        string code = WebhookResultCodes.For(outcome);
        if (outcome == WebhookDeliveryOutcome.Success)
            _logger.LogInformation("Webhook delivery {ResultCode} status={HttpStatus} incident={IncidentId}",
                code, status, incidentId);
        else
            _logger.LogWarning("Webhook delivery {ResultCode} status={HttpStatus} incident={IncidentId}",
                code, status, incidentId);
    }

    private static byte[] BuildPayload(NotificationEvent notification)
    {
        if (notification.Version != NotificationEvent.CurrentVersion)
            throw new InvalidOperationException("Unsupported notification version.");
        string type = notification.Kind switch
        {
            NotificationKind.AnomalyAwaitingHuman => "anomaly.awaiting_human",
            NotificationKind.Faulted => "run.faulted",
            _ => throw new InvalidOperationException("Unsupported notification kind.")
        };
        string reason = notification.Kind switch
        {
            NotificationKind.AnomalyAwaitingHuman when notification.ReasonCode == NotificationReasonCodes.AwaitingHuman
                => NotificationReasonCodes.AwaitingHuman,
            NotificationKind.Faulted when notification.ReasonCode == NotificationReasonCodes.Faulted
                => NotificationReasonCodes.Faulted,
            _ => throw new InvalidOperationException("Unsupported notification reason code.")
        };
        if (notification.Kind == NotificationKind.AnomalyAwaitingHuman && notification.IncidentId is null)
            throw new InvalidOperationException("AwaitingHuman requires an incident identity.");
        // The outbound summary is an allowlisted host constant, never arbitrary event text.
        // This keeps paths, exception text or other caller content out of the webhook body.
        string summary = notification.Kind switch
        {
            NotificationKind.AnomalyAwaitingHuman when string.Equals(notification.Summary,
                NotificationSummaries.AwaitingHuman, StringComparison.Ordinal) => NotificationSummaries.AwaitingHuman,
            NotificationKind.Faulted when string.Equals(notification.Summary,
                NotificationSummaries.Faulted, StringComparison.Ordinal) => NotificationSummaries.Faulted,
            _ => throw new InvalidOperationException("Notification summary is not the fixed host summary for this event.")
        };

        var payload = new Payload(notification.Version, type, notification.IncidentId?.ToString("D"), reason,
            summary, notification.OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        return JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
    }

    internal static void ValidateEndpoint(Uri endpoint, bool allowInsecureLoopback)
    {
        if (!endpoint.IsAbsoluteUri || string.IsNullOrEmpty(endpoint.Host))
            throw new ArgumentException("Webhook endpoint must be an absolute URL.", nameof(endpoint));
        if (endpoint.UserInfo.Length != 0)
            throw new ArgumentException("Webhook endpoint must not contain embedded credentials.", nameof(endpoint));
        if (endpoint.Scheme == Uri.UriSchemeHttps) return;
        if (endpoint.Scheme == Uri.UriSchemeHttp && allowInsecureLoopback && endpoint.IsLoopback) return;
        throw new ArgumentException("Webhook endpoint must use HTTPS; HTTP is allowed only for loopback tests.", nameof(endpoint));
    }

    private sealed record Payload(int Version, string Type, string? IncidentId, string ReasonCode,
        string Summary, string OccurredAt);
}

/// <summary>Non-2xx response. The message is fixed and never includes a response body.</summary>
public sealed class WebhookRejectedException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public WebhookRejectedException(HttpStatusCode statusCode)
        : base("Webhook endpoint rejected the notification.")
    {
        StatusCode = statusCode;
    }
}
