# 插件管理

本页说明如何在 Rug 桌面宿主中安装、更新、卸载插件，以及插件 ID、实例生命周期与热重载行为。

---

## 1. 插件目录结构

每个插件都是插件根目录（默认 `%LOCALAPPDATA%\Rug\plugins`）下的一个独立子文件夹，至少包含 `manifest.json` 和入口脚本（默认 `main.lua`）：

```text
%LOCALAPPDATA%\Rug\plugins\
└── my-plugin\
    ├── manifest.json     # 必需：插件标识、目标进程、入口与权限声明
    ├── main.lua          # 必需：Lua 业务逻辑
    ├── ui.json           # 可选：原生 WinUI 3 声明式界面
    ├── config.json       # 可选：插件配置项定义
    ├── recovery.json     # 可选：声明式视觉恢复条件
    └── key_7.png         # 可选：模板图片等静态资源（须位于插件目录内）
```

> **常见目录层级错误**：不要把 `manifest.json` 直接散落在 `plugins\` 根目录，也不要多套一层无 `manifest.json` 的父文件夹（例如 `plugins\calculator-minimal\plugin\manifest.json` 不会被直接识别，请确保 `manifest.json` 位于插件子目录的第一层）。

---

## 2. 安装、更新与卸载

- **安装**：将包含 `manifest.json` 的插件文件夹复制到 `%LOCALAPPDATA%\Rug\plugins\<插件目录名>`。宿主文件监控会自动扫描并校验；也可先用随包 CLI 校验：
  ```powershell
  .\cli\rug.exe plugin validate "%LOCALAPPDATA%\Rug\plugins\calculator-minimal" --json
  ```
- **更新**：直接修改或覆盖插件目录内的文件。宿主会重新抓取不可变快照并执行静态校验（不会自动重启正在运行的旧实例，详见下方「热重载」）。
- **卸载**：先在宿主中停止该插件的所有运行实例，再从 `%LOCALAPPDATA%\Rug\plugins\` 删除对应文件夹。

---

## 3. 插件 ID 与运行实例的区别

- **插件 ID（`pluginId`）**：在 `manifest.json` 中定义的静态标识符（例如 `calculator_minimal`），同一扫描目录下必须唯一。
- **运行实例（`instanceId` + `runGeneration`）**：每次点击「启动绑定任务」都会创建一个独立的运行实例，分配唯一的 `instanceId`（GUID）与递增的 `runGeneration`（运行代次），并绑定到当前的 `targetBindingId`（目标窗口绑定标识）。
- **同插件多实例**：Rug 支持同一插件拥有多个实例并分别管理其生命周期（运行中、已暂停、恢复中、已停止、已出错）。顶部实例选择器允许在不同实例之间切换查看状态、暂停/恢复或停止。

---

## 4. 热重载行为

宿主通过 `PluginUpdatePipeline` 监控插件目录变更，所有候选版本均在不可变快照中完成静态校验：

| 变更场景 | 宿主实际行为 | 对运行中实例的影响 |
| --- | --- | --- |
| **仅修改 `ui.json`（校验通过）** | 新界面文案与布局立即生效 | 运行中实例的 `instanceId`、`runGeneration` 与运行状态**保持不变**，不中断执行、不触发额外输入 |
| **修改 Lua 或声明文件但校验失败（如语法错误）** | 宿主提示校验失败，拒绝加载候选版本 | 旧界面与旧运行实例**继续正常可用**，自动保留上一有效版本 |
| **修改 Lua 且校验通过（运行时版本变化）** | 界面显示「更新待应用」 | **不会**强行杀死运行中的旧实例；旧实例继续运行在启动时的不可变代码快照上 |
| **停止旧实例后应用新版** | 显式点击「停止实例」等待旧实例退出，再次保存有效候选触发应用，再手动启动 | 新启动的实例获得全新的 `instanceId` 与 `runGeneration`，运行新版代码 |

> **安全边界**：任何插件更新都**不会**在后台自动重新启动已停止的实例。
