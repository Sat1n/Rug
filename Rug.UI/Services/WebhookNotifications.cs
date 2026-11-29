using Microsoft.Extensions.Logging;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

namespace Rug.UI.Services;

/// <summary>Sanitized settings view of the single host notification destination. It carries state
/// words, the host admission and delivery counters only, never the endpoint.</summary>
internal sealed record WebhookNotificationRow(
    string State, bool CanEnable, bool CanRevoke, bool Draining, long Generation, string Delivery, bool? RetryEnabled);

/// <summary>Host ownership for the webhook destination used from Settings. The destination lives for
/// the current run only and is never persisted; the shared entry is closed with the scheduler.</summary>
internal sealed class WebhookNotifications
{
    private readonly HostNotificationEntry _entry;
    private readonly ILogger<WebhookNotifications> _logger;

    public WebhookNotifications(HostNotificationEntry entry, ILogger<WebhookNotifications> logger)
    {
        _entry = entry;
        _logger = logger;
    }

    /// <summary>Read on the UI thread; it allocates the sanitized row only. The admission flags come
    /// from the host, which alone knows whether a previous generation has released its resources.</summary>
    public WebhookNotificationRow Snapshot()
    {
        HostNotificationSnapshot snapshot = _entry.HostSnapshot;
        string state = snapshot.State switch
        {
            HostNotificationState.Disabled => "未启用",
            HostNotificationState.Enabled => $"已启用 · 第 {snapshot.Generation} 代",
            HostNotificationState.Revoking => "正在撤销",
            HostNotificationState.Revoked when snapshot.Draining => "已撤销，正在清理",
            HostNotificationState.Revoked => "已撤销",
            _ => "已关闭"
        };
        return new(state, snapshot.CanEnable,
            CanRevoke: snapshot.State == HostNotificationState.Enabled,
            snapshot.Draining, snapshot.Generation, Describe(snapshot), snapshot.RetryEnabled);
    }

    /// <summary>Enables one destination for this run. The address is used here and dropped; it is
    /// neither stored nor logged, and enabling sends no request.</summary>
    public Task EnableAsync(string address, bool retryEnabled) => Task.Run(() =>
    {
        _entry.Enable(new Uri(address.Trim(), UriKind.Absolute), WebhookOptions.Default with { RetryEnabled = retryEnabled });
        _logger.LogInformation("Webhook notifications {Action} completed generation={Generation}",
            "enable", _entry.HostSnapshot.Generation);
    });

    /// <summary>Returns with the shared shutdown budget. A still-draining old generation is reported
    /// through <see cref="Snapshot"/> instead of delaying this completion.</summary>
    public Task RevokeAsync() => _entry.RevokeAsync().AsTask();

    private static string Describe(HostNotificationSnapshot snapshot)
    {
        WebhookDeliverySnapshot? webhook = snapshot.Webhook;
        if (webhook is null || webhook.Attempted == 0) return "尚无投递";
        string text = $"投递 · 事件 {webhook.Attempted} · HTTP 尝试 {webhook.RequestAttempts}" +
            $" · 成功 {webhook.Succeeded} · 被拒 {webhook.HttpRejected} · 传输失败 {webhook.TransportFailed}" +
            $" · 超时 {webhook.TimedOut} · 宿主取消 {webhook.HostCancelled}" +
            $" · 重试次数耗尽 {webhook.RetryExhausted} · 总预算耗尽 {webhook.BudgetExhausted}";
        return webhook.LastOutcome is { } outcome
            ? $"{text} · 上次结果 {WebhookResultCodes.For(outcome)}" +
              (webhook.LastHttpStatus is { } status ? $" ({status})" : "")
            : $"{text} · 上次结果 无";
    }
}
