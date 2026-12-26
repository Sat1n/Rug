# Windows 计算器最小闭环样例（`calculator-minimal`）

本样例面向 Rug Windows x64 便携发行包（`Rug.UI.exe` 与 `cli\rug.exe`），演示标准模式 Windows 计算器的最小安全闭环：

- **正例**：初始完整显示为 `0`（全宽 `440×66` `display_0.png` 匹配，排除 `70`、`10` 等含 `0` 非零值）→ 在**同一帧**定位 `7` 键中心（`key_7.png`）→ 仅提交一次带 `guardRegion` 的观察绑定输入 `rug.click_observed`（`Win32SendInput` / `roi-consistency-sendinput-v1`）→ 在点击后捕获的新帧（`frameId != source.frameId`）上确认完整显示变为 `7` 且 `display_0.png` 消失。
- **反例**：初始显示非 `0`（例如 `7` 或 `70`）→ 插件直接拒绝并记录原因 `rejected_unexpected_initial_display`，保证 **0 次输入**；若匹配后点击前显示区发生变化，宿主直接返回 `SceneChanged` 且 **0 次输入**。

## 插件文件

- [manifest.json](plugin/manifest.json)：声明 `id=calculator_minimal`、`targetProcess=ApplicationFrameHost`、`inputDelivery=Win32SendInput` 与 4 项最小权限（`vision.capture`、`vision.match`、`input`、`timer`）。
- [main.lua](plugin/main.lua)：无硬编码按键坐标、无盲目重试、无裸 `rug.click` 回退。
- `plugin/display_0.png`（`440×66`）、`plugin/display_7.png`（`440×66`）、`plugin/key_7.png`（`32×39`）：在浅色主题（Light）、144 DPI（150%）、标准模式下采集的视觉模板。
- [ui.json](plugin/ui.json)：原生 WinUI 3 只读说明页。

## 在便携发行包中运行

以下所有命令均在便携包根目录（含 `Rug.UI.exe` 与 `cli\rug.exe`）下执行，无需安装开发工具：

1. 离线静态校验插件（不执行 Lua）：
   ```powershell
   .\cli\rug.exe plugin validate .\samples\calculator-minimal\plugin --json
   ```
2. 将 `samples\calculator-minimal\plugin` 复制到插件目录 `%LOCALAPPDATA%\Rug\plugins\calculator-minimal\`（确保 `manifest.json` 位于该文件夹第一层）。
3. 以**进程级环境变量** `RUG_EXACT_BOUND_CAPTURE=1` 在便携包根目录启动 `Rug.UI.exe`（若此前已双击打开过 `Rug.UI.exe`，请先关闭后按此命令重启；同时确保 Windows 计算器为**浅色主题（Light）**、**150% DPI（144 DPI）**、标准模式）：
   ```powershell
   Set-Location '<你的便携包解压目录>'
   $env:RUG_EXACT_BOUND_CAPTURE = '1'
   .\Rug.UI.exe
   ```
4. 打开标准模式 Windows 计算器并清零为 `0`；在「开发工具」拖放准星绑定计算器窗口，切换到 **Windows Calculator minimal loop**，点击「启动绑定任务」并显式点击「允许权限」。
   > 本样例使用前台 `Win32SendInput`，点击瞬间会占用鼠标并前置计算器窗口；随时可点击「停止实例」停止，或移动鼠标/按键触发人工接管立即停止。
5. 反例测试：将计算器置为 `70` 后再次启动，确认拒绝执行且 0 次点击。
6. 关闭宿主后，使用随包 CLI 离线核验执行轨迹：
   ```powershell
   .\cli\rug.exe trace inspect --root "%LOCALAPPDATA%\Rug\traces" --session <session-guid> --trace <trace-guid> --json
   ```

更多使用说明见 [普通用户快速入门](../../docs/user/QuickStart.md) 与 [官方示例插件解析](../../docs/plugin-development/Examples.md)。
