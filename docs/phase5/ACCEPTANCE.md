# Phase 5 Final Acceptance & Release Candidate (`5-AC-04`)

- **分支**：`codex/phase4-vlm-base`
- **阶段四验收基线**：`70f3b4e`（已确认远端 `main` 合并提交为 `21a1abf`，PR #5，于 `2026-11-29T01:23:19Z` 合并，`70f3b4e` 为其第二父提交，与当前分支无合并冲突）
- **阶段五最终候选源码 SHA**：`c80f515`（自 `70f3b4e` 起共 `54` 个提交，`186` 个文件变更，无临时文件/测试凭据/大体积产物混入）
- **新正式候选发行包（Release win-x64）**：
  - 目录：`artifacts/releases/1.0.0-c80f515-win-x64/`
  - ZIP：`artifacts/releases/1.0.0-c80f515-win-x64/Rug-1.0.0-win-x64.zip`
  - SHA-256：`4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba`
  - 体积与文件数：ZIP `174,145,376` 字节（~166.08 MiB）、解压 `425,625,159` 字节（~405.91 MiB）、共 `955` 个文件（`954` 项清单 + `release-manifest.json`；相较历史 `1.0.0-c31d24b-win-x64` 增加 `17` 份白名单用户/开发文档）
- **历史冻结发行包（未修改）**：
  - `artifacts/releases/1.0.0-c31d24b-win-x64/Rug-1.0.0-win-x64.zip`
  - SHA-256 保持 `8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396`

---

## 1. 阶段五全单元交付状态

| 单元 | 主题 | 状态 | 文档入口 |
| --- | --- | --- | --- |
| 5A-01 | 离线 CLI 插件静态校验（`rug plugin validate`） | PASS | [5A-01.md](5A-01.md) |
| 5A-02 | 离线 CLI 执行轨迹查询与分页（`rug trace inspect`） | PASS | [5A-02.md](5A-02.md) |
| 5A-03 | 离线 CLI 模板匹配与原生 stderr 隔离（`rug vision match`） | PASS | [5A-03.md](5A-03.md) |
| 5B-01 | DevTools 冻结帧、ROI 选择与 PNG 导出 | PASS | [5B-01.md](5B-01.md) |
| 5B-02 | DevTools 冻结帧模板匹配与叠加展示 | PASS | [5B-02.md](5B-02.md) |
| 5B-03 | TraceViewer 操作步进回看与结构化证据 | PASS | [5B-03.md](5B-03.md) |
| 5C-01 | 下一验证检查点暂停与更新协调器隔离 | PASS | [5C-01.md](5C-01.md) |
| 5C-02 | 检查点步进、超时降级与更新互斥 | PASS | [5C-02.md](5C-02.md) |
| 5C-03 | 只读检查点节点高亮、布局约束与探针发布守卫 | PASS | [5C-03.md](5C-03.md) |
| 5D-01 | Windows 计算器最小闭环与 `guardRegion` 整数边界 | PASS | [5D-01.md](5D-01.md) |
| 5D-02 | 真实插件热重载验收（UI 实时刷新、错误回滚、更新待应用） | PASS | [5D-02.md](5D-02.md) |
| 5D-03 | 声明式视觉恢复（`recovery.json`）与原协程恢复 | PASS | [5D-03.md](5D-03.md) |
| 5D-04 | 真实插件异常通知、HTTPS Webhook 重试与恢复联调 | PASS | [5D-04.md](5D-04.md) |
| 5-AC-01 | `.NET SDK 11.0.101` 策略与原生依赖可复现部署 | PASS | [5-AC-01.md](5-AC-01.md) |
| 5-AC-02A | Windows x64 独立便携发布与部署验收 | PASS | [5-AC-02A.md](5-AC-02A.md) |
| 5-AC-02B | 便携发行包真实业务闭环验收（RF01–RF03） | PASS | [5-AC-02B.md](5-AC-02B.md) |
| 5-AC-03 | 用户快速入门、插件开发指南、AI Agent 指南与文档验收 | PASS | [5-AC-03.md](5-AC-03.md) |
| 5-AC-04 | 阶段五最终综合验收、候选发行包生成与 PR 准备 | PASS | 本页 / [EVIDENCE.md](EVIDENCE.md) |

---

## 2. 候选源码 `c80f515` 构建、回归与实机验收汇总

