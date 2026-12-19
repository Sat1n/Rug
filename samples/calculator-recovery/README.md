# Windows Calculator Recovery Sample (5D-03)

Real third-party plugin sample demonstrating incident archiving, human intervention (`AwaitingHuman`), host-executed declarative `template_match` verification (`recovery.json`), and exact same-coroutine Lua resumption on Windows Calculator (Standard mode, `144 DPI` / `150%` scale).

## Files

- `plugin/manifest.json`: declares `id=calculator_recovery`, `inputDelivery=Win32SendInput`, permissions `["vision.capture", "vision.match", "input", "timer", "agent"]`.
- `plugin/recovery.json`: declarative visual recovery contract (`schemaVersion: 1`, `type: "template_match"`, `reason: "calculator-display-not-zero"`, `template: "display_0.png"`, `threshold: 0.90`). No plugin ID is hardcoded in `App.xaml.cs`.
- `plugin/main.lua`:
  - **Normal path (`Display is 0`):** verifies exact `0`, locates `key_7.png` on the same frame, submits one `rug.click_observed` click with `guardRegion`, confirms `7` on a fresh frame.
  - **Recovery path (`Display is 70`):** calls `rug.agent.resolve_anomaly('calculator-display-not-zero', ...)`, suspends the Lua coroutine while the host archives the incident and enters `AwaitingHuman` (zero input). After the user clears Calculator to `0` and clicks **Verify recovery**, the host independently captures a fresh frame and matches the immutable `display_0.png` snapshot; upon success, the same Lua coroutine resumes (`init_count=1`, `before_recovery_count=1`, `after_recovery_count=1`, local table preserved), re-captures a fresh frame, submits one observed click with `guardRegion`, and confirms `7`.
- `plugin/display_0.png`, `plugin/key_7.png`, `plugin/display_7.png`: reused from `samples/calculator-minimal/plugin/`.

## Validation

For [5D-04 Webhook acceptance](../../docs/phase5/5D-04.md), use an unpackaged
PowerShell 7.5+ session. The full desktop flow needs the light Calculator theme
matching the supplied templates. `verify-5d04-webhook.ps1 -OnlyNQ` exercises Stop
and host close on two separate held POSTs at display 70. Pause keyboard and mouse
input during desktop runs. [Offline inspection](verify-5d04-offline.ps1#function:Verify-AreaTraces)
uses `-RunDir` and creates a sibling output directory. `test-5d04-offline.ps1 -RunDir <historical-full-run>`
retains the rejected copies separately.

```powershell
.\artifacts\5d01-evidence\published\Rug.Cli\rug.exe plugin validate samples/calculator-recovery/plugin --json
```
