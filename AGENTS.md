---
id: rug_root
type: logic_node
inputs: []
outputs: [rug_core, rug_ui_core, rug_agent, rug_mcp, rug_cli, rug_ui, rug_poc]
tags: [root, panorama]
---

# AGENTS.md — Rug Panorama (L1)

> Supreme behavioral spec: [BLUEPRINT.md](BLUEPRINT.md). This file is the **L1
> root panorama only** — global architecture, tech stack, directory topology.
> Implementation rules live in the L2 module indexes linked in §6.

## 1. System Overview

Rug is a desktop automation hosting framework that drives ordinary Windows
applications through visual perception and humanized input. It captures target
windows, reads on-screen text, and issues mouse/keyboard actions, exposing the
pipeline to scripts, plugins and AI agents. It serves automation authors who need
UI-level control without touching protected process internals.

## 2. Technology Stack & Rationale

* **Native core:** C++20 (`/utf-8`) — direct WinRT access to Windows.Graphics.Capture
  (WGC) and Windows.Media.Ocr plus low-level input synthesis, exported over a C-ABI.
* **Host / UI:** C# WinUI 3 + CommunityToolkit.Mvvm — desktop shell, dynamic
  JSON-Schema/WebView2 UI, async orchestration of native calls.
* **Scripting:** Lua runtime — sandboxed plugin/automation logic behind a permission gate.
* **Interop:** `extern "C"` C-ABI — stable boundary between the C++ core and the managed host.

## 3. Directory Topology

```text
Rug/
├── AGENTS.md        # This file: L1 panorama
├── BLUEPRINT.md     # Meta-specification (immutable rules)
├── Rug.slnx         # Solution (x64 / x86 / arm64)
├── Rug.Core/        # C++20 DLL — WGC, OCR, input, C-ABI    (L2: Rug.Core/README.md)
├── Rug.UI.Core/     # C# host logic — scheduler, plugins, Lua (L2: Rug.UI.Core/README.md)
├── Rug.Agent/       # Bounded VLM service and providers       (L2: Rug.Agent/README.md)
├── Rug.Mcp/         # Host-scoped read-only inspection       (L2: Rug.Mcp/README.md)
├── Rug.Mcp.Relay/   # Standalone Windows stdio relay         (L2: Rug.Mcp/README.md)
├── Rug.Cli/         # .NET 10 offline CLI (`rug`)            (L2: Rug.Cli/README.md)
├── Rug.UI/          # C# WinUI 3 app — views, VMs, P/Invoke   (L2: Rug.UI/README.md)
├── Rug.Poc/         # C++ sandbox — pipeline validator        (L2: Rug.Poc/README.md)
└── tests/           # Rug.Core C-ABI test harness             (see tests/README.md)
```

## 4. Top-Level Data Flow

```text
[Target Window]
      │ WGC capture
      ▼
[Rug.Core]  SoftwareBitmap ─> [WinRT OCR] ─> normalized coords ─> [InputController] ─> [OS input]
      ▲
      │ C-ABI (int32_t codes + owned buffers)
[Rug.UI / Rug.UI.Core]  orchestrate · script · render UI
```

## 5. Architectural Rules & Constraints (global)

1. **Layering / dependency direction:** `Rug.UI` → `Rug.Agent` → `Rug.UI.Core` → `Rug.Core`
   (the UI also consumes existing Core services directly).
   Native code never depends on managed code; all cross-boundary traffic goes
   through the C-ABI.
2. **Compliance:** no kernel anti-cheat bypass, no memory hacking, no automated
   CAPTCHA solving. Automation relies solely on visual perception and humanized input.
3. **Boundary discipline:** the C-ABI contract and memory-ownership rules are owned
   by [Rug.Core L2](Rug.Core/README.md); the single managed P/Invoke boundary lives
   in `Rug.UI.Core/Native/` and its restriction is owned by
   [Rug.UI.Core L2](Rug.UI.Core/README.md). `Rug.UI` consumes services, never P/Invokes.
4. **Zero documentation rot:** L3 changes and their L2 doc updates land in the same
   commit (BLUEPRINT §4 / §6).

## 6. Sub-Domain Indexes (L2)

