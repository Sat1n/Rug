# Rug (Release Your Game)

[中文文档](README_zh.md)

**Rug** is a modular Windows x64 desktop automation hosting framework built with C++20 (`Rug.Core`) and C# WinUI 3 (`Rug.UI` / `Rug.UI.Core`). It provides an isolated, permission-gated runtime for Lua automation plugins with hardware-accelerated capture, OpenCV template matching, observation-bound input, execution tracing, checkpoint debugging, and human-in-the-loop anomaly recovery.

> **Current Maturity & Scope**: Rug currently targets **Windows 10 (21H2+) / Windows 11 x64** as an unpackaged desktop host and portable release bundle (generated locally via `scripts/publish-rug.ps1`; no public release download link or Authenticode signature is published yet). Core desktop hosting, CLI tooling, hot reload, checkpoint debugging, declarative visual recovery, read-only MCP relay, and opt-in HTTPS Webhook notifications have been verified in Phase 5 acceptance. Optional VLM integration (`Rug.Agent`) and PaddleOCR ONNX inference remain opt-in / not wired into the default portable desktop host.

---

## Documentation Entry Points

| Audience | Start Here | What You Will Find |
| --- | --- | --- |
| **End Users (Windows)** | [User Quick Start (中文)](docs/user/QuickStart.md) · [Plugin Management](docs/user/PluginManagement.md) · [Permissions](docs/user/Permissions.md) · [Recovery](docs/user/Recovery.md) · [Troubleshooting](docs/user/Troubleshooting.md) | Unzipping the portable package, installing bundled Calculator plugins, window binding, explicit authorization, `0 → 7` run, human recovery, and common issues |
| **Plugin Developers** | [Getting Started](docs/plugin-development/GettingStarted.md) · [Lua API Reference](docs/plugin-development/LuaAPI.md) · [Vision](docs/plugin-development/Vision.md) · [Input](docs/plugin-development/Input.md) · [CLI](docs/plugin-development/CLI.md) | Plugin directory layout, `manifest.json` / `ui.json` / `recovery.json`, all 14 real Lua APIs, safe observation-bound clicks, debugging, and examples |
| **AI Coding Agents** | [AI Agent Plugin Development Guide](docs/plugin-development/AI_AGENT_GUIDE.md) | Standalone rules, real `rug.exe` CLI workflow, copy-paste prompt templates, and self-check checklist for Codex / Claude Code / Cursor |
| **Framework Developers** | [Phase 5 Build & SDK Policy](docs/phase5/5-AC-01.md) · [Portable Packaging](docs/phase5/5-AC-02A.md) · [Business Loop Acceptance](docs/phase5/5-AC-02B.md) | Native C++20 + WinUI 3 architecture, `global.json` SDK pinning, native dependency deployment, and release scripts |

---

## Implemented Capabilities & Boundaries

### Implemented & Verified
- **Windows Graphics Capture (WGC)**: Hardware-accelerated window capture (`Rug.Core`), supporting standard capture and opt-in exact bound-window capture (`RUG_EXACT_BOUND_CAPTURE=1`).
- **Vision & OCR**:
  - **OpenCV Template Matching**: Always enabled in `Rug.Core`, exposed via Lua (`rug.find_image`, `rug.wait_image`), DevTools, and CLI (`rug vision match`).
  - **WinRT OCR**: Built-in Windows OCR available via Lua (`rug.ocr`).
- **Safe Software Input (`Win32InputController`)**:
  - Foreground `Win32SendInput` and background `Win32PostMessage` via `rug.click`, `rug.press_key`, and observation-bound `rug.click_observed` (with QPC freshness, window geometry, ROI consistency, and integer `guardRegion` checks).
