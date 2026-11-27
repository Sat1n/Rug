---
id: rug_native_tests
type: logic_node
inputs: [rug_core]
outputs: []
tags: [tests, native, cabi]
---

# Rug.Core Native Tests

4B-01 [MCP acceptance](../docs/phase4/4B-01.md) separates the official
Client/stdio child in `Rug.Mcp.Tests --test` from the actual Lua/scheduler
projection in `Rug.UI.Core.Script.Tests --inspection-tests`. Both run offline.

4B-02A [offline bridge acceptance](../docs/phase4/4B-02A.md) uses a real MCP
Client, independent stdio relay and independent host with actual windowless
Lua. Deterministic transport and query barriers have separate evidence.

4B-02B [WinUI MCP acceptance](../docs/phase4/4B-02B.md) adds an opt-in
`Rug.UI.Tests/McpWinUi.ps1 -Live` matrix against an isolated production
WinUI process. The bridge suite separately tests the real manager with a
controlled catalog read.

4B-02C [external client acceptance](../docs/phase4/4B-02C.md) uses
`Rug.UI.Tests/McpExternalClient.ps1 -Live -Configuration Release` with the
pinned Inspector 2.13.0 `mcpdo` client against an isolated Release WinUI host.
It covers installation/exact scope, revocation, reconnect and shutdown; raw
logs remain in gitignored `artifacts/`. Its desktop-free predicate regression is
`Rug.UI.Tests/McpExternalClient.Logic.Tests.ps1`: complete close objects versus
truncated/substring/non-string variants, boolean `running` and status exit
checks, daemon/final acceptance and forced cleanup. Pass `-ReplayLog` to replay
the round-05 raw client log through the same predicates.

4C-01 [anomaly notification acceptance](../docs/phase4/4C-01.md) runs
`--notification-tests` against the real scheduler/recovery flow with a
controlled Fake sink: committed AwaitingHuman, dedupe/isolation, archive
failure (including a real `AnomalyLogger` write failure), missing identity,
Stop/revoke precedence, bounded queue, sink fault/hang and host shutdown with a
blocking cancellation callback, close-admission queue cutoff and cancellation
teardown without premature token-source disposal. Repeat with Debug and Release
x64.

4C-02A [webhook acceptance](../docs/phase4/4C-02A.md) runs `--webhook-tests`
with the real scheduler and an isolated loopback `TcpListener` receiver:
incident-bound POST/field whitelist, summary allowlist, duplicate suppression, transport failure,
non-2xx, redirect non-follow, timeout, null Faulted identity, task Stop and
host cancellation (extended with TLS valid/untrusted cases in 4C-02B).

4C-02B [host notification acceptance](../docs/phase4/4C-02B.md) runs
`--host-notification-tests` with the real scheduler and an isolated loopback
HTTPS receiver: default off, explicit HTTPS enable, incident-bound delivery,
revoke/switch timing gates, untrusted TLS, shared shutdown budget, deferred
resource release, 600 synchronous enable/revoke cycles, a revoke-timeout
admission gate, a held sink `DisposeAsync` bounded by the shutdown budget and
a `DisposeAsync` that blocks synchronously before returning, scheduled off the
revoke and direct-close paths. The review-fix scenarios also have directed
entries `--host-revoke-sync-tests`, `--host-revoke-timeout-tests`,
`--host-revoke-regression-tests`, `--host-dispose-budget-tests`,
`--host-sync-dispose-tests` and `--host-sync-dispose-close-tests`. Repeat with
Debug and Release x64.

4C-02C [real WinUI settings acceptance](../docs/phase4/4C-02C.md) runs
`--webhook-settings-ui` from the script harness: it launches `Rug.UI.exe` five
times per configuration against one isolated loopback HTTPS receiver and
`Rug.UI.Tests/WebhookSettingsUi.ps1` operates the real Settings controls.
Phases `Trusted`, `Restart`, `Inherited`, `Formal` and `Drain` record, per
mark, the receiver count and the `ui-action` audit, then the WinUI exit code.
`Formal` and `Inherited` use the production build; the others use the fixture
build (`-p:WebhookFixtureTrust=true`, separate output). `Inherited` sets the
fixture variables on the production build and must still deliver nothing. The
host suite gained `HostFixtureHooksAsync` (14 scenarios / 733 assertions). UI
Automation is not human acceptance; see the unit for what each layer covers.

4C-03A [bounded webhook retry](../docs/phase4/4C-03A.md) runs
`--webhook-retry-tests` with a controllable backoff clock and an isolated loopback
receiver: request order and count, Retry-After delta/date, budget exhaustion,
dedupe during backoff, revoke/close/destination switching, plus two admission
gates that hold the dispatcher cancellation callback while releasing the backoff
— the receiver must stay at one request on both the revoke and host-close paths.
The same entry verifies the production sink logger: per-attempt and final
delivery entries share one delivery ID and stay sanitized. Repeat with Debug and
Release x64.

