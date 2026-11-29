using System.Threading.Channels;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    private sealed class RetryClock(TimeSpan? controlledRequestTimeout = null) : TimeProvider
    {
        public readonly Channel<DelayGate> Delays = Channel.CreateBounded<DelayGate>(1);
        public readonly Channel<DelayGate> RequestTimers = Channel.CreateBounded<DelayGate>(1);
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            bool requestTimer = dueTime == controlledRequestTimeout;
            if (!requestTimer && dueTime != TimeSpan.FromMilliseconds(500) && dueTime != TimeSpan.FromSeconds(2) &&
                dueTime != TimeSpan.FromSeconds(8)) return base.CreateTimer(callback, state, dueTime, period);
            var gate = new DelayGate(dueTime, () =>
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
                callback(state);
            });
            Check((requestTimer ? RequestTimers : Delays).Writer.TryWrite(gate), "Multiple waits were started");
            return gate;
        }

        public async Task<DelayGate> NextAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            return await Delays.Reader.ReadAsync(limit.Token);
        }
    }

    private sealed class DelayGate(TimeSpan duration, Action fire) : ITimer
    {
        private int _closed;
        public TimeSpan Duration => duration;
        public void Fire() { if (Interlocked.Exchange(ref _closed, 1) == 0) fire(); }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _closed, 1);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    public static async Task RunWebhookRetryAsync()
    {
        await RetryCaseAsync(503, null, [500], WebhookDeliveryOutcome.Success, 2, recover: true);
        await RetryCaseAsync(429, "2", [2000], WebhookDeliveryOutcome.Success, 2, recover: true);
        await RetryCaseAsync(429, "Thu, 01 Jan 1970 00:00:02 GMT", [2000], WebhookDeliveryOutcome.Success, 2, recover: true);
        await RetryCaseAsync(400, null, [], WebhookDeliveryOutcome.HttpRejected, 1);
        await RetryCaseAsync(503, null, [], WebhookDeliveryOutcome.HttpRejected, 1, enabled: false);
        await RetryCaseAsync(503, "invalid", [500, 500], WebhookDeliveryOutcome.RetryExhausted, 3);
        await RetryCaseAsync(503, "8", [8000], WebhookDeliveryOutcome.BudgetExhausted, 2);
        await RetryCaseAsync(429, "15", [], WebhookDeliveryOutcome.BudgetExhausted, 1);
        await RetryCaseAsync(200, null, [], WebhookDeliveryOutcome.TimedOut, 1, hold: true);
        await RetryCaseAsync(200, null, [], WebhookDeliveryOutcome.TransportFailed, 1, abort: true);
        await RetryHostCancelAsync(close: false);
        await RetryHostCancelAsync(close: true);
        await RetryAdmissionGateAsync(close: false);
        await RetryAdmissionGateAsync(close: true);
        await RetryDeliveryLoggingAsync();
        await RetryTimeoutLoggingAsync();
        Console.WriteLine("4C-03A PASS: 16 real loopback retry, budget, dedup, revoke, close, admission-gate and delivery-log scenarios");
    }

    private static NotificationEvent RetryEvent() => new(NotificationEvent.CurrentVersion, NotificationKind.Faulted,
        NotificationChannels.Host, null, "recovery", Guid.NewGuid(), 1, null,
        NotificationReasonCodes.Faulted, NotificationSummaries.Faulted, DateTimeOffset.UtcNow);

    private static async Task RetryCaseAsync(int status, string? header, int[] delays,
        WebhookDeliveryOutcome expected, int requests, bool recover = false, bool hold = false,
        bool abort = false, bool enabled = true)
    {
        var clock = new RetryClock();
        await using var receiver = new HttpReceiver
        {
            Respond = n => recover && n > 1 ? (204, null) : (status, header), Hold = hold, Abort = abort
        };
        await using var sink = new WebhookNotificationSink(receiver.Endpoint(),
            new(TimeSpan.FromMilliseconds(hold ? 350 : 5000), enabled), true, clock: clock);
        var work = sink.DeliverAsync(RetryEvent(), Admitted, default).AsTask();
        for (int i = 0; i < delays.Length; i++)
        {
            var gate = await clock.NextAsync();
            Check(gate.Duration.TotalMilliseconds == delays[i] && receiver.RequestCount == i + 1, "Retry order or delay");
            gate.Fire();
        }
        try { await Bound(work); }
        catch (Exception error) when (error is WebhookRejectedException or TimeoutException or HttpRequestException) { }
        var snapshot = sink.Snapshot;
        Check(snapshot.LastOutcome == expected && snapshot.Attempted == 1 && snapshot.RequestAttempts == requests &&
              snapshot.LastRequestAttempts == requests && snapshot.LastDeliveryId.HasValue && receiver.RequestCount == requests &&
              receiver.Requests.Select(r => r.Body).Distinct().Count() == 1, $"Unexpected retry outcome for {status}: {snapshot.LastOutcome}");
    }

    private static async Task RetryHostCancelAsync(bool close)
    {
        var clock = new RetryClock();
        await using var old = new HttpReceiver { StatusCode = 503 };
        await using var next = new HttpReceiver();
        var policy = new WebhookOptions(TimeSpan.FromSeconds(5), RetryEnabled: true);
        var first = new WebhookNotificationSink(old.Endpoint(), policy, true, clock: clock);
        await using var host = new HostNotificationEntry { AllowInsecureLoopbackForTest = true, SinkFactoryForTest = () => first };
        host.Enable(old.Endpoint(), policy);
        var notification = RetryEvent();
        Check(host.Publish(notification).Outcome == NotificationPublishOutcome.Enqueued, "Retry enqueue");
        var gate = await clock.NextAsync();
        Check(host.Publish(notification).Outcome == NotificationPublishOutcome.Duplicate, "Second retry chain admitted");
        await Bound((close ? host.CloseAsync() : host.RevokeAsync()).AsTask());
        gate.Fire();
        Check(first.Snapshot.LastOutcome == WebhookDeliveryOutcome.HostCancelled && old.RequestCount == 1 &&
              first.Snapshot.RequestAttempts == 1, "Retry survived cancellation");
        if (!close)
        {
            host.SinkFactoryForTest = null;
            host.Enable(next.Endpoint(), policy);
            Check(host.Publish(RetryEvent()).Outcome == NotificationPublishOutcome.Enqueued, "New destination refused");
            await Until(() => host.HostSnapshot.Webhook?.Succeeded == 1);
            Check(next.RequestCount == 1 && next.Requests.Single().Body != old.Requests.Single().Body, "Old event replayed to new endpoint");
        }
    }

    /// <summary>P2 review regression: close admission must stop the next retry synchronously, even
    /// while the dispatcher's cancellation callback is still held. The backoff is released after
    /// admission closed but before cancellation runs; the receiver must never see a second POST.</summary>
    private static async Task RetryAdmissionGateAsync(bool close)
    {
        var clock = new RetryClock();
        await using var receiver = new HttpReceiver { Respond = n => n == 1 ? (503, null) : (204, null) };
        var policy = new WebhookOptions(TimeSpan.FromSeconds(5), RetryEnabled: true);
        var sinkLog = new CaptureLogger<WebhookNotificationSink>();
        var sink = new WebhookNotificationSink(receiver.Endpoint(), policy, true, logger: sinkLog, clock: clock);
        await using var host = new HostNotificationEntry
        {
            AllowInsecureLoopbackForTest = true,
            SinkFactoryForTest = () => sink
        };
        var cancelEntered = Signal();
        var releaseCancel = Signal();
        host.BeforeCancellation = () =>
        {
            cancelEntered.TrySetResult();
            releaseCancel.Task.GetAwaiter().GetResult();
        };
        host.Enable(receiver.Endpoint(), policy);
        Check(host.Publish(RetryEvent()).Outcome == NotificationPublishOutcome.Enqueued,
            "admission-gate event was not enqueued");
        var backoff = await clock.NextAsync();
        Check(receiver.RequestCount == 1 && backoff.Duration == TimeSpan.FromMilliseconds(500),
            "admission-gate scenario did not reach the first attempt and its backoff");

        Task stopping = (close ? host.CloseAsync() : host.RevokeAsync()).AsTask();
        await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // Admission is closed synchronously; only the cancellation callback is still held here.
        Check(receiver.RequestCount == 1, "closing admission by itself sent another request");
        backoff.Fire();
        await Until(() => sink.Snapshot.LastOutcome is not null);
        Check(receiver.RequestCount == 1,
            "a retry POST started after the host closed admission while cancellation was still held");
        Check(sink.Snapshot.LastOutcome == WebhookDeliveryOutcome.HostCancelled &&
              sink.Snapshot.RequestAttempts == 1 && sink.Snapshot.LastRequestAttempts == 1,
            $"retry admission outcome changed: {sink.Snapshot.LastOutcome}/{sink.Snapshot.RequestAttempts}");

        releaseCancel.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Check(sinkLog.Messages.Count(m => m.StartsWith("Webhook attempt ", StringComparison.Ordinal)) == 1,
            "Refused retry was logged as an HTTP attempt");
        NotificationQueueSnapshot queue = host.HostSnapshot.Queue;
        Check(queue.ClosingCancelled == 1 && queue.Failed == 0 && queue.Delivered == 0,
            $"closing cancellation was not counted: cancelled={queue.ClosingCancelled} failed={queue.Failed}");
        Check(host.State == (close ? HostNotificationState.Closed : HostNotificationState.Revoked),
            "admission-gate host state did not settle");
        host.BeforeCancellation = null;
    }

    /// <summary>P3 review regression: the production host wiring gives the sink a real logger, and
    /// every application attempt of one delivery ID is logged together with the final result,
    /// without the destination or the payload.</summary>
    private static async Task RetryDeliveryLoggingAsync()
    {
        // Production wiring only: no injected clock or sink, so the default 500 ms retry delay is
        // the real one and the host entry constructs the sink itself.
        await using var receiver = new HttpReceiver { Respond = n => n == 1 ? (503, null) : (204, null) };
        var sinkLog = new CaptureLogger<WebhookNotificationSink>();
        var policy = new WebhookOptions(TimeSpan.FromSeconds(5), RetryEnabled: true);
        // Production wiring: the entry receives the sink logger and passes it to the sink.
        await using var host = new HostNotificationEntry(webhookLogger: sinkLog)
        {
            AllowInsecureLoopbackForTest = true
        };
        host.Enable(receiver.Endpoint(), policy);
        Check(host.Publish(RetryEvent()).Outcome == NotificationPublishOutcome.Enqueued,
            "delivery-logging event was not enqueued");
        await Until(() => host.HostSnapshot.Webhook!.Succeeded == 1 &&
            host.HostSnapshot.Queue.Delivered == 1);

        WebhookDeliverySnapshot webhook = host.HostSnapshot.Webhook!;
        Guid? completed = webhook.LastDeliveryId;
        Check(completed.HasValue && webhook.LastRequestAttempts == 2,
            "the host snapshot did not expose the completed two-attempt delivery");
        string delivery = completed!.Value.ToString("D");
        string tagged = $"delivery={delivery}";
        string[] messages = sinkLog.Messages.ToArray();
        string[] attemptLines = messages.Where(m => m.StartsWith("Webhook attempt ", StringComparison.Ordinal) &&
            m.Contains(tagged, StringComparison.Ordinal)).ToArray();
        string[] resultLines = messages.Where(m => m.StartsWith("Webhook delivery ", StringComparison.Ordinal) &&
            m.Contains(tagged, StringComparison.Ordinal)).ToArray();
        Check(attemptLines.Length == 2 &&
              attemptLines[0].Contains("attempt=1", StringComparison.Ordinal) &&
              attemptLines[0].Contains("status=503", StringComparison.Ordinal) &&
              attemptLines[1].Contains("attempt=2", StringComparison.Ordinal) &&
              attemptLines[1].Contains("status=204", StringComparison.Ordinal),
            "per-attempt delivery logs did not share one delivery ID in order");
        Check(resultLines.Length == 1 &&
              resultLines[0].Contains($"attempts=2", StringComparison.Ordinal) &&
              resultLines[0].Contains(WebhookResultCodes.Success, StringComparison.Ordinal),
            "the final delivery log did not close the attempt chain");
        string all = string.Join("\n", messages);
        Check(!all.Contains("https://", StringComparison.Ordinal) &&
              !all.Contains("127.0.0.1", StringComparison.Ordinal) &&
              !all.Contains(NotificationSummaries.Faulted, StringComparison.Ordinal),
            "delivery logs leaked the destination or the payload");
    }

    private static async Task RetryTimeoutLoggingAsync()
    {
        var requestTimeout = TimeSpan.FromSeconds(5);
        var clock = new RetryClock(requestTimeout);
        await using var receiver = new HttpReceiver
        {
            Respond = n => n == 1 ? (503, null) : (204, null),
            HoldAttempt = 2
        };
        var sinkLog = new CaptureLogger<WebhookNotificationSink>();
        var policy = new WebhookOptions(requestTimeout, RetryEnabled: true);
        await using var sink = new WebhookNotificationSink(receiver.Endpoint("/private-hook"), policy,
            true, logger: sinkLog, clock: clock);
        var work = sink.DeliverAsync(RetryEvent(), Admitted, default).AsTask();
        var backoff = await clock.NextAsync();
        Check(receiver.RequestCount == 1 && clock.RequestTimers.Reader.TryRead(out _),
            "First HTTP attempt did not reach its retry delay");
        backoff.Fire();
        Check(await receiver.WaitForRequestsAsync(2, TimeSpan.FromSeconds(5)), "Second POST never arrived");
        Check(clock.RequestTimers.Reader.TryRead(out var secondTimer), "Second request timer was missing");
        secondTimer!.Fire();
        try { await work.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) when (work.IsCompleted) { }

        var snapshot = sink.Snapshot;
        var requests = receiver.Requests;
        Check(snapshot.LastOutcome == WebhookDeliveryOutcome.TimedOut && snapshot.LastRequestAttempts == 2 &&
              snapshot.RequestAttempts == 2 && snapshot.LastDeliveryId.HasValue && requests.Length == 2 &&
              requests.All(r => r.Method == "POST") && requests[0].Body == requests[1].Body,
            "503 followed by a timed-out POST must finish as timeout after exactly two POSTs");

        string delivery = snapshot.LastDeliveryId!.Value.ToString("D");
        Check(sinkLog.Messages.SequenceEqual(new[]
        {
            $"Webhook attempt delivery={delivery} attempt=1 status=503",
            $"Webhook attempt delivery={delivery} attempt=2 status=(null)",
            $"Webhook delivery timeout status=(null) incident=(null) delivery={delivery} attempts=2"
        }), "Expected only the two redacted attempt entries and the timeout result with the same delivery ID");
        Console.WriteLine("Webhook timeout logging PASS: POST=2, HTTP=503 then no response, two redacted attempts, final timeout, shared delivery ID");
    }
}
