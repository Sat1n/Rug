---
id: rug_ui_core
type: logic_node
inputs: [rug_core]
outputs: [rug_agent, rug_ui, rug_mcp, rug_cli]
tags: [host, logic, interop, vision, lua, plugins]
---

# Rug.UI.Core Index (L2)

5C-01 adds a host-only one-shot **pause at next verified checkpoint** state machine
([TaskExecutionContext.CheckpointBreak.cs](Models/TaskExecutionContext.CheckpointBreak.cs#class:TaskExecutionContext),
[CheckpointModels.cs](Models/CheckpointModels.cs#enum:CheckpointBreakStage),
[LifecycleSnapshot.cs](Models/LifecycleSnapshot.cs#record:LifecycleSnapshot),
[ITaskScheduler.cs](Abstractions/ITaskScheduler.cs#interface:ITaskScheduler),
[TaskScheduler.cs](Services/TaskScheduler.cs#class:TaskScheduler),
[RuntimeUpdateCoordinator.cs](Services/RuntimeUpdateCoordinator.cs#class:RuntimeUpdateCoordinator),
[RuntimeUpdateControl.cs](Services/RuntimeUpdateControl.cs#class:TaskScheduler)):
`SupportsCheckpointPause`, `ArmPauseAtNextCheckpoint`, and `CancelPauseAtNextCheckpoint` bind full
`RunIdentity`, stamp `BreakId` onto post-arm `CheckpointUpdateAttempt`s so historical, pre-arm
in-flight, and validation-rejected submissions never hit, transition `WaitingCheckpoint` →
`Pausing` → `PausedAtNode` on `CheckpointPublished` + `WaitIfPausedAsync` drain before Lua
consumes the checkpoint result, resume the original coroutine via existing `ResumeTask` with locals
and config snapshot intact, and preserve Stop/revocation/takeover/ordinary-Pause/Runtime-Update
control precedence (with `RuntimeUpdateCoordinator.Prepare` / `ControlRuntimeUpdateAsync` clearing
unhit waiting breaks only after whole-plan admission, deferring early-end `Failed` notifications via
`End(..., notify: false)`, and notifying lifecycle/update subscribers only after releasing both
coordinator locks and the per-plugin startup/reload lease so rolled-back or early-ended
multi-instance update preparations retain surviving waits and observers never block same-plugin
leases). Isolated trusted fixture: `CheckpointSamples.BreakNode` (`plugins/checkpoint_break_probe`).

[5C-02](../docs/phase5/5C-02.md) adds BreakId-bound checkpoint step and Resume.
The same serial driver arms the new wait before reopening admission. A missed
step requests a normal drained pause. See the [lifecycle contract](Lifecycle.md#step-from-a-verified-checkpoint).

5B-02 extracts 5A-03's single-read bounded PNG validator (`16 MiB` file cap, `8,192` max edge,
`16,777,216` decoded pixels, CRC-32/chunk/zlib/scanline-filter checks) into
[PngSnapshotValidator](Services/PngSnapshotValidator.cs#class:PngSnapshotValidator) (shared by
`Rug.Cli`'s `VisionMatcher` and DevTools) and adds `MatchFrameWithTemplateBytesAsync` to
[ITemplateMatchService](Contracts/Services/ITemplateMatchService.cs#interface:ITemplateMatchService) /
[TemplateMatchService](Services/TemplateMatchService.cs#class:TemplateMatchService) so DevTools
matches frozen in-memory BGRA8 pixels directly against pre-validated template PNG bytes with
single-offset full-frame physical coordinates and guaranteed temp-dir cleanup.

5B-01 extracts pure-managed BGRA8 frame cloning, physical-pixel ROI cropping, lossless
8-bit RGBA PNG encoding, and atomic `.tmp` + `File.Move` writing into
[FramePngEncoder](Services/FramePngEncoder.cs#class:FramePngEncoder), shared by
[AnomalyLogger](Services/AnomalyLogger.cs#class:AnomalyLogger) and DevTools freeze-frame export.

5A-01 adds non-breaking `Exception.Data` diagnostic tags (`DiagnosticStageKey`,
`DiagnosticFileKey`, `DiagnosticCodeKey`, `DiagnosticSourceTextKey`), strict
UTF-8 BOM stripping without falling back to non-throwing decoders, and
deterministic Lua compile ordering to
[PluginUpdatePipeline](Services/PluginUpdatePipeline.cs#class:PluginUpdatePipeline),
plus an optional `innerException` on [SchemaValidationException](Schema/UISchemaNode.cs#class:SchemaValidationException)
so [Rug.Cli](../Rug.Cli/README.md) reports exact plugin-relative paths and
snapshot-only JSON/Lua line/column locations while keeping host exception types
unchanged.

4B-01 adds detached [inspection contracts](Models/InspectionQueries.cs#class:InspectionAccess)
and an adapter over the host's existing
[scheduler and catalog](Services/SchedulerInspectionSource.cs#class:SchedulerInspectionSource).
[Rug.Mcp](../Rug.Mcp/README.md) consumes this projection in an explicitly scoped
connection. The projection exposes lifecycle and bounded recovery enums without
input or control capabilities.

4C-01 adds optional [anomaly notification events](Notifications.md): immutable
AwaitingHuman/Faulted summaries, a bounded in-process queue with one consumer,
incident+channel dedupe and explicit skip/full/failure/closing counters. Tests
inject a controlled Fake sink.
4C-02A adds an optional fixed-target `WebhookNotificationSink` over the same
contract. 4C-02B registers one shared `HostNotificationEntry` as the
`INotificationPublisher` in the WinUI composition root; it starts disabled and
creates no sink until a trusted host enables one HTTPS destination. Revoke
closes admission synchronously and reuses the existing shutdown budget.
[4C-02C](../docs/phase4/4C-02C.md) lets the WinUI Settings page drive that
entry; the snapshot reports the host admission (`CanEnable`) and whether a
revoke is still releasing (`Draining`).
[4C-03B](../docs/phase4/4C-03B.md) adds the active retry policy and presents
delivery events and HTTP attempts separately.

The [4B-02B](../docs/phase4/4B-02B.md) WinUI source reads
`GetPublishedPluginSnapshotsAsync`. This accessor supplies only the
effective catalog and never initializes it from disk. WinUI closes business
admission before draining MCP and disposes the scheduler after that drain.

4A-01 adds detached [VLM contracts](Vlm.md), implemented by
[Rug.Agent](../Rug.Agent/README.md). Core has no Agent reference; the new API is
host-only, not a Lua API, recovery executor or input capability.

4A-02 adds host-only bounded discovery/runtime facts and an explicit live harness;
see [VLM contract extension](Vlm.md) and [real evidence](../docs/phase4/4A-02.md).
Ordinary feature gates and recovery/input state contracts remain unchanged.

4A-03 adds opt-in host private recovery evidence and detached executor contracts;
[integration and evidence](../docs/phase4/4A-03.md) reuse independent validation
and the existing final commit. Defaults stay disabled and 5s/5s; explicit VLM
composition uses 20s/5s, with no new Lua API or input tool.
Shared shapes: [evidence and budget](Models/RecoveryDiagnostics.cs#class:RecoveryAttemptBudget),
[executor interface](Abstractions/IRecoveryCoordinator.cs#class:IRecoveryEvidenceExecutor),
[host coordinator](Services/RecoveryCoordinator.cs#class:RecoveryCoordinator).

4A-04 [original image budgets](../docs/phase4/4A-04.md) use shared
[immutable policy/facts/catalog](Models/VlmImagePolicy.cs#class:VlmImagePolicy).
Private recovery PNG encoding is lossless at captured dimensions with bounded
[encoding output](Services/PngBudgetStream.cs#class:PngBudgetStream); no1024 gate,
client scaling or action-policy change.

4A-05 [joint recovery sample](../docs/phase4/4A-05.md) uses the internal
`CaptureGeometryDiagnosticWindow` for an opt-in, isolated, large WGC target.
It adds host-controlled red/green scene transitions and visible receipt counters.

4A-06A [semantic target preview](../docs/phase4/4A-06A.md) adds a trusted
[registry](Services/SemanticTargetRegistry.cs#class:SemanticTargetRegistry) and
[same-frame composition](Services/SemanticTargetPreviewComposition.cs#class:SemanticTargetPreviewComposition).
Preview publication remains separate from recovery verification and input admission.

4A-06B [controlled semantic recovery](../docs/phase4/4A-06B.md) adds an opt-in
[one-shot action transaction](Services/SemanticRecoveryAction.cs#class:SemanticTargetPreviewComposition).
Fresh template localization, recovery input admission and an independent
post-click validator precede resuming the original Lua coroutine.

4A-06C [live semantic matrix](../docs/phase4/4A-06C.md) uses an opt-in
isolated diagnostic receiver and records real selection, relocation time,
input receipts and post-click validation evidence separately.

Current stage scope and evidence: [Phase 3.5 acceptance matrix](../docs/phase3.5/ACCEPTANCE.md).
Historical diagnostic restrictions are dated; use the matrix to distinguish later
production integration, user acceptance and still-open limitations.

EXIT-01: host-wide business admission closes before cancellation propagation; repeated
disposal shares actual cleanup completion. See [lifecycle boundary](Lifecycle.md) and
[UI shutdown ownership/evidence](../Rug.UI/Shutdown.md).


Managed host logic between the native core and the UI. It is the **single managed
P/Invoke boundary** to `Rug.Core.dll` and exposes safe, async vision services
(OCR, template matching, WGC capture) plus model discovery, humanized input
synthesis and OS window inspection; it also hosts task scheduling, plugin
loading and the sandboxed Lua runtime. It contains no XAML.

> **Status:** native vision/input/capture interop, Lua/plugins/scheduler,
> black-box logs, scoped state/commands, schema/hot reload and Gateway are implemented.
> Process-local explicit grants and shared input arbitration support host manual takeover.
> Task 3.5-05B-02 connects production candidate-input monitoring to safe takeover;
> 05B-02 human UI acceptance is user-confirmed; the independent Hook gap remains incomplete.
> 06B-01 retains Lua through verified recovery; the human main loop is user-confirmed.

## Internal Topology

| Path | Responsibility |
|---|---|
| `Native/Rug.Core.Native.cs` | **Only** Rug.Core P/Invoke surface — `LibraryImport`(UTF-8) + blittable struct maps (frame/OCR/match/input/capture) |
| `Native/WindowNative.cs` | user32 windowing interop for the crosshair picker (`WindowFromPoint`/`GetDpiForWindow`/`MonitorFromWindow`/`GetMonitorInfoW`/`ScreenToClient`/…); OS inspection, not Rug.Core capability |
| `Native/OcrEngineHandle.cs` · `SafeOcrResult.cs` · `SafeModelList.cs` · `InputControllerHandle.cs` · `CapturerHandle.cs` | `SafeHandle` wrappers releasing native engine/result/list/input/capturer deterministically |
| `Native/RugNativeException.cs` | Non-zero native status → exception |
| `Helpers/DpiHelper.cs` | Per-Monitor DPI `PhysicalToLogical` / `LogicalToPhysical` point conversion (96-DPI baseline) |
| `Models/Vision.cs` · `Models/VisionResultModels.cs` | Native-facing OCR/match records and Lua-facing best image hit / aggregated OCR result |
| `Models/Input.cs` | Managed records: native `InputMode`, delivery `InputDeliveryMode` (`Win32SendInput`/`Win32PostMessage`), `MouseButton`(L/R/M/X1/X2), `TrajectoryType`, `HumanizeConfig`, `TrajectorySample` |
| `Models/Capture.cs` · `Models/WindowInfo.cs` · `Models/Geometry.cs` | `CapturedFrame` (managed BGRA8 copy) · `WindowInfo` (HWND/title/process/window+client size/DPI/**monitor name+bounds**) · `PointInt` |
| `Contracts/Services/` | `IOcrService`, `ITemplateMatchService`, `IInputService`, `ICaptureService`, `IWindowSpyService`, `IFileService` |
| `Services/OcrService.cs` | Async OCR (Task.Run / MTA) from a file **or** an in-memory `CapturedFrame`; engine = WinRT or Paddle by discovered id; frees native memory |
| `Services/PngSnapshotValidator.cs` | Single-read bounded PNG byte snapshot validator (5A-03 limits, IHDR/CRC-32/zlib/scanline-filter checks) shared by `Rug.Cli` and DevTools |
| `Services/TemplateMatchService.cs` | Async template match over `Rug_MatchTemplate`, accepting a file, pinned managed BGRA frame, file+physical-pixel ROI (`MatchImageFileAsync`), immutable pre-validated PNG byte snapshots (`MatchPngBytesAsync`), or frozen in-memory BGRA frame + validated template PNG bytes (`MatchFrameWithTemplateBytesAsync`) with single-offset original coordinates and 64-result cap flag |
| `Services/VisualEngineBridge.cs` · `Services/ObservationFramePool.cs` · `Models/Observation.cs` · `Models/CaptureFacts.cs` | Shared bounded host frame leases, immutable run/frame provenance, opaque current-cache references, safe template paths and ROI transforms; [08A observation/facts contract](Observations.md) |
| `Services/ObservedClickServices.cs` · `Models/ObservedClick.cs` · `Native/ObservedInputEnvironment.cs` · `Native/ObservedInputCoordinates.cs` | Observation-bound click with shared post-geometry cancellation/deadline, live admission and QPC guard before activation/move/down; bounded private candidate selection/ROI comparison and typed time-rejection trace facts, PMv2 input and one-shot source qualification; [08A-02B contract](ObservedClicks.md) |
| `Models/ExecutionTrace.cs` · `Services/ExecutionTraceRecorder.cs` · `Services/TraceFileStore.cs` | Host-issued run/control trace identities, detached Gateway/lifecycle/observation summaries, bounded nonblocking producer and local checked append/query; [08B-01 contract](ExecutionTraces.md) |
| `Models/TraceReview.cs` · `Services/TraceReviewService.cs` · `Services/IncidentStore.cs` | Host-root bounded background review, latest-only dispatch, versioned incident reads and boundary links; [08B-02 contract](TraceReview.md) |
| `Services/InputService.cs` | Async humanized input (Task.Run / MTA): mouse move/click/drag, key press, `SendText`, dry-run `PlanTrajectoryAsync`; `SetTargetAsync(hwnd, background)` binds the window + delivery mode. Mouse coords are **client-space**, confined to the window by native |
| `Abstractions/ICoordinateMapper.cs` · `Services/CoordinateMapper.cs` | Validate a physical client point against the target HWND and project it through Win32 `ClientToScreen` for diagnostics and tests |
| `Services/InputBridge.cs` · `Native/ForegroundWindowActivation.cs` | Permission-gated dispatch, cancellable foreground confirmation and full-action shared leases; [contract](InputArbitration.md) |
| `Abstractions/IInputArbiter.cs` · `Models/InputOwnership.cs` · `Services/InputArbiter.cs` · `Services/InputWindowValidator.cs` · `Services/InputExecutionBoundary.cs` | Host owners, window lifetimes, bounded conflict-FIFO input queue, manual takeover and Gateway focus/input-progress outcome boundary; [contract](InputArbitration.md) |
| `Abstractions/IInputEventSource.cs` · `Models/InputEvents.cs` · `Services/RawInputEventSource.cs` · `Native/WindowsRawInputReceiver.cs` | Explicit host-owned Raw Input receiver, bounded detached events and diagnostics; [contract and acceptance](RawInputEvents.md) |
| `Abstractions/IInputInterventionCoordinator.cs` · `Services/InputInterventionCoordinator.cs` | Host input sessions, readiness guards and global candidate takeover; [contract](InputIntervention.md) |
| `Services/CaptureService.cs` | Async WGC: 64 MiB managed-copy ingress limit, validated BGRA layout, SafeHandle retained through actual native work; additive final-frame time/geometry facts and opt-in exact-window path; ambiguous no-frame status polls, never validates |
| `Services/WindowSpyService.cs` | Resolve the window under the cursor or enumerate visible top-level windows → `WindowInfo` (incl. monitor via `MonitorFromWindow`); inspect a given HWND, check foreground state, query client size and pick client points. All physical pixels (PMv2-aware host) |
| `Abstractions/IScriptRuntime.cs` · `Models/ScriptExecutionResult.cs` | Script lifecycle/state contract |
| `Models/PluginManifest.cs` · `Models/PluginConfigSchema.cs` · `Models/Permission.cs` | Plugin identity/entry/permission declarations, UI control schema and typed defaults, exact permission names |
| `Services/LuaRuntime.cs` | NLua coroutine bridge: `StepAsync` yields a `rug.*` operation, starts its .NET task, and `ResumeAsync` awaits that task before resuming Lua; all Lua-state access is serialized |
| `Abstractions/IPluginManager.cs` · `Services/PluginManager.cs` | Scan immediate plugin directories, validate manifest/entry/config, cache valid plugins and UI schema; skip malformed plugins with a warning |
| `Abstractions/IPluginAuthorization.cs` · `Services/PluginAuthorization.cs` · `Models/AuthorizationModels.cs` | Process-local installation-bound explicit grants, immutable snapshots/revisions, revocable admission leases; [contract](Authorization.md) |
| `Security/PermissionInterceptor.cs` · `Exceptions/PermissionDeniedException.cs` | Exact-match permission checks before sensitive API tasks start; denied calls log an audit warning and fault the script |
| `Abstractions/ITaskScheduler.cs` · `Models/TaskExecutionContext.cs` · `Models/RunIdentity.cs` · `Services/TaskScheduler.cs` | Concurrent plugin/window runs, independent run generation and target-binding identity, per-instance service ownership and lifecycle dispatch |
| `Models/StateScope.cs` · `Models/StateChangedEventArgs.cs` · `Services/StateStore.cs` | Structural AppState/PluginConfig/InstanceState partitions, bounded JSON values, scoped revisions and detached events |
| `Abstractions/ICommandBus.cs` · `Services/CommandBus.cs` | Scoped state subscriptions with stale UI callback rejection and async named-command routing |
| `Abstractions/IAnomalyLogger.cs` · `Models/AnomalyLogModel.cs` · `Services/AnomalyLogger.cs` | Per-instance PNG/JSON archive, v1 incident identity and bounded pre-capture trace link |
| `Models/Notifications.cs` · `Abstractions/INotificationSink.cs` · `Abstractions/INotificationPublisher.cs` · `Services/NotificationDispatcher.cs` | Optional immutable AwaitingHuman/Faulted summaries, bounded in-process queue, incident+channel dedupe, close/failure diagnostics and a synchronous close-admission boundary (`INotificationAdmission`) shared with sinks so a delivery cannot start after close; [contract](Notifications.md) |
| `Models/WebhookModels.cs` · `Services/WebhookNotificationSink.cs` | Optional fixed-target HTTPS webhook sink with six-field JSON, no redirects, per-request timeout, an admission check before every application attempt, per-attempt delivery logs correlated by one delivery ID and sanitized outcome diagnostics; [contract](Notifications.md#webhook-adapter-4c-02a) |
| `Models/HostNotificationModels.cs` · `Services/HostNotificationEntry.cs` | Host-owned publisher shared by the scheduler and recovery coordinator; disabled by default, one explicit HTTPS destination, synchronous revoke, shutdown-budget reuse, a drain gate that refuses a new enable until a timed-out old generation releases its resources, a budgeted completion that a held or synchronously blocking sink `DisposeAsync` cannot delay, the sanitized enable admission (`CanEnable`, `Draining`) and opt-in fixture hooks limited to loopback HTTPS destinations and wired only into the acceptance build; [contract](Notifications.md#host-enable-revoke-and-switch-4c-02b) |
| `Services/FileService.cs` · `Helpers/Json.cs` | File IO / JSON helpers |

08C-01 provides a [persistent controlled visual sample](../samples/controlled-visual/README.md):
real WGC/template matching, one observed PostMessage click, new-frame business
confirmation and read-only trace review. Exact-window capture is explicitly opt-in
in its isolated host; ordinary capture/input policies are unchanged.

08C-02 adds the [controlled recovery sample](../samples/controlled-visual/RECOVERY.md):
verified BEFORE, planned handoff, fresh WGC verification and original-coroutine
AFTER-only continuation, with incident/trace evidence and deterministic Stop barriers.
It composes existing recovery contracts without adding a recovery or input policy.

## Task lifecycle and watchdog (Task 2.1.3)

* `TaskScheduler.StartTaskAsync(pluginId, hwnd)` gets a scanned plugin, creates
  independent capture/input/runtime instances through factories, registers
  Starting before capture/runtime setup and returns its ID after setup.
  Capture precedes Lua `rug.capture()`. A background runner executes
  `on_init()` once, followed by `on_tick()` at a configurable interval. The script
  body defines hooks on its first run. Missing hooks are no-ops.
* `PauseTask` accepts a request; `LifecycleSnapshot` / `LifecycleChanged` confirm
  Paused only after Lua and admitted input/releases drain. Resume is submitted to
  the serial driver with fresh grant/target/control checks. Stop shares one cleanup,
  waits for actual native work, invokes bounded non-yielding `on_stop` once and
  disposes every resource before Stopped/Faulted. Failed observers cannot fail runs.
  Stopping closes business admission atomically before notifying observers;
  Gateway dispatch and input queue rechecks reject without depending on token
  propagation. The host retains Stop identity/dedup until cleanup ends; required
  releases and shared Stop cleanup remain available. Lua classifies host Stop
  admission refusals as cancellation; genuine errors still fault.
  See [06A transitions, cancellation and verification](Lifecycle.md).
* The host captures `debug.sethook` before removing Lua's `debug` and `coroutine`
  globals. Each host-created coroutine gets a count hook that checks cancellation
  every 10,000 Lua instructions. The hook and coroutine handles live in private
  Lua closures held by C#, so script globals cannot replace the cancellation
  callback or create an unhooked coroutine. A tight loop is interrupted once
  `Stop()` cancels its token; the stop hook has its own deadline. The capture and
  input factories must provide distinct service instances for each task.

## Anomaly notifications (4C-01)

* `RecoveryCoordinator` publishes only after the archive returns a record and
  `UpdateRecovery` commits `AwaitingHuman`. The host incident ID is required;
  missing record/ID calls `Skip` with `MissingArchivedRecord`/`MissingIncidentId`.
  Stop, cancellation or revocation that wins before the commit produces no event.
* `TaskScheduler` publishes an independent `Faulted` event only when the run
  commits `Faulted` with no committed incident archive. `RecoveryIncidentArchived`
  is set only after both files are written; an ID allocated before a failed
  write does not suppress the fallback.
* `NotificationDispatcher` is optional and off by default. One bounded queue
  (64), one consumer, 5-minute/1,024-key dedupe, drop-on-full, one attempt per
  event. Publish never awaits the sink. A delivery is admitted only while the
  synchronous `Closed` boundary is open, not on the asynchronous cancellation
  signal. The scheduler closes the publisher during `DisposeAsync`; close arms
  its budget before cancelling off-thread, waits for both the consumer and the
  cancellation task, and releases the token source only after both end. A
  blocking callback or non-cooperative sink is bounded by `ShutdownTimedOut`.
* Full payload, limits, counters and composition: [Notifications](Notifications.md).

## Webhook adapter (4C-02A)

* `WebhookNotificationSink` is an optional `INotificationSink` over one
  `HttpClient`. The endpoint is fixed at construction; the public constructor is
  HTTPS-only, loopback HTTP exists only behind an internal test constructor,
  embedded credentials are rejected and redirects are never followed.
* One POST carries exactly `version`, `type`, `incidentId`, `reasonCode`,
  `summary` and `occurredAt`. `summary` is allowlisted to the fixed host value
  for the event type; arbitrary text is invalid and sends nothing. Only 2xx
  succeeds; HTTP rejection, transport failure, the per-request timeout and host
  cancellation are distinct snapshot outcomes. Logs contain only the result
  code, HTTP status and incident ID.
* Delivery remains opt-in host composition; Task Stop never awaits the request,
  and host close cancels it in flight. The application registers one shared
  `HostNotificationEntry`, disabled by default; see [4C-02B](../docs/phase4/4C-02B.md)
  for enable, revoke and switch behavior.

## Anomaly black box and recovery (3.5-06B-01)

* Live `agent` grants admit bounded `rug.agent.resolve_anomaly(reason, contextString)`.
  [Recovery contract](Recovery.md) defines the injected coordinator/executor/validator,
  Recovering/AwaitingHuman states, preserved coroutine and Stop precedence.
* Production waits for human verification. Trusted installation/scenario validation
  returns Lua `{status="resolved",recoveryId,reason,error}`. Commit checks identity,
  cancellation and deadlines under the Stop transition lock. No Resume bypass.
* `AnomalyLogger` saves local PNG/JSON with run/recovery identity and verification.
  [08B-02](TraceReview.md) versions new incidents and snapshots trace association before capture; recovery updates preserve the link.
  Bounded context excludes VM stacks; permission/IO/Lua/cleanup errors still fault.
* Planned input handoff drains releases, retires the input epoch/session and
  preserves only that registered recovery. Other input runs stop; timer/vision
  survive. Return control never continues Lua. Explicit Gateway VerifyRecovery
  rechecks grants/target/detector, acquires a new session and bounds fresh-frame observation.
  No provider or recovery input tools are added.
* [Checkpoints](Checkpoints.md): bounded Lua saves, exact code/config identity and
  detached reads. [Startup](CheckpointStartup.md) validates fresh scenes before
  a new on_restore run; config.json existence/content and effective configuration
  are pinned through the final startup check. Ordinary Start is unchanged.

## Native input bridge and coordinates (Task 2.2)

* Task 3.5-05A adds [shared input arbitration](InputArbitration.md). Lua and
  Gateway input compete with host DevTools on actual window/global resources.
  Host takeover stops only input-declaring runs and waits for releases; grants
  are unchanged and returning control never revives an old run.

* `rug.click(x, y, button?, mode?)` and `rug.press_key(vk, duration_ms?)` require
  `input`. Buttons accept `left`, `right`, `middle`, `x1`, `x2` or their native
  integer values; modes accept `Win32SendInput`/`sendinput`/`foreground` and
  `Win32PostMessage`/`postmessage`/`background`, case-insensitively. A missing mode
  uses the plugin default. A positive key duration uses an asynchronous delay
  between KeyDown and KeyUp; cancellation still releases the key. Zero duration
  uses the native humanized press duration.
* `manifest.json` may declare `inputDelivery` as `Win32SendInput` or
  `Win32PostMessage`. If absent, the host-only `BackgroundInput` flag chooses the
  default (background by default). The bridge binds the task's HWND before any
  input, validates click points within the current client rect, and rejects a
  foreground click/key if that HWND cannot be brought to the foreground.
* The WinUI app manifest declares PerMonitorV2 awareness. Script and native input
  coordinates are **physical client pixels**. `CoordinateMapper.ClientToScreen`
  uses Win32 for the physical screen projection without applying a second DPI
  scale. The bound native controller still receives the original client point:
  its PostMessage path needs client coordinates, and its SendInput path performs
  ClientToScreen plus virtual-desktop normalization itself. Passing the managed
  screen projection to the native controller would offset the click twice.

## Visual engine bridge (Task 2.3)

* Phase 1 exposes `ICaptureService`, `IOcrService`, and `ITemplateMatchService`
  separately; there is no `IRecognizeService`. `VisualEngineBridge` composes those
  contracts. `rug.capture()` requires `vision.capture` and replaces the one cached
  managed BGRA8 frame. `rug.find_image(path, threshold?, region?)` requires
  `vision.match`, searches that frame with OpenCV, and returns the strongest hit's
  top-left `{x,y,similarity}` or `nil`. Both threshold and returned score are in
  `[0,1]`. A missing cached frame is an error.
* `rug.ocr(region?, language?, engine?)` requires `vision.ocr` and returns a Lua array of
  `{text,score,x,y,width,height}` blocks plus `.text` (joined lines) and `.blocks`.
  A region is `{x,y,width,height}` in physical client pixels. Match and OCR crop
  the frame in managed memory, then add the region origin to returned boxes so
  every Lua coordinate remains relative to the bound window. The older
  `rug.ocr('winrt')` / `rug.ocr('paddle')` engine selector remains supported.
  A WinRT language argument is a BCP-47 tag passed to the native engine; native
  falls back to user profile languages if the requested language is unavailable.
  For a region-scoped Paddle fallback, use
  `rug.ocr(region, nil, 'paddle:ppocr_v6_medium')`; the suffix selects the installed
  model ID. This lets a plugin combine complementary WinRT and Paddle detections
  when Minecraft's pixel font causes one engine to miss a character.
* `rug.wait_image(path, timeout_ms?, threshold?, interval_ms?)` is a Lua coroutine
  helper that repeatedly captures, matches, and yields through `rug.sleep` until
  the image appears or the monotonic-clock deadline passes. It needs
  `vision.capture`, `vision.match`, and `timer`; defaults are 5 s timeout, 0.8
  threshold, and 100 ms interval. The scheduler thread is released at every
  capture, match, and sleep operation.
* Relative template paths resolve inside the scanned plugin directory. An
  absolute or escaping path additionally requires `filesystem`; linked asset
  paths are rejected. Missing files throw `FileNotFoundException`; native decode
  errors become `InvalidDataException`. Template matching pins the managed
  frame only for the native call, with no ownership transfer or temporary image
  file. OCR follows the same ownership rule. Replacing/disposing the bridge
  releases the previous frame for garbage collection. The native synthetic-BMP
  test verifies the pinned-frame path across 1,000 OpenCV calls.

## Plugin declarations (Task 2.1.2)

* Each immediate child of the plugins root may contain `manifest.json` and the
  entry script. Required manifest properties are `id`, `name`, `version`,
  `targetProcess`, and `permissions` (an array of exact names); `entry` defaults
  to `main.lua`. `PluginManager.ScanPlugins` validates the entry stays inside its
  plugin directory, rejects links and duplicate IDs, and skips malformed JSON or
  invalid UI metadata. `GetPluginConfig(id)` returns the scanned config or throws
  for unknown/invalid IDs. A missing `config.json` means an empty UI schema.
* `config.json` uses `{ "fields": [...] }`. Each field has a unique `key`, `type`
  (`CheckBox`, `TextBox`, `Slider`, or `ComboBox`), and typed `default`; `label` is
  optional. Slider fields need `min`/`max` and may set `step`; ComboBox fields need
  string `options` containing the default. `PluginConfig.Defaults` exposes validated
  Boolean, string or numeric values for host-side rendering and initialization.
* `Configuration`, `TargetWindow`, `BackgroundInput`, and `PluginDirectory` on `PluginManifest` are
  host-only runtime fields ignored during JSON parsing. `InputDelivery` is an
  optional JSON declaration validated at scan time. The manager fills `Configuration`
  with typed config defaults; the host may override values and supplies the window.
  Permissions are requested capability ceilings. The host must explicitly grant
  all declarations before startup; live authorization and caller/run ceilings are
  checked before sensitive calls. See [Authorization](Authorization.md) for
  installation binding, revocation and reload rules. A missing grant throws
  `PermissionDeniedException`, logs plugin/API/
  permission details, and puts the runtime in `Faulted` state. Defined names:
  `timer`, `vision.capture`, `vision.match`, `vision.ocr`, `input`, `network`, `filesystem`, `agent`, `checkpoint`.

## Lua coroutine contract (Task 2.1.1)

* `InitializeAsync` compiles a script into a Lua coroutine. In one-shot mode the
  script body runs first, followed by `on_tick()` once. In scheduler mode,
  `PrepareLifecycleAsync` changes the initial hook to `on_init()` and
  `BeginTickAsync` creates a fresh coroutine for each tick. `StepAsync` begins execution and returns
  on the first async yield. `ResumeAsync` asynchronously waits for exactly one pending
  operation and drives the coroutine to the next yield or completion. Neither holds a
  thread during `Task.Delay` or a pending service call. `Stop()` cancels the linked
  lifetime token and promptly interrupts a pending `ResumeAsync`.
* `rug.sleep(ms)` requires `timer`; `rug.capture()` requires `vision.capture` and
  returns frame width/height/stride metadata; `rug.ocr(region?,language?)` requires
  `vision.ocr` and recognizes the most recently captured frame.
  `rug.click(x,y,button?,mode?)` and
  `rug.press_key(vk,duration_ms?)` require `input`.
  The host starts an `ICaptureService` session before `rug.capture()` is called.
  An input-enabled manifest must provide `TargetWindow`; initialization binds it via
  `IInputService.SetTargetAsync`. Click coordinates are client-space and confinement
  is performed by the input service.
  `rug.get_config(key)` reads manifest configuration; `rug.log(level,message)` routes
  through `ILogger` (one argument defaults to info). Permissions default to denied.
* Lua runs on a worker thread behind a state gate. `io`, `os`, `package`, `require`,
  `load`, `debug`, `coroutine`, `collectgarbage` and NLua CLR globals are removed
  before script execution. Host services are only reachable through gated `rug.*`
  operations.
  KeraLua is configured for UTF-8 so non-ASCII Lua reasons and context survive
  the bridge into the JSON incident record.
* The bridge is exercised by [script tests](../tests/Rug.UI.Core.Script.Tests/README.md)
  using fake services; no native DLL or target window is needed.
  The [Minecraft E2E harness](../Rug.UI.Core.Tests/README.md) instead binds a real
  visible HWND and runs the native WGC, WinRT/Paddle OCR, OpenCV, input, scheduler,
  Lua and anomaly path together.

## Real-window Phase 2 verification (Task 2.4)

* `Rug.UI.Core.Tests/E2E/Phase2EndToEndTests.cs` discovers one visible Minecraft
  window or accepts `--hwnd`. It checks a nonblack WGC frame and runs both WinRT
  `zh-CN` OCR and Paddle `ppocr_v6_medium`. The two OCR outputs are combined to
  locate `选项` and `单人游戏`, since each engine may miss a different pixel glyph.
* The harness crops a button template from the real WGC frame and verifies it with
  native OpenCV, then copies `minecraft_cn_e2e_loop.lua` into an isolated plugin
  directory with `vision.capture`, `vision.match`, `vision.ocr`, `input`, `timer`
  and `agent` grants. The Lua task clicks `选项`, polls WGC until `完成` appears,
  presses Esc, and polls for the main menu to return. Polling is necessary because
  the first frame after input may still show the preceding screen.
* The deliberate `rug.agent.resolve_anomaly` call must fault the task and write
  same-basename PNG/JSON with Chinese reason, Lua traceback, null
  `agent_resolution`, and a visually nonuniform capture. The harness also checks
  `on_stop` and that the scheduler's capture session is released. Output lives
  under the ignored E2E `bin/.../e2e-run/` directory. This is an explicit
  interactive test because it sends real input to the game.

## Scoped state and commands (Tasks 3.1.1, 3.5-02)

* `StateScope` is a structural address, separate from the user key; plugin IDs
  are normalized case-insensitively to match catalog lookup. `AppState`
  belongs to the application host for its lifetime; only host code uses the
  unscoped compatibility API. `PluginConfig` belongs to one plugin and is writable
  by the host/UI; it survives task stop and hot reload in the process, but this
  task does not persist it to disk. Lua reads a detached startup snapshot through
  `rug.get_config`, so later UI edits affect only future starts. `InstanceState`
  belongs to one `(pluginId, instanceId)` run; the host and that run's Lua may
  write it. The host opens the partition before launch inputs are written. Stop
  closes and evicts it, including its subscription registry; a missing instance
  partition rejects delayed writes, so no tombstone pool grows with run count.
  A new run never inherits it. `ActivePartitionCount` reports live partitions.
* A missing key returns the caller's default and is absent from `Snapshot`;
  explicit JSON null is present and reads as `default(T)` (null for nullable or
  reference types). `Contains` and `HadPreviousValue` distinguish it from absence.
  Values must serialize to JSON
  within 64 KiB and 16 levels. Stored bytes, typed reads, snapshots and complex
  event payloads are detached; complex event values are immutable `JsonElement`
  copies. Type mismatches throw `InvalidCastException`. Identical JSON writes do
  not notify. Each partition owns a monotonically increasing revision; per-key
  latest revisions suppress delayed UI notifications. Closed partitions reject
  writes and invalidate queued callbacks.
* `CommandBus.SubscribeState(scope, handler)` delivers only that scope and returns
  a disposable subscription; `CloseInstance` removes its subscribers. The legacy
  `StateChanged` event is AppState-only. Named commands remain host-routed. The
  core takes dispatcher delegates; `Rug.UI` supplies `DispatcherQueue`.
* A start creates a new `RunIdentity`: plugin ID, fresh instance GUID, per-plugin
  monotonic run generation within the scheduler lifetime, and a separate target-binding GUID for windowed
  runs. Windowless runs explicitly have no target binding. HWND is never used as
  identity. Launch inputs are copied into InstanceState before Lua starts;
  `ConfigureState` binds Lua to that scope. Lua `rug.get_state/set_state` cannot
  address AppState, PluginConfig or another instance. JSON launch scalars are
  unwrapped at the Lua read boundary: string, number, Boolean and null become
  Lua string, number, boolean and nil (including false taking the false branch).
  Arrays and objects remain detached structured JSON, preserving typed host
  reads such as StepFlow steps. Lua writes remain limited to nil, Boolean,
  string and number; actual Lua tests cover scalar types/values and structured
  launch inputs. Hot reload still stops the old run and
  starts a new one without preserving its Lua stack or InstanceState.

The host starts one Raw Input source and [candidate takeover coordinator](InputIntervention.md).
Input runs register before service creation and stay monitored through waits and cleanup;
DevTools input sessions share this policy. New candidate downs, wheels or effective
motion globally request existing takeover; releases, repeats, software tags and device
changes do not. Failed detection blocks input/return; timer/vision tasks remain.
[Diagnostics](RawInputEvents.md) and [production acceptance](../tests/Rug.UI.Core.Script.Tests/ProductionSourceAcceptance.md)
separate target, Raw and Hook evidence. Tags are spoofable hints, not authority.
The Hook gap and frozen native artifacts remain; 05B-02 human UI acceptance is user-confirmed.

## Native Interop & Memory Safety (CRITICAL)

* **All** Rug.Core P/Invoke lives in `Native/Rug.Core.Native.cs`; OS window inspection
  lives in `Native/WindowNative.cs` (user32). Neither appears in `Rug.UI`, services or
  view-models. Rug.Core imports use `LibraryImport` with `StringMarshalling.Utf8`; C
  fixed char buffers map to `fixed byte` and are decoded as UTF-8, so CJK text and
  paths never mojibake.
* Native memory is owned by native: engine/result/list/input/capturer handles are
  wrapped in `SafeHandle`s that call `Rug_DestroyOcrEngine` / `Rug_FreeOcrResult` /
  `Rug_FreeModelList` / `Rug_DestroyInputController` / `Rug_DestroyCapturer`; raw frame
  buffers are freed with `Rug_FreeBuffer`. A `CapturedFrame` is a **managed copy** — its
  pinned array is passed to `Rug_RecognizeText` read-only and must never be freed natively.
  Managed code never `Marshal.FreeHGlobal`s a native pointer.
* Capture, inference and input run on a background **MTA** thread (`Task.Run`) — never
  block the UI thread; the native WGC + WinRT OCR paths require MTA. Input synthesis
  (which sleeps between humanized samples) also runs off the UI thread.
* `Rug.UI` consumes `IOcrService` / `ITemplateMatchService` / `IInputService` /
  `ICaptureService` / `IWindowSpyService`; it does **not** P/Invoke.

## Plugin & Permission Rules

* [Explicit plugin grants](Authorization.md) are independent process-local host
  data. Scheduler/Lua startup and all sensitive bridges enforce live grants;
  revocation cancels affected instances before normal cleanup.
* Plugin UI lifecycle and Lua automation use `IAutomationGateway.ExecuteAsync`
  before dispatch to the registered run's services. Host-bound caller grants,
  complete run identity, cancellation/deadlines, bounded deduplication and
  sanitized outcomes and host-only failure logs are defined in [Automation Gateway](AutomationGateway.md).
  Existing bridge/path/input gates remain enforced; denied Lua calls retain
  `PermissionDeniedException` and a security warning. Anomaly/state/config/log
  keep their existing paths.
  `OperationParameterValidator` rejects wrong JSON types, missing fields and
  invalid static ranges before service dispatch. Capture checks cancellation
  again under its cache publication lock, so a late cancelled frame cannot
  replace a newer frame used by OCR or matching.

## Constraints

* Depends downward only on `Rug.Core` (through the `Native/` P/Invoke boundary);
  never references `Rug.UI` (L1 §5.1).
* Requires the native `Rug.Core.dll` (x64) plus its dependency DLLs at runtime.

## .NET 10 x64 build and verification (Task 3.5-01)

* `net10.0`; `global.json` pins SDK `10.0.402`, roll-forward disabled.
  [Build matrix](BuildBaseline.md); existing NuGet versions unchanged.
* Build with `dotnet build Rug.UI.Core/Rug.UI.Core.csproj -c Debug -p:Platform=x64 -warnaserror`
  (or use `Release`). Run the Lua/scheduler suite with
  `dotnet run --project tests/Rug.UI.Core.Script.Tests/Rug.UI.Core.Script.Tests.csproj -c Debug -p:Platform=x64`.
* With `x64/Debug/Rug.Core.dll` available, run the C# C-ABI visual path via
  `dotnet run --project tests/Rug.Core.CSharp.Tests/Rug.Core.CSharp.Tests.csproj -c Debug -p:Platform=x64 -- --visual-only`.
  The test project copies native DLLs from `x64/$(Configuration)/` next to its
  executable under `bin/x64/$(Configuration)/net10.0/`.

## Dynamic UI schema (Task 3.2)

* `Schema/SchemaParser.cs` parses UTF-8 `ui.json` into a bounded `UISchemaNode` tree (`Page`, `Group`, `SelectorBarGroup`, `Tab` and card nodes). It rejects malformed JSON, unknown controls, duplicate IDs, wrong default types, invalid numeric ranges, duplicate option keys and empty selector groups. The parser has no WinUI dependency.
* A node uses `type`, unique `id`, optional `title`/`description`, and type-specific properties. State controls use `stateKey` and a typed `default`; command controls use `command` and optional `parameter`. A selector group contains `tabs` of `Tab` nodes, each with `children`. `TaskSelectorCard` uses `tasks` (`id`, `title`) and a string-array default; `StepFlowView` uses `steps` (`id`, `title`, `status`, optional `thumbnail`) as defaults and reads its optional `stateKey` from the active InstanceState. `StepFlowStateBinding` matches notifications by both instance scope and schema key.
* `Rug.UI.Tests` loads the shipped example schema and checks every control kind, tab/tree structure, malformed input and state-bus round trips. The UI project owns actual WinUI construction; the core remains platform-neutral.

## Plugin hot reload (Task 3.3)

* `HotReloadService` watches each immediate plugin directory recursively for JSON/Lua writes, renames and deletes. It merges bursts per directory over a 400 ms window; watcher overflow schedules a full rescan. The service is background-only and exposes `RegisterUiHandler` plus success/failure events without referencing WinUI.
* [07A snapshot updates](HotReload.md) capture bounded immutable manifest/config/UI/Lua candidates, validate before touching live resources, and compile without execution. Invalid updates preserve old UI/runs/catalog; UI-only changes rebind the same run and preserve pause. Runtime/config/permission changes remain pending while any instance is active; no automatic Stop/Start occurs.
* [07B-01 preparation](RuntimeUpdates.md) adds trusted Gateway prepare/query/cancel,
  complete source-set reservations and new-checkpoint freezes. Cancellation releases
  only the plan's hold in the original coroutine; user pause/Stop/fault precedence
  remains. Every checkpoint outcome is bound to its invocation's plan/source,
  including failed attempts without receipts. Frozen is not code publication or a new generation.
* [07B-02 switching](RuntimeSwitch.md) adds explicit host-only Gateway group switching,
  injected exact-snapshot direct-continuation rules, declaration-only candidates,
  fresh pre/post-stop scene checks and irreversible source-stop/publication decisions.
  New on_restore runs have separate origin metadata/state; inherited Pause blocks business.
  A pre-publication group guard closes admission/stops peers on restore-phase fault or Stop;
  completion checks all member lifecycles atomically. Publication shares the host shutdown lock.
* The per-plugin start lease serializes validated publication. The shell and future starts use the applied snapshot, not fresh disk reads. Staged UI construction rolls back on failure and releases old subscriptions only after success. Ready precedes host activation; dispose the watcher before the scheduler. Notifications distinguish pending, unchanged, applied, superseded and failed outcomes.

## Script-only demo tasks (Task 3.4)

* `TaskScheduler.StartTaskAsync(pluginId, 0)` accepts a windowless task only when the manifest declares neither `vision.capture` nor `input`. Such tasks still use a fresh Lua runtime and the ordinary lifecycle, but skip WGC session initialization. Window-bound automation continues to require a nonzero HWND and starts capture before Lua.
