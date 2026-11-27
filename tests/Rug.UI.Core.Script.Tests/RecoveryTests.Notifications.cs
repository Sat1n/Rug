#nullable enable
using System.Diagnostics;
using System.Text.Json;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    public static async Task RunNotificationsAsync()
    {
        await RealArchiveAsync();
        await RealArchiveWriteFailureAsync();
        await AwaitingHumanNotificationAsync();
        await DuplicateAndIsolationAsync();
        await DedupeWindowAsync();
        await DefaultOffAsync();
        await ArchiveFailureAsync();
        await MissingIdentityAsync();
        await StopAndRevokeBeforeCommitAsync();
        await QueueLimitsAsync();
        await SinkFailureAndHangAsync();
        await HostShutdownAsync();
        await ShutdownCancellationBudgetAsync();
        await CloseAdmissionStopsQueuedDeliveryAsync();
        await ConsumerExitDoesNotDisposeCancellationAsync();
        Console.WriteLine("4C-01 notification PASS: committed AwaitingHuman, dedupe/isolation, real archive IO failure, missing identity, Stop/revoke precedence, bounded queue, sink fault/hang, shutdown budget, close admission and cancellation teardown");
    }

    private static NotificationDispatcher Dispatcher(Sink sink, int capacity = 64, TimeSpan? shutdown = null) =>
        new(sink, new NotificationOptions(capacity, TimeSpan.FromMinutes(5), shutdown ?? TimeSpan.FromSeconds(1)));

    private static NotificationEvent Event(Guid? incidentId = null, NotificationKind kind = NotificationKind.AnomalyAwaitingHuman)
    {
        bool faulted = kind == NotificationKind.Faulted;
        return new NotificationEvent(NotificationEvent.CurrentVersion, kind, NotificationChannels.Host,
            faulted ? null : incidentId ?? Guid.NewGuid(), "recovery", Guid.NewGuid(), 1, null,
            faulted ? NotificationReasonCodes.Faulted : NotificationReasonCodes.AwaitingHuman,
            faulted ? NotificationSummaries.Faulted : NotificationSummaries.AwaitingHuman, DateTimeOffset.UtcNow);
    }

    private static async Task RealArchiveAsync()
    {
        var sink = new Sink();
        NotificationDispatcher dispatcher = Dispatcher(sink);
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
        Guid incident = c.RecoveryIncidentId ?? throw new Exception("real archive did not issue an incident id");
        NotificationEvent e = sink.Snapshot().Single();
        Check(e.IncidentId == incident, "event incident does not match the host archive");
        string recordPath = Directory.GetFiles(Path.Combine(f.Root, "incidents"), "*.json").Single();
        using (JsonDocument record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath)))
            Check(record.RootElement.GetProperty("incidentId").GetGuid() == incident,
                "archive record incident does not match the event");
        string json = JsonSerializer.Serialize(e);
        Check(!json.Contains(f.Root, StringComparison.Ordinal) && !json.Contains(".png", StringComparison.Ordinal) &&
            !json.Contains("bounded business context", StringComparison.Ordinal),
            "real archive path or detail leaked into the event");
    }

    private static async Task RealArchiveWriteFailureAsync()
    {
        var sink = new Sink();
        NotificationDispatcher dispatcher = Dispatcher(sink);
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        // A file at the archive path makes the real AnomalyLogger fail before any record exists.
        await File.WriteAllTextAsync(Path.Combine(f.Root, "incidents"), "blocks the archive directory");
        var c = await f.StartAsync();
        await Bound(c.Completion);
        Check(c.TaskStatus == AutomationTaskStatus.Faulted, "real archive IO failure did not fault");
        Check(c.RecoveryIncidentId is null && !c.RecoveryIncidentArchived,
            "failed archive still reported a committed incident");
        Check(dispatcher.Snapshot.Enqueued == 1 && dispatcher.Snapshot.Skipped == 0,
            $"real archive IO failure enqueued {dispatcher.Snapshot.Enqueued} events instead of the Faulted fallback");
        await Until(() => sink.Count == 1);
        NotificationEvent e = sink.Snapshot().Single();
        Check(e.Kind == NotificationKind.Faulted && e.IncidentId is null &&
            e.ReasonCode == NotificationReasonCodes.Faulted, "real archive IO failure did not emit the Faulted fallback");
    }

    private static async Task AwaitingHumanNotificationAsync()
    {
        var sink = new Sink();
        NotificationDispatcher dispatcher = Dispatcher(sink);
        await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
        NotificationEvent e = sink.Snapshot().Single();
        Guid incident = f.Archive.Issued.Single();
        Check(e.Version == NotificationEvent.CurrentVersion && e.Kind == NotificationKind.AnomalyAwaitingHuman &&
            e.Channel == NotificationChannels.Host && e.IncidentId == incident, "notification identity");
        Check(e.PluginId == "recovery" && e.InstanceId == c.InstanceId && e.RunGeneration == c.RunGeneration &&
            e.TargetBindingId == c.TargetBindingId, "notification run identity");
        Check(e.ReasonCode == NotificationReasonCodes.AwaitingHuman && e.Summary == NotificationSummaries.AwaitingHuman &&
            e.OccurredAt != default, "notification reason/time");
        string json = JsonSerializer.Serialize(e);
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            string[] fields = document.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
            Check(fields.SequenceEqual(["Version", "Kind", "Channel", "IncidentId", "PluginId", "InstanceId",
                "RunGeneration", "TargetBindingId", "ReasonCode", "Summary", "OccurredAt"]),
                "notification payload fields changed");
        }
        Check(!json.Contains("test-only.json", StringComparison.Ordinal) &&
            !json.Contains("archive failed", StringComparison.Ordinal) &&
            !json.Contains("bounded business context", StringComparison.Ordinal), "notification leaked host-only data");
        NotificationQueueSnapshot stats = dispatcher.Snapshot;
        Check(stats.Enqueued == 1 && stats.Delivered == 1 && stats.Duplicate == 0 && stats.Failed == 0,
            "notification delivery stats");
        await f.Scheduler.DisposeAsync();
        Check(dispatcher.Snapshot.Closed && dispatcher.Snapshot.ShutdownTimedOut == 0, "publisher did not close normally");
    }

    private static async Task DuplicateAndIsolationAsync()
    {
        var sink = new Sink();
        NotificationDispatcher dispatcher = Dispatcher(sink);
        await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
        var a = await f.StartAsync();
        await Until(() => a.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
        using var registration = f.Registry.Register(f.Installation, "controlled-ready", new Validator { Valid = false });
        await f.Verify(a);
        await Until(() => dispatcher.Snapshot.Duplicate == 1);
        Check(sink.Count == 1, "duplicate AwaitingHuman delivered twice");
        var b = await f.StartAsync();
        await Until(() => b.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 2);
        NotificationEvent[] events = sink.Snapshot();
        Check(events.Select(e => e.IncidentId).Distinct().Count() == 2, "different incidents were deduplicated");
        Check(dispatcher.Snapshot.Delivered == 2 && dispatcher.Snapshot.Duplicate == 1, "dedupe/isolation stats");

        var channelSink = new Sink();
        NotificationDispatcher channelDispatcher = Dispatcher(channelSink);
        Guid sameIncident = Guid.NewGuid();
        Check(channelDispatcher.Publish(Event(sameIncident)) is { Outcome: NotificationPublishOutcome.Enqueued },
            "first channel enqueue");
        Check(channelDispatcher.Publish(Event(sameIncident) with { Channel = "other" }) is
            { Outcome: NotificationPublishOutcome.Enqueued }, "channel did not isolate dedupe");
        await Until(() => channelSink.Count == 2 && channelDispatcher.Snapshot.Delivered == 2);
        Check(channelDispatcher.Snapshot.Duplicate == 0, "channel isolation counted a duplicate");
        await channelDispatcher.CloseAsync();
    }

    private static async Task DedupeWindowAsync()
    {
        var sink = new Sink();
        var clock = new Clock();
        var dispatcher = new NotificationDispatcher(sink,
            new NotificationOptions(8, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), clock);
        Guid incident = Guid.NewGuid();
        Check(dispatcher.Publish(Event(incident)) is { Outcome: NotificationPublishOutcome.Enqueued }, "dedupe first");
        await Until(() => dispatcher.Snapshot.Delivered == 1);
        Check(dispatcher.Publish(Event(incident)) is { Outcome: NotificationPublishOutcome.Duplicate }, "dedupe inside window");
        clock.Advance(TimeSpan.FromSeconds(2));
        Check(dispatcher.Publish(Event(incident)) is { Outcome: NotificationPublishOutcome.Enqueued }, "dedupe did not expire");
        await Until(() => dispatcher.Snapshot.Delivered == 2 && dispatcher.Snapshot.Duplicate == 1);
        await dispatcher.CloseAsync();
    }

    private static async Task DefaultOffAsync()
    {
        var dispatcher = new NotificationDispatcher(null);
        NotificationPublishResult result = dispatcher.Publish(Event());
        Check(result.Outcome == NotificationPublishOutcome.Disabled && !dispatcher.Snapshot.Enabled &&
            dispatcher.Snapshot.Enqueued == 0, "disabled publisher accepted an event");
        await dispatcher.CloseAsync();
        Check(dispatcher.Snapshot.Closed, "disabled publisher did not close");
    }

    private static async Task ArchiveFailureAsync()
    {
        var sink = new Sink();
        NotificationDispatcher dispatcher = Dispatcher(sink);
        await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
        f.Archive.Fail = true;
        var c = await f.StartAsync();
        await Bound(c.Completion);
        await Until(() => sink.Count == 1);
        NotificationEvent e = sink.Snapshot().Single();
        Check(c.TaskStatus == AutomationTaskStatus.Faulted && c.RecoveryIncidentId is null,
            "archive failure did not fault without an incident");
        Check(e.Kind == NotificationKind.Faulted && e.IncidentId is null &&
            e.ReasonCode == NotificationReasonCodes.Faulted && e.Summary == NotificationSummaries.Faulted,
            "archive failure produced the wrong fallback event");
        Check(sink.Snapshot().All(x => x.Kind != NotificationKind.AnomalyAwaitingHuman),
            "archive failure produced an AwaitingHuman event");
    }

    private static async Task MissingIdentityAsync()
    {
        foreach (bool omitIncident in new[] { true, false })
        {
            var sink = new Sink();
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            if (omitIncident) f.Archive.OmitIncidentId = true; else f.Archive.OmitRecord = true;
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            await Until(() => dispatcher.Snapshot.Skipped == 1);
            Check(sink.Count == 0, "missing identity delivered an event");
            Check(dispatcher.Snapshot.LastSkipReason == (omitIncident ? "MissingIncidentId" : "MissingArchivedRecord"),
                "wrong skip reason");
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        }
    }

    private static async Task StopAndRevokeBeforeCommitAsync()
    {
        {
            var sink = new Sink();
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            f.Archive.ArchiveEntered = Signal(); f.Archive.ArchiveRelease = Signal();
            var c = await f.StartAsync();
            await Bound(f.Archive.ArchiveEntered!.Task);
            Task stop = f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(!stop.IsCompleted, "Stop completed while archive was blocked");
            f.Archive.ArchiveRelease.TrySetResult();
            await Bound(stop);
            await Until(() => c.TaskStatus == AutomationTaskStatus.Stopped);
            Check(sink.Count == 0 && dispatcher.Snapshot.Enqueued == 0, "Stop before commit produced a notification");
        }
        {
            var sink = new Sink();
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            f.Archive.ArchiveEntered = Signal(); f.Archive.ArchiveRelease = Signal();
            var c = await f.StartAsync();
            await Bound(f.Archive.ArchiveEntered!.Task);
            f.Auth.Revoke(f.Installation, [Permission.Agent]);
            f.Archive.ArchiveRelease.TrySetResult();
            await Bound(c.Completion);
            await Until(() => c.TaskStatus is AutomationTaskStatus.Stopped or AutomationTaskStatus.Faulted);
            Check(sink.Count == 0 && dispatcher.Snapshot.Enqueued == 0, "revoke before commit produced a notification");
        }
    }

    private static async Task QueueLimitsAsync()
    {
        var sink = new Sink { Hold = true };
        NotificationDispatcher dispatcher = Dispatcher(sink, capacity: 1);
        Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "first enqueue");
        await Bound(sink.Entered.Task);
        NotificationPublishResult second = dispatcher.Publish(Event());
        NotificationPublishResult third = dispatcher.Publish(Event());
        Check(second.Outcome == NotificationPublishOutcome.Enqueued && third.Outcome == NotificationPublishOutcome.QueueFull,
            "full queue did not drop");
        Check(dispatcher.Snapshot.Enqueued == 2 && dispatcher.Snapshot.QueueFull == 1, "queue stats");
        sink.Release.TrySetResult();
        await Until(() => dispatcher.Snapshot.Delivered == 2);
        await dispatcher.CloseAsync();
        Check(dispatcher.Snapshot.Closed, "queue did not close");
    }

    private static async Task SinkFailureAndHangAsync()
    {
        {
            var sink = new Sink { Throw = true };
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && dispatcher.Snapshot.Failed == 1);
            var watch = Stopwatch.StartNew();
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
            Check(watch.Elapsed < TimeSpan.FromSeconds(3) && c.TaskStatus == AutomationTaskStatus.Stopped &&
                dispatcher.Snapshot.Failed == 1, "task stop waited for or retried a throwing sink");
        }
        {
            var sink = new Sink { Hold = true, IgnoreCancellation = true };
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
            await Bound(sink.Entered.Task);
            var watch = Stopwatch.StartNew();
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
            Check(watch.Elapsed < TimeSpan.FromSeconds(3) && c.TaskStatus == AutomationTaskStatus.Stopped,
                "task stop waited for a hanging sink");
            sink.Release.TrySetResult();
            await dispatcher.CloseAsync();
        }
    }

    private static async Task HostShutdownAsync()
    {
        {
            var sink = new Sink();
            NotificationDispatcher dispatcher = Dispatcher(sink);
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
            await f.Scheduler.DisposeAsync();
            Check(dispatcher.Snapshot.Closed && dispatcher.Snapshot.Delivered == 1, "host did not close the publisher");
            NotificationPublishResult late = dispatcher.Publish(Event());
            Check(late.Outcome == NotificationPublishOutcome.Closing && dispatcher.Snapshot.ClosingRejected == 1,
                "closed publisher accepted a late event");
        }
        {
            var sink = new Sink { Hold = true, IgnoreCancellation = true };
            NotificationDispatcher dispatcher = Dispatcher(sink, shutdown: TimeSpan.FromMilliseconds(200));
            await using var f = await Fixture.CreateAsync(Script(true), notifications: dispatcher);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && sink.Count == 1);
            await Bound(sink.Entered.Task);
            Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "shutdown queue fixture");
            var watch = Stopwatch.StartNew();
            await Bound(f.Scheduler.DisposeAsync().AsTask());
            Check(watch.Elapsed < TimeSpan.FromSeconds(5), "host shutdown hung on a hanging sink");
            Check(dispatcher.Snapshot.ShutdownTimedOut == 1 && dispatcher.Snapshot.ClosingCancelled == 1,
                "host shutdown did not record the sink timeout or queued cancellation");
            sink.Release.TrySetResult();
            await dispatcher.CloseAsync();
        }
    }

    private static async Task ShutdownCancellationBudgetAsync()
    {
        var sink = new Sink { Hold = true, BlockCancellation = true };
        NotificationDispatcher dispatcher = Dispatcher(sink, shutdown: TimeSpan.FromMilliseconds(100));
        Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "budget fixture enqueue");
        await Bound(sink.Entered.Task);
        // Run CloseAsync off the test thread so a synchronous cancel callback cannot hang the suite.
        Task close = Task.Run(async () => await dispatcher.CloseAsync());
        await Bound(sink.CancellationEntered.Task); // Cancellation is now blocked inside a sink callback.
        Task finished = await Task.WhenAny(close, Task.Delay(TimeSpan.FromSeconds(2)));
        Check(ReferenceEquals(finished, close) && close.IsCompletedSuccessfully,
            "shutdown waited for a blocking cancellation callback");
        Check(dispatcher.Snapshot.ShutdownTimedOut == 1,
            "blocking cancellation callback bypassed the shutdown budget");
        sink.CancellationRelease.TrySetResult();
        sink.Release.TrySetResult();
        await Bound(close);
        Check(dispatcher.Snapshot.Closed, "dispatcher did not close after the blocked callback returned");
    }

    private static async Task CloseAdmissionStopsQueuedDeliveryAsync()
    {
        var gate = Signal();
        var entered = Signal();
        var sink = new Sink { Hold = true, IgnoreCancellation = true };
        NotificationDispatcher dispatcher = Dispatcher(sink, shutdown: TimeSpan.FromSeconds(1));
        // Hold cancellation before the token is signalled, so only close admission can stop the queue.
        dispatcher.BeforeCancellation = () => { entered.TrySetResult(); gate.Task.GetAwaiter().GetResult(); };
        Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "close-admission first enqueue");
        await Bound(sink.Entered.Task);
        Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "close-admission second enqueue");
        Task close = dispatcher.CloseAsync().AsTask();
        await Bound(entered.Task);
        sink.Release.TrySetResult();
        try
        {
            Check(await Within(() => dispatcher.Snapshot.ClosingCancelled == 1, TimeSpan.FromSeconds(2)),
                "queued notification was not cancelled at close admission");
            Check(sink.Count == 1 && dispatcher.Snapshot.Delivered == 1,
                "queued notification started delivery after close admission");
        }
        finally
        {
            gate.TrySetResult();
            sink.Release.TrySetResult();
        }
        await Bound(close);
        Check(dispatcher.Snapshot.Closed, "dispatcher did not close after the admission gate");
    }

    private static async Task ConsumerExitDoesNotDisposeCancellationAsync()
    {
        var sink = new Sink { BlockCancellation = true };
        NotificationDispatcher dispatcher = Dispatcher(sink, shutdown: TimeSpan.FromMilliseconds(100));
        Check(dispatcher.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued }, "cancellation-budget enqueue");
        await Until(() => sink.Count == 1);
        Task close = dispatcher.CloseAsync().AsTask();
        await Bound(sink.CancellationEntered.Task);
        Task finished = await Task.WhenAny(close, Task.Delay(TimeSpan.FromSeconds(2)));
        try
        {
            Check(ReferenceEquals(finished, close),
                "close did not return while the consumer had exited and cancellation was blocked");
        }
        finally
        {
            sink.CancellationRelease.TrySetResult();
        }
        await Bound(sink.CancellationCompleted.Task);
        Check(sink.CancellationError is null,
            $"token source was disposed while a cancellation callback was running: {sink.CancellationError?.GetType().Name}");
        Check(dispatcher.Snapshot.ShutdownTimedOut == 1,
            "consumer exit bypassed the cancellation budget");
        await Bound(close);
        Check(dispatcher.Snapshot.Closed, "dispatcher did not close after the consumer exited");
    }

    private static async Task<bool> Within(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < timeout) await Task.Delay(10);
        return condition();
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class Sink : INotificationSink
    {
        private readonly List<NotificationEvent> _events = [];
        public bool Throw, Hold, IgnoreCancellation, BlockCancellation;
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal();
        public readonly TaskCompletionSource CancellationEntered = Signal(), CancellationRelease = Signal();
        public readonly TaskCompletionSource CancellationCompleted = Signal();
        public Exception? CancellationError;
        public int Count { get { lock (_events) return _events.Count; } }
        public NotificationEvent[] Snapshot() { lock (_events) return _events.ToArray(); }
        public async ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission, CancellationToken cancellationToken)
        {
            if (Throw) throw new InvalidOperationException("sink failure");
            lock (_events) _events.Add(notification);
            Entered.TrySetResult();
            if (BlockCancellation)
            {
                // The callback stays registered after delivery returns so the consumer can exit first.
                cancellationToken.Register(() =>
                {
                    CancellationEntered.TrySetResult();
                    try
                    {
                        CancellationRelease.Task.GetAwaiter().GetResult();
                        _ = cancellationToken.WaitHandle; // Throws if the source was disposed underneath us.
                    }
                    catch (ObjectDisposedException error) { CancellationError = error; }
                    finally { CancellationCompleted.TrySetResult(); }
                });
                // Let the cancellable delivery finish only after the callback is actually running.
                if (!Hold) { await CancellationEntered.Task; return; }
            }
            if (!Hold) return;
            if (BlockCancellation) { await Release.Task; return; }
            if (IgnoreCancellation) await Release.Task;
            else await Release.Task.WaitAsync(cancellationToken);
        }
    }
}