4C-03B [Webhook retry settings acceptance](../docs/phase4/4C-03B.md) extends
`--webhook-settings-ui` with `RetryOff`, `RetryOn`, `RetryRevoke`,
`RetryLimit` and `RetryBudget`. The matrix also runs `Restart` with the
same settings directory and `Inherited` with the production build. Each phase
has an isolated HTTPS receiver and records counts, payload hashes, real control
values and the owned WinUI process exit. The standalone `Restart` phase
launches WinUI twice and keeps its receiver, pinned certificate, endpoint and
settings directory alive between launches.

Phase 4A-01 has a separate [offline VLM suite](../Rug.Agent.Tests/README.md), with
Fake Provider/HTTP and no Native/model/desktop requirement. See its
[validation record](../docs/phase4/4A-01.md); Native acceptance is not inferred
from that suite.

4A-02 explicit local-router entry: [run_vlm_live_probe.ps1](run_vlm_live_probe.ps1)
and [fixed matrix/evidence](../docs/phase4/4A-02.md). Default Agent tests remain
offline; this opt-in entry uses synthetic PNGs, not desktop screenshots or input.

4A-03 [offline recovery integration](../docs/phase4/4A-03.md) runs via
`--vlm-recovery-tests`: actual Lua/coordinator/shared VLM service, Fake evidence,
provider/validator/input, real incident files; no desktop or model network.

4A-04 [original image/configuration acceptance](../docs/phase4/4A-04.md) adds
`--original-image-tests` and offline `--show-image-policy --image-config` CLI;
these do not send real inference or operate a desktop.

4A-06A [semantic preview acceptance](../docs/phase4/4A-06A.md) runs via
`--semantic-preview-tests` with real Lua/coordinator and controlled fake
capture, matching, model and input.

4A-06B [semantic recovery action matrix](../docs/phase4/4A-06B.md) runs via
`--semantic-action-tests`. The fixture exercises actual recovery, input
arbitration and observed-click processing with controlled offline doubles.

4A-06C [semantic recovery live matrix](../docs/phase4/4A-06C.md) uses
`run_live_vlm_recovery.ps1 -Semantic -Live`.
`--semantic-live-offline-tests` checks fixture assets and counters without
WGC, a real model or a window.

Stage-wide evidence/configuration audit: [Phase 3.5 acceptance](../docs/phase3.5/ACCEPTANCE.md)
and [evidence index](../docs/phase3.5/EVIDENCE.md). Historical and current Native
configuration claims are kept separate.

A console harness that exercises Rug.Core pipeline operations through its public
C-ABI (`RugCoreAbi.h`) — the same boundary the C# host uses. It validates OCR
correctness, OCR memory/stability under repetition, and OpenCV template matching.
The `capture` mode additionally unit-tests the internal pure candidate, geometry
sample and QPC helpers; actual WGC marker/resize/DPI evidence is provided by the
[managed capture smoke](Rug.UI.Core.Script.Tests/README.md).
`Rug.Tests.exe capture-lifetime` adds deterministic real-WGC delivery-barrier
tests for in-flight lifetime token removal/replacement (exact bound and distinct
selected capture windows). It compiles the same internal capturer source for a
test-only Config callback; production C-ABI exposes no injection facility.

## Independent input Hook comparison

