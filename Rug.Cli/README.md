---
id: rug_cli
type: logic_node
inputs: [rug_ui_core]
outputs: []
tags: [cli, plugins, validation, phase5]
---

# Rug.Cli Index (L2)

Standalone .NET 10 console entry point (`rug.exe`, project `Rug.Cli`) for offline
developer tooling. Depends downward only on [Rug.UI.Core](../Rug.UI.Core/README.md);
never starts WinUI, VLM/model services or window bindings.

## 5A-01 — Plugin validation (`rug plugin validate`)

[CliApp](CliApp.cs#class:CliApp) parses `--help` and `rug plugin validate <directory> [--json]`.
[PluginValidator](PluginValidator.cs#class:PluginValidator) directly reuses the host's
[PluginUpdatePipeline](Rug.UI.Core/Services/PluginUpdatePipeline.cs#class:PluginUpdatePipeline)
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

### Internal topology

| Path | Responsibility |
| --- | --- |
| `Program.cs` | UTF-8 (no BOM) console setup and top-level dispatch |
| `CliApp.cs` | Argument parser, `--help`, human-readable & `--json` renderers |
| `PluginValidator.cs` | `PluginUpdatePipeline` adapter, exception-to-diagnostic & line/column resolver |
| `CliModels.cs` | Exit codes, stable error codes, JSON DTOs and serializer options |

Full 5A-01 contract and acceptance record: [docs/phase5/5A-01.md](../docs/phase5/5A-01.md).
