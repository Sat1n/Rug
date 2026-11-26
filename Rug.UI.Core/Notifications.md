---
id: rug_notifications
type: logic_node
inputs: [rug_ui_core]
outputs: [rug_ui]
tags: [notifications, queue, host, phase4]
---

# Notifications (4C-01)

Optional host notification delivery for committed anomaly and fault states.
It is **off by default**: no sink is registered by the application, and an
absent `INotificationPublisher` starts no queue or consumer. Acceptance injects
a controlled Fake sink.

## Event contract

[NotificationEvent](Models/Notifications.cs#class:NotificationEvent) is an
immutable summary. Its payload is limited to:

| Field | Meaning |
| --- | --- |
| `Version` | Event schema version; currently `1` |
| `Kind` | `AnomalyAwaitingHuman` or `Faulted` |
| `Channel` | Host channel; currently `host` |
| `IncidentId` | Host-confirmed archived incident; `null` for the independent Faulted event |
| `PluginId`, `InstanceId`, `RunGeneration`, `TargetBindingId` | Detached run identity |
| `ReasonCode` | Fixed code: `recovery.awaiting_human` or `run.faulted` |
| `Summary` | Host-generated bounded text |
| `OccurredAt` | Host UTC timestamp |

The event never contains screenshots, file paths, Lua context, raw exception
text, model output or recovery reason/detail strings. The subscription endpoint
is [INotificationSink](Abstractions/INotificationSink.cs#interface:INotificationSink),
which receives only that record and a cancellation token.

## Publication rules

- `AnomalyAwaitingHuman` is published only after
  [AnomalyLogger](Services/AnomalyLogger.cs#class:AnomalyLogger) returns an
  archived record **and** `TaskExecutionContext.UpdateRecovery` has committed
  `AwaitingHuman`. The incident ID comes from the host archive, not from the
  plugin, Lua or model.
- A missing archived record returns the skip reason `MissingArchivedRecord`; a
  missing host incident ID returns `MissingIncidentId`.
- Stop, cancellation or grant revocation that wins before the state commit
  prevents the transition and the event. The commit checks terminal state,
  lifetime cancellation and the authorization lease under the lifecycle lock.
- An independent `Faulted` event is published after the run commits `Faulted`
  only when no incident archive was **committed**. The incident identity becomes
  visible on the run only after both archive files are durably written. An ID
  allocated before a failed capture or write does not count as an archive and
  does not suppress the Faulted fallback.
- Publishing is synchronous and non-blocking. Task Stop and resource cleanup
  never await a sink.

## Queue and delivery

[NotificationDispatcher](Services/NotificationDispatcher.cs#class:NotificationDispatcher)
owns one bounded in-process channel and one background consumer:

- Capacity: **64** events (`NotificationOptions.Default`).
- Dedupe key: `incidentId + channel`; the Faulted fallback is
  `kind + instanceId + runGeneration + channel`.
- Dedupe window: **5 minutes**, with at most **1,024** retained keys. Expired
  keys are purged; the oldest key is evicted if the cap is exceeded.
- Full queue: `Publish` returns `QueueFull` and drops the event. It never blocks
  the task and does not reserve a dedupe key for the dropped event.
- One consumer, one delivery attempt per event. A sink exception is recorded as
  `Failed` with its type name only; it is not retried.
- Close first closes admission and establishes one shared close task. The
  shutdown budget is armed **before** cancellation is initiated; cancellation
  then runs off the closing thread and outside the dispatcher lock. The same
  budget covers the consumer **and** the cancellation task. The token source is
  released only after both actually end; on timeout `ShutdownTimedOut` is
  recorded and disposal is deferred until they finish. A blocking callback or a
  sink that ignores cancellation therefore cannot return close early or dispose
  the token under a running callback. Queued items are drained as
  `ClosingCancelled`, and new publishes are `ClosingRejected`.
- A delivery may start only while close admission is open. The consumer checks
  the synchronous `Closed` boundary before each delivery, not the asynchronous
  cancellation signal. A queued item that is read after close is counted as
  `ClosingCancelled` and is never delivered, even if the cancellation callback
  has not run yet.
- `NotificationQueueSnapshot` exposes `Enqueued`, `Delivered`, `Duplicate`,
  `QueueFull`, `Failed`, `Skipped`, `Disabled`, `Invalid`, `ClosingCancelled`,
  `ClosingRejected`, `ShutdownTimedOut` and the last skip/failure reason.

The dispatcher itself is in-process only. It has no persistence, retry or
network path; the optional webhook adapter below is a separate sink.

## Composition and shutdown

[TaskScheduler](Services/TaskScheduler.cs#class:TaskScheduler) and
[RecoveryCoordinator](Services/RecoveryCoordinator.cs#class:RecoveryCoordinator)
accept an optional `INotificationPublisher`. The application passes none, so
production remains disabled. A host that opts in shares one publisher with both
objects; the scheduler closes it during ordered `DisposeAsync` after run
cleanup. Closing is idempotent.

## Webhook adapter (4C-02A)

[WebhookNotificationSink](Services/WebhookNotificationSink.cs#class:WebhookNotificationSink)
is an optional `INotificationSink` over one `HttpClient`. The dispatcher is
unchanged; the application registers no sink.

- **Fixed target.** The absolute endpoint is supplied once at construction and
  never mutated. The public constructor accepts **HTTPS only**. Loopback HTTP is
  reachable only through an internal test constructor; non-loopback HTTP is
  rejected even there. Embedded `user:password@` credentials are rejected.
- **No ambient routing.** `SocketsHttpHandler` uses `AllowAutoRedirect=false`,
  `UseCookies=false` and `UseProxy=false`. A 3xx is a rejection, not a followed
  request.
- **Fixed body.** One `POST` with `application/json` and exactly six fields:
  `version`, `type`, `incidentId`, `reasonCode`, `summary`, `occurredAt`.
  `type` is `anomaly.awaiting_human` or `run.faulted`; `incidentId` may be
  `null` only for the independent Faulted event. `summary` must exactly equal
  the fixed host summary for that type; arbitrary text, including a path, is
  `invalid` and makes no request. Run identity, paths, screenshots, exception
  text, Lua context and model output are never mapped.
- **Outcomes.** Only 2xx is success. A non-2xx response is
  `http_rejected`; a connection/protocol failure is `transport_failed`; the
  per-request budget is `timeout`; dispatcher cancellation is `host_cancelled`;
  an unsupported version/kind/reason is `invalid`. Each `DeliverAsync` makes one
  application-level attempt. Non-success throws so the dispatcher records
  `Failed` (or `ClosingCancelled` for host cancellation).
- **Request budget.** `WebhookOptions.RequestTimeout` defaults to **5 seconds**,
  is bounded to greater than zero and at most 30 seconds and is recorded in `WebhookDeliverySnapshot`. A
  linked cancellation source covers the whole send; the host token wins over
  the timeout when both are set.
- **Sanitized logs.** Events carry only the fixed result code, optional HTTP
  status and incident ID. The URL, request headers, request body and response
  body are never logged or copied into diagnostics.
- **Shutdown.** Delivery runs on the dispatcher consumer. Task Stop does not
  await the HTTP request; host close cancels the in-flight request through the
  dispatcher token, and queued notifications never start after close admission.
  The host that opts in owns the sink and disposes it after closing the
  dispatcher.

`WebhookDeliverySnapshot` exposes attempt/success/rejection/transport/timeout/
host-cancel/invalid counters, the last outcome, HTTP status, incident ID,
elapsed milliseconds and the configured request timeout. It contains no
endpoint, headers or body.

Offline and real-HTTP acceptance: [4C-02A](../docs/phase4/4C-02A.md).

## Evidence

Offline acceptance and boundaries: [4C-01](../docs/phase4/4C-01.md).
