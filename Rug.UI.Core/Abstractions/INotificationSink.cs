#nullable enable
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Abstractions;

/// <summary>Synchronous close-admission boundary shared with delivery. The host closes
/// admission synchronously, while the cancellation token may only be signalled asynchronously
/// afterwards; a sink that starts another attempt - for example the next webhook retry - must be
/// refused here, not only through the token.</summary>
public interface INotificationAdmission
{
    /// <summary>Admit one delivery attempt. Returns <c>false</c> once close admission has been
    /// closed. This call is atomic with the close boundary: an attempt that is admitted
    /// linearizes before the close, and an attempt that starts after it is never admitted.</summary>
    bool TryAdmit();
}

/// <summary>Optional host delivery boundary. It receives only the immutable summary, the
/// synchronous admission boundary and a cancellation token.</summary>
public interface INotificationSink
{
    ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission,
        CancellationToken cancellationToken);
}