The standalone [x64 native probe](NativeInputProbe/README.md) compares F8/B with
real Rug.Core input and optionally observes managed diagnostic input in another
process. Run `./tests/run_native_input_probe.ps1 -Mode Test` or `-Mode Human`.
It builds separately, changes no C-ABI, stores no human key sequences and does
not integrate takeover. User runs now include a passing paired session and a
failing opposite order; see [evidence and remaining limits](NativeInputProbe/HookComparison.md).
The [controlled stages](NativeInputProbe/ControlledStages.md) retain native sending
while comparing threads, managed Hooks and [device-class registration/packet processing/delivery](NativeInputProbe/ReceiverRegistrationControl.md).
The runner also builds a [test-only same-process native receiver](NativeInputProbe/NativeReceiverControl.md),
replacing B's keyboard count receiver without changing Rug.Core or the sender.
Its no-managed-Hook control retains B's idle receiver thread and uses A's observers.
The [native callback control](NativeInputProbe/NativeHookCallbackControl.md) retains
B's thread/receiver while selecting a separate callback DLL. The next
[module/send evidence repair](NativeInputProbe/InputEvidenceControl.md) verifies its
owning hmod, native send returns and specific F8/B target down/up before new
order/role controls. Original integrated acceptance remains open.
The next [startup-order control](NativeInputProbe/StartupOrderControl.md) fixes
A-first process order and compares awaited Hook installation against native
receiver startup/registration readiness, without modifying the native binaries.
All three ordered pairs reproduced the observation gap. The next
[separate observer process C](NativeInputProbe/ExternalObserverControl.md) retains
A's Core sender and B's target/native count receiver. Real child-process lifecycle
tests preserve parent registrations; manual three-process acceptance remains pending.
The next [manual B/C Hook order](NativeInputProbe/ManualHookOrderControl.md) holds
process/Raw preparation fixed before the one-shot install commands; real paired
subprocess tests verify clocks, unchanged ownership and clean disposal without AUTO.
The user's nine-log order reversal recovered/missed/recovered all observers.
The next [native B/C hosts](NativeInputProbe/NativeRolesControl.md) preserve A's
sender and existing callback/receiver DLLs. Build with `-Mode Build`, then run
`tests/run_native_role_tests.ps1` for actual no-AUTO A/B/C contract checks.
Original integrated acceptance remains open and automatic takeover stays closed.
That native user run also recovered/missed/recovered without CLR. The next
[Raw owner control](NativeInputProbe/RawOwnerControl.md) fixes Hook order and
compares owner B/C/B while B retains the target/Core. Subprocess tests accept
`-RawOwner B|C`. The user's fixed B-C ownership run was complete in all three
sessions; fixed C-B/owner B-C-B reproduced missing/complete/missing. The next
[target owner control](NativeInputProbe/TargetOwnerControl.md) fixes Core/Raw B,
Hook C-B and moves target B/C/B. Subprocess tests additionally accept
-TargetOwner B|C. The user reproduced missing/complete/missing with target B/C/B.
The next [B Core load control](NativeInputProbe/CoreLoadControl.md) fixes target/
Raw B and Hook C-B, comparing --core-load on/off/on without altering A's sender.
Tests accept -CoreLoad on|off. The user reproduced missing/missing/missing with
Core on/off/on; B's diagnostic load is not necessary. The next
[registration control](NativeInputProbe/RawRegistrationControl.md) fixes B Core
off and compares only keyboard registration on/off/on, preserving the receiver
DLL/thread/window/timer. Tests additionally accept -RawRegistration on|off.
The user reproduced missing/complete/missing with registration on/off/on. The
[DEVNOTIFY control](NativeInputProbe/DeviceNotifyControl.md) kept registration and
INPUTSINK, adding actual registration-call evidence; notification on/off/on
missed in all three sessions. The next
[INPUTSINK control](NativeInputProbe/InputSinkControl.md) keeps registration on
and DEVNOTIFY off, compares sink on/off/on and preserves previous exports/layouts.
Tests accept -InputSink on|off; all 64 subprocess configurations passed. Manual
sink reversal reproduced the gap in all three sessions, including flags zero
with successful registration. The next [native A+B reduction](NativeInputProbe/TwoProcessControl.md)
removes C, retains all five binaries and checks the no-AUTO contract with
`tests/run_native_two_process_tests.ps1`. Manual verification requires two full
A/B logs; the clean user retry reproduced the gap without AUTO interference.
The next [A+B registration control and thread audit](NativeInputProbe/TwoProcessRegistrationControl.md)
retains binaries and receiver infrastructure; the runner accepts
-RawRegistration on|off. The completed A+B ON/OFF/ON reversal recovered Hooks
only in OFF, with complete F8 targets throughout and an unresolved OFF B target
down/up=0/1. The [expert review package](NativeInputProbe/RegistrationReversalReview.md)
records six artifacts, clocks, hashes and next decision gates; no identical rerun
is requested. Raw attribution is NOT COLLECTED and takeover stays closed.

## Layout

```
tests/
├── Rug.Tests.vcxproj        # console exe (Debug/Release × Win32/x64)
├── TestCommon.h / .cpp      # PNG→RugFrame (WinRT), repo/image/model path resolution
├── test_ocr_correctness.cpp # Task 2: dual-engine structured comparison over ocr_*.png
├── test_ocr_stress.cpp      # Task 3: 20× recognize/free per engine + timing + leak check
├── test_template_match.cpp  # Task 4: Rug_MatchTemplate (skips if images absent)
├── test_model_discovery.cpp # model auto-discovery + Rug_CreateOcrEngineById
├── main.cpp                 # dispatch: all | ocr | stress | match | models
├── run_tests.cmd            # one-key build + run
└── test_images/             # put ocr_*.png, tmpl_search.png, tmpl_target.png here
```

