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
    private readonly ILogger<WebhookNotificationSink> _webhookLogger;
    private NotificationDispatcher? _dispatcher;
    private INotificationSink? _sink;
    private bool _retryEnabled;
    private RevokeOperation? _revoke;
    private Task? _closeTask;
    private HostNotificationState _state = HostNotificationState.Disabled;
    private NotificationQueueSnapshot? _lastQueue;
    private WebhookDeliverySnapshot? _lastWebhook;
    private long _generation, _disabledPublishes, _closingPublishes;

    /// <summary>One shared revoke operation. The budgeted task bounds host shutdown; the drained
    /// task completes only after the old generation actually finishes its work and releases its
    /// sink. The entry holds this object (and so refuses a new Enable) until the drain ends.</summary>
    private sealed class RevokeOperation
    {
        internal readonly TaskCompletionSource Budget =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Drained =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public HostNotificationEntry(ILogger<HostNotificationEntry>? logger = null,
        ILogger<WebhookNotificationSink>? webhookLogger = null)
    {
        _logger = logger ?? NullLogger<HostNotificationEntry>.Instance;
        _webhookLogger = webhookLogger ?? NullLogger<WebhookNotificationSink>.Instance;
    }

    /// <summary>Isolated-fixture hooks. Production composition leaves this null.</summary>
    public HostNotificationHooks? Hooks { get; init; }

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

    /// <summary>Test-only gate before the dispatcher's asynchronous cancellation callback. The
    /// entry forwards it on every Enable, so a controlled test can hold cancellation while close
    /// admission has already been closed synchronously.</summary>
    internal Action? BeforeCancellation { get; set; }

    public HostNotificationState State { get { lock (_gate) return _state; } }

    public HostNotificationSnapshot HostSnapshot
    {
        get
        {
            HostNotificationState state;
            long generation, disabled, closing;
            bool canEnable, draining;
            bool? retryEnabled;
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
                // Admission mirrors exactly what Enable accepts under this lock: a never-enabled or
                // a fully drained revoked entry. An already-enabled, revoking, draining or closed
                // entry refuses a new destination.
                canEnable = _revoke is null && _state is HostNotificationState.Disabled or HostNotificationState.Revoked;
                draining = _revoke is not null && _state != HostNotificationState.Revoking;
                retryEnabled = state == HostNotificationState.Enabled ? _retryEnabled : null;
            }
            NotificationQueueSnapshot queue = dispatcher?.Snapshot ?? lastQueue ?? DisabledQueue(state);
            WebhookDeliverySnapshot? webhook = (sink as WebhookNotificationSink)?.Snapshot ?? lastWebhook;
            return new(state, generation, queue, webhook, disabled, closing)
            {
                CanEnable = canEnable, Draining = draining, RetryEnabled = retryEnabled
            };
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
            if (_revoke is not null)
                throw new InvalidOperationException(
                    "Notification revocation is still draining; enable is refused until the previous generation has finished its work and released its resources.");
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
                // A hook-supplied handler is consulted for loopback HTTPS destinations only, so
                // fixture trust can never reach any other destination.
                SocketsHttpHandler? handler = HandlerFactoryForTest?.Invoke();
                if (handler is null && endpoint.IsLoopback && Hooks?.HandlerFactory is { } hookFactory)
                    handler = hookFactory(endpoint);
                if (handler is not null)
                    sink = new WebhookNotificationSink(endpoint, options, false, _webhookLogger, handler);
                else if (AllowInsecureLoopbackForTest)
                    sink = new WebhookNotificationSink(endpoint, options, true, _webhookLogger);
                else
                    sink = new WebhookNotificationSink(endpoint, options, _webhookLogger);
            }
            NotificationDispatcher dispatcher;
            try { dispatcher = new NotificationDispatcher(sink, NotificationOptions.Default); }
            catch
            {
                _ = DisposeSinkAsync(sink);
                throw;
            }
            dispatcher.BeforeDelivery = () => BeforeDelivery?.Invoke();
            dispatcher.BeforeCancellation = () => BeforeCancellation?.Invoke();
            _sink = sink;
            _dispatcher = dispatcher;
            _retryEnabled = effective.RetryEnabled;
            _state = HostNotificationState.Enabled;
            generation = ++_generation;
        }
        _logger.LogInformation("Host notifications {State} generation={Generation}", "enabled", generation);
    }

    /// <summary>Close old admission synchronously, then cancel/drain it under the dispatcher budget.
    /// The shared revoke operation is registered before cleanup starts, so a synchronously
    /// completed cleanup cannot write an already-completed task back over the cleared field.
    /// A new Enable stays refused until the old generation actually drains and releases its
    /// resources; the budgeted task still lets host shutdown return in budget. RevokeAsync and
    /// CloseAsync never block their caller on sink disposal, however that sink disposes.</summary>
    public ValueTask RevokeAsync()
    {
        NotificationDispatcher dispatcher;
        INotificationSink? sink;
        ValueTask closing;
        long generation;
        RevokeOperation operation;
        lock (_gate)
        {
            // A repeated call waits for the full drain rather than starting a second cleanup.
            if (_revoke is { } pending) return new(pending.Drained.Task);
            if (_state != HostNotificationState.Enabled || _dispatcher is null) return ValueTask.CompletedTask;
            dispatcher = _dispatcher;
            sink = _sink;
            _state = HostNotificationState.Revoking;
            closing = dispatcher.CloseAsync(); // admission closes synchronously here
            _dispatcher = null;
            _sink = null;
            generation = _generation;
            operation = new RevokeOperation();
            _revoke = operation; // register the shared revoke before cleanup can clear it
        }
        // The host shutdown budget starts with the revoke, in step with the dispatcher's own
        // close budget. Sink disposal is resource release, not delivery/cancellation work, and
        // must never extend past this boundary.
        Task budget = Task.Delay(NotificationOptions.Default.ShutdownTimeout);
        _ = RevokeCoreAsync(operation, dispatcher, sink, closing, generation, budget);
        return new(operation.Budget.Task);
    }

    private async Task RevokeCoreAsync(RevokeOperation operation, NotificationDispatcher dispatcher,
        INotificationSink? sink, ValueTask closing, long generation, Task budget)
    {
        bool timedOut = false;
        try
        {
            // The dispatcher close is the only bounded work: delivery + cancellation. Sink
            // disposal lives entirely outside the dispatcher budget and is never awaited here.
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
        }

        // Resource release (WorkCompletion + sink DisposeAsync) is unbounded and owns the enable
        // gate. It is deliberately NOT awaited on the budgeted path, matching the host's direct
        // CloseAsync. It is also scheduled onto the thread pool: an async method runs on its
        // caller's thread until its first incomplete await, and once the dispatcher work has
        // finished nothing here awaits, so a sink whose DisposeAsync blocks before returning its
        // ValueTask would otherwise block this thread ahead of the budget decision - or, when
        // the dispatcher close is already complete, the caller of RevokeAsync itself.
        _ = Task.Run(() => DrainAsync(operation, dispatcher, sink));

        // Budget completes at the earlier of the drained gate and the shared shutdown budget. A
        // slow or blocking DisposeAsync can therefore never hold RevokeAsync or host CloseAsync
        // past the budget: at the boundary Budget is published while the gate stays closed until
        // the old generation really finishes its work and releases its resources. In the normal
        // case the drain finishes long inside the budget, so the gate is already clear here.
        await Task.WhenAny(operation.Drained.Task, budget).ConfigureAwait(false);
        operation.Budget.TrySetResult();
        _logger.LogInformation("Host notifications {State} generation={Generation} timedOut={TimedOut}",
            "revoked", generation, timedOut);
    }

    private async Task DrainAsync(RevokeOperation operation, NotificationDispatcher dispatcher,
        INotificationSink? sink)
    {
        try { await dispatcher.WorkCompletion.ConfigureAwait(false); }
        catch (Exception) { }
        await DisposeSinkAsync(sink).ConfigureAwait(false);
        lock (_gate)
        {
            if (ReferenceEquals(_revoke, operation)) _revoke = null;
        }
        operation.Drained.TrySetResult();
    }

    public ValueTask CloseAsync()
    {
        Task close;
        lock (_gate)
        {
            if (_closeTask is not null) return new(_closeTask);
            _state = HostNotificationState.Closed;
            // Host close waits only for the budgeted part of a revoke, never for an unbounded drain.
            Task? revoke = _revoke?.Budget.Task;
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
            // Scheduled off the close path: a sink whose DisposeAsync blocks before returning must
            // not block the thread running the host close, which may still be the caller of
            // CloseAsync when the dispatcher close was already complete.
            _ = Task.Run(() => DisposeWhenDrainedAsync(dispatcher, sink));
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

    private async Task DisposeWhenDrainedAsync(NotificationDispatcher dispatcher, INotificationSink? sink)
    {
        try { await dispatcher.WorkCompletion.ConfigureAwait(false); }
        catch (Exception) { }
        await DisposeSinkAsync(sink).ConfigureAwait(false);
    }

    private async Task DisposeSinkAsync(INotificationSink? sink)
    {
        // Fixture hook only: it delays the drain, never a budgeted completion.
        if (Hooks?.BeforeSinkRelease is { } beforeSinkRelease)
        {
            try { await beforeSinkRelease(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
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
