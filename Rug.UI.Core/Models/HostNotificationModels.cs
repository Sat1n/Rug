#nullable enable
using System.Net;
using System.Net.Http;
using System.Net.Security;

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

    /// <summary>The fixed retry policy of an enabled generation, or null when none is delivering.</summary>
    public bool? RetryEnabled { get; init; }

    /// <summary>Host-provided admission for a new destination. It is false while a revoke is
    /// registered, including after its budget returned but the old generation is still draining,
    /// and after the host closed. A UI follows this instead of inferring from the state word.</summary>
    public bool CanEnable { get; init; } = true;

    /// <summary>A revoke is still registered: its budget has returned but the old generation has
    /// not finished releasing resources. With <see cref="HostNotificationState.Revoked"/> this is
    /// the "revoked, still cleaning" case a UI must keep distinct from a settled revoke.</summary>
    public bool Draining { get; init; }
}

/// <summary>Explicit opt-in hooks for an isolated acceptance fixture that runs the real host
/// composition. Both are null in production: the sink then keeps default TLS validation and
/// resources are released as soon as the drain ends.</summary>
/// <param name="HandlerFactory">Consulted only for loopback HTTPS destinations and only when no
/// test hook supplies a handler. It must pin exactly one test certificate; every other
/// destination keeps the formal client's default chain validation.</param>
/// <param name="BeforeSinkRelease">Awaited before a sink is disposed, so a fixture can hold an old
/// generation in the draining state. It never runs on a budgeted path.</param>
public sealed record HostNotificationHooks(
    Func<Uri, SocketsHttpHandler?>? HandlerFactory = null,
    Func<CancellationToken, ValueTask>? BeforeSinkRelease = null);