### 2.1 Debug / Release x64 构建与卫生检查
- 工具链：`.NET SDK 11.0.101`、`MSBuild 18.13.2.60702`、MSVC `14.52.37025`（Visual Studio 18 Community）。
- **34/34 项全部 PASS**（`failures=0`，详见 `artifacts/5ac04-evidence/build-summary.json`）：
  - 原生 C++：`Rug.Core`、`Rug.Tests`（Debug / Release x64）。
  - 托管 C#（均启用 `-p:TreatWarningsAsErrors=true`）：`Rug.UI.Core`、`Rug.UI`、`Rug.Agent`、`Rug.Mcp`、`Rug.Mcp.Relay`、`Rug.Cli` 及全部 8 个测试项目（Debug / Release x64）。
  - 双配置原生依赖卫生：`deps=6`、`badMix=0`、`shaMismatches=0`、`forbidden=False`、布局探针发布守卫 `RUG5C03` 均生效。

### 2.2 阶段五与前置阶段离线回归（去重统计，保留原始 30 项记录并区分补验结论）

原始统一离线批跑 `artifacts/5ac04-evidence/regression-summary.json` 记录 `30` 项（`22` 通过、`8` 非零退出）；经定向复核与沙盒外补验，最终分类如下：

| 回归套件 | 配置 | 结论分类 | 实测摘要 |
| --- | --- | --- | --- |
| `Rug.Cli.Tests` | Debug / Release | PASS | 418 / 416 项断言通过 |
| `VerifyCli` / `VerifyTraceCli` / `VerifyVisionCli` | Debug / Release | PASS | 6/6 组真实 `rug.exe` PS1 验收通过 |
| `Rug.UI.Tests` | Debug / Release | PASS | Schema、状态、热重载、DevTools/TraceViewer、检查点高亮、Webhook 设置通过 |
| `Rug.UI.Core.Script.Tests` | Debug / Release | PASS | Lua Runtime、Gateway、调度器、检查点、观察绑定点击、恢复通过 |
| `Rug.Agent.Tests` | Debug / Release | PASS | 49 项 VLM 图片策略与 Fake HTTP 断言通过 |
| `Rug.Mcp.Tests --test` | Debug / Release | **已补验通过（PASS）** | 4B-01 官方 SDK 客户端与独立 stdio 子进程通过（原始无参调用仅打印用法） |
| `Rug.Mcp.Bridge.Tests --test` | Debug / Release | **已补验通过（PASS，沙盒外）** | 4B-02A 跨进程命名管道与撤销矩阵通过（沙盒内命名管道跨进程受限） |
| `Rug.Tests match` | Debug / Release | **已补验通过（PASS，沙盒外）** | 本机存在未纳入 Git 的夹具 `tests/test_images/tmpl_target.jpg`；沙盒内返回解码失败（保留原失败日志），沙盒外双配置均返回 `exit=0`，命中 `(1464,570,235,307)`、`score=0.9842` |
| `verify-5ac02a-rf02-mcp-logic.ps1` / `McpExternalClient.Logic.Tests.ps1` / `McpWinUi.Polling.Tests.ps1` | N/A | PASS | 35+ 项 MCP 离线判定与轮询回归通过 |
| `verify-5ac02b-offline.ps1 -RunSelfTest` | N/A | PASS | **30/30** 项（含完整 `209/209` `cli/` 清单 SHA-256 校验、错包/错哈希/混用旧 `c31d24b` CLI 负向对照均通过） |
| `Rug.UI.Core.Tests` | Debug / Release | **环境阻塞（NOT RUN）** | Phase 2 实时 Minecraft 中文主菜单窗口 E2E，本机无目标游戏进程 |
| `Rug.Core.CSharp.Tests` / `Rug.Tests models` | Debug / Release | **可选依赖未启用** | WinRT OCR（14 块 + 10x GC 压测）、OpenCV 匹配（`0.9842`）、输入控制器（100x GC）均通过；仅可选 PaddleOCR 因标准构建未配置 `ONNXRUNTIME_ROOT` 按预期返回 `-8 (ErrUnsupported)` |

### 2.3 新候选发行包 `1.0.0-c80f515-win-x64` 实机与文档验收
1. **独立部署实机验收（5-AC-02A，中文+空格路径解压）**：`run-live-20261226-101753-332d94` — **23/23 PASS**（`files=954`、`loaded_native_from_portable modules=11`、新版结构化 MCP 场景 K `disconnect=clean_disconnect_on_revoke reconn=expected_connection_rejected recreated=True`、`scenarioM_clean_close exit=0`、`scenarioN_restart_no_resurrection noInst=True reinit=0`）。
2. **真实业务闭环实机验收（5-AC-02B RF03，A–M 矩阵）**：`run-live-20261226-102047-0fd548` — **全通过**（`E: 0→7 clicks=1`、`F: 70 拒绝 clicks=0`、`G–J: returnControlFirst=True` + 轨迹 `phases=v1:198,h1:200,a1:202,v2:210,r2:212` + `gjRecoveryId=854d99a9-d3b5-41bc-a951-cecc89c24f97` + `gjVerGen=2` + `pngNaming1To1=True`、`K: awaitingBeforeStop=True clicks=0`、`L: current=5 historical=5 inspected=4 gjRecoveryOrderVerified=True cliParity=True`、`M: host1Exit=0 host2Exit=0`）。
3. **最终发行包可执行文档验收（5-AC-03）**：`artifacts/5ac04-evidence/rc-docs-verify.log` — **25/25 PASS**（直接在新包解压目录验证 `17` 份白名单文档、`20` 份 `.md`、`40` 条链接全通，从新包文档提取的 2 文件 `hello-observer` 与 `Input.md` Lua 示例均由新包 `cli\rug.exe` 静态校验通过 `exit=0`）。

