# Windows 计算器声明式恢复样例（`calculator-recovery`）

本样例面向 Rug Windows x64 便携发行包（`Rug.UI.exe` 与 `cli\rug.exe`），在 `calculator-minimal` 基础上演示**事故归档、人工接管（`AwaitingHuman`）、宿主执行声明式模板验证（`recovery.json`）以及原 Lua 协程继续执行**。

## 插件文件

- [manifest.json](plugin/manifest.json)：声明 `id=calculator_recovery`、`targetProcess=ApplicationFrameHost`、`inputDelivery=Win32SendInput`，权限 `["vision.capture", "vision.match", "input", "timer", "agent"]`。
- [recovery.json](plugin/recovery.json)：声明式视觉恢复契约（`schemaVersion: 1`、`type: "template_match"`、`reason: "calculator-display-not-zero"`、`template: "display_0.png"`、`threshold: 0.90`）。
- [main.lua](plugin/main.lua)：
  - **正常路径（显示 `0`）**：同帧验证 `0` 与定位 `7` 键，提交一次带 `guardRegion` 的 `rug.click_observed`，新帧确认 `7`。
  - **异常恢复路径（显示非 `0`，如 `70`）**：调用 `rug.agent.resolve_anomaly("calculator-display-not-zero", ...)` 挂起当前 Lua 协程，宿主归档事故 JSON 与 PNG 并进入 `AwaitingHuman`（0 次输入）。人工将计算器清零为 `0`、点击 **交还控制（Return control）** 并点击 **验证恢复（Verify recovery）** 通过后，**同一条挂起的 Lua 协程继续执行**（局部变量与计数完整保留），重新捕获新帧并完成 `0 → 7`。
- `plugin/display_0.png`、`plugin/display_7.png`、`plugin/key_7.png`：浅色主题（Light）、144 DPI（150%）、标准模式视觉模板。
- [ui.json](plugin/ui.json)：原生 WinUI 3 只读说明页。

## 在便携发行包中运行

以下操作在便携包根目录执行，无需安装开发工具：

1. 离线静态校验插件（同时校验 `recovery.json` 与模板非退化性）：
   ```powershell
   .\cli\rug.exe plugin validate .\samples\calculator-recovery\plugin --json
   ```
2. 将 `samples\calculator-recovery\plugin` 复制到 `%LOCALAPPDATA%\Rug\plugins\calculator-recovery\`。
3. 在便携包根目录通过 PowerShell 设置**进程级环境变量** `RUG_EXACT_BOUND_CAPTURE=1` 启动 `Rug.UI.exe`（若此前已双击打开，请先关闭后重启；计算器需为**浅色主题（Light）**、**150% DPI（144 DPI）**、标准模式）：
   ```powershell
   Set-Location '<你的便携包解压目录>'
   $env:RUG_EXACT_BOUND_CAPTURE = '1'
   .\Rug.UI.exe
   ```
   随后在「开发工具」绑定 Windows 计算器窗口。
4. 将计算器置为 `70`，切换到 **Windows Calculator recovery loop**，点击「启动绑定任务」并显式点击「允许权限」：
   - 观察任务进入等待人工恢复状态，并在事故目录（默认 `<当前工作目录>\logs\anomalies`，可通过 `$env:RUG_ANOMALY_ROOT` 覆盖）生成成对 `.json` 与 `.png`。
   - 先将计算器清零为 `0`，点击 **交还控制（Return control）** 确认出现「自动化可用」（此时仍保持等待，0 次点击），再点击 **验证恢复（Verify recovery）**，确认原协程继续执行并完成 `0 → 7`（点击瞬间前台 `Win32SendInput` 会短暂占用鼠标；随时可点击「停止实例」退出）。

详细恢复机制见 [人工介入与异常恢复](../../docs/user/Recovery.md) 与 [声明式异常恢复](../../docs/plugin-development/Recovery.md)。
