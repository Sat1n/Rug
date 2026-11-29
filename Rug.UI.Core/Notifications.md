---
id: rug_notifications
type: logic_node
inputs: [rug_ui_core]
outputs: [rug_ui]
tags: [notifications, queue, host, phase4]
---

# Notifications (4C-01, 4C-02A, 4C-02B)

Optional host notification delivery for committed anomaly and fault states.
It is **off by default**. The application registers one shared
[HostNotificationEntry](Services/HostNotificationEntry.cs#class:HostNotificationEntry)
as `INotificationPublisher`; that entry starts `Disabled` and creates no queue,
consumer, sink or `HttpClient` until a trusted host explicitly enables one
HTTPS destination. Reading its snapshot has no side effects. Acceptance injects
a controlled Fake sink or an isolated loopback HTTPS receiver.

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
- The same synchronous boundary is handed to the sink as
  [INotificationAdmission](Abstractions/INotificationSink.cs#interface:INotificationAdmission).
  A sink that retries internally must call `TryAdmit()` before every application
  attempt. `CloseAsync` closes admission under the dispatcher gate, so
  `TryAdmit()` is atomic with the close: an attempt admitted before the close may
  still be sent, and no attempt starts after it — even while the cancellation
  callback is still pending. An attempt refused there ends as
  `ClosingCancelled`, not `Failed`.
- `NotificationQueueSnapshot` exposes `Enqueued`, `Delivered`, `Duplicate`,
  `QueueFull`, `Failed`, `Skipped`, `Disabled`, `Invalid`, `ClosingCancelled`,
  `ClosingRejected`, `ShutdownTimedOut` and the last skip/failure reason.
- `WorkCompletion` signals when the consumer and cancellation task really end,
  independently of the bounded close task. The host entry uses it to defer sink
  disposal until the actual work is finished.

The dispatcher itself is in-process only. It has no persistence, retry or
network path; the optional webhook adapter below is a separate sink.

## Composition and shutdown

[TaskScheduler](Services/TaskScheduler.cs#class:TaskScheduler) and
[RecoveryCoordinator](Services/RecoveryCoordinator.cs#class:RecoveryCoordinator)
accept an optional `INotificationPublisher`. The WinUI composition root
registers one `HostNotificationEntry` singleton and passes the same instance to
both objects, so a single enablement applies to every publisher path. The
scheduler closes it during ordered `DisposeAsync` after run cleanup. Closing
is idempotent.

## Webhook adapter (4C-02A)

[WebhookNotificationSink](Services/WebhookNotificationSink.cs#class:WebhookNotificationSink)
is an optional `INotificationSink` over one `HttpClient`. The dispatcher is
unchanged.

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
  status, incident ID and opaque delivery ID. The URL, request headers, request
  body and response body are never logged or copied into diagnostics.
- **Attempt and result logs.** One Information entry per application attempt
  (`Webhook attempt ... delivery=… attempt=… status=…`) and one final outcome
  entry share the same delivery ID, so a host that enables retries can follow
  every HTTP client submission from the ordinary production log. The attempt
  entry is written even if the submission times out, fails in transport or is
  cancelled. Its HTTP status is null if no response headers were received.
  Refused admission produces no attempt entry. The WinUI composition passes
  the sink its real `ILogger<WebhookNotificationSink>`; production logging admits
  Information by default.
- **Shutdown.** Delivery runs on the dispatcher consumer. Task Stop does not
  await the HTTP request; host close cancels the in-flight request through the
  dispatcher token, and queued notifications never start after close admission.
  The host that opts in owns the sink and disposes it after closing the
  dispatcher.

[4C-03B](../docs/phase4/4C-03B.md) exposes the enabled generation's fixed
`RetryEnabled` policy through the sanitized
[HostNotificationSnapshot](Models/HostNotificationModels.cs#class:HostNotificationSnapshot).
The policy is absent when no generation is enabled. Settings reads event
count, HTTP attempt count and final result from the same host snapshot.

`WebhookDeliverySnapshot` exposes attempt/success/rejection/transport/timeout/
host-cancel/invalid counters, the last outcome, HTTP status, incident ID,
elapsed milliseconds and the configured request timeout. It contains no
endpoint, headers or body.

## Bounded webhook retry (4C-03A)

A trusted host opts in with `new WebhookOptions(TimeSpan.FromSeconds(5), RetryEnabled: true)`.
The default remains one request.
Only explicit HTTP 429 or 503 responses are eligible for retransmission,
up to three application attempts within a single 15-second monotonic budget.
A valid Retry-After delta or HTTP date controls waiting. Past dates are due
immediately. Missing or invalid values use a 500 ms delay. A delay that
cannot leave time for a request finishes with `budget_exhausted`.

The original endpoint and serialized six-field body stay fixed. Attempts
run on the existing consumer, including the wait. Revocation and shutdown
cancel both waiting and requests, while task Stop remains independent.
Transport failures and request timeouts retain their original outcomes with
unknown remote receipt. An eligible final rejection records `retry_exhausted`.
The total budget can also expire during a request.

The snapshot counts events separately from application requests and exposes
the last event's opaque delivery ID and attempt count. Status diagnostics
share that ID. Receivers may observe the same notification more than once.

Every application attempt is admitted through the dispatcher's synchronous
admission boundary immediately before the POST and before the backoff wait.
Revocation and host close therefore stop the next attempt synchronously: a
backoff that ends after admission closed finishes as `host_cancelled` and makes
no further request, even while the asynchronous cancellation callback is still
held. Cancelling an attempt that is already in flight stays asynchronous and is
still covered by the existing shutdown budget.
See [4C-03A](../docs/phase4/4C-03A.md) for test coverage.

## Host enable, revoke and switch (4C-02B)

[HostNotificationEntry](Services/HostNotificationEntry.cs#class:HostNotificationEntry)
is the host-owned `INotificationPublisher` and `IAsyncDisposable`. It starts
`Disabled` and creates nothing until `Enable(Uri, WebhookOptions?)` is called by
a trusted host with one complete HTTPS destination and an explicit request
budget. Endpoint and budget validation is enforced even when an internal test
hook substitutes the sink; production reaches only the public HTTPS-only
constructor. A second `Enable`, or one while a revoke is still registered
(including a timed-out revoke whose old generation has not yet drained), is
refused; `Generation` increments only on a successful enable.

`HostNotificationState` is `Disabled` (never enabled), `Enabled`, `Revoking`,
`Revoked` or `Closed`. Only `Enabled` admits delivery. `Revoked` is distinct
from `Disabled`: publishes after a revoke are `Closing` and counted in
`ClosingPublishes`, while a never-enabled entry returns `Disabled` and counts
`DisabledPublishes`. `Closed` is terminal and rejects `Enable`.

`RevokeAsync` closes old admission synchronously inside the entry lock
(`NotificationDispatcher.CloseAsync` sets the synchronous `Closed` boundary and
completes the writer), then nulls the dispatcher and sink. The in-flight
request is cancelled and the queue drained under the existing shutdown budget.
The old queue and sink are never transferred to a new address; a fresh `Enable`
creates a new generation with its own dispatcher, sink and zeroed diagnostics.
An already-sent request may have been received by the peer, so its outcome is
recorded exactly as observed.

The revoke is one shared operation registered before cleanup starts; cleanup
never writes a completed task back over the field it clears, so a synchronously
completed revoke leaves no stale gate. It carries two signals:

- The budgeted signal bounds `RevokeAsync` and host `CloseAsync`. It completes
  at the earlier of the drained gate and a shutdown-budget task started with
  the revoke, aligned with the dispatcher's own close budget. The dispatcher
  close covers only delivery and cancellation; a sink's `DisposeAsync` is
  resource release and is never awaited on the budgeted path, so a held release
  cannot hold the revoke or host shutdown past the budget even when
  `ShutdownTimedOut` stays 0. The release is scheduled onto the thread pool on
  both the revoke and the direct-close path, because an async method runs on its
  caller's thread until its first incomplete await: a `DisposeAsync` that
  blocks before returning its `ValueTask` therefore never blocks the caller of
  `RevokeAsync`/`CloseAsync` or the budget decision. It still occupies one
  thread-pool thread until it returns, and the gate stays closed for that long.
- The drained signal completes only after `WorkCompletion` and sink disposal.
  `Enable` stays refused until the drain ends, so a timed-out old generation
  cannot be followed by another live generation and a held sink release keeps
  the gate closed. A repeated `RevokeAsync` waits for that full release.

Host close waits only for the budgeted signal, never an unbounded drain.
`DisposeWhenDrainedAsync` still waits for `WorkCompletion` before disposing a
sink closed directly by the host, so a timed-out close does not release
resources underneath running work.

`HostNotificationSnapshot` exposes only the state, generation, the existing
queue and webhook snapshots, and the two publish counters. No endpoint,
header, request body or response body appears in the snapshot or in host logs.
The application registers this entry but no sink: until a trusted host enables
a destination, notification delivery remains off.

`HostNotificationSnapshot.CanEnable` is the host's sanitized admission for a
new destination and mirrors exactly what `Enable` accepts under the entry
lock: a never-enabled or a fully drained revoked entry. `Draining` is true
while a revoke is still registered after its budget returned. A UI follows
these two flags instead of inferring from the state word, so "revoked, still
cleaning" stays distinct from a settled revoke.

[4C-02C](../docs/phase4/4C-02C.md) adds the Settings area that drives the
entry through the host-owned `WebhookNotifications` service, and
`HostNotificationHooks`: explicit opt-in hooks for an isolated acceptance
fixture that runs the real host composition. The hooks are wired only into an
acceptance build of the app (a compile-time constant); the production build
contains no code that can set them. The handler factory is consulted only for
loopback HTTPS destinations, so fixture trust never reaches any other
destination; the release hook is never awaited on a budgeted path.

Acceptance uses a test certificate and an isolated loopback `TcpListener`/
`SslStream` receiver. A valid certificate succeeds with the `incidentId`
matching the archived record; an untrusted certificate fails as
`transport_failed` with zero HTTP requests while the formal client keeps its
default TLS chain validation. Test-only trust is injected through an internal
handler factory and never reaches production composition.

Offline and real-HTTP acceptance: [4C-02A](../docs/phase4/4C-02A.md).
Host wiring and lifecycle: [4C-02B](../docs/phase4/4C-02B.md).

## Evidence

Offline acceptance and boundaries: [4C-01](../docs/phase4/4C-01.md).