## Build

The test project has a **ProjectReference to Rug.Core**, so building it builds the
DLL first and auto-links `Rug.Core.lib`. No OpenCV/ONNX wiring is needed in the
test itself — it only includes `RugCoreAbi.h`.

Both projects use the default `OutDir = $(SolutionDir)$(Platform)\$(Configuration)\`,
so `Rug.Tests.exe` lands in `x64\Debug\` **next to** `Rug.Core.dll` and the DLLs
vcpkg/ONNX deployed there (opencv_world, yaml-cpp, onnxruntime). That is the
"auto-associated DLL" path — no manual copying.

- **In Visual Studio:** open `Rug.slnx`, select **Debug / x64**, right-click
  **Rug.Tests → Build**.
- **One-key CLI:** run `tests\run_tests.cmd` (builds `Rug_Tests` via MSBuild, then
  runs the exe). Pass a mode argument through, e.g. `run_tests.cmd stress`.

## Run

```
x64\Debug\Rug.Tests.exe                    # runs all tests
x64\Debug\Rug.Tests.exe ocr                # correctness only
x64\Debug\Rug.Tests.exe stress             # stress only
x64\Debug\Rug.Tests.exe match              # template match only
x64\Debug\Rug.Tests.exe models             # model discovery + create-by-id
x64\Debug\Rug.Tests.exe ocr 2              # correctness with engine #2 (skip menu)
```

**Engine selection:** `ocr` and `stress` first scan `models/ocr` and print a
numbered menu — `[0] WinRT OCR (system)` plus one entry per discovered Paddle
model — then ask which to use. Pass a second argument (the index) to skip the
prompt; with no console input (piped/CI) it defaults to `[0]` WinRT. In `all`
mode the menu is shown once and reused for both tests.

Paths are resolved from the executable location (it walks up to the directory
containing `Rug.slnx`), so the working directory does not matter.

Real marker/resize validation runs via [managed geometry smoke](Rug.UI.Core.Script.Tests/README.md).

## Prerequisites

- **Images:** see [test_images/README.md](test_images/README.md). Without `ocr_*.png`
  the OCR tests error out; without `tmpl_*.png` the match test prints `[SKIP]`.
- **PP-OCRv6:** requires `Rug.Core` built with `RUG_HAS_ONNX` (i.e. `ONNXRUNTIME_ROOT`
  set at build time) and the model directory `models/ocr/ppocr_v6` populated
  (`det.onnx`, `rec.onnx`, `det.yml`, `rec.yml`). Otherwise the PP-OCR engine
  reports unavailable and the harness still runs WinRT OCR.
- **Template match:** requires `Rug.Core` built with `RUG_HAS_OPENCV` (vcpkg OpenCV);
  otherwise it returns `RUG_ERR_UNSUPPORTED` and the test prints `[SKIP]`.

## What "pass" looks like

- **Correctness:** aligned per-image blocks for the selected engine with
  per-line `Score`, `Box [x,y,w,h]`, and `Text`.
- **Stress:** avg/min/max latency over 20 iterations for the selected engine,
  clean `Rug_DestroyOcrEngine`, no crash (an access violation aborts the run), and
  the CRT leak dump at exit is empty (Debug).
- **Match:** best match `(x, y, w, h)` + `Score` + timing, or `[SKIP]`.
- **Discovery:** lists every bundle under `models/ocr` (id/engine/version),
  creates the first by id, and confirms an unknown id reports model-not-found.

08A-02B adds [observed click tests](Rug.UI.Core.Script.Tests/README.md): deterministic
execution boundaries in both input modes and actual Lua/Gateway/WGC/PostMessage
marker delivery/refusal. `Rug_CheckCaptureGeometry` is checked against live frames,
resize, destroyed identity and unsupported ABI version by the geometry smoke.

## EXIT-01 host process verification

Use [run_host_exit_probe.ps1](run_host_exit_probe.ps1) for empty-plugin startup,
loaded-runtime/dependency versions, natural close, stderr and exit status. Run
`-Configuration Debug -Count 5`, then Release, and `-Viewer -RepeatClose` in both.
The real scenario matrix is the script test host's `--host-exit-ui` entry.
[Shutdown contract](../Rug.UI/Shutdown.md) and [preserved evidence](evidence/host-exit/README.md)
separate functional assertions, resource drain and process exit. Owned timeout
cleanup is a failure, never a substitute for natural exit.

3.5-ENV-01: [Application Control and regression recheck](evidence/environment-recheck/README.md)
separates historical blocks, current security state, rebuilt-process validation
and read-only capture-time counts; current success is not permanent trust acceptance.
