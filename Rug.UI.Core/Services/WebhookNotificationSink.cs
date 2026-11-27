#nullable enable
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
/// Every application attempt must pass the dispatcher's synchronous admission boundary, so a
/// retry cannot start after the host revoked or closed.
/// Logs contain only the fixed result code, HTTP status, delivery ID and incident ID.</summary>
public sealed class WebhookNotificationSink : INotificationSink, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    private readonly TimeProvider _clock;
    private readonly Uri _endpoint;
    private readonly WebhookOptions _options;
    private readonly HttpClient _client;
    private readonly ILogger<WebhookNotificationSink> _logger;
    private readonly object _lastGate = new();
    private int _attempted, _succeeded, _httpRejected, _transportFailed, _timedOut, _hostCancelled, _invalid;
    private long _requests;
    private int _exhausted, _budgetExhausted, _lastAttempts;
    private Guid? _lastDelivery;
    private WebhookDeliveryOutcome? _lastOutcome;
    private int? _lastHttpStatus;
    private Guid? _lastIncidentId;
    private long _lastElapsedMilliseconds;

    public WebhookNotificationSink(Uri endpoint, WebhookOptions? options = null,
        ILogger<WebhookNotificationSink>? logger = null)
        : this(endpoint, options, allowInsecureLoopback: false, logger) { }

    /// <summary>Isolated loopback HTTP and TLS test trust are reachable only through this internal constructor.</summary>
    internal WebhookNotificationSink(Uri endpoint, WebhookOptions? options, bool allowInsecureLoopback,
        ILogger<WebhookNotificationSink>? logger = null, SocketsHttpHandler? handler = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _clock = clock ?? TimeProvider.System;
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
                    _lastElapsedMilliseconds, _options.RequestTimeout, Interlocked.Read(ref _requests),
                    Volatile.Read(ref _exhausted), Volatile.Read(ref _budgetExhausted), _lastDelivery, _lastAttempts);
        }
    }

    public async ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(admission);
        Interlocked.Increment(ref _attempted);
        Guid delivery = Guid.NewGuid();
        long started = _clock.GetTimestamp();
        int attempts = 0;
        bool admissionRefused = false;
        TimeSpan Remaining() => Budget - _clock.GetElapsedTime(started);
        void Finish(WebhookDeliveryOutcome outcome, int? status = null) =>
            Complete(outcome, status, notification.IncidentId, _clock.GetElapsedTime(started), delivery, attempts);
        byte[] body;
        try { body = BuildPayload(notification); }
        catch (Exception error)
        {
            Finish(WebhookDeliveryOutcome.Invalid);
            throw new InvalidOperationException("Webhook notification payload is not supported.", error);
        }

        using var budget = _options.RetryEnabled
            ? new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(0, Remaining().Ticks)), _clock)
            : new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            if (_options.RetryEnabled && Remaining() <= TimeSpan.Zero) throw new OperationCanceledException();
        }

        // Attempt admission is the synchronous close boundary: a retry may not start after the host
        // revoked or closed, even when the cancellation callback has not run yet. The token below is
        // only a wake-up for an attempt already in flight.
        void Admit()
        {
            if (!admission.TryAdmit())
            {
                admissionRefused = true;
                throw new OperationCanceledException(cancellationToken);
            }
            Check();
        }

        try
        {
            while (true)
            {
                using var timer = new CancellationTokenSource(_options.RequestTimeout, _clock);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timer.Token);
                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
                request.Headers.ExpectContinue = false;
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                Admit();
                attempts++;
                Interlocked.Increment(ref _requests);
                int status;
                TimeSpan delay;
                try
                {
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token).ConfigureAwait(false);
                    Check();
                    timeout.Token.ThrowIfCancellationRequested();
                    status = (int)response.StatusCode;
                    delay = _options.RetryEnabled && status is 429 or 503 ? RetryDelay(response.Headers) : TimeSpan.Zero;
                }
                catch (HttpRequestException) when (timeout.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                    (_options.RetryEnabled && Remaining() <= TimeSpan.Zero))
                {
                    throw new OperationCanceledException(timeout.Token);
                }
                // One entry per application attempt, so a host that enables retries can follow every
                // attempt of one delivery ID. Production logging admits Information by default.
                _logger.LogInformation("Webhook attempt delivery={DeliveryId} attempt={Attempt} status={HttpStatus}",
                    delivery, attempts, status);
                Check();
                if (status is >= 200 and <= 299)
                {
                    Finish(WebhookDeliveryOutcome.Success, status);
                    return;
                }
                if (!_options.RetryEnabled || status is not (429 or 503) || attempts == 3)
                {
                    Finish(_options.RetryEnabled && status is 429 or 503
                        ? WebhookDeliveryOutcome.RetryExhausted : WebhookDeliveryOutcome.HttpRejected, status);
                    throw new WebhookRejectedException((HttpStatusCode)status);
                }
                Admit();
                if (delay >= Remaining())
                {
                    Finish(WebhookDeliveryOutcome.BudgetExhausted, status);
                    throw new TimeoutException("Webhook delivery budget exhausted.");
                }
                await Task.Delay(delay, _clock, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (admissionRefused)
        {
            // Close admission refused the attempt that was about to start; an earlier attempt may
            // already have reached the peer, so this is host cancellation, not a request timeout.
            Finish(WebhookDeliveryOutcome.HostCancelled);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Finish(WebhookDeliveryOutcome.HostCancelled);
            throw;
        }
        catch (OperationCanceledException) when (_options.RetryEnabled && (budget.IsCancellationRequested || Remaining() <= TimeSpan.Zero))
        {
            Finish(WebhookDeliveryOutcome.BudgetExhausted);
            throw new TimeoutException("Webhook delivery budget exhausted.");
        }
        catch (OperationCanceledException)
        {
            Finish(WebhookDeliveryOutcome.TimedOut);
            throw new TimeoutException("Webhook request timed out.");
        }
        catch (HttpRequestException)
        {
            Finish(WebhookDeliveryOutcome.TransportFailed);
            throw;
        }
    }

    private TimeSpan RetryDelay(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("Retry-After", out var values))
        {
            var candidates = values.Take(2).ToArray();
            if (candidates.Length == 1 && RetryConditionHeaderValue.TryParse(candidates[0], out var retry))
            {
                var delay = retry.Delta ?? retry.Date!.Value - _clock.GetUtcNow();
                return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
            }
        }
        return TimeSpan.FromMilliseconds(500);
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private void Complete(WebhookDeliveryOutcome outcome, int? status, Guid? incidentId, TimeSpan elapsed, Guid delivery, int attempts)
    {
        switch (outcome)
        {
            case WebhookDeliveryOutcome.Success: Interlocked.Increment(ref _succeeded); break;
            case WebhookDeliveryOutcome.HttpRejected: Interlocked.Increment(ref _httpRejected); break;
            case WebhookDeliveryOutcome.TransportFailed: Interlocked.Increment(ref _transportFailed); break;
            case WebhookDeliveryOutcome.TimedOut: Interlocked.Increment(ref _timedOut); break;
            case WebhookDeliveryOutcome.HostCancelled: Interlocked.Increment(ref _hostCancelled); break;
            case WebhookDeliveryOutcome.RetryExhausted: Interlocked.Increment(ref _exhausted); break;
            case WebhookDeliveryOutcome.BudgetExhausted: Interlocked.Increment(ref _budgetExhausted); break;
            case WebhookDeliveryOutcome.Invalid: Interlocked.Increment(ref _invalid); break;
        }
        lock (_lastGate)
        {
            _lastDelivery = delivery;
            _lastAttempts = attempts;
            _lastOutcome = outcome; _lastHttpStatus = status; _lastIncidentId = incidentId;
            _lastElapsedMilliseconds = (long)elapsed.TotalMilliseconds;
        }
        string code = WebhookResultCodes.For(outcome);
        if (outcome == WebhookDeliveryOutcome.Success)
            _logger.LogInformation("Webhook delivery {ResultCode} status={HttpStatus} incident={IncidentId} delivery={DeliveryId} attempts={Attempts}",
                code, status, incidentId, delivery, attempts);
        else
            _logger.LogWarning("Webhook delivery {ResultCode} status={HttpStatus} incident={IncidentId} delivery={DeliveryId} attempts={Attempts}",
                code, status, incidentId, delivery, attempts);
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
