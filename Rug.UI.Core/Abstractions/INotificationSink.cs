#nullable enable
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Abstractions;

/// <summary>Optional host delivery boundary. It receives only the immutable summary and a cancellation token.</summary>
public interface INotificationSink
{
    ValueTask DeliverAsync(NotificationEvent notification, CancellationToken cancellationToken);
}
