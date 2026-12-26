# 普通用户快速入门（Windows x64 便携版）

本指南面向普通 Windows 用户，帮助你从零开始使用 Rug 便携发行包完成一次完整的计算器自动化（`0 → 7`），整个流程**无需安装 Visual Studio、.NET SDK、vcpkg、OpenCV，也无需修改系统 `PATH`**。

---

## 1. 获取并解压便携发行包

1. 获取 Windows x64 便携发行包压缩文件（例如 `Rug-1.0.0-win-x64.zip`）。
   > 注：当前尚未提供公开下载站或签名安装包；若由团队内部构建，请按 `release-manifest.json` 或随附校验值核对 ZIP 的 SHA-256。
2. 将压缩包解压到任意可写目录（支持中文路径和空格路径，例如 `D:\工具\Rug-1.0.0-win-x64`）。
3. **不要**直接从压缩包预览窗口双击运行程序，请先完整解压。

---

## 2. 认识发行包目录结构

解压后的目录包含以下核心入口：

| 路径 | 用途 |
| --- | --- |
| `Rug.UI.exe` | **桌面主程序**（WinUI 3 宿主），负责加载插件、绑定窗口、授权、运行控制与查看轨迹 |
| `cli\rug.exe` | **命令行工具**，用于离线校验插件（`plugin validate`）、测试模板匹配（`vision match`）与查询执行轨迹（`trace inspect`） |
| `samples\` | **随包示例插件**（`calculator-minimal` 与 `calculator-recovery`）。默认**不会**自动加载、不会自动授权、不会自动运行 |
| `mcp-relay\Rug.Mcp.Relay.exe` | **只读 MCP 中继程序**，仅在你于设置页主动创建 MCP 连接时供外部客户端调用 |
| `README.md` / `THIRD-PARTY-NOTICES.txt` / `release-manifest.json` | 便携包说明、第三方组件许可声明与文件完整性清单 |

---

## 3. 首次启动（区分普通启动与计算器样例启动）

- **普通只读使用（不运行需要精确绑定几何校验的 UWP 样例）**：可以直接双击解压目录中的 `Rug.UI.exe` 启动。
- **运行随包 Windows 计算器样例（已验证的正式启动方式）**：Windows 计算器为 UWP（`ApplicationFrameHost`）窗口，随包计算器插件的观察绑定点击（`rug.click_observed`）需要宿主开启精确绑定捕获（`RUG_EXACT_BOUND_CAPTURE=1`）。请打开 PowerShell，直接复制并运行以下命令（将路径替换为你实际解压的目录）：

```powershell
Set-Location 'D:\工具\Rug-1.0.0-win-x64'
$env:RUG_EXACT_BOUND_CAPTURE = '1'
.\Rug.UI.exe
```

> **启动注意事项**：
> 1. **工作目录**：通过 `Set-Location` 切换到便携包目录启动，可确保默认事故归档目录 `<当前工作目录>\logs\anomalies` 落在可预期位置（也可额外设置 `$env:RUG_ANOMALY_ROOT` 指定独立目录）。
> 2. **进程级环境变量与重启要求**：`$env:RUG_EXACT_BOUND_CAPTURE = '1'` 仅对当前 PowerShell 会话及其启动的 `Rug.UI.exe` 进程生效；如果你之前已双击打开过 `Rug.UI.exe`，必须**先完全关闭再通过上述命令重新启动**，设置才会生效。

首次启动后的默认安全状态：
- 顶部任务栏显示「无运行实例」，**不会自动执行任何任务**。
- **没有预授权插件**。
- **Webhook 通知**、**MCP 服务**均默认处于关闭状态。

---

## 4. 安装随包计算器插件

默认插件目录为：

```text
%LOCALAPPDATA%\Rug\plugins
```

1. 打开文件资源管理器，在地址栏输入 `%LOCALAPPDATA%\Rug\plugins` 并回车（若目录不存在，首次启动 `Rug.UI.exe` 会自动创建，或可手动新建）。
2. 将解压目录中的 `samples\calculator-minimal\plugin` 文件夹复制到 `%LOCALAPPDATA%\Rug\plugins\` 下，并建议重命名为 `calculator-minimal`，使最终路径为：
   ```text
   %LOCALAPPDATA%\Rug\plugins\calculator-minimal\manifest.json
   ```
   > 若也要体验异常恢复闭环，可同样复制 `samples\calculator-recovery\plugin` 到 `%LOCALAPPDATA%\Rug\plugins\calculator-recovery\`。
3. 在 `Rug.UI.exe` 左侧导航栏中，确认出现 **Windows Calculator minimal loop**。

---

## 5. 打开目标应用并绑定窗口

1. 打开 Windows 自带的 **计算器**，确认处于**标准模式**，且当前显示为 **`0`**。
   > **显示条件提示**：随包计算器模板（`display_0.png`、`display_7.png`、`key_7.png`）是在**浅色主题（Light）**、**150% 缩放（144 DPI）**、标准模式下采集的。如果你的系统是深色主题或不同 DPI，请先参考 [故障排查手册](Troubleshooting.md#4-视觉与模板匹配) 或使用开发工具重新截取模板。
2. 在 `Rug.UI.exe` 左侧导航栏切换到 **开发工具**。
3. 按住 **窗口准星（Window crosshair）**，拖拽到 Windows 计算器窗口内部松开，直到界面显示「已绑定，见上方窗口信息卡片」。

---

## 6. 显式授权并完成 `0 → 7`

1. 在左侧导航栏切换到 **Windows Calculator minimal loop**。
2. 点击 **启动绑定任务（Start bound task）**。
3. 宿主弹出权限确认对话框，列出插件在 `manifest.json` 中声明的全部权限（本例为 `vision.capture`、`vision.match`、`input`、`timer`）：
   - 点击 **拒绝权限（Deny permissions）**：任务不会启动，也不会产生任何输入。
   - 点击 **允许权限（Allow permissions）**：授权后任务开始运行。
4. 插件会自动捕获当前画面、确认显示为 `0`、在同一帧定位 `7` 键、提交一次观察绑定点击，并用点击后的新帧确认计算器显示变为 **`7`**。
   > **真实输入提示与随时停止**：计算器样例使用前台 `Win32SendInput`，执行点击时会短时间激活计算器窗口并**占用鼠标光标**，请在此瞬间避免移动鼠标。如需随时停止任务，可点击界面中的 **停止实例（Stop instance）**；在普通输入任务运行期间，你也可以直接移动鼠标或按下键盘触发人工接管，宿主会立即停止该输入实例。
   > 如果计算器初始显示不是 `0`（例如 `70`），插件会明确拒绝本次点击并保持 **0 次输入**。

---

## 7. 停止任务与退出程序

1. 在顶部实例控制区点击 **停止实例（Stop instance）**，等待状态恢复为「无运行实例」。
2. 关闭 `Rug.UI.exe` 主窗口即可正常退出；再次启动程序时，已停止的实例**不会**自动复活。

---

## 8. 找到执行记录与默认数据目录

- **在界面中查看**：点击主窗口中的 **查看执行轨迹（Open trace viewer）**，点击「刷新轨迹列表」可查看当前窗口和历史轨迹文件，点击「刷新异常列表」可查看归档事故。
- **使用随包 CLI 查看**：在命令行运行 `.\cli\rug.exe trace inspect --root "%LOCALAPPDATA%\Rug\traces" --session <会话GUID> --trace <轨迹GUID> --json`。

### 默认数据目录与环境变量覆盖

以下路径均经源码核对；除特殊说明外，可通过启动前设置环境变量进行隔离覆盖（适用于多套配置隔离或排障）：

| 数据类型 | 默认路径 | 覆盖环境变量 | 说明 |
| --- | --- | --- | --- |
| 插件目录 | `%LOCALAPPDATA%\Rug\plugins` | `RUG_PLUGINS_ROOT` | 设置后不再自动写入演示插件 |
| 执行轨迹 | `%LOCALAPPDATA%\Rug\traces` | `RUG_TRACE_ROOT` | 可设 `RUG_TRACE_DISABLED=1` 关闭落盘 |
| 检查点存储 | `%LOCALAPPDATA%\Rug\checkpoints` | `RUG_CHECKPOINT_ROOT` | 存储检查点提交记录 |
| 异常与事故归档 | `<当前工作目录>\logs\anomalies` | `RUG_ANOMALY_ROOT` | **注意**：默认相对于进程当前工作目录，而非 `%LOCALAPPDATA%`；建议固定工作目录或显式设置 `RUG_ANOMALY_ROOT` |
| MCP 连接描述符 | `%LOCALAPPDATA%\Rug\mcp-connections` | `RUG_MCP_DESCRIPTOR_ROOT` | 仅同用户可读写，连接后自动删除 |
| 应用本地设置 | `%LOCALAPPDATA%\Rug.UI\ApplicationData\LocalSettings.json` | `LocalSettingsOptions__ApplicationDataFolder` / `LocalSettingsOptions__LocalSettingsFile` | 非打包桌面版使用该 JSON 保存本地设置 |
| 精确绑定捕获 | 默认关闭 | `RUG_EXACT_BOUND_CAPTURE=1` | 计算器 UWP 窗口启用观察绑定点击时建议开启 |

---

## 下一步

- 了解插件安装、更新、多实例与热重载：[插件管理](PluginManagement.md)
- 了解权限含义与安全注意事项：[权限说明](Permissions.md)
- 了解暂停、人工接管与异常恢复：[人工介入与异常恢复](Recovery.md)
- 遇到问题时查阅：[故障排查手册](Troubleshooting.md)
