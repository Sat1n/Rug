---
id: rug_ui_tests
type: logic_node
inputs: [rug_ui_core, rug_ui]
outputs: []
tags: [ui, tests]
---

# Rug.UI.Tests

5C-03 adds [CheckpointNodeHighlightTests](CheckpointNodeHighlightTests.cs) to the default
`Rug.UI.Tests` suite (covering waiting/stepping/`Pausing` drain, `#1 → #2 → #3` same-node hits,
60/64-char `CheckpointJson.ValidId` node IDs and badge segment splits, missing
`NodeId`/`SubmissionSequence` fallbacks, timeout/ordinary-pause/recovery/terminal clearing, instance
switching, full `RunIdentity` and lower-revision fencing, and closed-state rejection) and extends
`CheckpointBreakUi.ps1` to assert UIA `CheckpointNodeHighlight` text and `ItemStatus` across
waiting, `#1`/`#2`/`#3` pauses, stepping, explicit Resume, and Stop. See
[5C-03 evidence](../docs/phase5/5C-03.md).

5C-01 adds `LifecyclePresentation.CheckpointBreakCaption` assertions (waiting, pausing, paused-at-node,
unsupported, and terminal-status override) to the default `Rug.UI.Tests` suite, plus UTF-8-BOM UI
Automation script `CheckpointBreakUi.ps1` invoked by `Rug.UI.Core.Script.Tests --checkpoint-break-ui`
to drive real WinUI (`Rug.UI.exe`) + real WGC + `plugins/checkpoint_break_probe`: bind green target,
arm **「在下一个检查点暂停」**, verify **「等待检查点」** → **「已暂停于节点 panel-ready · 提交 #1」**,
handshake live paused counts (`before=1, after=0`), resume via existing **「恢复」**, verify preserved
Lua locals and single `on_init`, and verify clean Stop and natural exit code `0`. See
[5C-01 evidence](../docs/phase5/5C-01.md).

08C-02 `ControlledRecoveryUi.ps1` uses an owned host/target and production recovery
controls: actual consent, planned wait, return-only, red rejection, green explicit
verification, AFTER/new-frame confirmation, Stop and real incident-to-trace jump.
The script-host launcher preserves the actual UI exit code separately from UIA
assertions. See [sample and boundaries](../samples/controlled-visual/RECOVERY.md).

4C-02C `WebhookSettingsUi.ps1` is invoked only by the isolated script-host
`--webhook-settings-ui` entry with `-Phase Trusted|Restart|Formal|Inherited|Drain`.
It operates the real **设置 → Webhook 通知** controls with UI Automation: types the
destination into the masked `PasswordBox` through Unicode `SendInput`, invokes
**启用** and **撤销**, reads the status and delivery lines, and drives a real
controlled recovery incident. It never reads a request count: it writes a
mark file and waits for the harness to sample the isolated HTTPS receiver and
acknowledge. `Formal` and `Inherited` run the production build (the production
binary has no fixture trust code); the other phases run the fixture build
(`-p:WebhookFixtureTrust=true`). The address control's `IsPassword` flag and
the visible scope statement are recorded in `script-report.json`. See
[unit and coverage](../docs/phase4/4C-02C.md).

08C-01 `ControlledVisualSampleUi.ps1` is invoked only by the isolated script-host
`--controlled-visual-sample` entry. It scrolls the virtualized trace catalog to the
specified stable-run ID and checks offline Valid without starting any task. UI
interaction and process shutdown results remain separate. EXIT-01 now verifies natural
exit 0; historical failing reports remain unchanged. See the [sample](../samples/controlled-visual/README.md).

