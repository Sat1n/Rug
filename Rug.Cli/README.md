---
id: rug_cli
type: logic_node
inputs: [rug_ui_core]
outputs: []
tags: [cli, plugins, validation, trace, vision, phase5]
---

# Rug.Cli Index (L2)

Standalone .NET 10 console entry point (`rug.exe`, project `Rug.Cli`) for offline
developer tooling. Depends downward only on [Rug.UI.Core](../Rug.UI.Core/README.md);
never starts WinUI, VLM/model services or window bindings.

## 5A-01 — Plugin validation (`rug plugin validate`)

[CliApp](CliApp.cs#class:CliApp) parses `--help` and `rug plugin validate <directory> [--json]`.
[PluginValidator](PluginValidator.cs#class:PluginValidator) directly reuses the host's
[PluginUpdatePipeline](../Rug.UI.Core/Services/PluginUpdatePipeline.cs#class:PluginUpdatePipeline)
(`PrepareAsync` + `ValidateAsync`) to check `manifest.json`, optional `config.json`,
optional `ui.json` ([SchemaParser](../Rug.UI.Core/Schema/SchemaParser.cs#class:SchemaParser)),
declared entry presence and compile-only Lua loading (`Lua.LoadString`), preserving all
host file-scope, symlink and size limits (1 MiB/file, 4 MiB/candidate, 128 files, 128
directories, depth 8, 4096 entries). No Lua chunk or lifecycle hook is executed.

### Commands

```powershell
rug --help
rug plugin validate <directory>
rug plugin validate <directory> --json
```

### Exit code contract ([CliExitCodes](CliModels.cs#class:CliExitCodes))

| Code | Meaning |
| --- | --- |
| `0` | Validation passed (or `--help` displayed) |
| `1` | Plugin content, schema, entry, Lua syntax or candidate limits invalid |
| `2` | Command usage error (missing/unknown command, bad flag, missing/extra argument) |
| `3` | Read or runtime environment failure (directory missing, path is a file, IO/runtime error) |

### JSON contract (`--json`, [PluginValidationReport](CliModels.cs#class:PluginValidationReport))

With `--json`, stdout emits exactly one UTF-8 (no BOM) JSON object with `schemaVersion: 1`:
- `schemaVersion`: `1`
- `command`: `"plugin.validate"`
- `ok`: `true | false`
- `exitCode`: `0 | 1 | 2 | 3`
- `targetDirectory`: normalized full path or `null`
- `plugin`: `{ id, name, version, entry, targetProcess, permissions, contentVersion, runtimeVersion, files: { captured, luaCompiled, hasConfig, hasUi } }` on success, `null` on failure
- `diagnostics`: array of `{ severity, code, stage, file, line, column, message }` where `file` is plugin-relative (`/`) and `line`/`column` are 1-based integers computed strictly from the first-read captured snapshot when reliably locatable (otherwise `null`, never re-reading disk). First version stops on the first error.

## 5A-02 — Offline trace inspection (`rug trace inspect`)

[CliApp](CliApp.cs#class:CliApp) parses `rug trace --help` and
`rug trace inspect --root <directory> --session <GUID> --trace <GUID> [--operation-id <GUID>] [--after-sequence <n>] [--limit <n>] [--json]`.
[TraceInspector](TraceInspector.cs#class:TraceInspector) directly reuses the host's
[TraceFileStore.Read](../Rug.UI.Core/Services/TraceFileStore.cs#class:TraceFileStore)
in strict read-only mode (never writes, repairs, locks or seals trace files).
Pagination defaults to `100` events per page (max `256`); `--after-sequence` is an
exclusive cursor and callers resume with `page.nextSequence`.

### Integrity vs. business outcome

File integrity (`readStatus`: `Valid`, `Incomplete`, `Corrupt`, `UnsupportedFormat`,
`NotFound`, `CapacityExceeded`) is presented separately from task/operation business
outcomes. A `Valid` trace may still record denied authorizations, rejected requests,
failed operations, uncertain outcomes, cleanup failures or unknown (`null`) fields.
An `Incomplete` trace returns its verified event prefix while marking incompleteness
explicitly. Missing values stay unknown rather than being fabricated.

### Status-to-exit-code contract

| Exit code | `readStatus` / condition | Stable error code(s) |
| --- | --- | --- |
| `0` | `Valid` (including 0 matched events under `--operation-id`, or business failures recorded inside a valid trace); `--help` | *(none)* |
| `1` | `Incomplete` (verified prefix returned), `Corrupt`, `UnsupportedFormat`, `CapacityExceeded` | `TRACE_INCOMPLETE`, `TRACE_CORRUPT`, `TRACE_UNSUPPORTED_FORMAT`, `TRACE_CAPACITY_EXCEEDED` |
| `2` | Command usage or parameter error (missing/duplicate/unknown option, bad GUID, `--after-sequence < 0`, `--limit` outside `1..256`) | `CLI_USAGE_ERROR` |
| `3` | `NotFound` (trace missing, root missing, root is a file) or IO/runtime failure | `TRACE_NOT_FOUND`, `TRACE_ROOT_NOT_FOUND`, `TRACE_ROOT_NOT_DIRECTORY`, `TRACE_IO_READ_FAILED`, `RUNTIME_ERROR` |

### JSON contract (`--json`, [TraceInspectReport](CliModels.cs#class:TraceInspectReport))

With `--json`, stdout emits exactly one UTF-8 (no BOM) JSON object (`schemaVersion: 1`,
`command: "trace.inspect"`) and stderr is empty:
- `schemaVersion`, `command`, `ok`, `exitCode`
- `query`: `{ root, sessionId, traceId, operationId, afterSequence, limit }`
- `readStatus`: `Valid | Incomplete | Corrupt | UnsupportedFormat | NotFound | CapacityExceeded | null`
- `integrity`: `{ status, complete, fromDisk, sessionDroppedEvents, diagnostic, note }`
- `summary`: host `TraceSummary` or `null`
- `page`: `{ returned, afterSequence, limit, nextSequence, hasMore }`
- `events`: array of host `ExecutionTraceEvent` records (enum names serialized as strings, missing fields serialized as `null`)
- `diagnostics`: array of `{ severity, code, stage, file, line, column, message }`

### Declarative recovery validation (`recovery.json`, 5D-03)

When a plugin includes an optional `recovery.json` (`schemaVersion: 1`, `validators` array of `template_match` entries), `rug plugin validate --json` validates it through the shared `PluginUpdatePipeline` (exit `1` on failure, `stage: "recovery"`), reporting stable codes: `RECOVERY_JSON_INVALID` (with line/column), `RECOVERY_SCHEMA_INVALID`, `RECOVERY_VALIDATOR_TYPE_UNSUPPORTED`, `RECOVERY_SCENARIO_DUPLICATE`, `RECOVERY_TEMPLATE_PATH_INVALID`, `RECOVERY_TEMPLATE_MISSING`, `RECOVERY_TEMPLATE_INVALID`, `RECOVERY_TEMPLATE_DEGENERATE` (constant RGB / zero-variance / alpha-only-varying templates under `cv::IMREAD_COLOR`), and `RECOVERY_THRESHOLD_INVALID` (including `float` underflow such as `1e-60`). Plugins without `recovery.json` remain unaffected.

## 5A-03 — Fixed-image template matching (`rug vision match`)

[CliApp](CliApp.cs#class:CliApp) parses `rug vision --help` and
`rug vision match --image <screenshot.png> --template <template.png> [--roi <x,y,width,height>] [--threshold <0..1>] [--json]`.
[VisionMatcher](VisionMatcher.cs#class:VisionMatcher) reads each input PNG once into a
bounded immutable byte snapshot, validates file size, IHDR dimensions, chunk ordering/CRC-32,
IDAT zlib stream, and every scanline filter byte (`0..4`) on that snapshot in managed code,
and passes those exact validated bytes to
[TemplateMatchService.MatchPngBytesAsync](../Rug.UI.Core/Services/TemplateMatchService.cs#class:TemplateMatchService)
(`Rug.Core.dll` / OpenCV) without re-opening user paths. Default threshold is `0.8`. ROI uses original-image physical
pixels and must fit completely inside the image; returned hit boxes (`x`, `y`, `width`,
`height`) are always in original-image physical pixels with ROI offset applied once.

### Image & capacity limits

| Boundary | Limit |
| --- | --- |
| PNG file size | `16 MiB` (`16,777,216` bytes) per input file |
| Max dimension per side | `8,192` px (`width <= 8192`, `height <= 8192`) |
| Decoded pixel budget | `16,777,216` pixels (`64 MiB` BGRA8, aligned with `ObservationLimits.MaxFrameBytes`) |
| Native match result ceiling | `64` hits (`ITemplateMatchService.ResultCapacity`); reaching `64` sets `reachedResultLimit: true`, populates `limitWarning`, and adds warning diagnostic `MATCH_RESULT_LIMIT_REACHED` |

### Windows x64 local run & native dependencies

`Rug.Cli.csproj` embeds [app.manifest](app.manifest) (`activeCodePage=UTF-8` so OpenCV
`cv::imread` resolves UTF-8/Chinese paths cleanly on Windows 10 1903+/11) and copies the
Windows x64 native runtime DLLs from `../x64/$(Configuration)/` (excluding test-only
`Rug.Native*.dll`) into both build (`bin/x64/<Cfg>/net10.0/`) and `dotnet publish` output
directories. Required native DLLs alongside `rug.exe`:
- **Release x64:** `Rug.Core.dll`, `opencv_world4.dll`, `yaml-cpp.dll`, `onnxruntime.dll`,
  `onnxruntime_providers_shared.dll`, `libpng16.dll`, `z.dll`, `jpeg62.dll` (plus standard
  MSVC x64 C++ Redistributable).
- **Debug x64:** `Rug.Core.dll`, `opencv_world4d.dll`, `yaml-cppd.dll`, `onnxruntime.dll`,
  `onnxruntime_providers_shared.dll`, `libpng16d.dll`, `zd.dll`, `jpeg62.dll` (plus Visual
  Studio Debug CRT).

### Exit code contract (`rug vision match`)

| Exit code | Outcome / condition | Stable diagnostic code(s) |
| --- | --- | --- |
| `0` | Match completed: `result: "Matched"` or `result: "NoMatch"` (0 hits); `--help` | *(none, or warning `MATCH_RESULT_LIMIT_REACHED` at 64 hits)* |
| `1` | Corrupt/non-PNG file, file size or decoded pixel limit exceeded, or ROI outside image bounds | `IMAGE_INVALID`, `TEMPLATE_INVALID`, `IMAGE_FILE_TOO_LARGE`, `TEMPLATE_FILE_TOO_LARGE`, `IMAGE_PIXELS_EXCEEDED`, `TEMPLATE_PIXELS_EXCEEDED`, `ROI_OUT_OF_BOUNDS` |
| `2` | Command usage error (missing/duplicate/unknown flag, missing option value before flag, malformed ROI, invalid threshold) | `CLI_USAGE_ERROR` |
| `3` | Image/template missing or is a directory, native DLL/OpenCV missing, or IO/runtime failure | `IMAGE_FILE_NOT_FOUND`, `TEMPLATE_FILE_NOT_FOUND`, `IMAGE_PATH_NOT_FILE`, `TEMPLATE_PATH_NOT_FILE`, `NATIVE_DEPENDENCY_MISSING`, `NATIVE_MATCH_FAILED`, `VISION_IO_READ_FAILED`, `RUNTIME_ERROR` |

### JSON contract (`--json`, [VisionMatchReport](CliModels.cs#class:VisionMatchReport))

With `--json`, stdout emits exactly one UTF-8 (no BOM) JSON object (`schemaVersion: 1`,
`command: "vision.match"`) and stderr is empty:
- `schemaVersion`, `command`, `ok`, `exitCode`, `result` (`"Matched" | "NoMatch" | "Error"`)
- `query`: `{ image, template, roi, threshold }`
- `image`, `template`: `{ width, height }` or `null`
- `effectiveRoi`: `{ x, y, width, height }` in original physical pixels (or `null` on error)
- `threshold`, `coordinateSpace` (`"image-physical-pixels"`), `matchCount`, `resultCapacity` (`64`), `reachedResultLimit`, `limitWarning`, `limits`
- `matches`: array of `{ x, y, width, height, score }` in original-image physical pixels
- `diagnostics`: array of `{ severity, code, stage, file, line, column, message }`

### Internal topology

| Path | Responsibility |
| --- | --- |
| `Program.cs` | UTF-8 (no BOM) console setup and top-level dispatch |
| `CliApp.cs` | Argument parser, `--help`, human-readable & `--json` renderers for `plugin`, `trace`, and `vision` |
| `PluginValidator.cs` | `PluginUpdatePipeline` adapter, exception-to-diagnostic & line/column resolver |
| `TraceInspector.cs` | Read-only `TraceFileStore.Read` adapter and status/exit-code mapper |
| `VisionMatcher.cs` | Adapter over `Rug.UI.Core`'s shared `PngSnapshotValidator` and `TemplateMatchService`, ROI check, and `OPENCV_LOG_LEVEL=SILENT` guard (preventing OpenCV Debug INFO stdout leaks) |
| `NativeStderrScope.cs` | CLI native-boundary guard redirecting Win32 `STD_ERROR_HANDLE` and loaded UCRT (`ucrtbase.dll`/`ucrtbased.dll`) fd 2 to `NUL` during native OpenCV/libpng calls, then flushing and restoring stderr cleanly |
| `CliModels.cs` | Exit codes, stable error codes, JSON DTOs and serializer options |
| `app.manifest` | Windows UTF-8 activeCodePage manifest for native OpenCV path handling |

Full contracts and acceptance records: [docs/phase5/5A-01.md](../docs/phase5/5A-01.md), [docs/phase5/5A-02.md](../docs/phase5/5A-02.md), [docs/phase5/5A-03.md](../docs/phase5/5A-03.md).
