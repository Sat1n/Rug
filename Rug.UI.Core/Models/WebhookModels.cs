#nullable enable
namespace Rug.UI.Core.Models;

/// <summary>Fixed webhook delivery outcomes. Only 2xx is success.</summary>
public enum WebhookDeliveryOutcome { Success, HttpRejected, TransportFailed, TimedOut, HostCancelled, Invalid, RetryExhausted, BudgetExhausted }

/// <summary>Fixed result codes used in logs and evidence; they never include a URL or body.</summary>
public static class WebhookResultCodes
{
    public const string Success = "success";
    public const string HttpRejected = "http_rejected";
    public const string TransportFailed = "transport_failed";
    public const string TimedOut = "timeout";
    public const string HostCancelled = "host_cancelled";
    public const string Invalid = "invalid";

    public static string For(WebhookDeliveryOutcome outcome) => outcome switch
    {
        WebhookDeliveryOutcome.Success => Success,
        WebhookDeliveryOutcome.HttpRejected => HttpRejected,
        WebhookDeliveryOutcome.TransportFailed => TransportFailed,
        WebhookDeliveryOutcome.TimedOut => TimedOut,
        WebhookDeliveryOutcome.HostCancelled => HostCancelled,
        WebhookDeliveryOutcome.Invalid => Invalid,
        WebhookDeliveryOutcome.RetryExhausted => "retry_exhausted",
        WebhookDeliveryOutcome.BudgetExhausted => "budget_exhausted",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };
}

/// <summary>Host-supplied webhook policy. The endpoint itself is fixed at sink construction.</summary>
public sealed record WebhookOptions(TimeSpan RequestTimeout, bool RetryEnabled = false)
{
    public static WebhookOptions Default { get; } = new(TimeSpan.FromSeconds(5));
}

/// <summary>Sanitized delivery diagnostics. It carries no endpoint, headers or response body.</summary>
public sealed record WebhookDeliverySnapshot(
    int Attempted,
    int Succeeded,
    int HttpRejected,
    int TransportFailed,
    int TimedOut,
    int HostCancelled,
    int Invalid,
    WebhookDeliveryOutcome? LastOutcome,
    int? LastHttpStatus,
    Guid? LastIncidentId,
    long LastElapsedMilliseconds,
    TimeSpan RequestTimeout,
    long RequestAttempts = 0,
    int RetryExhausted = 0,
    int BudgetExhausted = 0,
    Guid? LastDeliveryId = null,
    int LastRequestAttempts = 0);
