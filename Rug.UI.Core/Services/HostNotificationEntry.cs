#nullable enable
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Stable host notification entry shared by the scheduler and recovery coordinator.
/// It starts disabled: construction creates no queue and no HTTP client. A trusted host must
/// explicitly Enable one fixed webhook destination. Revoke closes old admission before any new
/// address can be enabled; the old queue and sink are never transferred.</summary>
public sealed class HostNotificationEntry : INotificationPublisher, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly ILogger<HostNotificationEntry> _logger;
    private NotificationDispatcher? _dispatcher;
    private INotificationSink? _sink;
    private Task? _revokeTask;
    private Task? _closeTask;
    private HostNotificationState _state = HostNotificationState.Disabled;
    private NotificationQueueSnapshot? _lastQueue;
    private WebhookDeliverySnapshot? _lastWebhook;
    private long _generation, _disabledPublishes, _closingPublishes;

    public HostNotificationEntry(ILogger<HostNotificationEntry>? logger = null)
    {
        _logger = logger ?? NullLogger<HostNotificationEntry>.Instance;
    }

    private Action? _beforeDelivery;

    /// <summary>Test-only gate between dispatcher admission and the sink call. It is read on each
    /// delivery so a controlled test can arm or disarm the gate after Enable.</summary>
    internal Action? BeforeDelivery
    {
        get => Volatile.Read(ref _beforeDelivery);
        set => Volatile.Write(ref _beforeDelivery, value);
    }

    /// <summary>Test-only sink substitution for shutdown-budget and drain tests.</summary>
    internal Func<INotificationSink>? SinkFactoryForTest { get; set; }

    /// <summary>Test-only loopback HTTP enablement; production uses the public HTTPS-only sink constructor.</summary>
    internal bool AllowInsecureLoopbackForTest { get; set; }

    /// <summary>Test-only TLS trust for the isolated loopback HTTPS receiver. A fresh handler is
    /// created per Enable because the owning HttpClient disposes its handler on revoke.</summary>
    internal Func<SocketsHttpHandler>? HandlerFactoryForTest { get; set; }

    /// <summary>Test-only capture of the sink logger for sanitization assertions.</summary>
    internal ILogger<WebhookNotificationSink>? WebhookLoggerForTest { get; set; }

    public HostNotificationState State { get { lock (_gate) return _state; } }

    public HostNotificationSnapshot HostSnapshot
    {
        get
        {
            HostNotificationState state;
            long generation, disabled, closing;
            NotificationDispatcher? dispatcher;
            INotificationSink? sink;
            NotificationQueueSnapshot? lastQueue;
            WebhookDeliverySnapshot? lastWebhook;
            lock (_gate)
            {
                state = _state; generation = _generation;
                disabled = Interlocked.Read(ref _disabledPublishes);
                closing = Interlocked.Read(ref _closingPublishes);
                dispatcher = _dispatcher; sink = _sink;
                lastQueue = _lastQueue; lastWebhook = _lastWebhook;
            }
            NotificationQueueSnapshot queue = dispatcher?.Snapshot ?? lastQueue ?? DisabledQueue(state);
            WebhookDeliverySnapshot? webhook = (sink as WebhookNotificationSink)?.Snapshot ?? lastWebhook;
            return new(state, generation, queue, webhook, disabled, closing);
        }
    }

    public NotificationQueueSnapshot Snapshot => HostSnapshot.Queue;

    /// <summary>Explicitly enable one fixed webhook destination. Requires a completed revoke.</summary>
    public void Enable(Uri endpoint, WebhookOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        long generation;
        lock (_gate)
        {
            if (_state == HostNotificationState.Closed) throw new ObjectDisposedException(nameof(HostNotificationEntry));
            if (_revokeTask is not null)
                throw new InvalidOperationException("Notification revocation is still in progress.");
            if (_state == HostNotificationState.Enabled)
                throw new InvalidOperationException("Notifications are already enabled; revoke first.");

            // Enforce the fixed HTTPS destination and the request budget even when a test
            // substitutes the sink. Production reaches only the public HTTPS-only constructor.
            WebhookNotificationSink.ValidateEndpoint(endpoint, AllowInsecureLoopbackForTest);
            WebhookOptions effective = options ?? WebhookOptions.Default;
            if (effective.RequestTimeout <= TimeSpan.Zero || effective.RequestTimeout > TimeSpan.FromSeconds(30))
                throw new ArgumentOutOfRangeException(nameof(options),
                    "Webhook request timeout must be greater than zero and at most 30 seconds.");
            INotificationSink sink;
            if (SinkFactoryForTest is { } factory) sink = factory();
            else
            {
                SocketsHttpHandler? handler = HandlerFactoryForTest?.Invoke();
                if (handler is not null)
                    sink = new WebhookNotificationSink(endpoint, options, false, WebhookLoggerForTest, handler);
                else if (AllowInsecureLoopbackForTest)
                    sink = new WebhookNotificationSink(endpoint, options, true, WebhookLoggerForTest);
                else
                    sink = new WebhookNotificationSink(endpoint, options, WebhookLoggerForTest);
            }
            NotificationDispatcher dispatcher;
            try { dispatcher = new NotificationDispatcher(sink, NotificationOptions.Default); }
            catch
            {
                _ = DisposeSinkAsync(sink);
                throw;
            }
            dispatcher.BeforeDelivery = () => BeforeDelivery?.Invoke();
            _sink = sink;
            _dispatcher = dispatcher;
            _state = HostNotificationState.Enabled;
            generation = ++_generation;
        }
        _logger.LogInformation("Host notifications {State} generation={Generation}", "enabled", generation);
    }

    /// <summary>Close old admission synchronously, then cancel/drain it under the dispatcher budget.
    /// The old sink is disposed only after the dispatcher's actual work completes.</summary>
    public ValueTask RevokeAsync()
    {
        Task revoke;
        lock (_gate)
        {
            if (_revokeTask is not null) return new(_revokeTask);
            if (_state != HostNotificationState.Enabled || _dispatcher is null) return ValueTask.CompletedTask;
            NotificationDispatcher dispatcher = _dispatcher;
            INotificationSink? sink = _sink;
            _state = HostNotificationState.Revoking;
            ValueTask closing = dispatcher.CloseAsync(); // admission closes synchronously here
            _dispatcher = null;
            _sink = null;
            revoke = _revokeTask = RevokeCoreAsync(dispatcher, sink, closing, _generation);
        }
        return new(revoke);
    }

    private async Task RevokeCoreAsync(NotificationDispatcher dispatcher, INotificationSink? sink,
        ValueTask closing, long generation)
    {
        bool timedOut = false;
        try
        {
            await closing.ConfigureAwait(false);
            timedOut = dispatcher.Snapshot.ShutdownTimedOut != 0;
        }
        catch (Exception error)
        {
            _logger.LogWarning("Host notification revoke failed: {Type}", error.GetType().Name);
        }
        lock (_gate)
        {
            _lastQueue = dispatcher.Snapshot;
            _lastWebhook = (sink as WebhookNotificationSink)?.Snapshot ?? _lastWebhook;
            if (_state == HostNotificationState.Revoking) _state = HostNotificationState.Revoked;
            _revokeTask = null;
        }
        _ = DisposeWhenDrainedAsync(dispatcher, sink);
        _logger.LogInformation("Host notifications {State} generation={Generation} timedOut={TimedOut}",
            "revoked", generation, timedOut);
    }

    public ValueTask CloseAsync()
    {
        Task close;
        lock (_gate)
        {
            if (_closeTask is not null) return new(_closeTask);
            _state = HostNotificationState.Closed;
            Task? revoke = _revokeTask;
            NotificationDispatcher? dispatcher = _dispatcher;
            INotificationSink? sink = _sink;
            long generation = _generation;
            _lastQueue = dispatcher?.Snapshot ?? _lastQueue;
            _lastWebhook = (sink as WebhookNotificationSink)?.Snapshot ?? _lastWebhook;
            ValueTask closing = dispatcher?.CloseAsync() ?? default;
            _dispatcher = null;
            _sink = null;
            close = _closeTask = CloseCoreAsync(revoke, dispatcher, sink, closing, generation);
        }
        return new(close);
    }

    private async Task CloseCoreAsync(Task? revoke, NotificationDispatcher? dispatcher,
        INotificationSink? sink, ValueTask closing, long generation)
    {
        if (revoke is not null)
        {
            try { await revoke.ConfigureAwait(false); }
            catch (Exception error) { _logger.LogWarning("Host notification close failed: {Type}", error.GetType().Name); }
        }
        if (dispatcher is not null)
        {
            try { await closing.ConfigureAwait(false); }
            catch (Exception error) { _logger.LogWarning("Host notification close failed: {Type}", error.GetType().Name); }
            lock (_gate)
            {
                _lastQueue = dispatcher.Snapshot;
                _lastWebhook = (sink as WebhookNotificationSink)?.Snapshot ?? _lastWebhook;
            }
            _ = DisposeWhenDrainedAsync(dispatcher, sink);
        }
        _logger.LogInformation("Host notifications {State} generation={Generation}", "closed", generation);
    }

    public NotificationPublishResult Publish(NotificationEvent notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        NotificationDispatcher? dispatcher;
        HostNotificationState state;
        lock (_gate) { dispatcher = _dispatcher; state = _state; }
        if (dispatcher is not null) return dispatcher.Publish(notification);
        if (state is HostNotificationState.Closed or HostNotificationState.Revoking or HostNotificationState.Revoked)
        {
            Interlocked.Increment(ref _closingPublishes);
            return new(NotificationPublishOutcome.Closing, "Revoked");
        }
        Interlocked.Increment(ref _disabledPublishes);
        return new(NotificationPublishOutcome.Disabled, "Disabled");
    }

    public NotificationPublishResult Skip(string reason)
    {
        NotificationDispatcher? dispatcher;
        HostNotificationState state;
        lock (_gate) { dispatcher = _dispatcher; state = _state; }
        if (dispatcher is not null) return dispatcher.Skip(reason);
        if (state is HostNotificationState.Closed or HostNotificationState.Revoking or HostNotificationState.Revoked)
        {
            Interlocked.Increment(ref _closingPublishes);
            return new(NotificationPublishOutcome.Closing, "Revoked");
        }
        Interlocked.Increment(ref _disabledPublishes);
        return new(NotificationPublishOutcome.Disabled, "Disabled");
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private static async Task DisposeWhenDrainedAsync(NotificationDispatcher dispatcher, INotificationSink? sink)
    {
        try { await dispatcher.WorkCompletion.ConfigureAwait(false); }
        catch (Exception) { }
        await DisposeSinkAsync(sink).ConfigureAwait(false);
    }

    private static async Task DisposeSinkAsync(INotificationSink? sink)
    {
        try
        {
            if (sink is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (sink is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception) { }
    }

    private static NotificationQueueSnapshot DisabledQueue(HostNotificationState state) => new(
        false, state is HostNotificationState.Closed or HostNotificationState.Revoking or HostNotificationState.Revoked, 0, TimeSpan.Zero,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "Disabled", null);
}