- **Declarative Native WinUI 3 Plugin UI**: Non-compiled plugin UI rendered natively from `ui.json` (`Page`, `Group`, `SelectorBarGroup`, `Tab`, and 10 card types). *(Note: WebView2 is **not** used in this codebase.)*
- **Sandboxed Lua Runtime & Hot Reload**: Text-only Lua compilation, cooperative instruction watchdog, explicit `manifest.json` permissions, immutable runtime snapshots, UI-only live reload, and "update pending" queuing for running instances.
- **DevTools & Checkpoint Debugging**: Window crosshair binding, frame freeze & ROI export, template matching test, `rug.checkpoint.commit`, arm pause at next checkpoint, step to next checkpoint, and `PausedAtNode` UI highlight.
- **Anomaly Archiving & Declarative Recovery**: `rug.agent.resolve_anomaly` + `recovery.json` (`template_match` validator with non-degenerate PNG check), incident JSON/PNG archiving, human `Return control` + `Verify recovery` to resume the original suspended Lua coroutine.
- **Execution Traces & CLI (`cli\rug.exe`)**: Local trace recording, read-only `TraceViewerPage`, and self-contained CLI supporting `plugin validate`, `vision match`, and `trace inspect` with `--json` output.
- **Read-Only MCP & Opt-In Webhook**:
  - **MCP (`Rug.Mcp` / `mcp-relay\Rug.Mcp.Relay.exe`)**: Disabled by default; per-user one-time named-pipe grants (60s TTL) exposing 3 read-only tools (`rug_list_plugins`, `rug_list_instances`, `rug_get_instance`).
  - **Webhook**: Disabled by default; in-memory HTTPS-only endpoint per session, allowlisted event payloads, optional `429`/`503` retry (up to 3 attempts within 15s budget).

### Experimental / Opt-In / Not Implemented
- **VLM (`Rug.Agent`)**: `VlmRequestService` and `LlamaCppRouterProvider` are implemented and verified against controlled local `llama.cpp` fixtures, but **not wired into `Rug.UI` startup by default**; streaming, tool execution, and external cloud VLM providers are not implemented.
- **PaddleOCR (ONNX Runtime)**: Optional build-time feature (`ONNXRUNTIME_ROOT` + `models/ocr/`). Not bundled in the portable x64 release package (`rug.ocr` defaults to WinRT OCR).
- **Hardware Input (`HardwareKmbox`)**: Skeleton only (`RUG_ERR_UNSUPPORTED`).
- **CLI OCR Subcommand**: Not implemented (`rug.exe` only provides `plugin validate`, `vision match`, and `trace inspect`).

---

## Portable Release vs. Source Build Requirements

| Requirement | Running the Portable Release (`Rug-1.0.0-win-x64.zip`) | Building from Source (Repository) |
| --- | --- | --- |
| **OS** | Windows 10 (21H2+) or Windows 11 (x64) | Windows 10 (21H2+) or Windows 11 (x64) |
| **.NET / WinUI Runtime** | **Bundled** (self-contained .NET 10 + Windows App SDK 1.6 + VC++ Release CRT) | .NET SDK `11.0.101` (pinned via `global.json`, targeting `net10.0` / `net10.0-windows10.0.22621.0`) |
| **C++ / Native Deps** | **Bundled** (`Rug.Core.dll`, OpenCV 4.12, yaml-cpp, libpng, libjpeg-turbo, zlib) | Visual Studio 2022 / Build Tools (C++ & .NET Desktop workloads), Windows SDK `10.0.22621.0`, vcpkg `x64-windows` |
| **Optional** | — | `ONNXRUNTIME_ROOT` (only if building PaddleOCR support) |

---

## Repository Architecture

```text
Rug/
├── Rug.Core/                  # C++20 native core (WGC capture, OpenCV match, WinRT/Paddle OCR, Win32 input, C-ABI)
├── Rug.UI/                    # WinUI 3 desktop host application
├── Rug.UI.Core/               # C# host services (LuaRuntime, TaskScheduler, ObservedClick, Checkpoint, Recovery, Trace)
├── Rug.Cli/                   # Self-contained CLI (`rug.exe`: plugin validate, vision match, trace inspect)
├── Rug.Mcp/                   # Read-only MCP inspection server (3 tools)
├── Rug.Mcp.Relay/             # Stdio-to-named-pipe relay (`Rug.Mcp.Relay.exe`)
├── Rug.Agent/                 # Optional VLM client & recovery executor (not wired into default UI host)
├── samples/                   # Bundled sample plugins (`calculator-minimal`, `calculator-recovery`)
├── scripts/                   # Release packaging script (`publish-rug.ps1`)
├── tests/                     # Automated & acceptance verification scripts
└── docs/                      # User guides, plugin development docs, AI Agent guide, and phase acceptance records
```

## License

This project is licensed under the [MIT License](LICENSE).
