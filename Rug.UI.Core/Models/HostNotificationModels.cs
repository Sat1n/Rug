#nullable enable
namespace Rug.UI.Core.Models;

/// <summary>Host-managed notification lifecycle. Reading configuration does not create a queue.</summary>
/// <summary>Enabled is the only delivering state. Disabled means never enabled; Revoked means a
/// previous authorization was withdrawn and a new destination needs an independent Enable.</summary>
public enum HostNotificationState { Disabled, Enabled, Revoking, Revoked, Closed }

/// <summary>Sanitized host notification diagnostics; no endpoint, headers or payload.</summary>
public sealed record HostNotificationSnapshot(
    HostNotificationState State,
    long Generation,
    NotificationQueueSnapshot Queue,
    WebhookDeliverySnapshot? Webhook,
    long DisabledPublishes,
    long ClosingPublishes)
{
    public bool Enabled => State == HostNotificationState.Enabled;
}