* **Rug.Core** — native pipeline + C-ABI: [Rug.Core/README.md](Rug.Core/README.md)
* **Rug.UI.Core** — host logic, Lua, plugins: [Rug.UI.Core/README.md](Rug.UI.Core/README.md)
* **Rug.Agent** — VLM request service and provider adapters: [Rug.Agent/README.md](Rug.Agent/README.md)
* **Rug.Mcp** — host-scoped inspection over stdio: [Rug.Mcp/README.md](Rug.Mcp/README.md)
* **Rug.Cli** — offline developer CLI (`rug`): [Rug.Cli/README.md](Rug.Cli/README.md)
* **Rug.UI** — WinUI 3 shell + P/Invoke: [Rug.UI/README.md](Rug.UI/README.md)
* **Rug.Poc** — validator sandbox: [Rug.Poc/README.md](Rug.Poc/README.md)

## 7. Roadmap (navigation aid)

* **Phase 3.5 acceptance:** [stage matrix, evidence and PR draft](docs/phase3.5/ACCEPTANCE.md)
  records the current baseline and retained limits; historical task evidence remains unchanged.

* **Phase 1 foundation:** `Rug.Core` decoupling — `WgcCapturer`, `WinRtOcr`, `InputController`, C-ABI.
* **Phase 2:** `Rug.UI.Core` host logic — Lua runtime, `TaskScheduler`, permission interceptor.
* **Phase 3:** JSON-Schema dynamic UI, `CommandBus`, hot reload.
* **Phase 4:** [VLM and controlled recovery](Rug.Agent/README.md),
  [read-only MCP inspection](Rug.Mcp/README.md) and optional
  [anomaly notifications](Rug.UI.Core/Notifications.md), including a
  fixed-target webhook adapter and [host enable/revoke wiring](docs/phase4/4C-02B.md).
  The application registers one shared host notification entry, disabled by
  default; no sink is created until a trusted host enables one HTTPS destination.
  [4C-02C](docs/phase4/4C-02C.md) adds the Settings area that drives that
  entry through a host-owned service; the address lasts for the run only.
* **Phase 5:** [5A-01 CLI plugin validation](docs/phase5/5A-01.md) (`rug plugin validate`) reuses `PluginUpdatePipeline` offline without executing Lua; [5A-02 CLI offline trace inspection](docs/phase5/5A-02.md) (`rug trace inspect`) reuses `TraceFileStore.Read` read-only with pagination, operation filtering and integrity/outcome separation; [5A-03 CLI fixed-image template matching](docs/phase5/5A-03.md) (`rug vision match`) reuses `TemplateMatchService` (`Rug.Core.dll`/OpenCV) over local PNGs with physical-pixel ROI, bounded PNG validation and standalone x64 native deployment; [5B-01 DevTools freeze-frame & ROI export](docs/phase5/5B-01.md) adds immutable displayed-frame freeze, any-direction physical-pixel ROI selection (`--roi` copy), overlay-free lossless PNG export (`FileSavePicker`) and generation-fenced lifecycle cleanup verified end-to-end with `rug vision match`; [5B-02 DevTools frozen-frame template matching](docs/phase5/5B-02.md) reuses `TemplateMatchService` and `PngSnapshotValidator` for full-frame and non-zero ROI matching directly over frozen pixels with resize-aligned Lime Green overlays, 64-result cap warning, single-concurrency native serialization, generation-fenced invalidation/shutdown drain, and CLI parity verification; [5B-03 Trace Viewer operation replay](docs/phase5/5B-03.md) adds one-click read-only **「查看本次操作」** step-by-step replay (`sequence` order, previous/next/load-more pagination, query-generation stale fencing, and separated structured evidence vs raw JSON without fabricating missing fields) cross-verified against `rug trace inspect --operation-id` while keeping live target input counts and historical files unchanged; [5C-01 Pause at next verified checkpoint](docs/phase5/5C-01.md) adds a trusted WinUI host one-shot pause (**「在下一个检查点暂停」**) bound to full `RunIdentity` that accepts only post-arm committed checkpoints, drains actual checkpoint/input/Lua work before stopping the coroutine ahead of Lua result consumption, displays node name and submission sequence (`WaitingCheckpoint` / `Pausing` / `PausedAtNode`), and resumes the original Lua coroutine (locals, config snapshot, single `on_init`) via existing **「恢复」**; [5C-03 Checkpoint node highlight](docs/phase5/5C-03.md) adds a read-only host node/sequence highlight pill in `MainWindow` that highlights `已暂停 · <NodeId> · #<Seq>` (`ItemStatus="highlighted"`) solely on confirmed `PausedAtNode` snapshots, updates across repeated node hits, clears on waiting/stepping/draining/timeout/ordinary-pause/resume/switch/terminal/close transitions, and fences stale `RunIdentity`/`Revision` callbacks without touching `Rug.UI.Core`; WebView2 container and demo polish follow in later units.
