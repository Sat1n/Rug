#nullable enable
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>
/// Bounded in-process notification queue with one background consumer.
/// Publish never awaits a sink. Dedupe is incidentId+channel, with a run fallback for Faulted.
/// Full queue drops the event and records QueueFull; each event is attempted at most once.
/// </summary>
public sealed class NotificationDispatcher : INotificationPublisher, INotificationAdmission, IAsyncDisposable
{
    private readonly INotificationSink? _sink;
    private readonly NotificationOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly Channel<NotificationEvent>? _queue;
    private readonly CancellationTokenSource? _closing;
    private readonly Task? _consumer;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<Task> _cancellation =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _workCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _closeTask;
    private volatile bool _closed;
    private long _enqueued, _delivered, _duplicate, _queueFull, _failed, _skipped, _disabled, _invalid;
    private long _closingCancelled, _closingRejected, _shutdownTimedOut;
    private string? _lastSkipReason, _lastFailureType;

    public NotificationDispatcher(INotificationSink? sink, NotificationOptions? options = null,
        TimeProvider? clock = null, ILogger<NotificationDispatcher>? logger = null)
    {
        _sink = sink;
        _options = options ?? NotificationOptions.Default;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<NotificationDispatcher>.Instance;
        if (_options.Capacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.DedupeWindow <= TimeSpan.Zero || _options.DedupeWindow > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.ShutdownTimeout <= TimeSpan.Zero || _options.ShutdownTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.DedupeCapacity is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(options));
        if (sink is null) { _workCompletion.TrySetResult(); return; }
        _queue = Channel.CreateBounded<NotificationEvent>(new BoundedChannelOptions(_options.Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _closing = new CancellationTokenSource();
        _consumer = Task.Run(ConsumeAsync);
    }

    public bool Enabled => _sink is not null;

    /// <summary>The synchronous admission boundary shared with the sink. CloseAsync sets
    /// <c>_closed</c> under the same gate, so an attempt admitted here linearizes before the close
    /// and an attempt that starts after it is refused even while the cancellation callback is still
    /// pending. The mutable <c>_closing</c> token stays a wake-up signal only.</summary>
    bool INotificationAdmission.TryAdmit()
    {
        lock (_gate) return !_closed;
    }

    /// <summary>Test-only gate before cancellation callbacks; production leaves it null.</summary>
    internal Action? BeforeCancellation { get; set; }

    /// <summary>Test-only gate after admission and before the sink call; production leaves it null.</summary>
    internal Action? BeforeDelivery { get; set; }

    /// <summary>Completes when the consumer and cancellation task actually finish; not the bounded close task.</summary>
    internal Task WorkCompletion => _workCompletion.Task;

    public NotificationQueueSnapshot Snapshot => new(
        Enabled, _closed, _options.Capacity, _options.DedupeWindow,
        Interlocked.Read(ref _enqueued), Interlocked.Read(ref _delivered), Interlocked.Read(ref _duplicate),
        Interlocked.Read(ref _queueFull), Interlocked.Read(ref _failed), Interlocked.Read(ref _skipped),
        Interlocked.Read(ref _disabled), Interlocked.Read(ref _invalid), Interlocked.Read(ref _closingCancelled),
        Interlocked.Read(ref _closingRejected), Interlocked.Read(ref _shutdownTimedOut),
        Volatile.Read(ref _lastSkipReason), Volatile.Read(ref _lastFailureType));

    public NotificationPublishResult Publish(NotificationEvent notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!IsValid(notification))
        {
            Interlocked.Increment(ref _invalid);
            return new(NotificationPublishOutcome.Invalid, "InvalidEvent");
        }
        lock (_gate)
        {
            if (_closed)
            {
                Interlocked.Increment(ref _closingRejected);
                return new(NotificationPublishOutcome.Closing, "Closed");
            }
            if (_queue is null)
            {
                Interlocked.Increment(ref _disabled);
                return new(NotificationPublishOutcome.Disabled, "Disabled");
            }
            DateTimeOffset now = _clock.GetUtcNow();
            Purge(now);
            string key = Key(notification);
            if (_seen.TryGetValue(key, out DateTimeOffset expires) && expires > now)
            {
                Interlocked.Increment(ref _duplicate);
                return new(NotificationPublishOutcome.Duplicate, "Duplicate");
            }
            if (!_queue.Writer.TryWrite(notification))
            {
                Interlocked.Increment(ref _queueFull);
                return new(NotificationPublishOutcome.QueueFull, "Capacity");
            }
            _seen[key] = now + _options.DedupeWindow;
            TrimSeen();
            Interlocked.Increment(ref _enqueued);
            return new(NotificationPublishOutcome.Enqueued, key);
        }
    }

    public NotificationPublishResult Skip(string reason)
    {
        lock (_gate)
        {
            if (_closed)
            {
                Interlocked.Increment(ref _closingRejected);
                return new(NotificationPublishOutcome.Closing, "Closed");
            }
            string bounded = Bound(reason, 128);
            Volatile.Write(ref _lastSkipReason, bounded);
            Interlocked.Increment(ref _skipped);
            return new(NotificationPublishOutcome.Skipped, bounded);
        }
    }

    public ValueTask CloseAsync()
    {
        Task close;
        lock (_gate)
        {
            if (_closeTask is not null) return new(_closeTask);
            _closed = true;
            _queue?.Writer.TryComplete();
            // The shared close task arms the budget before cancellation is initiated.
            close = _closeTask = CloseCoreAsync();
        }
        // Never run sink/consumer cancellation callbacks on the closing thread or under the gate.
        // Publish the task so the same budget can cover callback completion and token-source release.
        Task cancellation = Task.Run(CancelForShutdown);
        _cancellation.TrySetResult(cancellation);
        return new(close);
    }

    private void CancelForShutdown()
    {
        try
        {
            BeforeCancellation?.Invoke();
            _closing?.Cancel();
        }
        catch (ObjectDisposedException) { }
        catch (AggregateException error)
        {
            _logger.LogWarning("Notification cancellation callback failed: {Type}",
                error.InnerException?.GetType().Name ?? error.GetType().Name);
        }
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private async Task CloseCoreAsync()
    {
        if (_consumer is null) { _workCompletion.TrySetResult(); return; }
        Task budget = Task.Delay(_options.ShutdownTimeout);
        Task cancellation = await _cancellation.Task.ConfigureAwait(false);
        Task work = Task.WhenAll(_consumer, cancellation);
        _ = work.ContinueWith(task => { _ = task.Exception; _workCompletion.TrySetResult(); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            System.Threading.Tasks.TaskScheduler.Default);
        Task completed = await Task.WhenAny(work, budget).ConfigureAwait(false);
        if (!ReferenceEquals(completed, work))
        {
            Interlocked.Increment(ref _shutdownTimedOut);
            DrainQueued();
            _logger.LogWarning("Notification shutdown timed out; the consumer or cancellation callback did not finish.");
            // Both tasks may still use the token; release it only after they actually end.
            _ = work.ContinueWith(task =>
            {
                _ = task.Exception;
                try { _closing?.Dispose(); } catch (ObjectDisposedException) { }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, System.Threading.Tasks.TaskScheduler.Default);
            return;
        }
        try { await work.ConfigureAwait(false); }
        catch (Exception error)
        {
            Interlocked.Increment(ref _failed);
            Volatile.Write(ref _lastFailureType, error.GetType().Name);
            _logger.LogWarning("Notification consumer failed: {Type}", error.GetType().Name);
        }
        _closing?.Dispose();
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (NotificationEvent notification in _queue!.Reader.ReadAllAsync(_closing!.Token).ConfigureAwait(false))
            {
                // Close admission is the synchronous boundary; the token is only a wake-up.
                // A delivery may not start after CloseAsync has closed admission, even if the
                // asynchronous cancellation callback has not run yet.
                if (_closed)
                {
                    Interlocked.Increment(ref _closingCancelled);
                    continue;
                }
                BeforeDelivery?.Invoke();
                if (_closed)
                {
                    Interlocked.Increment(ref _closingCancelled);
                    continue;
                }
                try
                {
                    // The sink gets the same admission boundary, so a retry inside the sink cannot
                    // start a new attempt after this synchronous close even while cancellation is
                    // still pending asynchronously.
                    await _sink!.DeliverAsync(notification, this, _closing.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _delivered);
                }
                catch (OperationCanceledException) when (_closed || _closing.IsCancellationRequested)
                {
                    // Closing admission - not only the cancellation token - ends admission; the
                    // attempt refused by an asynchronous sink is counted here, not as a failure.
                    Interlocked.Increment(ref _closingCancelled);
                }
                catch (Exception error)
                {
                    Interlocked.Increment(ref _failed);
                    Volatile.Write(ref _lastFailureType, error.GetType().Name);
                    _logger.LogWarning("Notification delivery failed: {Type}", error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (_closing?.IsCancellationRequested == true) { }
        finally { DrainQueued(); }
    }

    private void DrainQueued()
    {
        if (_queue is null) return;
        while (_queue.Reader.TryRead(out _)) Interlocked.Increment(ref _closingCancelled);
    }

    private void Purge(DateTimeOffset now)
    {
        if (_seen.Count == 0) return;
        List<string>? expired = null;
        foreach ((string key, DateTimeOffset expires) in _seen)
            if (expires <= now) (expired ??= []).Add(key);
        if (expired is null) return;
        foreach (string key in expired) _seen.Remove(key);
    }

    private void TrimSeen()
    {
        while (_seen.Count > _options.DedupeCapacity)
        {
            string oldest = _seen.OrderBy(pair => pair.Value).First().Key;
            _seen.Remove(oldest);
        }
    }

    private static string Key(NotificationEvent notification) => notification.IncidentId is { } incident
        ? $"incident:{incident:D}:{notification.Channel}"
        : $"run:{notification.Kind}:{notification.InstanceId:D}:{notification.RunGeneration}:{notification.Channel}";

    private static string Bound(string? value, int maximum) =>
        value is not null && value.Length > maximum ? value[..maximum] : value ?? string.Empty;

    private static bool IsValid(NotificationEvent notification) =>
        notification.Version == NotificationEvent.CurrentVersion &&
        Enum.IsDefined(notification.Kind) &&
        notification.Channel is { Length: >= 1 and <= 32 } &&
        notification.PluginId is { Length: >= 1 and <= 128 } &&
        notification.InstanceId != Guid.Empty &&
        notification.RunGeneration >= 1 &&
        notification.ReasonCode is { Length: >= 1 and <= 64 } &&
        notification.Summary is { Length: >= 1 and <= NotificationSummaries.MaximumLength } &&
        notification.OccurredAt != default &&
        (notification.Kind != NotificationKind.AnomalyAwaitingHuman || notification.IncidentId is not null);
}
