---
id: rug_ui
type: logic_node
inputs: [rug_core, rug_ui_core, rug_agent, rug_mcp]
outputs: []
tags: [host, winui, ui]
---

# Rug.UI Index (L2)

[5C-03](../docs/phase5/5C-03.md) adds read-only checkpoint node highlighting in
[MainWindow](MainWindow.xaml.cs#class:MainWindow) (`CheckpointHighlightRow` /
`CheckpointNodeHighlightBadge` / `CheckpointNodeHighlightPrefix` /
`CheckpointNodeHighlightText` / `CheckpointNodeHighlightSequence`) backed by
`CheckpointNodeHighlight` (carrying segmented `PrefixText`, `NodeText`, `SequenceText` plus full
`BadgeText` for UIA/tooltip) and `CheckpointHighlightState` in
[LifecyclePresentation](Helpers/LifecyclePresentation.cs#class:LifecyclePresentation). The
narrow-window layout probe hook (`RUG_HIGHLIGHT_LAYOUT_PROBE_OUT` /
`RunHighlightLayoutProbeAsync`) in [App](App.xaml.cs#class:App) and
[MainWindow](MainWindow.xaml.cs#class:MainWindow) is gated behind `#if HIGHLIGHT_LAYOUT_PROBE`
and compiled only in isolated `-p:HighlightLayoutProbe=true` builds (`bin/layout-probe/`,
`obj/layout-probe/` in [Rug.UI.csproj](Rug.UI.csproj)), leaving production Debug/Release builds
completely free of probe code, while `BlockHighlightLayoutProbePublishEarly` /
`BlockHighlightLayoutProbePublish` (`RUG5C03`, prepended ahead of `Build`, `PrepareForPublish`,
`PublishOnlyDependsOn`, and publish clean/copy targets) reject `dotnet publish`,
`dotnet publish --no-build`, and direct `dotnet msbuild -t:Publish` / `-t:PublishOnly` whenever
`HighlightLayoutProbe=true` across `win-x64`/`win-x86`/`win-arm64` and `-o`/`PublishDir` outputs.
It constrains the badge with an inner `Auto,*,Auto` `Grid` so
only the middle node ID ellipsizes under narrow windows while `#<Sequence>` stays visible and full
UIA text remains intact, highlights **「已暂停 · `<NodeId>` · `#<Sequence>`」**
(`AutomationProperties.ItemStatus="highlighted"`) only when the selected instance is confirmed in
`PausedAtNode`, updates across consecutive same-node hits, clears during waiting, stepping,
`Pausing` drain, step timeout, ordinary pause, resuming, recovery, and terminal/close states
(preserving partial known metadata without fabricating missing fields), and fences out late
notifications from stale instances, generations, bindings, HWNDs, or lower revisions without
modifying `Rug.UI.Core`.

[5C-01](../docs/phase5/5C-01.md) extends [MainWindow](MainWindow.xaml.cs#class:MainWindow) and
[LifecyclePresentation](Helpers/LifecyclePresentation.cs#class:LifecyclePresentation) with trusted
host controls **「在下一个检查点暂停」** (`HostPauseAtCheckpointButton`), **「取消等待检查点」**
(`HostCancelCheckpointPauseButton`), and status readout (`HostCheckpointBreakStatus`), clearly
distinguishing **「等待检查点」**, **「正在暂停」**, and **「已暂停于节点 `<NodeId>` · 提交
`#<SubmissionSequence>`」** while reusing the existing **「恢复」** button to continue the same
Lua coroutine. Selection switches re-query by active plugin and `InstanceId` without stale callback
overwrite, and [App.xaml.cs](App.xaml.cs#class:App) registers the embedded exact-hash
`checkpoint_break_probe` sample node.

[5C-02](../docs/phase5/5C-02.md) adds **「步进到下一检查点」** at confirmed
checkpoint pauses. It displays the active wait, the next committed node and
submission number, or the actual ordinary pause state if the step missed.
The existing **「恢复」** button keeps normal continuation semantics.

[5B-03](../docs/phase5/5B-03.md) extends [TraceViewerPage](Views/TraceViewerPage.xaml.cs#class:TraceViewerPage)
and [TracePresentation](Helpers/TracePresentation.cs#class:TracePresentation) with read-only
one-click operation replay (**「查看本次操作」**, reusing active `hostSessionId` and `traceId`):
step-by-step `sequence` navigation (**「上一条」**, **「下一条」**, bounded **「继续翻页」** up
to 1024 events, **「退出操作回看」**), structured evidence breakdown separating trace integrity
from business outcomes (authorization, source/validation frame IDs, `ClientPoint` coordinates and
coordinate space, validation verdict / rejection reason, `CallerReturned`, `WorkCompleted`, cleanup,
and preserved raw JSON; missing fields stay「未采集」/「未知」), async `TextChanged` echo defense,
initial-load list clearing (preventing stepping into another operation before page 1 loads),
append-preserving intra-operation stepping, and expected-query fencing so stale reads never backfill.

[5B-02](../docs/phase5/5B-02.md) extends [DevToolsPage](Views/DevToolsPage.xaml.cs#class:DevToolsPage)
and [DevToolsViewModel](ViewModels/DevToolsViewModel.cs#class:DevToolsViewModel) with
frozen-frame local PNG template matching (`FileOpenPicker` or path entry, full-frame default or
selected ROI scope, finite `[0, 1]` threshold defaulting to `0.8`), reusing `Rug.UI.Core`'s
`PngSnapshotValidator` and `TemplateMatchService.MatchFrameWithTemplateBytesAsync` over the frozen
snapshot's original physical pixels. Hit boxes (`x, y, width, height, score`) render on
`MatchOverlayCanvas` in Lime Green (`#FF00E676`) inside `PreviewRoot` (`Viewbox`), staying aligned
across resizes without contaminating exported PNGs. Distinct status reporting covers `Matched` (with explicit 64-result cap warning), `NoMatch`,
`InvalidInput` (invalid threshold, missing/directory/corrupt/oversized template, missing ROI), and
`Failed` (IO/permission read errors, `FileOpenPicker` failures caught cleanly via
`BrowseTemplateAsync` without escaping `async void`, or native errors); editing inputs or
leaving/resuming/rebinding/closing immediately invalidates stale results, while `_matchNativeGate`
serializes native matches and `ShutdownAsync` drains active work (`match-drain`).

[5B-01](../docs/phase5/5B-01.md) extends [DevToolsPage](Views/DevToolsPage.xaml.cs#class:DevToolsPage)
and [DevToolsViewModel](ViewModels/DevToolsViewModel.cs#class:DevToolsViewModel) with
immutable displayed-frame freezing, any-direction physical-pixel ROI drag selection
([DevToolsFreezeRoi](Helpers/DevToolsFreezeRoi.cs#class:DevToolsFreezeRoi), `--roi x,y,width,height`
copy), overlay-free full-frame and cropped PNG export via `FileSavePicker` (reusing
`FramePngEncoder` in `Rug.UI.Core`), a dedicated UIA-accessible preview host
([PreviewSurfaceControl](Controls/PreviewSurfaceControl.cs#class:PreviewSurfaceControl)),
and generation/CTS callback fencing across resume (with WGC refresh on static windows),
window rebind (including pinning each capture session to its start-time target HWND and
generation and verifying current binding after `StartAsync` completes), page unload and
host shutdown. No direct P/Invoke is added to `Rug.UI`.

[4B-02B](../docs/phase4/4B-02B.md) adds an explicit read-only MCP area in
[Settings](Views/SettingsPage.xaml.cs#class:SettingsPage). The host-owned
[connection manager](Services/McpConnections.cs#class:McpConnections) uses
the published catalog and existing scheduler and drains before scheduler
disposal. Launching WinUI creates no grants.
The [follow-up acceptance](../docs/phase4/4B-02B.md#follow-up-acceptance)
records both complete WinUI matrices and the opt-in action diagnostics.
[4B-02C](../docs/phase4/4B-02C.md) runs the deployed Release settings flow with
an external Inspector `mcpdo` client and records installation/exact scope,
revocation, reconnect and shutdown evidence. No production code changed.

[4C-01](../docs/phase4/4C-01.md) adds optional anomaly notification delivery.
A host or acceptance fixture may inject one shared `INotificationPublisher`;
the scheduler closes it during ordered shutdown.
[4C-02A](../docs/phase4/4C-02A.md) adds an optional fixed-target
`WebhookNotificationSink` over the same contract.
[4C-02B](../docs/phase4/4C-02B.md) registers one shared `HostNotificationEntry`
as `INotificationPublisher` in the composition root and passes the same
instance to the scheduler and the recovery coordinator. It starts disabled and
creates no sink or HTTP client; a trusted host must explicitly enable a single
HTTPS destination. Revoke closes admission synchronously and reuses the
existing shutdown budget. No configuration UI or secret storage is added.

[4C-02C](../docs/phase4/4C-02C.md) adds the **Webhook 通知** area in
[Settings](Views/SettingsPage.xaml.cs#class:SettingsPage): a masked HTTPS
address box, **启用**, **撤销**, a status line and a delivery line. The
host-owned [WebhookNotifications](Services/WebhookNotifications.cs#class:WebhookNotifications)
reads a sanitized row from the shared entry and makes the two host calls. Both
buttons follow the host admission (`CanEnable`), so a revoked generation that
is still releasing shows `已撤销，正在清理` and keeps enabling closed. The address
is used for one host call and dropped; it is never persisted, shown in a status
text or logged. Completions are fenced by page visit. `RUG_UI_ACTION_DIAGNOSTICS=1`
records `webhook-enable` / `webhook-revoke` entry, manager and completion with
fixed results only.
[WebhookFixtureHooks](Helpers/WebhookFixtureHooks.cs) is compiled only into
the isolated acceptance build (`-p:WebhookFixtureTrust=true`, with output under
`bin/fixture/`, intermediate/NuGet assets under `obj/fixture/`, and profile
publish under `bin/fixture/...`); it reads the two fixture variables there. The
production build contains no code that reads a test certificate pin and keeps
its own `bin/`, `obj/`, and publish artifacts isolated from fixture builds, so
neither inherited variables nor `dotnet publish --no-build` can pick up fixture
trust.

[4C-03A](../docs/phase4/4C-03A.md) wires the real sink logger in the composition
root: `App.xaml.cs` resolves `ILogger<WebhookNotificationSink>` and passes it to
the shared entry, so production logging records one Information entry per
application attempt and the final outcome under the same delivery ID, still
sanitized. Revoke and host close also stop the next retry synchronously through
the dispatcher's admission boundary, while cancellation of an in-flight request
stays asynchronous and inside the existing shutdown budget.

[4C-03B](../docs/phase4/4C-03B.md) adds an unchecked retry option to Settings.
Enable captures the address and option together for one host generation.
The active policy is shown separately from the draft controls. Drafts clear
on navigation and the controls stay closed until the previous generation
has drained. The delivery summary shows events, HTTP attempts and the last
result separately, including retry-count and total-budget exhaustion.

4A-01 references [Rug.Agent](../Rug.Agent/README.md) for the dependency boundary
only. No VLM provider/service is registered or enabled in App's composition root;
existing recovery, observation and input behavior is unchanged.

Stage scope, historical UI evidence and remaining limits:
[Phase 3.5 acceptance](../docs/phase3.5/ACCEPTANCE.md).

EXIT-01: [orderly shutdown contract, dependency evidence and validation](Shutdown.md).
Windows App SDK 1.6.240829007; runtime/SDK baseline and native ownership stay explicit.

C# WinUI 3 desktop shell: views, view-models, navigation/activation and theming. It
renders the dynamic UI and forwards user intent to `Rug.UI.Core` host logic; it owns
no automation pipeline and no native interop itself.

08A-02B: DevTools input tests enter the Core frame pool's trusted external-input
scope after acquiring the existing input lease. This retires observation action
qualification and prevents captures during that sequence from becoming actionable.
It adds no input lock, detector policy or interop to UI; see
[observed click contract](../Rug.UI.Core/ObservedClicks.md).

08B-01: `App.xaml.cs` enables the Core execution trace recorder by default at
`%LOCALAPPDATA%/Rug/traces` and injects it into the scheduler. Host environment can
select the root or disable it; input behavior is unchanged.
The scheduler closes recording after run cleanup with a bounded writer flush;
see [trace limits and fault isolation](../Rug.UI.Core/ExecutionTraces.md).

08B-02: host button **轨迹与异常** opens `Views/TraceViewerPage.xaml(.cs)` for
current/control/history event pages and versioned incidents with boundary links.
The Core singleton broker bounds background IO and latest-only delivery; window
close never waits on disk. No live frames, task/grant restoration or P/Invoke are
introduced. See [review and incident semantics](../Rug.UI.Core/TraceReview.md).
Event selection invalidates pending incident reads and owns the shared detail pane;
clearing a selection or replacing a page discards stale detail/navigation state.
The UI test suite executes the actual page handlers with controlled read/dispatch barriers.

> **Status:** WinUI 3 template scaffold (activation, services, VMs, views) plus the
> **Dev Tools sandbox** (Task 1.6): `Views/DevToolsPage.xaml(.cs)` +
> `ViewModels/DevToolsViewModel.cs` visualize WGC capture, OCR overlay, the Spy++-style
> crosshair window picker, input self-tests and a 100x stress run. Native interop is
> **not** done here — the app consumes `Rug.UI.Core` services.
> Task 3.1.1 registers a singleton `StateStore`/`ICommandBus`; Task 3.5-02
> structurally partitions its data by application, plugin and run. The WinUI
> `DispatcherQueue` delivers scoped background notifications on the UI thread.

## Internal Topology

| Path | Responsibility |
|---|---|
| `Views/` | XAML pages (Main, DevTools, Settings, Shell) |
| `Views/DevToolsPage.xaml(.cs)` | Dev sandbox UI: crosshair window picker (HWND/title/process/size/DPI/**monitor**), WriteableBitmap live preview + OCR/ROI box overlays, freeze/resume & on-demand PNG export (`FileSavePicker`), input-test buttons, client-space coordinate picker, colored console log |
| `Controls/PreviewSurfaceControl.cs` | `ContentControl` wrapper for the DevTools preview viewport exposing a real UIA `FrameworkElementAutomationPeer` bounding rectangle without interfering with pointer capture |
| `ViewModels/` | MVVM view-models (CommunityToolkit.Mvvm) |
| `ViewModels/DevToolsViewModel.cs` | Orchestrates window binding, preview loop, immutable freeze-frame snapshots, physical-pixel ROI selection, fenced PNG export, input self-tests, coordinate picker, stress run; emits `Logged`/`FrameReady`/`FreezeStateCleared`/`SelectedRoiChanged` |
| `Helpers/DevToolsFreezeRoi.cs` | Pure-managed uniform-scale/letterbox coordinate mapping, any-direction drag normalization (`MidpointRounding.AwayFromZero`, zero-area -> `null`) and `--roi` CLI formatting |
| `Helpers/LogLevelToBrushConverter.cs` | `LogLevel` → console foreground brush |
| `Models/DevTools.cs` | `LogLevel` / `LogEntry` / `PreviewFrame` / `FrozenFrameSnapshot` / `DevToolsExportOutcome` UI-layer records |
| `Services/` | Activation, navigation, theming, local settings |
| (consumes) `Rug.UI.Core` | `IOcrService` / `ITemplateMatchService` / `IInputService` / `ICaptureService` / `IWindowSpyService` plus shared `StateStore`/`ICommandBus` — no direct P/Invoke here |

## Interop Restriction (CRITICAL)

* **No direct P/Invoke in `Rug.UI`.** The single native boundary lives in
  [Rug.UI.Core](../Rug.UI.Core/README.md) (`Native/Rug.Core.Native.cs` for Rug.Core,
  `Native/WindowNative.cs` for user32 window inspection); the app consumes the
  `I*Service` contracts. P/Invoke in Views, ViewModels or app Services is forbidden.
* Native memory safety is handled inside `Rug.UI.Core` (SafeHandle + `Rug_FreeBuffer`);
  UI code never touches native pointers. The crosshair drag only handles XAML pointer
  events and calls `IWindowSpyService`.
* Native operations run on `Rug.UI.Core` background threads; the DevTools view marshals
  frame/log events onto the UI thread via `DispatcherQueue`.

## Coding Standards (C# / WinUI 3)

* Use `CommunityToolkit.Mvvm` (`[ObservableProperty]`, `[RelayCommand]`).
* Never block the UI thread; run native operations asynchronously.

## Constraints

* Depends downward only on `Rug.UI.Core` (which wraps `Rug.Core`); `Rug.UI` does not
  P/Invoke the native DLL directly (L1 §5.1).
* **Multi-monitor / DPI:** `app.manifest` declares `PerMonitorV2`, so the whole
  pipeline (user32, WGC, native input) is consistently in PHYSICAL pixels — no
  logical↔physical conversion is applied on the capture/input path. The live-preview
  OCR overlay stays aligned at any DPI because the `Image` and the overlay `Canvas`
  share one frame-pixel coordinate space inside a `Viewbox` (scaled together), so no
  manual ratio matrix is needed. `DpiHelper` (in Rug.UI.Core) converts only for
  script-facing DIP output.

## Dynamic UI renderer (Task 3.2)

* [07B-02 runtime switch](../Rug.UI.Core/RuntimeSwitch.md) adds a host-created explicit
  confirmation dialog, candidate progress, irreversible-stop warning, new identities,
  committed-versus-restored states and failure reasons. Pre-stop Cancel stays usable;
  inherited Pause requires Resume. The same staged UI builder/rollback/subscription
  lifetime protects the old tree during candidate preparation. No input-policy bypass.

* `Services/UIFactory.cs` maps validated `UISchemaNode` trees to WinUI 3 controls. Settings cards use Windows Community Toolkit `SettingsCard`; navigation uses the native `SelectorBar`. `Controls/TaskSelectorCard` provides selection, ordering, select-all, clear and command dispatch; `Controls/StepFlowView` renders status and optional app-owned thumbnail URIs. `InfoBanner` maps to `InfoBar`.
* `Views/DynamicUIHost` accepts JSON text or a file plus `ICommandBus`. The host calls `SetActiveInstance(RunIdentity?, displayFallbacks)` for any plugin; the binding survives card rebuilds, and null releases the live instance subscription. Settings controls read/write the selected plugin's `PluginConfig` scope; each `StepFlowView` reads and subscribes to its own schema `stateKey` in the active run's `InstanceState`. Instance changes and card rebuilds reread that scope, with schema steps as defaults. The factory applies exact-scope/key UI notifications on the dispatcher and detaches subscriptions when replaced or unloaded. Command failures surface in the host `InfoBar`.
* `MainWindow` hosts plugin navigation, `DynamicUIHost` and the active-instance picker. It follows scheduler changes, clears stopped runs and rebinds after hot reload. Schema commands `host.start_windowless`/`host.stop_selected` keep their existing Gateway route. The host's **运行绑定窗口任务** button starts the selected plugin against the trusted DevTools crosshair binding, with explicit consent; schema parameters cannot supply HWNDs. The older `MainPage` remains a legacy page.
* [LifecyclePresentation](Helpers/LifecyclePresentation.cs#class:LifecyclePresentation) gives Stopping/Faulted/Stopped precedence over
  retained recovery phases. Only an active Recovering snapshot shows “正在验证”.
  Recovery registry/coordinator are each registered once in the composition root.
* `Services/PluginAutomationCommands` binds verified plugin UI callers and routes
  start/stop/pause/resume through the scheduler's Automation Gateway. Schema
  parameters remain launch data, never identity/permission grants or HWNDs.
  Foreground starts use host-owned `PluginPermissionConsent` to display and
  explicitly approve the requested permissions first. Deny/close never starts.
  The main-window Plugin permissions button displays grants and revokes them.
  Demo start and automatic completion-stop use that same path. The host also
  registers `host.pause_selected`/`host.resume_selected` for schema commands.
  See the [Gateway contract](../Rug.UI.Core/AutomationGateway.md) for deadlines,
  cancellation, bounded deduplication and sanitized outcomes, and the
  [authorization contract](../Rug.UI.Core/Authorization.md) for process-local
  installation-bound grants, startup/revocation ordering and background reload.
* `Rug.UI` targets Windows SDK 22621 and pins Windows App SDK 1.5 plus SettingsControls 8.1 because `SelectorBar` first appears in 1.5 and this toolkit build requires the 22621 target framework.

## .NET 10 x64 build and verification (Task 3.5-01)

* The app targets `net10.0-windows10.0.22621.0` with the existing
  `TargetPlatformMinVersion` of `10.0.17763.0`; root `global.json` pins SDK
  `10.0.402`. Existing NuGet versions need no migration-specific upgrades.
* Run `dotnet build Rug.UI/Rug.UI.csproj -c Debug -p:Platform=x64 -warnaserror`
  and repeat with `-c Release`. The x64 native DLLs from
  `x64/$(Configuration)/` are copied next to `Rug.UI.exe` under
  `Rug.UI/bin/x64/$(Configuration)/net10.0-windows10.0.22621.0/win-x64/`.
* Run the non-interactive UI schema suite with
  `dotnet run --project Rug.UI.Tests/Rug.UI.Tests.csproj -c Debug -p:Platform=x64`.
  See [UI tests](../Rug.UI.Tests/README.md) for desktop smoke and Phase 3 E2E runs.

## Plugin hot reload (Task 3.3)

* The app watches `%LOCALAPPDATA%/Rug/plugins/` by default; RUG_PLUGINS_ROOT isolates tests. MainWindow reads the validated effective snapshot catalog. [07A updates](../Rug.UI.Core/HotReload.md) stage UI on the dispatcher and retain old trees/subscriptions on build failure. UI-only replacement rebinds the same InstanceState and preserves Lua identity/pause without restarting tasks.
* Applied updates show a two-second success notice. Runtime/config/permission changes with active runs show 更新待应用; invalid changes show a persistent error while old UI/tasks remain. Unchanged content clears obsolete errors without reconstruction. UI defaults are staged until successful replacement; later controls sharing a missing key read and type-check its first staged value, so incompatible bindings fail before replacing the old UI or publishing defaults. Old subscriptions are released only after success. Ready precedes shell activation. Active-run code switching remains deferred.

## Shared input and host takeover (Task 3.5-05A)

The [07B-01 footer](../Rug.UI.Core/RuntimeUpdates.md) offers explicit runtime-update
preparation and cancellation through trusted Gateway callers, per-instance node
progress and **已冻结，尚未切换**. Cancelling retains the original Lua/run and
any user Pause. Preparation never grants permissions or publishes runtime code.

* `App` registers one `IInputArbiter` for scheduler/Lua and singleton DevTools.
  It also owns the checkpoint store/coordinator and exact embedded-code sample
  node registry. Explicit permission consent describes `checkpoint`; the footer adds
  [checkpoint restore UI](../Rug.UI.Core/CheckpointStartup.md). Selection, explicit
  confirmation and preparation cancellation use the Gateway; no automatic grants.
  The checkpoint selector is disabled throughout confirmation/preparation and is
  re-enabled after completion/cancellation; late query results cannot replace it.
  DevTools mouse, drag, key and stress tests hold a compound-action lease and
  validate it before native input; target rebinding takes place inside the lease.
  It uses a trusted host owner independent of plugin identities.
* `MainWindow` displays Manual takeover / Return control and current status.
  Takeover closes input immediately, cancels input runs/queues, and shows manual
  control only after actual native input and required releases settle. Timer and
  vision-only runs continue. Cleanup failure stays blocked; return cannot bypass
  cleanup, change grants or restart old instances. UI notifications reread current
  revision/state on the dispatcher, and handlers detach on window close.
* See [input arbitration](../Rug.UI.Core/InputArbitration.md) for window lifetime,
  mutual exclusion, conflict FIFO, noncooperative native calls and fault behavior.
  Verify real UI state transitions with the UI suite `--takeover-ui`.
* Task 3.5-05B-02 starts one production `IInputEventSource` and
  `IInputInterventionCoordinator` before app activation. Input runs and DevTools
  tests register whole input sessions; timer/vision/trajectory-only work does not.
  Candidate external downs, wheel or effective movement request existing global
  takeover, including between input actions and in other windows. Software tags,
  repeat/held keys, trailing releases and old observations do not trigger it.
* The footer shows detector readiness, monitoring count, trigger reason and
  separate detector/cleanup faults, plus the global rule. Return cannot bypass an
  unhealthy detector or revive stopped runs. Window close awaits watcher shutdown,
  input/source/scheduler cleanup before final close. 05B-02 human-triggered UI checks
  are user-confirmed passed; reproduce with `--intervention-manual` using the
  [isolated acceptance steps](../Rug.UI.Core/InputIntervention.md). No diagnostic
  Hooks, raw human contents, new grant behavior or automatic restart is introduced.

## Phase 3 MVP integration (Task 3.4)

Task 3.5-06A adds host footer Pause/Resume/Stop and selected-run lifecycle labels:
“正在暂停”, “已暂停”, “正在恢复”, “正在停止”. Pause success means request accepted;
only the snapshot confirms pause. Buttons follow live status; selection/reload and
coalesced dispatcher notifications re-query current identity, not stale event
values. Human observation stays active, including physical Pause clicks on input
runs. See [lifecycle contract](../Rug.UI.Core/Lifecycle.md) and `--lifecycle-ui`.
New real-human 06A checks remain NOT RUN by the agent.

* `MainWindow` owns the plugin sidebar, selected dynamic host, hot-reload status and a footer entry for DevTools. The bundled `plugins/demo_arknights` is copied into the app output and seeded into the default local plugin directory only when absent; an explicit `RUG_PLUGINS_ROOT` is never modified.
* `DemoWorkflowCoordinator` subscribes to `demo.start_selected` and passes the selected task IDs as that run's launch input. Its per-instance state subscription converts `rug.set_state("demo.step_event", json)` into `SchemaStep[]` at the same instance's `demo.steps`; the subscription is released on stop. `MainWindow` supplies a key-specific detached display copy after completion so a card rebuild can still show the timeline, while the stopped InstanceState is evicted. The generic `DynamicUIHost` and `UIFactory` have no demo-specific state key. The demo uses only `timer` permission and simulates wake/OCR steps without controlling an external app.

Task 3.5-06B-01 injects recovery coordinator and exact installation/scenario
validator registry. Production has no executor; arbitrary plugins have no default
validator. Trusted `recovery_probe` and `controlled_visual_recovery` installation/scenario
pairs register fresh green-panel validation at the composition root.
`RUG_EXACT_BOUND_CAPTURE=1` opts an isolated host into exact-window capture; unset
keeps the existing default. See the [controlled sample](../samples/controlled-visual/RECOVERY.md).
Footer shows recovery/waiting/verification,
reason, Verify recovery and Stop; Pause/Resume reject recovery. Verify sends a
Gateway control with the selected full identity/recoveryId; it never calls Runtime
Resume. Selection/queued updates re-query current revision. The DevTools crosshair
has an accessibility name for isolated UI automation. See [recovery/manual contract](../Rug.UI.Core/Recovery.md).