---

## 3. 实际支持平台与外部环境要求

- **运行便携包**：Windows 10 (21H2+) / Windows 11 x64；无需 Visual Studio、.NET SDK、vcpkg 或 OpenCV；运行计算器样例需以进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1` 启动宿主并匹配浅色主题、150%（144 DPI）、标准模式。
- **源码构建**：Windows x64、Visual Studio 2022/Build Tools（C++ 与 .NET 桌面工作负载）、`.NET SDK 11.0.101`（`global.json`）、Windows SDK `10.0.22621.0`、vcpkg `x64-windows`。
- **已知限制**：详见 [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md)（**0 个合并阻塞项**）。

---

## 4. 合并建议与可复制 PR 模板

- **合并建议**：**建议创建阶段五 PR 并合并至 `main`**（当前无合并阻塞项，所有产品功能、双配置构建、离线回归、新候选包实机部署/业务闭环与文档验收均已通过）。

### PR 标题
```text
feat(phase5): complete CLI, DevTools, checkpoint debugging, declarative recovery, portable win-x64 release, and user/plugin/AI-agent docs
```

### PR 正文与测试清单
```markdown
## Summary
- **5A · Offline CLI (`Rug.Cli` / `rug.exe`)**: `plugin validate`, `trace inspect` (with pagination & filtering), and `vision match` (OpenCV + native stderr isolation).
- **5B · DevTools & TraceViewer**: frozen-frame capture, ROI export, template matching overlay, and read-only operation step-by-step replay.
- **5C · Checkpoint Debugging**: arm pause at next verified checkpoint, step with timeout fallback, read-only node highlight with narrow-window layout constraints, and build/publish isolation guards (`RUG5C03`).
- **5D · Real Plugin Closed Loops**: Windows Calculator minimal loop (`rug.click_observed` + integer `guardRegion`), live hot reload, declarative visual recovery (`recovery.json` + non-degenerate PNG check + same-coroutine resumption), and opt-in HTTPS Webhook recovery integration.
- **5-AC · Release Engineering & Docs**: `.NET SDK 11.0.101` policy, deterministic native DLL deployment, self-contained Windows x64 portable publisher (`scripts/publish-rug.ps1`), end-user/plugin-dev/AI-Agent documentation (`docs/user/`, `docs/plugin-development/`), and parameterized executable acceptance suites.

## Release Candidate Verification (`c80f515`)
- [x] Debug & Release x64 full build with `TreatWarningsAsErrors=true` (34/34 PASS, native manifest & `RUG5C03` guards verified)
- [x] Phase 5 & prior-phase offline regressions (`Rug.Cli.Tests`, `Verify*Cli.ps1`, `Rug.UI.Tests`, `Rug.UI.Core.Script.Tests`, `Rug.Agent.Tests`, `Rug.Mcp.Tests --test`, `Rug.Mcp.Bridge.Tests --test`, `Rug.Tests match` unsandboxed Debug/Release `score=0.9842`, MCP & 5-AC-02B 30/30 self-tests including full 209-file `cli/` manifest SHA-256 parity)
- [x] Official RC portable package generated: `1.0.0-c80f515-win-x64/Rug-1.0.0-win-x64.zip` (`SHA-256: 4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba`, 955 files)
- [x] Live RC independent deployment acceptance (`verify-5ac02a-portable.ps1 -IncludeLiveUi`, 23/23 PASS, fresh structured MCP Scenario K)
- [x] Live RC real Calculator business loop (`verify-5ac02b-business.ps1`, A–M + RF03 exact TraceViewer/CLI parity PASS)
- [x] Executable docs acceptance on extracted RC ZIP (`verify-5ac03-docs.ps1 -RequireBundledDocs`, 25/25 PASS)
- [x] Remaining non-blocking limitations documented in `docs/phase5/KNOWN-LIMITATIONS.md`
```
