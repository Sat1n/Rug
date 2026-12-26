# Rug (Release Your Game)

[English README](README.md)

**Rug** 是一款基于 C++20（`Rug.Core`）与 C# WinUI 3（`Rug.UI` / `Rug.UI.Core`）构建的模块化 Windows x64 桌面自动化托管框架。它为 Lua 自动化插件提供权限受控的隔离运行环境，内置硬件加速抓图、OpenCV 模板匹配、观察绑定输入、执行轨迹记录、检查点调试与人工介入异常恢复能力。

> **当前成熟度与边界**：Rug 当前仅面向 **Windows 10 (21H2+) / Windows 11 x64** 非打包桌面宿主与便携发行包（由 `scripts/publish-rug.ps1` 在本地生成；目前尚未发布公开下载链接、正式 Release 或代码签名）。桌面宿主、CLI 工具、热重载、检查点调试、声明式视觉恢复、只读 MCP 中继与可选 HTTPS Webhook 通知已完成阶段 5 验收；可选 VLM 接入（`Rug.Agent`）与 PaddleOCR ONNX 推理仍为可选/未默认接入便携桌面宿主的能力。

---

## 文档导航入口

| 读者角色 | 推荐入口 | 主要内容 |
| --- | --- | --- |
| **普通用户** | [快速入门](docs/user/QuickStart.md) · [插件管理](docs/user/PluginManagement.md) · [权限说明](docs/user/Permissions.md) · [人工介入与异常恢复](docs/user/Recovery.md) · [故障排查](docs/user/Troubleshooting.md) | 解压便携包、安装随包计算器插件、绑定窗口、显式授权、完成 `0 → 7`、人工恢复及常见问题排查 |
| **插件开发者** | [开发入门](docs/plugin-development/GettingStarted.md) · [Lua API 参考](docs/plugin-development/LuaAPI.md) · [视觉定位](docs/plugin-development/Vision.md) · [安全输入](docs/plugin-development/Input.md) · [CLI 工具](docs/plugin-development/CLI.md) | 插件目录结构、`manifest.json` / `ui.json` / `recovery.json`、全部 14 个真实 Lua API、观察绑定点击、调试与示例 |
| **AI 编程 Agent** | [AI Agent 专用插件开发指南](docs/plugin-development/AI_AGENT_GUIDE.md) | 面向 Codex / Claude Code / Cursor 的独立开发规范、真实 `rug.exe` 命令行流程、可直接复制的提示词与自检清单 |
| **框架开发者** | [SDK 与原生依赖构建](docs/phase5/5-AC-01.md) · [便携发行打包](docs/phase5/5-AC-02A.md) · [发行包业务验收](docs/phase5/5-AC-02B.md) | C++20 + WinUI 3 架构、`global.json` SDK 策略、原生动态依赖部署与发行脚本 |

---

## 已实现能力与功能边界

### 已实现并验证
- **Windows Graphics Capture (WGC)**：硬件加速窗口抓图（`Rug.Core`），支持标准捕获与环境变量启用的精确绑定窗口捕获（`RUG_EXACT_BOUND_CAPTURE=1`）。
- **视觉与 OCR**：
  - **OpenCV 模板匹配**：默认内置于 `Rug.Core`，覆盖 Lua（`rug.find_image`、`rug.wait_image`）、DevTools 与 CLI（`rug vision match`）。
  - **WinRT OCR**：依托 Windows 内置能力，可通过 Lua（`rug.ocr`）调用。
- **软件安全输入（`Win32InputController`）**：
  - 支持前台 `Win32SendInput` 与后台 `Win32PostMessage`，提供 `rug.click`、`rug.press_key` 与观察绑定点击 `rug.click_observed`（含 QPC 时效、窗口几何、ROI 一致性与整数 `guardRegion` 校验）。