08B-02 detail-selection regression is part of the default suite in both Debug and
Release x64. It links the production `TraceViewerPage.xaml.cs` and supplies only
test-only generated fields, control selection events and a queued dispatcher.
The actual page handlers and real `TraceReviewService` execute with a blocked
incident reader: select an event, release the old read, and verify the event detail
is unchanged. A second barrier holds an already-queued UI delivery. Direct stale
delivery, clearing either selection, event paging, catalog replacement and incident
list refresh are covered. No fixed sleeps or copied selection logic is used.
These are deterministic code-behind tests, not native WinUI rendering/WGC or human
acceptance; WinUI itself is compiled separately through `Rug.UI.csproj`.

07B-02 uses script harness `--runtime-switch-ui`: fixed embedded v1/v2 sample,
explicit switch dialog, actual fresh WGC before/after Stop, new-generation AFTER-only,
inherited Pause and visible red-scene rejection. `CheckpointRestoreUiSmoke.ps1`
adds Switch/SwitchPause/SwitchReject phases. `--runtime-switch-manual` provides
isolated user steps; automated UI results are not human acceptance. See
[switching and commands](../Rug.UI.Core/RuntimeSwitch.md).

07B-01 actual UI verification runs through the script harness `--runtime-update-ui`
after Debug/x64 app/test builds. `CheckpointRestoreUiSmoke.ps1 -Phase Update`
uses its fixture's green isolated target and temporary `update_probe`; it confirms
explicit consent, new-checkpoint real WGC freeze, same-generation cancellation,
and Stop while frozen. Actual Lua logs assert one INIT/STOP and no held AFTER
after Stop. See [preparation contract](../Rug.UI.Core/RuntimeUpdates.md).

Run `dotnet run --project Rug.UI.Tests/Rug.UI.Tests.csproj -c Debug -p:Platform=x64` to validate the shipped `ui.json`, control-tree parsing, invalid schemas, and CommandBus state round trips. The suite targets `net10.0` under SDK `10.0.402`; the native WinUI renderer is compiled through `Rug.UI/Rug.UI.csproj` and can be viewed on the app's main page.

The hot-reload tests use real FileSystemWatcher events and validated snapshots: five rapid saves produce one application, inactive code changes publish without starting Lua, malformed JSON/Lua retain old UI/catalog, and corrections recover. The script harness --plugin-update-tests adds actual Lua and deterministic barriers for old-run preservation, UI-only pause/state retention, pending runtime/config/permissions, revocation, immutable startup source, rollback, ordering and capacity. See [07A contract](../Rug.UI.Core/HotReload.md).

Run `pwsh -File Rug.UI.Tests/HotReloadUiSmoke.ps1` from the repository root after building the Debug/x64 WinUI app and Debug/x64 UI test project. The script resolves their net10.0 output paths. The script creates a unique disposable plugin under the test output and passes it through `RUG_PLUGINS_ROOT`, starts the app, uses Windows UI Automation to find the rendered `BeforeReload` title, rewrites `ui.json`, waits for `AfterReload`, then verifies both JSON and Lua syntax errors appear in the `InfoBar` and recover after corrected saves. It records each elapsed time. It closes only the process it started and verifies the resolved temporary path before removing the test directory. It does not edit installed plugins.

Run `dotnet run --project Rug.UI.Tests/Rug.UI.Tests.csproj -c Debug -p:Platform=x64 -- --e2e` after building the x64 app to run the Phase 3 UI Automation integration. `E2ETests.cs` launches `Phase3E2E.ps1`, which creates an isolated copy of the demo plugin, verifies sidebar discovery and UI rendering, selects a task and invokes the Lua command, waits for the completed step, edits `ui.json`, and checks that the UI reloads within one second while selection and timeline state persist. The test closes its own app process and deletes only its verified test directory.

Run with `--instance-ui` to launch `GenericInstanceUiSmoke.ps1`. Its non-demo
`timeline_probe` plugin supplies `probe.timeline` as launch input for two
concurrent windowless runs. UI Automation verifies actual `StepFlowView` text
when selecting each run, fallback after stop, timeline/pause preservation during
UI-only hot reload, safe actual UIFactory build failure, and subsequent new runs.
TextCard/ToggleCard defaults sharing a previously missing key must reject both
the initial update and its title-only retry, retaining the same UI tree and paused
run generation. A subsequent valid bool binding to that key proves failed staging
did not publish the string default into PluginConfig. The test
uses an isolated plugin directory and cleans it up.

