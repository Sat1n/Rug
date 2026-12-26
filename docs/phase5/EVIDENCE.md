# Phase 5 Evidence Index (`5-AC-04`)

本文档索引阶段五全部单元的历史证据与本轮最终候选（`c80f515` / `1.0.0-c80f515-win-x64`）的构建、回归、发布、实机与文档验收记录。

---

## 1. 历史各单元证据入口

- **5A**：[5A-01](5A-01.md) · [5A-02](5A-02.md) · [5A-03](5A-03.md)（索引目录 `docs/phase5/evidence/5A-01..03/`）
- **5B**：[5B-01](5B-01.md) · [5B-02](5B-02.md) · [5B-03](5B-03.md)（索引目录 `docs/phase5/evidence/5B-01..03/`）
- **5C**：[5C-01](5C-01.md) · [5C-02](5C-02.md) · [5C-03](5C-03.md)（索引目录 `docs/phase5/evidence/5C-01..03/`）
- **5D**：[5D-01](5D-01.md) · [5D-02](5D-02.md) · [5D-03](5D-03.md) · [5D-04](5D-04.md)（索引目录 `docs/phase5/evidence/5D-01..04/`）
- **5-AC**：[5-AC-01](5-AC-01.md) · [5-AC-02A](5-AC-02A.md) · [5-AC-02B](5-AC-02B.md) · [5-AC-03](5-AC-03.md)（索引目录 `docs/phase5/evidence/5-AC-01..04/`）

---

## 2. 本轮（`5-AC-04`）构建、回归、发布与实机日志索引

| 类别 | 产物 / 日志路径 | 关键结果 |
| --- | --- | --- |
| 工具链信息 | `artifacts/5ac04-evidence/env-toolchain.log` | `.NET SDK 11.0.101`、`MSBuild 18.13.2.60702`、MSVC `14.52.37025` |
| Debug/Release 构建 | `artifacts/5ac04-evidence/build-summary.json`、`artifacts/5ac04-evidence/builds/*.log` | `34/34` 项零失败通过（含双配置原生依赖卫生与 `RUG5C03` 守卫） |
| 离线回归汇总（原始 30 项） | `artifacts/5ac04-evidence/regression-summary.json`、`artifacts/5ac04-evidence/regressions/*.log` | 保留原始 22 通过 / 8 非零退出记录（含沙盒内 `Rug.Tests_match_{Debug,Release}.log` 原始失败日志） |
| 定向补验（MCP + Native match） | `artifacts/5ac04-evidence/regressions/{Rug.Mcp.Tests_real_*, Rug.Mcp.Bridge.Tests_real_*, Rug.Tests_match_unsandboxed_*}.log` | 全部双配置 PASS：`Rug.Mcp.Tests`、`Rug.Mcp.Bridge.Tests`（沙盒外）、`Rug.Tests match`（沙盒外 `(1464,570,235,307)`、`score=0.9842`） |
| 新候选发行包 | `artifacts/releases/1.0.0-c80f515-win-x64/{Rug-1.0.0-win-x64.zip, publish-report.json, Rug-1.0.0-win-x64/release-manifest.json}` | `955` 文件、ZIP `174,145,376 B`、SHA-256 `4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba` |
| 新包独立部署实机与 MCP 场景 K | `artifacts/5ac02a-evidence/runs/run-live-20261226-101753-332d94/{summary.json, scenarioK-mcp-revoked.json}` | `23/23 PASS`（新版结构化 MCP 场景 K 已实际生成） |
| 新包业务闭环实机与 CLI 清单负向对照 | `artifacts/5ac02b-evidence/runs/run-live-20261226-102047-0fd548/{run-meta.json, scenarioL-trace-viewer.json}`、`artifacts/5ac04-evidence/rf01-rc-business-and-cli-neg.log` | `A–M + RF03 PASS`；30/30 自检、`209/209 cli/` 清单校验通过；混用旧 `c31d24b` CLI 明确拒绝（`exit=1`） |
| 新包文档可执行验收 | `artifacts/5ac04-evidence/rc-docs-verify.log` | `25/25 PASS`（含 `extracted_rc_zip_docs_verified`） |
| 历史冻结发行包 | `artifacts/releases/1.0.0-c31d24b-win-x64/Rug-1.0.0-win-x64.zip` | 完整保留，SHA-256 保持 `8bf52f80ea4552af971e0ae7ac23d6aae31271efe715f22d31322e57153c6396` |

