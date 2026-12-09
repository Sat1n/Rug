---
id: rug_calculator_minimal_sample
type: logic_node
inputs: [rug_ui_core, rug_ui, rug_cli]
outputs: []
tags: [sample, calculator, wgc, ocr, observed-click, trace, phase5]
---

# Windows 计算器最小闭环样例 — 5D-01

面向正式 **Release x64** 发布产物（`Rug.UI.exe` 与 `rug.exe`）的最小外部应用闭环插件。目标应用为标准模式 Windows 计算器：

- **正例**：初始完整显示为 `0`（全宽 `440×66` `display_0.png` 匹配，排除 `70`、`10` 等含 `0` 非零值）→ 视觉定位键盘 `7` 键中心（`key_7.png` 匹配）→ 仅提交一次观察绑定输入 `rug.click_observed`（`Win32SendInput` / `roi-consistency-sendinput-v1`）→ 在点击后捕获的新帧（`frameId != source.frameId`）上再次匹配全宽 `440×66` `display_7.png` 确认完整显示为 `7` 且 `display_0.png` 消失。
- **反例**：初始显示非 `0`（例如 `7` 或含 `0` 的多位数 `70`）→ 插件直接拒绝并记录原因 `rejected_unexpected_initial_display`，不提交任何输入；若匹配后场景变化导致 `roi-consistency-sendinput-v1` 校验失败，亦拒绝点击且零输入。

## 插件文件

- [manifest.json](plugin/manifest.json)：声明 `id=calculator_minimal`、`targetProcess=ApplicationFrameHost`、`inputDelivery=Win32SendInput` 与 4 项最小权限（`vision.capture`、`vision.match`、`input`、`timer`）。
- [main.lua](plugin/main.lua)：无硬编码按键坐标、无重试点击、无旧 `rug.click` 回退；点击坐标严格来自 `key_7.png` 匹配框中心并通过 `rug.click_observed` 提交。
- `display_0.png`（`440×66`）、`display_7.png`（`440×66`）、`key_7.png`（`32×39`）：144 DPI（150%）标准模式计算器视觉模板。
- [ui.json](plugin/ui.json)：最小只读说明页。

## 复现步骤（Release x64 发布产物）

1. 发布正式 Release x64 宿主与 CLI：
   ```powershell
   dotnet publish Rug.Cli/Rug.Cli.csproj -c Release -p:Platform=x64 -o artifacts/5d01-evidence/published/Rug.Cli
   dotnet publish Rug.UI/Rug.UI.csproj -c Release -p:Platform=x64 -o artifacts/5d01-evidence/published/Rug.UI
   ```
2. 使用发布版 `rug.exe` 离线校验插件：
   ```powershell
   .\artifacts\5d01-evidence\published\Rug.Cli\rug.exe plugin validate samples/calculator-minimal/plugin --json
   ```
3. 将 `samples/calculator-minimal/plugin` 复制到隔离的 `RUG_PLUGINS_ROOT\calculator_minimal`，同时设置隔离的 `RUG_TRACE_ROOT`、`RUG_CHECKPOINT_ROOT`、`RUG_ANOMALY_ROOT`、`LocalSettingsOptions__ApplicationDataFolder` 以及 `RUG_EXACT_BOUND_CAPTURE=1`，启动发布版 `Rug.UI.exe`。
4. 打开标准模式 Windows 计算器并清零为 `0`；在 WinUI 开发工具中拖放准星绑定计算器窗口，选中 `calculator_minimal` 插件，通过现有界面显式授权并启动。
5. 反例：将计算器置为非 `0` 后再次启动同一插件，确认未产生输入调用。
6. 使用发布版 `rug.exe` 离线检查正反两例轨迹：
   ```powershell
   .\artifacts\5d01-evidence\published\Rug.Cli\rug.exe trace inspect --root <traceRoot> --session <sessionId> --trace <traceId> --json
   ```

完整验收记录与证据哈希见 [docs/phase5/5D-01.md](../../docs/phase5/5D-01.md)。
