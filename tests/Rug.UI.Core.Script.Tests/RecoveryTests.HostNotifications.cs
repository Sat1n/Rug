#nullable enable
using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    private static int _hostChecks;

    private static void HostCheck(bool condition, string message)
    {
        Interlocked.Increment(ref _hostChecks);
        Check(condition, message);
    }

    public static async Task RunHostNotificationsAsync()
    {
        await HostDefaultOffAsync();
        await HostEnablePolicyAsync();
        await HostEnableIncidentRevokeAsync();
        await HostHttpsUntrustedAsync();
        await HostRevokeBeatsAdmissionAsync();
        await HostRevokeAfterRequestSentAsync();
        await HostSwitchDestinationAsync();
        await HostShutdownBudgetAsync();
        await HostTaskStopDoesNotWaitHttpAsync();
        await HostRevokeCompletionIsStableAsync();
        await HostRevokeTimeoutBlocksNewGenerationAsync();
        await HostSinkDisposeDoesNotHoldShutdownBudgetAsync();
        await HostSyncDisposeRevokeAndConcurrentCloseAsync();
        await HostSyncDisposeDirectCloseAsync();
        await HostFixtureHooksAsync();
        Console.WriteLine($"4C-02B host notifications PASS: 14 scenarios, {_hostChecks} assertions - default off, explicit HTTPS enable, incident-bound delivery, revoke, three timing gates, untrusted TLS, shared shutdown budget, deferred resource release, synchronous revoke completion, revoke-timeout admission gate, a held sink release bounded by the shutdown budget, a synchronously blocking sink release scheduled off the close path and the isolated-fixture hooks with host-provided enable admission");
    }

    /// <summary>Directed regression entry for the two enable/revoke findings, kept separate so a
    /// negative control can run only these two controlled timings.</summary>
    public static async Task RunHostRevokeRegressionsAsync()
    {
        await HostRevokeCompletionIsStableAsync();
        await HostRevokeTimeoutBlocksNewGenerationAsync();
        Console.WriteLine($"4C-02B host revoke regressions PASS: 2 scenarios, {_hostChecks} assertions - synchronous completion leaves no stale revoke task, and a timed-out revoke refuses new generations until the old one drains");
    }

    /// <summary>Negative-control entry for the stale revoke task finding.</summary>
    public static async Task RunHostRevokeSyncRegressionAsync()
    {
        await HostRevokeCompletionIsStableAsync();
        Console.WriteLine($"4C-02B synchronous revoke regression PASS: {_hostChecks} assertions - every empty-queue cycle stays re-enablable");
    }

    /// <summary>Negative-control entry for the multi-generation accumulation finding.</summary>
    public static async Task RunHostRevokeTimeoutRegressionAsync()
    {
        await HostRevokeTimeoutBlocksNewGenerationAsync();
        Console.WriteLine($"4C-02B revoke-timeout regression PASS: {_hostChecks} assertions - a timed-out old generation blocks new enables until it drains");
    }

    /// <summary>Directed regression for the third finding: a held sink DisposeAsync must not hold
    /// the concurrent revoke and host shutdown past the shared shutdown budget.</summary>
    public static async Task RunHostDisposeBudgetRegressionAsync()
    {
        await HostSinkDisposeDoesNotHoldShutdownBudgetAsync();
        Console.WriteLine($"4C-02B sink-dispose budget regression PASS: {_hostChecks} assertions - delivery and cancellation finish normally, a held DisposeAsync never extends the budgeted revoke or host close, and the enable gate stays closed until the old sink is released");
    }

    /// <summary>Directed regression for the fourth finding: DisposeAsync that blocks synchronously
    /// before returning its ValueTask must not run on the revoke/close path.</summary>
    public static async Task RunHostSyncDisposeRegressionAsync()
    {
        await HostSyncDisposeRevokeAndConcurrentCloseAsync();
        await HostSyncDisposeDirectCloseAsync();
        Console.WriteLine($"4C-02B sync-dispose budget regression PASS: {_hostChecks} assertions - a synchronously blocking DisposeAsync never holds a revoke with a concurrent host close, nor a direct host close, past the 2 s budget");
    }

    /// <summary>Negative-control entry for the direct host close path only.</summary>
    public static async Task RunHostSyncDisposeCloseRegressionAsync()
    {
        await HostSyncDisposeDirectCloseAsync();
        Console.WriteLine($"4C-02B sync-dispose direct close regression PASS: {_hostChecks} assertions - a synchronously blocking DisposeAsync never holds a direct host close past the 2 s budget");
    }

    private static SocketsHttpHandler TrustedHandler(X509Certificate2 certificate) => new()
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, presented, _, _) => presented is not null &&
                presented.GetCertHash(HashAlgorithmName.SHA256)
                    .SequenceEqual(certificate.GetCertHash(HashAlgorithmName.SHA256))
        }
    };

    private static (HostNotificationEntry Entry, CaptureLogger<HostNotificationEntry> HostLog,
        CaptureLogger<WebhookNotificationSink> SinkLog) CreateHttpsEntry(X509Certificate2 certificate)
    {
        var hostLog = new CaptureLogger<HostNotificationEntry>();
        var sinkLog = new CaptureLogger<WebhookNotificationSink>();
        var entry = new HostNotificationEntry(hostLog, sinkLog)
        {
            HandlerFactoryForTest = () => TrustedHandler(certificate)
        };
        return (entry, hostLog, sinkLog);
    }

    private static async Task HostDefaultOffAsync()
    {
        await using var entry = new HostNotificationEntry();
        HostNotificationSnapshot initial = entry.HostSnapshot;
        HostCheck(entry.State == HostNotificationState.Disabled && !initial.Enabled,
            "host notifications are not off by default");
        HostCheck(initial.Generation == 0 && !initial.Queue.Enabled && initial.Queue.Enqueued == 0 &&
            initial.Webhook is null, "reading host configuration created a queue or a webhook client");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Disabled },
            "default publish was not disabled");
        HostCheck(entry.Skip("MissingArchivedRecord") is { Outcome: NotificationPublishOutcome.Disabled },
            "default skip was not disabled");
        HostNotificationSnapshot afterReads = entry.HostSnapshot;
        HostCheck(afterReads.Generation == 0 && afterReads.Queue.Enqueued == 0 &&
            afterReads.DisabledPublishes == 2 && afterReads.Webhook is null,
            "snapshot reads changed host state");
        await entry.CloseAsync();
        HostCheck(entry.State == HostNotificationState.Closed, "close did not mark the host entry closed");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "closed entry accepted a publish");
    }

    private static async Task HostEnablePolicyAsync()
    {
        await using var entry = new HostNotificationEntry();
        Throws<ArgumentException>(() => entry.Enable(new Uri("http://example.com/hook")),
            "non-HTTPS destination was enabled");
        Throws<ArgumentException>(() => entry.Enable(new Uri("http://127.0.0.1:9/hook")),
            "loopback HTTP destination was enabled without the test switch");
        Throws<ArgumentException>(() => entry.Enable(new Uri("https://user:pass@example.com/hook")),
            "embedded endpoint credentials were enabled");
        Throws<ArgumentException>(() => entry.Enable(new Uri("ftp://example.com/hook")),
            "non-HTTP scheme was enabled");
        Throws<ArgumentException>(() => entry.Enable(new Uri("/hook", UriKind.Relative)),
            "relative destination was enabled");
        Throws<ArgumentOutOfRangeException>(() => entry.Enable(new Uri("https://example.com/hook"),
            new WebhookOptions(TimeSpan.Zero)), "zero request budget was enabled");
        Throws<ArgumentOutOfRangeException>(() => entry.Enable(new Uri("https://example.com/hook"),
            new WebhookOptions(TimeSpan.FromSeconds(31))), "unbounded request budget was enabled");
        HostCheck(entry.State == HostNotificationState.Disabled && entry.HostSnapshot.Generation == 0,
            "a rejected enable changed the host state or generation");

        await using var single = new HostNotificationEntry { SinkFactoryForTest = () => new NullSink() };
        single.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(single.State == HostNotificationState.Enabled && single.HostSnapshot.Generation == 1 &&
            single.HostSnapshot.Enabled && single.HostSnapshot.Queue.Enabled,
            "an explicit HTTPS destination with an explicit budget did not take effect");
        Throws<InvalidOperationException>(() => single.Enable(new Uri("https://example.com/second")),
            "a second destination was enabled without revoke");
        HostCheck(single.HostSnapshot.Generation == 1, "a rejected second enable changed the generation");
        await single.RevokeAsync();
        HostCheck(single.State == HostNotificationState.Revoked, "revoke did not record the revoked state");

        await entry.CloseAsync();
        Throws<ObjectDisposedException>(() => entry.Enable(new Uri("https://example.com/hook")),
            "a closed entry accepted a new enable");
    }

    /// <summary>Primary acceptance: default off -> explicit HTTPS enable -> real scheduler incident
    /// -> revoke -> delivery stops, with the incident ID matching the archived record.</summary>
    private static async Task HostEnableIncidentRevokeAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var (entry, hostLog, sinkLog) = CreateHttpsEntry(certificate);

        HostCheck(entry.State == HostNotificationState.Disabled && !entry.HostSnapshot.Enabled,
            "integration entry did not start disabled");
        entry.Enable(receiver.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostNotificationSnapshot enabled = entry.HostSnapshot;
        HostCheck(entry.State == HostNotificationState.Enabled && enabled.Generation == 1 && enabled.Enabled &&
            enabled.Queue.Enabled && enabled.Webhook is not null,
            "host enable did not expose one bounded HTTPS queue");
        HostCheck(enabled.Webhook!.RequestTimeout == TimeSpan.FromSeconds(5),
            "the explicit request budget was not applied");

        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: entry);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1);
        HostCheck(await receiver.WaitForRequestsAsync(1, TimeSpan.FromSeconds(2)),
            "the HTTPS webhook request was not received");

        Guid incident = c.RecoveryIncidentId ?? throw new Exception("real archive did not issue an incident id");
        Request request = receiver.Requests.Single();
        using (JsonDocument body = JsonDocument.Parse(request.Body))
        {
            JsonElement root = body.RootElement;
            CheckPayloadFields(root);
            HostCheck(request.Method == "POST" && request.Path == "/hook", "host webhook method/path changed");
            HostCheck(root.GetProperty("type").GetString() == "anomaly.awaiting_human", "host webhook type changed");
            HostCheck(root.GetProperty("incidentId").GetGuid() == incident,
                "host webhook incident did not match the run");
            HostCheck(root.GetProperty("reasonCode").GetString() == NotificationReasonCodes.AwaitingHuman,
                "host webhook reason changed");
            HostCheck(root.GetProperty("summary").GetString() == NotificationSummaries.AwaitingHuman,
                "host webhook summary was not the fixed host text");
        }
        string recordPath = Directory.GetFiles(Path.Combine(f.Root, "incidents"), "*.json").Single();
        using (JsonDocument record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath)))
            HostCheck(record.RootElement.GetProperty("incidentId").GetGuid() == incident,
                "host webhook incident does not match the archive record");
        await Until(() => entry.HostSnapshot.Webhook!.Succeeded == 1 && entry.HostSnapshot.Queue.Delivered == 1);
        HostCheck(receiver.RequestCount == 1 && entry.HostSnapshot.Webhook!.Attempted == 1 &&
            entry.HostSnapshot.Webhook!.LastIncidentId == incident, "host webhook was delivered more than once");

        await entry.RevokeAsync();
        HostNotificationSnapshot revoked = entry.HostSnapshot;
        HostCheck(entry.State == HostNotificationState.Revoked && !revoked.Enabled,
            "revoke did not disable notifications");
        HostCheck(revoked.Generation == 1 && revoked.Queue.Closed && revoked.Webhook is not null,
            "revoke discarded the closed queue and webhook diagnostics");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish after revoke was admitted");
        HostCheck(entry.Skip("MissingArchivedRecord") is { Outcome: NotificationPublishOutcome.Closing },
            "skip after revoke was admitted");
        await Task.Delay(200);
        HostCheck(receiver.RequestCount == 1, "a new webhook request was sent after revoke");
        HostCheck(revoked.ClosingPublishes == 0 && entry.HostSnapshot.ClosingPublishes == 2,
            "revoke publish counters were not recorded");

        string logs = string.Join("\n", hostLog.Messages) + "\n" + string.Join("\n", sinkLog.Messages);
        HostCheck(!logs.Contains("127.0.0.1", StringComparison.Ordinal) &&
            !logs.Contains("https://", StringComparison.Ordinal) &&
            !logs.Contains("/hook", StringComparison.Ordinal) &&
            !logs.Contains("Recovery is awaiting", StringComparison.Ordinal),
            "host notification logs leaked the destination or payload");

        await f.Scheduler.DisposeAsync();
        HostCheck(entry.State == HostNotificationState.Closed,
            "the shared host entry was not closed with the scheduler");
    }

    /// <summary>The formal client keeps default TLS chain validation when no test trust is injected.</summary>
    private static async Task HostHttpsUntrustedAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var hostLog = new CaptureLogger<HostNotificationEntry>();
        var sinkLog = new CaptureLogger<WebhookNotificationSink>();
        await using var entry = new HostNotificationEntry(hostLog, sinkLog);
        entry.Enable(receiver.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(2)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "untrusted TLS event was not enqueued");
        await Until(() => entry.HostSnapshot.Webhook!.TransportFailed == 1);
        HostCheck(entry.HostSnapshot.Webhook!.LastOutcome == WebhookDeliveryOutcome.TransportFailed &&
            entry.HostSnapshot.Queue.Failed == 1, "an untrusted certificate was accepted or misclassified");
        HostCheck(receiver.RequestCount == 0, "an untrusted certificate reached the HTTP request");
        HostCheck(!string.Join("\n", sinkLog.Messages).Contains("https://", StringComparison.Ordinal) &&
            !string.Join("\n", hostLog.Messages).Contains("127.0.0.1", StringComparison.Ordinal),
            "the TLS failure log leaked the destination");
        await entry.RevokeAsync();
    }

    /// <summary>Gate 1: revoke closes admission synchronously before a gated delivery can start.</summary>
    private static async Task HostRevokeBeatsAdmissionAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var (entry, _, _) = CreateHttpsEntry(certificate);
        var entered = Signal();
        var release = Signal();
        entry.BeforeDelivery = () => { entered.TrySetResult(); release.Task.Wait(); };
        entry.Enable(receiver.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "revoke-race event was not enqueued");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        ValueTask revoke = entry.RevokeAsync();
        HostCheck(entry.State == HostNotificationState.Revoking,
            "revoke did not synchronously close the old admission");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish during revoke was admitted");
        HostCheck(receiver.RequestCount == 0, "the gated event reached the old destination before revoke");
        release.TrySetResult();
        await revoke;

        HostCheck(entry.State == HostNotificationState.Revoked, "the revoke race did not settle to revoked");
        HostCheck(receiver.RequestCount == 0,
            "the old destination received a delivery after revoke closed admission");
        HostCheck(entry.HostSnapshot.Queue.ClosingCancelled >= 1,
            "the gated delivery was not counted as closing-cancelled");
        HostCheck(entry.HostSnapshot.Queue.ShutdownTimedOut == 0,
            "revoke exceeded the shutdown budget while the gate was armed");
        entry.BeforeDelivery = null;
    }

    /// <summary>Gate 2: the request was already received by the peer; the observed outcome is recorded.</summary>
    private static async Task HostRevokeAfterRequestSentAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate, Hold = true };
        var (entry, hostLog, sinkLog) = CreateHttpsEntry(certificate);
        entry.Enable(receiver.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(30)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the in-flight event was not enqueued");
        await Until(() => receiver.RequestCount == 1);
        HostCheck(receiver.RequestCount == 1, "the receiver did not observe the already-sent request");

        await entry.RevokeAsync();
        WebhookDeliverySnapshot webhook = entry.HostSnapshot.Webhook!;
        HostCheck(webhook.LastOutcome is WebhookDeliveryOutcome.HostCancelled or WebhookDeliveryOutcome.Success,
            $"the in-flight request outcome was not recorded as observed: {webhook.LastOutcome}");
        HostCheck(webhook.Attempted == 1 && receiver.RequestCount == 1,
            "revoke retried or delivered a second request");
        HostCheck(entry.HostSnapshot.Queue.Closed && entry.State == HostNotificationState.Revoked,
            "revoke after send did not close admission");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish after revoke was admitted");
        HostCheck(entry.HostSnapshot.Queue.ShutdownTimedOut == 0, "revoke exceeded the shutdown budget");
        string logs = string.Join("\n", hostLog.Messages) + "\n" + string.Join("\n", sinkLog.Messages);
        string code = WebhookResultCodes.For(webhook.LastOutcome!.Value);
        HostCheck(logs.Contains(code, StringComparison.Ordinal), "the fixed result code was not logged");
        HostCheck(!logs.Contains("127.0.0.1", StringComparison.Ordinal) &&
            !logs.Contains("https://", StringComparison.Ordinal), "the in-flight revoke log leaked the destination");
        receiver.Release.TrySetResult();
    }

    /// <summary>Gate 3: the old queue is never transferred; the new address needs an independent enable.</summary>
    private static async Task HostSwitchDestinationAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var first = new HttpReceiver { Certificate = certificate };
        await using var second = new HttpReceiver { Certificate = certificate };
        var (entry, _, _) = CreateHttpsEntry(certificate);

        entry.Enable(first.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        Guid oldIncident = Guid.NewGuid();
        HostCheck(entry.Publish(Event(oldIncident)) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the first generation event was not enqueued");
        await Until(() => first.RequestCount == 1 && entry.HostSnapshot.Webhook!.Succeeded == 1);
        HostCheck(first.RequestCount == 1, "the first destination did not receive its notification");

        // One event is admitted but held before the sink call; a third waits in the old queue.
        var entered = Signal();
        var release = Signal();
        entry.BeforeDelivery = () => { entered.TrySetResult(); release.Task.Wait(); };
        Guid heldIncident = Guid.NewGuid();
        Guid queuedIncident = Guid.NewGuid();
        HostCheck(entry.Publish(Event(heldIncident)) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the held event was not enqueued");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        HostCheck(entry.Publish(Event(queuedIncident)) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the queued event was not enqueued");

        ValueTask revoke = entry.RevokeAsync();
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish during revoke was admitted");
        release.TrySetResult();
        await revoke;
        entry.BeforeDelivery = null;
        await Until(() => entry.HostSnapshot.Queue.ClosingCancelled >= 1);
        HostCheck(first.RequestCount == 1, "the old queue was delivered during revoke");

        HostCheck(entry.State == HostNotificationState.Revoked, "revoke did not disable before switching");
        entry.Enable(second.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostNotificationSnapshot switched = entry.HostSnapshot;
        HostCheck(switched.Generation == 2 && switched.Enabled && switched.Webhook is not null &&
            switched.Webhook!.Attempted == 0, "the new generation reused the old queue or webhook client");

        Guid newIncident = Guid.NewGuid();
        HostCheck(entry.Publish(Event(newIncident)) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the new generation event was not enqueued");
        await Until(() => second.RequestCount == 1 && entry.HostSnapshot.Webhook!.Succeeded == 1);
        HostCheck(first.RequestCount == 1 && second.RequestCount == 1,
            "the old queue was transferred to the new destination");
        using (JsonDocument body = JsonDocument.Parse(second.Requests.Single().Body))
            HostCheck(body.RootElement.GetProperty("incidentId").GetGuid() == newIncident,
                "the new destination received an old incident");
        await entry.RevokeAsync();
    }

    /// <summary>The existing shutdown budget bounds host close; the sink is released only after the
    /// actual work finishes, even when the budget has already expired.</summary>
    private static async Task HostShutdownBudgetAsync()
    {
        var sink = new TrackedSink();
        await using var entry = new HostNotificationEntry { SinkFactoryForTest = () => sink };
        entry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the budget event was not enqueued");
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var watch = Stopwatch.StartNew();
        await Bound(entry.CloseAsync().AsTask());
        watch.Stop();
        HostCheck(watch.Elapsed < TimeSpan.FromSeconds(4), "host close waited for a non-cooperative sink");
        HostCheck(entry.HostSnapshot.Queue.ShutdownTimedOut == 1,
            "host close did not record the shared shutdown budget timeout");
        HostCheck(entry.State == HostNotificationState.Closed && !entry.HostSnapshot.Enabled,
            "host close did not stop admission");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish after host close was admitted");
        HostCheck(Volatile.Read(ref sink.Disposed) == 0,
            "the sink was released before its actual work completed");
        sink.Release.TrySetResult();
        await Until(() => Volatile.Read(ref sink.Disposed) == 1);
        HostCheck(Volatile.Read(ref sink.Disposed) == 1,
            "the sink was not released after its actual work completed");
    }

    /// <summary>Task Stop does not wait for HTTP; host close cancels the in-flight request and
    /// returns under the existing budget.</summary>
    private static async Task HostTaskStopDoesNotWaitHttpAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate, Hold = true };
        var (entry, _, _) = CreateHttpsEntry(certificate);
        entry.Enable(receiver.Endpoint("/hook"), new WebhookOptions(TimeSpan.FromSeconds(30)));
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: entry);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1);

        var stopWatch = Stopwatch.StartNew();
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        stopWatch.Stop();
        HostCheck(stopWatch.Elapsed < TimeSpan.FromSeconds(2) &&
            c.TaskStatus == AutomationTaskStatus.Stopped, "task Stop waited for the held HTTP response");

        var closeWatch = Stopwatch.StartNew();
        await Bound(entry.CloseAsync().AsTask());
        closeWatch.Stop();
        HostCheck(closeWatch.Elapsed < TimeSpan.FromSeconds(4),
            "host close exceeded the shared shutdown budget");
        HostCheck(entry.State == HostNotificationState.Closed && !entry.HostSnapshot.Enabled,
            "host close did not stop admission");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish after host close was admitted");
        HostCheck(entry.HostSnapshot.Queue.ShutdownTimedOut == 0,
            "host close timed out while cancelling the in-flight request");
        HostCheck(receiver.RequestCount == 1, "a queued request started after host close");
        receiver.Release.TrySetResult();
        await f.Scheduler.DisposeAsync();
    }

    /// <summary>P2 regression: a synchronously completed revoke must not leave a stale shared
    /// task behind. Empty-queue enable/revoke cycles must stay re-enablable. Registering the
    /// shared revoke operation before cleanup starts avoids writing an already-completed task
    /// back over the field that cleanup just cleared.</summary>
    private static async Task HostRevokeCompletionIsStableAsync()
    {
        const int cycles = 600;
        await using var entry = new HostNotificationEntry { SinkFactoryForTest = () => new NullSink() };
        for (int cycle = 1; cycle <= cycles; cycle++)
        {
            try
            {
                entry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidOperationException(
                    $"empty-queue cycle {cycle}: state is {entry.State} but a completed revoke still blocks a new enable: {error.Message}",
                    error);
            }
            await Bound(entry.RevokeAsync().AsTask());
            HostCheck(entry.State == HostNotificationState.Revoked &&
                entry.HostSnapshot.Generation == cycle,
                $"empty-queue cycle {cycle}: a completed revoke left a stale task or lost the generation");
        }
        HostCheck(entry.HostSnapshot.Generation == cycles &&
            entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "the synchronous revoke loop did not complete every cycle");
    }

    /// <summary>P2 regression: after a timed-out revoke a non-cooperative sink still owns in-flight
    /// work. Enable must be refused until that generation actually drains and releases its
    /// resources, so three rounds cannot accumulate three live sinks. Host close still returns
    /// under the budget. A repeated RevokeAsync waits for the full drain; only then may one
    /// independent generation be enabled.</summary>
    private static async Task HostRevokeTimeoutBlocksNewGenerationAsync()
    {
        var created = new List<TrackedSink>();
        await using var entry = new HostNotificationEntry
        {
            SinkFactoryForTest = () =>
            {
                var sink = new TrackedSink();
                created.Add(sink);
                return sink;
            }
        };
        entry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the held generation event was not enqueued");
        await created[0].Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var revokeWatch = Stopwatch.StartNew();
        await Bound(entry.RevokeAsync().AsTask());
        revokeWatch.Stop();
        HostCheck(revokeWatch.Elapsed < TimeSpan.FromSeconds(4),
            "revoke waited for the non-cooperative sink");
        HostCheck(entry.State == HostNotificationState.Revoked &&
            entry.HostSnapshot.Queue.ShutdownTimedOut == 1,
            "a timed-out revoke did not settle to Revoked with the shared budget timeout");
        HostCheck(Volatile.Read(ref created[0].Disposed) == 0,
            "the still-working sink was released before its work completed");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
            "publish during the drain was admitted");

        // Three rounds of enable attempts while generation 1 still holds work.
        for (int attempt = 1; attempt <= 3; attempt++)
            Throws<InvalidOperationException>(
                () => entry.Enable(new Uri($"https://example.com/round{attempt}")),
                $"enable attempt {attempt} was admitted while the old generation was still working");
        HostCheck(created.Count == 1 && entry.HostSnapshot.Generation == 1,
            "a refused enable still created a new sink or generation");

        // Release the held work; a repeated RevokeAsync waits for the full drain.
        created[0].Release.TrySetResult();
        await Bound(entry.RevokeAsync().AsTask());
        HostCheck(Volatile.Read(ref created[0].Disposed) == 1,
            "the old sink was not released after its work completed");

        // Only now may one independent generation be enabled.
        entry.Enable(new Uri("https://example.com/next"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.State == HostNotificationState.Enabled &&
            entry.HostSnapshot.Generation == 2 && created.Count == 2,
            "an independent generation could not be enabled after the drain");
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the independent generation did not admit its own event");
        await created[1].Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Host close is still bounded with one generation of held work, not three.
        var closeWatch = Stopwatch.StartNew();
        await Bound(entry.CloseAsync().AsTask());
        closeWatch.Stop();
        HostCheck(closeWatch.Elapsed < TimeSpan.FromSeconds(4) &&
            entry.State == HostNotificationState.Closed,
            "host close waited for the held generation or did not close");
        HostCheck(created.Count == 2,
            "three rounds accumulated more than one live generation at host close");
        HostCheck(Volatile.Read(ref created[0].Disposed) == 1,
            "the first generation was not released before close");
        created[1].Release.TrySetResult();
        await Until(() => Volatile.Read(ref created[1].Disposed) == 1);
        HostCheck(Volatile.Read(ref created[1].Disposed) == 1,
            "the last generation was not released after close");
    }

    /// <summary>P2 regression: delivery and cancellation both finish normally, only the sink's
    /// DisposeAsync is held. The dispatcher therefore reports ShutdownTimedOut == 0, yet the old
    /// host still completed Budget only after that unbounded release. A held resource release may
    /// keep the enable gate closed, but it must never hold the concurrent revoke and host close
    /// past the shared 2 s shutdown budget. Releasing the gate then drains and opens the gate.</summary>
    /// <summary>Enables one generation on the entry and lets one delivery finish normally.</summary>
    private static async Task StartSyncDisposeGenerationAsync(
        HostNotificationEntry entry, SyncBlockingDisposeSink sink, string context)
    {
        entry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            $"{context}: the event was not enqueued");
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => entry.HostSnapshot.Queue.Delivered == 1);
        HostCheck(entry.HostSnapshot.Queue.Delivered == 1 && entry.HostSnapshot.Queue.Failed == 0,
            $"{context}: delivery did not finish normally before the close");
    }

    /// <summary>P2 regression, revoke path: DisposeAsync blocks synchronously while a revoke is
    /// in progress and the host closes concurrently. An async method runs on its caller's thread
    /// until its first incomplete await, so the drain call must be scheduled off the revoke path:
    /// when the dispatcher close is already complete, that prefix otherwise blocks the thread
    /// that called RevokeAsync or the one that decides Budget.</summary>
    private static async Task HostSyncDisposeRevokeAndConcurrentCloseAsync()
    {
        const string context = "sync-dispose revoke";
        var sink = new SyncBlockingDisposeSink();
        var hostLog = new CaptureLogger<HostNotificationEntry>();
        await using var entry = new HostNotificationEntry(hostLog) { SinkFactoryForTest = () => sink };
        await StartSyncDisposeGenerationAsync(entry, sink, context);
        try
        {
            // The reviewer's probe shape: revoke off the test thread, let it reach the blocking
            // release, then close the host concurrently.
            var revokeCallReturned = Signal();
            Task revoke = Task.Run(async () =>
            {
                ValueTask pending = entry.RevokeAsync();
                revokeCallReturned.TrySetResult();
                await pending;
            });
            await sink.DisposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            HostCheck(entry.State is HostNotificationState.Revoking or HostNotificationState.Revoked,
                $"{context}: revoke did not close admission before the release was reached");

            Task close = entry.CloseAsync().AsTask();
            Task both = Task.WhenAll(revoke, close);
            Task first = await Task.WhenAny(both, Task.Delay(TimeSpan.FromMilliseconds(2600)));
            bool bounded = ReferenceEquals(first, both);
            HostCheck(bounded,
                $"{context}: a synchronously blocking DisposeAsync held the revoke and concurrent host close past the 2 s budget (RevokeAsync call returned to its caller: {revokeCallReturned.Task.IsCompleted})");
            await Bound(both);
            HostCheck(revokeCallReturned.Task.IsCompleted,
                $"{context}: RevokeAsync did not return to its caller");
            HostCheck(Volatile.Read(ref sink.Disposed) == 0,
                $"{context}: the blocking sink was released inside the budget while its dispose had not returned");
            HostCheck(entry.State == HostNotificationState.Closed &&
                entry.HostSnapshot.Queue.ShutdownTimedOut == 0,
                $"{context}: host close did not settle to Closed, or the dispatcher timed out although delivery finished normally");
            HostCheck(!string.Join("\n", hostLog.Messages).Contains("example.com", StringComparison.Ordinal),
                $"{context}: the close log leaked the destination");
            // The gate stays closed until the release actually returns.
            sink.Release.TrySetResult();
            await Until(() => Volatile.Read(ref sink.Disposed) == 1);
            HostCheck(Volatile.Read(ref sink.Disposed) == 1,
                $"{context}: the sink was not released after its blocking dispose returned");
        }
        finally
        {
            // Always open the gate so an unfixed blocking path unwinds and reports its assertion.
            sink.Release.TrySetResult();
        }
    }

    /// <summary>P2 regression, direct close path: the host's own CloseAsync releases its sink
    /// fire-and-forget too, so the same synchronous prefix must be scheduled off that path.</summary>
    private static async Task HostSyncDisposeDirectCloseAsync()
    {
        const string context = "sync-dispose close";
        var sink = new SyncBlockingDisposeSink();
        await using var entry = new HostNotificationEntry { SinkFactoryForTest = () => sink };
        await StartSyncDisposeGenerationAsync(entry, sink, context);
        try
        {
            // Close off the test thread: on an unfixed implementation the release prefix can run
            // synchronously inside CloseAsync() itself and block whoever called it.
            var closeCallReturned = Signal();
            Task close = Task.Run(async () =>
            {
                ValueTask pending = entry.CloseAsync();
                closeCallReturned.TrySetResult();
                await pending;
            });
            Task first = await Task.WhenAny(close, Task.Delay(TimeSpan.FromMilliseconds(2600)));
            bool bounded = ReferenceEquals(first, close);
            HostCheck(bounded,
                $"{context}: a synchronously blocking DisposeAsync held the direct host close past the 2 s budget (CloseAsync call returned to its caller: {closeCallReturned.Task.IsCompleted})");
            await Bound(close);
            // The close task completes once the release is scheduled; the release itself is
            // reached afterwards, off the close path, and may still block there.
            await sink.DisposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            HostCheck(closeCallReturned.Task.IsCompleted,
                $"{context}: CloseAsync did not return to its caller while the old sink release was blocking");
            HostCheck(entry.State == HostNotificationState.Closed && !entry.HostSnapshot.Enabled &&
                entry.HostSnapshot.Queue.ShutdownTimedOut == 0,
                $"{context}: host close did not stop admission, or the dispatcher timed out although delivery finished normally");
            HostCheck(sink.DisposeEntered.Task.IsCompleted && Volatile.Read(ref sink.Disposed) == 0,
                $"{context}: the blocking sink was released inside the budget while its dispose had not returned");
            HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Closing },
                $"{context}: publish after host close was admitted");
            sink.Release.TrySetResult();
            await Until(() => Volatile.Read(ref sink.Disposed) == 1);
            HostCheck(Volatile.Read(ref sink.Disposed) == 1,
                $"{context}: the sink was not released after its blocking dispose returned");
        }
        finally
        {
            sink.Release.TrySetResult();
        }
    }

    private static async Task HostSinkDisposeDoesNotHoldShutdownBudgetAsync()
    {
        // Stage 1: a revoke and a host close run concurrently while DisposeAsync is held.
        var sink = new BlockingDisposeSink();
        var hostLog = new CaptureLogger<HostNotificationEntry>();
        await using var entry = new HostNotificationEntry(hostLog) { SinkFactoryForTest = () => sink };
        entry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(entry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the budget-boundary event was not enqueued");
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => entry.HostSnapshot.Queue.Delivered == 1);
        HostCheck(entry.HostSnapshot.Queue.Delivered == 1 && entry.HostSnapshot.Queue.Failed == 0,
            "delivery did not finish normally before the revoke");

        ValueTask revoke = entry.RevokeAsync();
        HostCheck(entry.State is HostNotificationState.Revoking or HostNotificationState.Revoked,
            "revoke did not synchronously close admission");
        Task close = entry.CloseAsync().AsTask();

        var watch = Stopwatch.StartNew();
        Task both = Task.WhenAll(revoke.AsTask(), close);
        Task first = await Task.WhenAny(both, Task.Delay(TimeSpan.FromMilliseconds(2600)));
        watch.Stop();
        bool bounded = ReferenceEquals(first, both);
        // On the unfixed implementation the budgeted completion is stuck behind DisposeAsync;
        // opening the gate lets that old path unwind so the negative control prints its assertion.
        if (!bounded) sink.Release.TrySetResult();
        HostCheck(bounded,
            "a held sink DisposeAsync held the concurrent revoke and host shutdown past the 2 s budget");
        await Bound(both);
        HostCheck(watch.Elapsed < TimeSpan.FromSeconds(2.6),
            "revoke and host close did not return within the shared shutdown budget");
        HostCheck(entry.HostSnapshot.Queue.ShutdownTimedOut == 0,
            "the dispatcher recorded a timeout although delivery and cancellation finished normally");
        HostCheck(entry.State == HostNotificationState.Closed,
            "host close did not settle to Closed while sink disposal was held");
        HostCheck(sink.DisposeEntered.Task.IsCompleted && Volatile.Read(ref sink.Disposed) == 0,
            "sink disposal was not still pending when the budget boundary completed the revoke");
        HostCheck(!string.Join("\n", hostLog.Messages).Contains("https://", StringComparison.Ordinal) &&
            !string.Join("\n", hostLog.Messages).Contains("example.com", StringComparison.Ordinal),
            "the budget-boundary log leaked the destination");
        sink.Release.TrySetResult();
        await Until(() => Volatile.Read(ref sink.Disposed) == 1);
        HostCheck(Volatile.Read(ref sink.Disposed) == 1,
            "the sink was not released after its DisposeAsync gate opened");

        // Stage 2: with the same held release but no host close, the budgeted revoke returns and
        // the enable gate stays closed until the old generation actually releases its resources.
        var gated = new BlockingDisposeSink();
        await using var gatedEntry = new HostNotificationEntry { SinkFactoryForTest = () => gated };
        gatedEntry.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(gatedEntry.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the gated generation event was not enqueued");
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => gatedEntry.HostSnapshot.Queue.Delivered == 1);
        await Bound(gatedEntry.RevokeAsync().AsTask());
        HostCheck(gatedEntry.State == HostNotificationState.Revoked &&
            gated.DisposeEntered.Task.IsCompleted && Volatile.Read(ref gated.Disposed) == 0,
            "the budgeted revoke did not return while the sink release was still held");
        Throws<InvalidOperationException>(
            () => gatedEntry.Enable(new Uri("https://example.com/next"), new WebhookOptions(TimeSpan.FromSeconds(5))),
            "a new generation was admitted while the old sink release was still held");
        HostCheck(gatedEntry.HostSnapshot.Generation == 1,
            "a refused enable created a new generation");
        gated.Release.TrySetResult();
        // A repeated RevokeAsync waits for the full drain while the operation is still registered.
        await Bound(gatedEntry.RevokeAsync().AsTask());
        HostCheck(Volatile.Read(ref gated.Disposed) == 1,
            "the held sink was not released after its gate opened");
        gatedEntry.Enable(new Uri("https://example.com/next"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(gatedEntry.State == HostNotificationState.Enabled &&
            gatedEntry.HostSnapshot.Generation == 2,
            "the enable gate did not open after the held sink was released");
    }

    /// <summary>4C-02C: the explicit fixture hooks and the host-provided enable admission. A pinned
    /// handler is consulted for a loopback HTTPS destination and never for any other host. A
    /// release delay holds the old generation in Revoked + Draining with CanEnable false while the
    /// revoke still returns inside its budget; the direct host close behaves the same way.</summary>
    private static async Task HostFixtureHooksAsync()
    {
        // Admission follows the registered revoke operation, not the state word alone.
        await using (var plain = new HostNotificationEntry { SinkFactoryForTest = () => new NullSink() })
        {
            HostCheck(plain.HostSnapshot is { State: HostNotificationState.Disabled, CanEnable: true, Draining: false },
                "a never-enabled entry did not admit enable");
            plain.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
            HostCheck(plain.HostSnapshot is { CanEnable: false, Draining: false },
                "an already-enabled entry admitted a second enable");
            await plain.RevokeAsync();
            HostCheck(plain.HostSnapshot is { State: HostNotificationState.Revoked, CanEnable: true, Draining: false },
                "a drained revoke did not admit enable again");
            await plain.CloseAsync();
            HostCheck(plain.HostSnapshot is { State: HostNotificationState.Closed, CanEnable: false },
                "a closed entry admitted enable");
        }

        // A pinned loopback handler reaches the real sink; the same hook is ignored off loopback.
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var consulted = new List<Uri>();
        await using var pinned = new HostNotificationEntry
        {
            Hooks = new(HandlerFactory: endpoint =>
            {
                lock (consulted) consulted.Add(endpoint);
                return TrustedHandler(certificate);
            })
        };
        Uri endpoint = receiver.Endpoint("/hook");
        pinned.Enable(endpoint, new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(pinned.Publish(Event()) is { Outcome: NotificationPublishOutcome.Enqueued },
            "the pinned loopback generation did not admit an event");
        await Until(() => pinned.HostSnapshot.Webhook!.Succeeded == 1);
        HostCheck(receiver.RequestCount == 1, "the pinned handler did not deliver to the loopback receiver");
        HostCheck(consulted.Count == 1 && consulted[0] == endpoint,
            "the hook handler was not consulted exactly once for the loopback destination");
        await pinned.RevokeAsync();

        int offLoopback = 0;
        await using var remote = new HostNotificationEntry
        {
            // No event is published, so nothing is sent; the hook must simply never be consulted.
            Hooks = new(HandlerFactory: _ => { Interlocked.Increment(ref offLoopback); return TrustedHandler(certificate); })
        };
        remote.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        HostCheck(offLoopback == 0, "fixture trust was consulted for a destination that is not loopback");
        await remote.RevokeAsync();

        // A release delay keeps the old generation draining after the budgeted revoke returned.
        var gate = Signal();
        await using var delayed = new HostNotificationEntry
        {
            SinkFactoryForTest = () => new NullSink(),
            Hooks = new(BeforeSinkRelease: _ => new ValueTask(gate.Task))
        };
        delayed.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        Task revoke = delayed.RevokeAsync().AsTask();
        HostCheck(delayed.HostSnapshot is { State: HostNotificationState.Revoking, CanEnable: false, Draining: false },
            "a revoking entry exposed the wrong admission");
        await Bound(revoke);
        HostCheck(delayed.HostSnapshot is { State: HostNotificationState.Revoked, CanEnable: false, Draining: true },
            "a revoke whose release is still held did not report revoked-and-draining");
        Throws<InvalidOperationException>(
            () => delayed.Enable(new Uri("https://example.com/next"), new WebhookOptions(TimeSpan.FromSeconds(5))),
            "enable was admitted while the old generation was still releasing");
        gate.TrySetResult();
        await Until(() => delayed.HostSnapshot is { Draining: false, CanEnable: true });
        HostCheck(delayed.HostSnapshot.State == HostNotificationState.Revoked,
            "the drained revoke did not settle to Revoked");

        // The direct host close also returns inside its budget. It registers no revoke operation,
        // so Closed is terminal and there is no draining state to report.
        var closeGate = Signal();
        await using var closing = new HostNotificationEntry
        {
            SinkFactoryForTest = () => new NullSink(),
            Hooks = new(BeforeSinkRelease: _ => new ValueTask(closeGate.Task))
        };
        closing.Enable(new Uri("https://example.com/hook"), new WebhookOptions(TimeSpan.FromSeconds(5)));
        var closeWatch = Stopwatch.StartNew();
        await Bound(closing.CloseAsync().AsTask());
        closeWatch.Stop();
        HostCheck(closeWatch.Elapsed < TimeSpan.FromSeconds(4) &&
            closing.HostSnapshot is { State: HostNotificationState.Closed, CanEnable: false, Draining: false },
            "a held release delayed the direct host close, or a closed entry exposed enable or draining");
        closeGate.TrySetResult();
    }

    private sealed class NullSink : INotificationSink
    {
        public ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class TrackedSink : INotificationSink, IAsyncDisposable
    {
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal();
        public int Deliveries, Disposed;

        public async ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Deliveries);
            Entered.TrySetResult();
            // Deliberately non-cooperative: cancellation does not end the in-flight work.
            await Release.Task;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref Disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Delivery and cancellation both finish normally; only DisposeAsync is held by a
    /// gate, so a close can be inside the dispatcher budget while resource release is not.</summary>
    private sealed class BlockingDisposeSink : INotificationSink, IAsyncDisposable
    {
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal(), DisposeEntered = Signal();
        public int Deliveries, Disposed;

        public ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Deliveries);
            Entered.TrySetResult();
            // Cooperative: the delivery returns at once, unlike TrackedSink's held work.
            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            DisposeEntered.TrySetResult();
            await Release.Task;
            Interlocked.Exchange(ref Disposed, 1);
        }
    }

    /// <summary>Delivery and cancellation finish normally; DisposeAsync blocks the calling thread
    /// BEFORE returning its ValueTask. A fire-and-forget call still runs on the caller's thread
    /// until its first incomplete await, so the release prefix used to sit on the close/revoke
    /// path ahead of the budget decision.</summary>
    private sealed class SyncBlockingDisposeSink : INotificationSink, IAsyncDisposable
    {
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal(), DisposeEntered = Signal();
        public int Deliveries, Disposed;

        public ValueTask DeliverAsync(NotificationEvent notification, INotificationAdmission admission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Deliveries);
            Entered.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeEntered.TrySetResult();
            // Blocks the caller before returning, like a sink whose DisposeAsync disposes inline.
            Release.Task.GetAwaiter().GetResult();
            Interlocked.Exchange(ref Disposed, 1);
            return ValueTask.CompletedTask;
        }
    }
}
