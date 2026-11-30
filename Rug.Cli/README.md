---
id: rug_cli
type: logic_node
inputs: [rug_ui_core]
outputs: []
tags: [cli, plugins, validation, trace, phase5]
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

### Internal topology

| Path | Responsibility |
| --- | --- |
| `Program.cs` | UTF-8 (no BOM) console setup and top-level dispatch |
| `CliApp.cs` | Argument parser, `--help`, human-readable & `--json` renderers for `plugin` and `trace` |
| `PluginValidator.cs` | `PluginUpdatePipeline` adapter, exception-to-diagnostic & line/column resolver |
| `TraceInspector.cs` | Read-only `TraceFileStore.Read` adapter and status/exit-code mapper |
| `CliModels.cs` | Exit codes, stable error codes, JSON DTOs and serializer options |

Full contracts and acceptance records: [docs/phase5/5A-01.md](../docs/phase5/5A-01.md), [docs/phase5/5A-02.md](../docs/phase5/5A-02.md).