Run with `--lifecycle-ui` for `LifecycleUiSmoke.ps1`: actual timer Pause/Resume
labels/buttons, two identities, a paused timer retained across takeover/return,
fresh snapshots after hot reload and disabled terminal controls. Consent is
explicit; isolated files/app are cleaned. It does not perform human input or
prove hardware native pause timing. See [06A contract/manual steps](../Rug.UI.Core/Lifecycle.md).

Since Task 3.5-02, selected tasks are per-run launch inputs. The Lua demo writes
only its InstanceState, and the displayed completed timeline is a detached UI
copy associated with that run; PluginConfig remains plugin-scoped in memory.

Task 3.5-04 UI automation explicitly invokes the real host permission dialog.
`--instance-ui` verifies denied Start produces no timeline, Allow starts, revoke
stops all runs, and regrant starts a new run; it waits for enabled navigation
before switching asynchronously created instances. `--e2e` explicitly approves
the demo before running and checks its completed timeline survives UI reload.
No environment variable auto-approves grants. Background reload never prompts.

Task 3.5-05A: run `dotnet run --no-build --project Rug.UI.Tests/Rug.UI.Tests.csproj
-c Debug -p:Platform=x64 -- --takeover-ui` after the x64 app/test build.
`ManualTakeoverUiSmoke.ps1` uses an isolated timer-only plugin, explicitly grants
its timer permission in the real host dialog, and invokes Manual takeover /
Return control three times. It verifies actual state labels, idempotent clicks
and timer-run preservation, then stops its run and cleans up its own app/files.
Task 3.5-05B-02 additionally checks actual production detector Ready/no-session
status and the global takeover rule before/after timer startup and each return.
It does not simulate human acceptance. Real human-triggered WinUI verification
is user-confirmed passed via the script harness `--intervention-manual`; see
[isolated target steps](../Rug.UI.Core/InputIntervention.md). The host UI owns
permission confirmation and target binding; no automatic approval/test bypass
is added. Existing generic-instance/demo/hot-reload regressions remain enabled.

06B-01 recovery UI automation is hosted by the script harness `--recovery-ui`
with an isolated target and temporary explicitly-authorized plugin.
`RecoveryUiSmoke.ps1` receives only the fixture-owned UI PID/HWND: it binds via
the actual DevTools crosshair before input session startup, invokes consent,
checks AwaitingHuman/ManualControl, selection re-query, no ordinary Resume,
Return without continuation, fresh WGC Verify and terminal controls. UIA plus a
trusted test panel change do not prove human recovery; use `--recovery-manual`.
Green verification must finish after one Verify invocation; the smoke test has no
retry-until-success loop. See [recovery acceptance](../Rug.UI.Core/Recovery.md).
No production approval switch.
06C-02 `--checkpoint-restore-ui` in the script harness runs
`CheckpointRestoreUiSmoke.ps1` against two separately started WinUI processes.
The fixture-owned target and store survive the restart. Actual consent/crosshair
binding, source stop, checkpoint selection, fresh WGC red rejection and green
on_restore are checked; B/C counters must each grow once. Human input remains
separate: the `--checkpoint-restore-manual` flow was subsequently user-confirmed
with save/restart/AFTER-only continuation and red rejection (see startup contract).
The automated fixture also creates a second host-owned checkpoint solely for
selection coverage. A controlled real consent await must disable the selector,
block choosing another record, and re-enable selection after Deny/cancellation.
No timing delay or production test/auto-approval switch is added.
The noninteractive suite compiles the actual LifecyclePresentation helper and
asserts that retained Validating snapshots cannot hide Stopping/Faulted/Stopped.

## EXIT-01 shutdown tests

