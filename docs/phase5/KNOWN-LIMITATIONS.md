# Phase 5 Known Limitations & Remaining Items

本文档逐项核对阶段五收尾时的已知限制与遗留事项。所有条目均经源码或实机证据核实，**当前存在 0 个合并阻塞项**，下列事项均为明确标注边界的可延后改进项。

---

## 合并阻塞项

- **无（0 项）**。

---

## 可延后事项（按严重程度与影响分类）

| 编号 | 遗留项 | 级别 | 当前状态与实际影响 | 现有规避方法 | 后续建议 |
| --- | --- | --- | --- | --- | --- |
| L-01 | **全新 Windows 系统独立部署** | P2（可延后） | 本机未启用 Windows Sandbox / 干净 VM；便携包已在当前机器的项目外中文+空格路径、清理开发 `PATH`/环境变量下通过全部 23 项部署与业务实机验收 | 随包自包含 .NET 10、Windows App SDK 1.6、Release VC++ CRT 与全部 Native DLL | 在后续正式公开分发前于干净 Windows 10/11 VM 补跑一次 `verify-5ac02a-portable.ps1` |
| L-02 | **x86 / ARM64、MSIX、代码签名与自动更新** | P2（可延后） | 当前仅正式发布非打包 `win-x64` 便携 ZIP，无 Authenticode 签名与自动更新；首次运行可能触发 SmartScreen 提示 | 用户按 `release-manifest.json` 与 `.sha256` 校验完整性 | 后续发行阶段接入代码签名证书、按需扩展架构/MSIX |
| L-03 | **WebView2 实际交付状态** | P3（已澄清） | 代码库零 WebView2 依赖，插件 UI 全部使用原生 WinUI 3 `ui.json` 声明式渲染 | 已在 `README.md` / `README_zh.md` / `UI.md` 删除过时 WebView2 描述 | 如未来确需 Web 容器再单独立项 |
| L-04 | **多显示器与跨 DPI** | P2（可延后） | 实机业务闭环在单屏 `3840×2160`、`144 DPI (150%)` 验证；跨多屏不同 DPI 拖拽与坐标映射尚未全矩阵实机覆盖 | 在目标窗口所在固定 DPI 屏幕截取模板并运行 | 后续补充多屏混合 DPI 受控实机矩阵 |
| L-05 | **计算器模板主题与尺寸适配** | P2（可延后） | 随包模板基于浅色主题、`144 DPI (150%)`、`484×753` 标准模式采集；深色主题或其他缩放下无法直接命中 | 文档已明确前置提示，用户可用 DevTools 冻结帧重新导出模板 | 后续可考虑提供主题/DPI 自检提示或双主题样例 |
| L-06 | **`RUG_EXACT_BOUND_CAPTURE=1` 启动配置** | P2（可延后） | Windows 计算器等 UWP 窗口的观察绑定点击需以进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1` 启动宿主 | 已在 `QuickStart.md` 与示例 README 前置可直接复制的 PowerShell 启动命令 | 后续评估在宿主内提供受控开关或自动识别 UWP 精确捕获 |
| L-07 | **事故归档默认工作目录** | P2（可延后） | `AnomalyLogger` 默认写入 `<CurrentDirectory>\logs\anomalies` 而非 `%LOCALAPPDATA%\Rug\anomalies` | 文档已明确提示先 `Set-Location` 到便携目录或显式设置 `RUG_ANOMALY_ROOT` | 后续统一默认迁移至 `%LOCALAPPDATA%\Rug\anomalies` 并兼容旧路径 |
| L-08 | **历史 WGC 帧时间异常与 `Stale`** | P2（可延后） | 极少数静止帧场景下旧帧年龄可能超过 `1000 ms` 触发 `Stale` 拒绝（安全保护生效，0 次点击） | `rug.click_observed` 返回 `Stale` 后脚本可安全退出或重捕新帧 | 后续观察 WGC 帧率保活策略，不放宽安全时效上限 |
| L-09 | **低级键盘 Hook 诊断缺口** | P3（可延后） | 跨进程或受 UIPI 隔离窗口下低级键盘 Hook 诊断信息仍较精简 | 常规同权限桌面人工接管已验证可用 | 后续补充结构化 Hook 健康诊断字段 |
| L-10 | **取消归档分类** | P3（可延后） | 异常恢复期间触发显式 `Stop` 或取消时，部分日志未细分所有取消来源子类 | 实例可正常停止、零点击且不复活 | 后续细化取消原因枚举 |
| L-11 | **第三方 MCP 客户端兼容范围** | P2（可延后） | 已通过官方 MCP C# SDK 客户端与 `Rug.Mcp.Relay.exe` 实机验证（含 3 只读工具与撤销断连）；未逐一覆盖所有第三方 IDE MCP 客户端 | 提供标准 stdio `Rug.Mcp.Relay.exe` 中继与一次性凭据 | 后续按需补充主流第三方客户端联调记录 |
| L-12 | **Webhook 持久化与外部端点验证** | P2（可延后） | Webhook 配置按设计仅当前会话内存保存（不落盘），实机验证使用本地受控 HTTPS 接收夹具；未对公网第三方 Webhook 服务做实测 | 启动后在设置页按需启用 HTTPS 端点 | 后续如引入持久化需配套凭据加密与外网域名策略 |
| L-13 | **VLM 提供商范围与真实模型边界** | P2（可延后） | `Rug.Agent` 仅实现并验证了本地 `llama.cpp` 路由非流式文本/图片请求，且**未默认接入 `Rug.UI` 桌面宿主**；流式、工具调用与云端 VLM 均未实现 | 文档与首页已明确标注实验性/未默认接入边界 | 阶段六专门开展真实模型与桌面宿主联调 |
| L-14 | **历史 Trace 收尾时序** | P3（已说明） | `Rug.UI.exe` 运行期间磁盘 session 尚未封存，`TraceViewerPage` 正常显示 `Incomplete`（同时 `已知丢失 0`），关闭宿主后 CLI 核验为 `Valid` | 已在 `Debugging.md`、`Troubleshooting.md` 与 `verify-5ac02b-offline.ps1` 明确区分运行中未封存态与关闭后封存态 | 保持现有诚实状态展示，不伪造未封存的 `Valid` |
| L-15 | **验收脚本 P3 加固与未入库测试夹具** | P3（可延后） | `GettingStarted.md` 中的 2 文件 `hello-observer` 已完成新包 CLI 静态校验，尚未补充桌面实机自动运行用例；`Rug.Tests match` 依赖的 `tests/test_images/tmpl_target.jpg` 本机存在且沙盒外双配置通过（`score=0.9842`），但该测试图片未纳入 Git 跟踪 | 已在 `5-AC-03.md`、`ACCEPTANCE.md` 与 `EVIDENCE.md` 明确标注边界 | 后续可补充合成夹具与 `hello-observer` 桌面冒烟 |