- **原生 WinUI 3 声明式插件界面**：通过 `ui.json` 免编译渲染原生 WinUI 3 控件（`Page`、`Group`、`SelectorBarGroup`、`Tab` 及 10 种卡片）。*（注：当前代码库**未**使用 WebView2。）*
- **沙箱 Lua 运行时与热重载**：仅文本模式编译 Lua、指令级协作看门狗、`manifest.json` 显式权限、不可变运行快照、纯 UI 实时刷新，以及运行中实例的「更新待应用」排队机制。
- **DevTools 与检查点调试**：准星拖拽绑定窗口、冻结帧与 ROI 导出、离线模板匹配测试、`rug.checkpoint.commit`、下一检查点暂停、步进与 `PausedAtNode` 节点高亮。
- **事故归档与声明式恢复**：`rug.agent.resolve_anomaly` 配合 `recovery.json`（`template_match` 验证器，拒绝退化纯色模板），归档事故 JSON 与 PNG，支持人工「交还控制」+「验证恢复」后继续原 Lua 协程。
- **执行轨迹与命令行工具（`cli\rug.exe`）**：本地轨迹落盘、宿主只读 `TraceViewerPage`，以及自包含 CLI（`plugin validate`、`vision match`、`trace inspect`，均支持 `--json`）。
- **只读 MCP 与可选 Webhook**：
  - **MCP（`Rug.Mcp` / `mcp-relay\Rug.Mcp.Relay.exe`）**：默认关闭；按需签发同用户一次性命名管道凭据（60 秒有效），仅暴露 3 个只读工具（`rug_list_plugins`、`rug_list_instances`、`rug_get_instance`）。
  - **Webhook**：默认关闭；仅当前会话内存保存 HTTPS 端点、白名单载荷，可选开启仅针对 `429`/`503` 的重试（15 秒总预算内最多 3 次）。

### 实验性 / 可选 / 未实现
- **VLM（`Rug.Agent`）**：已实现 `VlmRequestService` 与 `LlamaCppRouterProvider` 并在受控本地 `llama.cpp` 夹具通过验证，但**未默认接入 `Rug.UI` 桌面宿主启动流程**；流式输出、工具调用与其他外部云端 VLM 提供商尚未实现。
- **PaddleOCR（ONNX Runtime）**：仅在构建时配置 `ONNXRUNTIME_ROOT` 并提供 `models/ocr/` 模型包时启用，**未随便携 x64 发行包打包**（便携包内 `rug.ocr` 默认使用 WinRT OCR）。
- **硬件键鼠输入（`HardwareKmbox`）**：仅保留接口骨架，实际调用返回 `RUG_ERR_UNSUPPORTED`。
- **CLI OCR 子命令**：未实现（`rug.exe` 仅提供 `plugin validate`、`vision match` 与 `trace inspect`）。

---

## 运行便携发行包 vs. 源码构建要求

| 项目 | 运行便携发行包（`Rug-1.0.0-win-x64.zip`） | 从源码仓库构建 |
| --- | --- | --- |
| **操作系统** | Windows 10 (21H2+) 或 Windows 11（x64） | Windows 10 (21H2+) 或 Windows 11（x64） |
| **.NET / WinUI 运行时** | **已随包自包含**（.NET 10 + Windows App SDK 1.6 + VC++ Release CRT） | .NET SDK `11.0.101`（由 `global.json` 锁定，目标框架 `net10.0` / `net10.0-windows10.0.22621.0`） |
| **C++ / 原生依赖** | **已随包提供**（`Rug.Core.dll`、OpenCV 4.12、yaml-cpp、libpng、libjpeg-turbo、zlib） | Visual Studio 2022 / Build Tools（C++ 与 .NET 桌面开发工作负载）、Windows SDK `10.0.22621.0`、vcpkg `x64-windows` |
| **可选组件** | — | `ONNXRUNTIME_ROOT`（仅在需要编译 PaddleOCR 支持时配置） |

---

## 仓库目录结构

```text
Rug/
├── Rug.Core/                  # C++20 原生核心库（WGC 抓图、OpenCV 匹配、WinRT/Paddle OCR、Win32 输入、C-ABI）
├── Rug.UI/                    # WinUI 3 桌面宿主应用
├── Rug.UI.Core/               # C# 宿主核心服务（LuaRuntime、TaskScheduler、ObservedClick、Checkpoint、Recovery、Trace）
├── Rug.Cli/                   # 自包含 CLI（`rug.exe`：plugin validate、vision match、trace inspect）
├── Rug.Mcp/                   # 只读 MCP 检查服务（3 个只读工具）
├── Rug.Mcp.Relay/             # Stdio 到命名管道中继（`Rug.Mcp.Relay.exe`）
├── Rug.Agent/                 # 可选 VLM 客户端与恢复执行器（未默认接入桌面宿主）
├── samples/                   # 随包示例插件（`calculator-minimal`、`calculator-recovery`）
├── scripts/                   # 便携发行打包脚本（`publish-rug.ps1`）
├── tests/                     # 自动化与验收脚本
└── docs/                      # 普通用户手册、插件开发指南、AI Agent 指南与阶段验收记录
```

## 开源协议

本项目采用 [MIT License](LICENSE) 开源协议。