---

## 3. 原始失败与修复复验关联

- **5-AC-02B 恢复时序**：RF01 实机运行 `run-live-20261225-155647-7396b6` 因缺少场景 H 首次 `Return control` 导致仅发生 1 次真实验证（`verification.generation=1`），该原始记录已完整保留并纳入离线脚本作为负向对照（`exit=1`）；RF02 (`161312`)、RF03 与本轮新候选包 (`102047`) 均复验确认 `Validating → HandingOff(ValidationRejected) → AwaitingHuman → Validating → Resolved` 且 `gjVerGen=2`。
- **5-AC-03 锚点与 `guardRegion` 示例**：首轮文档验收检出 `QuickStart.md` 错锚点并立即修复；RF01 修正 `Input.md` 改用同帧 `initial_zero` 命中框构造 `guardRegion` 并新增 `neg6_old_display_roi_guardregion_rejected` 回归。

---

## 4. 关键复现命令

```powershell
# 1. 新候选包文档可执行验收（直接验证解压后的 17 份白名单文档与 CLI 示例）
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -NonInteractive -File 'F:\Cardinal\Rug\Rug\tests\verify-5ac03-docs.ps1' -ZipPath 'F:\Cardinal\Rug\Rug\artifacts\releases\1.0.0-c80f515-win-x64\Rug-1.0.0-win-x64.zip' -ExpectedZipSha '4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba' -RequireBundledDocs

# 2. 新候选包独立部署实机验收（需桌面会话）
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -ExecutionPolicy Bypass -File 'F:\Cardinal\Rug\Rug\tests\verify-5ac02a-portable.ps1' -ReleaseDir 'F:\Cardinal\Rug\Rug\artifacts\releases\1.0.0-c80f515-win-x64' -ExpectedZipSha '4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba' -IncludeLiveUi

# 3. 新候选包真实业务闭环实机验收（需桌面会话 + 浅色主题 150% DPI 计算器）
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -ExecutionPolicy Bypass -File 'F:\Cardinal\Rug\Rug\tests\verify-5ac02b-business.ps1' -ZipPath 'F:\Cardinal\Rug\Rug\artifacts\releases\1.0.0-c80f515-win-x64\Rug-1.0.0-win-x64.zip' -ExpectedZipSha '4dba46386033652a436ce7a9d3cb4de5f2e736b937ec80ec3eaf36059a9546ba'
```

---

## 5. 环境限制与未覆盖说明

- `Rug.UI.Core.Tests` 为 Phase 2 Minecraft 实机窗口 E2E，本机无运行中的 Minecraft 窗口，标记为环境阻塞（NOT RUN）。
- `Rug.Core.CSharp.Tests` 与 `Rug.Tests models` 中的 PaddleOCR 测试项因标准构建未配置可选 `ONNXRUNTIME_ROOT` 按预期返回 `-8 (ErrUnsupported)`。
- `Rug.Tests match` 使用的 `tests/test_images/tmpl_target.jpg` **在本机实际存在**（仅未纳入 Git 跟踪，非本机缺失）：沙盒内运行返回解码失败（原始日志已保留），沙盒外双配置独立复跑均返回 `exit=0`，命中 `(1464,570,235,307)`、`score=0.9842`（详见 `Rug.Tests_match_unsandboxed_{Debug,Release}.log`）。
- `GettingStarted.md` 的 2 文件 `hello-observer` 示例已完成新包 `cli\rug.exe` 静态校验，尚未在桌面宿主执行实机运行。
- 本轮证据 SHA-256 自检索引见 [docs/phase5/evidence/5-AC-04/validation.json](evidence/5-AC-04/validation.json)。
