#nullable enable
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Abstractions;

/// <summary>Non-blocking publish and bounded queue diagnostics; delivery never runs on the task path.</summary>
public interface INotificationPublisher
{
    NotificationPublishResult Publish(NotificationEvent notification);
    NotificationPublishResult Skip(string reason);
    NotificationQueueSnapshot Snapshot { get; }
    ValueTask CloseAsync();
}