The default suite links the actual HostShutdownSequence, UiCallbackFence,
DevToolsViewModel and AppNotificationService implementations. Deterministic barriers
cover shared repeated close, sibling cleanup failure, held preview start/capture,
entered/queued notification callbacks and owned dialog drain. WinRT doubles are
explicitly separate from the real UI matrix. No unused input service is created
by shutdown. The script-host --host-exit-ui entry drives real preview, active task
and AwaitingHuman shutdown. See [commands and evidence](../Rug.UI/Shutdown.md).

## 5B-01 DevTools freeze-frame & ROI export tests

The default suite compiles the actual `DevToolsFreezeRoi` helper and `DevToolsViewModel`
in `DevToolsFreezeRoiTests.cs`, covering uniform-scale/letterbox/pillarbox mapping, all
four drag directions, multi-size invariance, zero-area rejection, `MidpointRounding.AwayFromZero`,
lossless PNG encoding/cropping pixel equality, frozen snapshot immutability, cancel/failure
status, generation/CTS callback fencing across resume, rebind, leave-page, and shutdown,
and controlled pending-`StartAsync` rebind fencing (suspending A's capture start, rebinding
to B, releasing A, and asserting A frames never display/freeze/export while B's first frame
displays, freezes, and exports cleanly), plus switch-drain unload cleanup (A mid-grab ->
rebind B drain -> page unload -> release A -> asserting A stops cleanly once, B never starts,
and zero stale frames publish), and queued-start unload invalidation (rebind B drain ->
queued TogglePreview/StartPreview -> page unload -> release A -> asserting B starts zero
times, A stops once, and re-entering the page can still explicitly start B).
Interactive WinUI + `rug.exe` acceptance is driven by `DevToolsFreezeRoiUi.ps1` across
Debug/Release x64; see [5B-01 evidence](../docs/phase5/5B-01.md).

## 5B-02 DevTools frozen-frame template matching tests

The default suite compiles `DevToolsTemplateMatchTests.cs` against the real `DevToolsViewModel`,
`DevToolsFreezeRoi`, and `PngSnapshotValidator`, covering threshold parsing, empty/missing/directory/corrupt/oversized/too-large-for-ROI
templates (`InvalidInput`), locked-file IO read failure (`Failed`), controlled `FileOpenPicker`
`COMException 0x80004005` fault handling & freeze-generation fencing (`BrowseTemplateAsync`),
`NoMatch`, `Matched` with single-offset ROI coordinates, 64-result capacity warning,
native dependency failure (`DllNotFoundException`), immediate result clearing on condition edits,
single-concurrency native serialization (`maxConcurrent == 1`) with stale discard and subsequent
request success, and pending-match invalidation + cleanup across resume, rebind, leave page, and
host shutdown (`match-drain`). Interactive WinUI + `rug.exe` acceptance is driven by
`DevToolsTemplateMatchUi.ps1` across Debug/Release x64; see [5B-02 evidence](../docs/phase5/5B-02.md).

## 5B-03 Trace viewer operation replay tests

`TraceViewerPageRegression.cs` extends the linked production `TraceViewerPage.xaml.cs` and
`TracePresentation.cs` regressions with interleaved dual-operation isolation, blocking initial-page
load (old list cleared so stepping cannot enter another operation), blocking append-page load
(intra-operation Prev/Next preserves the in-flight append query), cross-page step-through
(`TracePageLimit=3`, 「继续翻页」 + 「上一条」/「下一条」 across page boundaries), delayed async
`Filter_Changed` echo resilience, `Incomplete` / missing frame & coordinate presentation (`未采集`/`未知`),
controlled barrier rapid operation switching + stale callback rejection, closed-viewer rejection,
and read-only directory SHA-256 invariance. Interactive WinUI + `rug.exe` + live target acceptance
is driven by `TraceOperationReplayUi.ps1` via `Rug.UI.Core.Script.Tests --trace-operation-replay-acceptance`
across Debug/Release x64; see [5B-03 evidence](../docs/phase5/5B-03.md).
