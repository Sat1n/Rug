---
id: rug_run_lifecycle
type: logic_node
inputs: [rug_ui_core, rug_ui]
outputs: [rug_ui_core, rug_ui]
tags: [lifecycle, pause, cancellation]
---

# Run lifecycle and confirmed pause — 3.5-06A

[TaskExecutionContext](Models/TaskExecutionContext.cs#class:TaskExecutionContext)
owns transitions, signals and actual-work counters. The scheduler is the single
Lua driver. [LifecycleSnapshot](Models/LifecycleSnapshot.cs#class:LifecycleSnapshot)
is immutable: complete `RunIdentity`, status, `PauseRequested`, `ResumeRequested`,
run-local revision starting at 1, `HasFailure`, and optional detached recovery snapshot. Accepted changes increment
revision; duplicates do not. Events may arrive late/out of order: match identity
and re-query the selected live run, or compare its revision. The scheduler retains
only live contexts, clears subscriptions at completion, and keeps no unbounded
terminal snapshot cache. A held context retains its final snapshot.

## Transitions

| Current state | Request / boundary | Result |
| --- | --- | --- |
| Starting | Initialization and on_init finish | Running |
| Starting / Running | Pause | Same status, `PauseRequested=true` |
| Pause pending | Lua segment and admitted input drain | Paused |
| Paused | Pause again | Accepted, no change |
| Paused | Valid Resume | Request accepted; driver returns to pre-pause Starting / Running |
| Pause pending / active without confirmed pause | Resume | Rejected, `InvalidLifecycleState` |
| Starting / Running / pause pending / Paused / Recovering / AwaitingHuman | Stop, grant/input epoch cancellation, execution fault | Stopping |
| Stopping | Real work and cleanup finish | Stopped; Faulted if execution or cleanup failed |
| Stopping / Stopped / Faulted | Pause / Resume | Rejected, cannot revive |
| Stopping | Stop again | Same completion/cleanup |
| Stopped / Faulted, absent from live collection | Stop again | Idempotent no-op |

Starting is visible before capture/runtime setup finishes. Startup failure uses
the same cleanup authority. Capture still precedes Lua execution. Loading/setup
is not a pause confirmation: requests await setup and a driver boundary. Stop
wins over late start, pause, resume and recovery callbacks. [06B recovery](Recovery.md)
adds Recovering/AwaitingHuman under this same authority; ordinary Pause/Resume reject there.

Gateway registers a host-only preparing executor with that identity, enabling
Pause/Stop during setup. Business operations are rejected before initialization;
Lua replaces that executor only for the same live host-owned context.

## Pause boundary

`ITaskScheduler.PauseTask(id)` returns **request accepted**, not “already Paused”.
Gateway Pause preserves its success/Boolean envelope and deduplication contract.
`GetLifecycle(id)` and `LifecycleChanged` provide confirmation. Resume is accepted
only for confirmed Paused (pending duplicates coalesce); it never executes Lua on
the caller thread. Current grants, the original window lifetime stamp and input
control are checked before accepting and again on the serial driver.
The driver first distinguishes Stop from an explicit Resume wake, independent
of token propagation. Stop skips resume validation and uses a narrow host-stop
cancellation signal; unrelated Lua/permission/resource/cleanup errors still fault.
An explicit resume check racing with Stop cannot reactivate the closed run.
Gateway Resume also requires the current declared permissions within the caller's live
authorization/capability ceiling, just as Start does. Gateway
also checks full plugin/instance/generation/binding identity.

Pause interrupts the driver's await, not the underlying sleep/vision operation.
Lua must leave its synchronous segment. That fragment may finish synchronous
state/log work before yielding, but cannot resume or submit the next business
action after the request. An unadmitted yielded action is deferred until explicit
Resume. If pause wins Gateway admission without effects, that unexecuted action
gets a fresh ID after Resume; the rejected ID remains deduplicated. Completed
physical actions are never retried/replayed.

Already admitted input, including dispatch/per-instance/arbiter queues, finishes
under existing permission/target/cancellation/control checks. Its permit spans
foreground confirmation, the full action and mandatory release, even if Gateway
returns timeout/cancellation early. New input is rejected during pending/confirmed
pause; after Paused, no queued input can still fire. Release failure retains
arbiter quarantine and leads to Faulted cleanup, not confirmed safe pause.

Timer/vision may finish while Paused. Results/frame cache are retained without Lua
progress and consumed once after Resume. InstanceState and startup PluginConfig
snapshot survive pause. A Lua fragment that never yields cannot confirm ordinary
pause; Stop still uses the watchdog. No timeout pretends Native work has ended.

## Step from a verified checkpoint

Trusted host controls use
[StepToNextCheckpoint](Services/TaskScheduler.cs#function:StepToNextCheckpoint)
and [ResumeCheckpoint](Services/TaskScheduler.cs#function:ResumeCheckpoint)
with the displayed run identity and `BreakId`. Both compete for the same
resume decision. The serial driver revalidates the normal resume conditions
and arms a fresh waiting break under the run lock before reopening business
admission. Lua consumes the previous checkpoint result on its original
coroutine. Only a new committed submission attributed to the new break can
pause it again, including a new submission for the same node.

The step timeout uses elapsed monotonic time from the driver decision. Expiry
and ordinary Pause mark the step as interrupted and use the existing pause
drain. The UI can report pausing before actual work finishes. The missed
step has no node or submission sequence. Stop, revoked authorization,
takeover, recovery and host closure retain their existing priority.
An active step rejects runtime update preparation with `UpdateUnavailable`
at the run reservation boundary. The step keeps its BreakId and remaining
timeout. After whole-plan admission, updates still supersede ordinary
checkpoint-pause waits under the 5C-01 lease and notification rules.
[5C-02 verification](../docs/phase5/5C-02.md)

## Stop and cleanup


The transition to Stopping atomically closes business admission under the run's
transition lock, before publishing lifecycle notifications. Cancellation and
notifications execute outside that lock; their propagation speed is never an
admission condition. Gateway checks Stopping/Stopped/Faulted at receipt and
dispatch (`Rejected/InvalidLifecycleState`, no uncertainty before execution).
Run work permits and deferred-business waits enforce the same closed state.
Input rechecks it after bridge/arbiter queues and between composite action steps;
already queued input cannot start after closure even while the token remains
uncancelled. A late Resume validation cannot reopen the run. Stop requests still
share cleanup, and KeyUp/MouseUp releases bypass business admission.

Lua classifies a Rejected/InvalidLifecycleState result for its closed host run
as normal Stop cancellation, for both immediate and awaited Gateway results.
Pause-deferred business waits use the same explicit cancellation tag. The serial
driver accepts that host-closed lifecycle as evidence even before token callbacks
propagate; a closed pause boundary cannot resume Lua. This does not suppress
arbitrary exceptions: genuine Lua errors, permission denials and unrelated service
cancellation remain faults. Mandatory release/cleanup errors remain in LastError
and lead to Faulted/quarantine even when they also cancel Lua. Gateway status,
deduplication and input OutcomeUncertain remain unchanged.
The direct `resolve_anomaly` work admission uses the same Stop cancellation
conversion, scoped only to EnterOperation. Agent permission checks and actual
archive failures remain faults; already-admitted anomaly work keeps its existing
drain/cancellation/terminal incident behavior.

Stop waits for actual service tasks (including
noncooperative capture/OCR/input and the existing anomaly logger), Lua exit and mandatory releases before `on_stop`,
capture stop, runtime/input/capture disposal and state/subscription cleanup. Every
cleanup stage is attempted independently. Prepared instances invoke `on_stop`
at most once, with a watchdog and no yield. Host logs/`LastError` preserve errors;
the terminal snapshot indicates failure. A caller/Gateway timeout cannot complete
Stop or free live handles. Late exceptions are observed; input cleanup failures
are recorded before drain signals, preventing an early terminal success.
Stop's own run cancellation does not mask a caller deadline: Gateway returns
TimedOut while the shared cleanup continues in Stopping.

Lua Stop/Faulted does not unregister a scheduler-owned run. Its identity,
installation, generation and binding stay in the host Gateway until the scheduler
completes cleanup, including disposal and terminal notifications. Business remains
closed. Valid Stop requests with different IDs await the captured host completion;
the live picker removing an instance cannot shortcut that wait. Same-ID replays
share the original request task/result, including a timeout, without replacing its
deadline. Identity and live permission policy still precede deduplication.
Completion unregisters the run and removes its completed entries; requests after
unregistration are rejected, not an unbounded terminal replay cache. Standalone
Lua runtimes continue to unregister themselves on Stop/Faulted.

The original input epoch/grant cancellation still permits clean Lua Stopped.
Unexpected Stopped without host cancellation still faults. Human candidate input
uses takeover: stop input runs, preserve timer/vision, and require explicit Return
control/new startup. Paused input remains an input session and is stopped by
takeover/revocation. A physical Pause click does not suppress detection.

Hot reload remains stop-old/start-new; it preserves no pause position/checkpoint.
The new identity's snapshot governs UI refresh. Explicit `resolve_anomaly` now uses
[06B verified recovery](Recovery.md), not ordinary pause. Uncaught Lua errors still
fault. Hot reload stops recovery and creates a new identity; no checkpoint is added.

## Verification

From the repository root:

```powershell
dotnet build tests/Rug.UI.Core.Script.Tests/Rug.UI.Core.Script.Tests.csproj -c Debug -p:Platform=x64 --no-restore -warnaserror
dotnet run --project tests/Rug.UI.Core.Script.Tests/Rug.UI.Core.Script.Tests.csproj -c Debug -p:Platform=x64 --no-build -- --lifecycle-tests
dotnet run --project tests/Rug.UI.Core.Script.Tests/Rug.UI.Core.Script.Tests.csproj -c Debug -p:Platform=x64 --no-build
dotnet build Rug.UI/Rug.UI.csproj -c Debug -p:Platform=x64 --no-restore -warnaserror
dotnet build Rug.UI.Tests/Rug.UI.Tests.csproj -c Debug -p:Platform=x64 --no-restore -warnaserror
dotnet run --project Rug.UI.Tests/Rug.UI.Tests.csproj -c Debug -p:Platform=x64 --no-build -- --lifecycle-ui --instance-ui --takeover-ui --e2e
```

Actual Lua plus controlled barriers cover init/tick, sleep/capture/OCR, KeyUp and
native work, admitted queues, timeout/Pause/concurrent Stop, dual runs, startup
stop, invalid target, grants/takeover, late results, repeats and cleanup failures.
Stopping-notification barriers deliberately retain an uncancelled token while
asserting new UI/Lua/Agent/MCP requests, bridge/arbiter queues and Gateway dispatch
queues cannot execute. Independent-thread cancellation callbacks verify locks are
not held; late Resume and all terminal states reject without physical side effects.
Repeated Stop barriers cover noncooperative input, final capture disposal, removal
from the picker before host completion and first-request timeout/replay. They
assert one on_stop/cleanup, retained validation and zero leftover run/entry/lease
records after completion; these tests do not emit native input.
Real Lua classification barriers close admission with an uncancelled token before
immediate rejection, held movement completion and paused deferral. They assert
normal Stopped/no next input, while real Lua/permission/unrelated cancellation
errors and failed KeyUp retain their fault semantics.
The isolated WinUI timer regression explicitly grants permission and verifies
labels, button enablement, independent selection, explicit Resume, a paused timer
retained across manual takeover, refreshed new runs after UI reload and cleanup.

Automated verification on 2026-10-11: full script/Gateway/grant/input/intervention
regressions, Schema/state/hot reload and all four WinUI automation scenarios PASS.
Debug/x64 Core, script/UI tests and WinUI builds have zero warnings/errors.
Final demo reload was 589 ms; UI reload 549 ms, JSON recovery 458 ms and Lua
recovery 558 ms. Desktop UI tests require the interactive desktop; sandbox-only
app startup failures are not product passes. Frozen native experiments were not
rebuilt or repeated.

**NOT RUN by the agent:** fresh real-human 06A acceptance and an actual hardware
uncancellable-input pending-label run. Fakes/UI automation do not replace these.
Use the [isolated manual fixture](InputIntervention.md): pause timer/vision through
the footer, confirm “已暂停”, switch instances and back, explicitly Resume then
Stop. With input_probe active, physical clicking/moving on Pause must trigger
takeover and stop input; Return must not revive it. For Paused input testing,
submit Pause with a trusted automated host request before human front/background
interaction (a physical click already takes over). For verified long native input,
expect “正在暂停” until releases end, or “正在停止” until actual work drains.
Record these separately from the [05B-02 user-confirmed acceptance](InputIntervention.md).
The independent Hook gap/frozen native artifacts are unchanged.

## EXIT-01 host shutdown boundary

The scheduler now gives every context a shared host admission gate. Dispose closes
it under the scheduler lifecycle gate before any cancellation callbacks. New and
queued business operations and Lua segments cannot proceed merely because linked
cancellation has not propagated. Pause/Resume and recovery/checkpoint commit checks
also respect host closure. Required releases and actual work drain normally.
Repeated DisposeAsync shares one real cleanup completion; action failures remain
visible while other cleanup actions are attempted. No lifecycle lock executes
external cleanup, Native work or callbacks. See the [UI ownership and evidence](../Rug.UI/Shutdown.md).
