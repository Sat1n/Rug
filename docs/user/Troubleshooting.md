# 故障排查手册

本手册基于当前源码与阶段 4 / 阶段 5 实机验收记录整理，覆盖启动、插件、捕获、视觉、输入、调试、恢复、轨迹、MCP、Webhook 与 VLM 常见故障。对于依赖外部环境的问题，仅陈述已验证的事实，不做无依据的根因推测。

---

## 1. 启动问题

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 启动 `Rug.UI.exe` 或 `cli\rug.exe` 报错缺少 DLL（退出码 `3` 或 `DllNotFoundException`） | 便携包解压不完整、文件被杀毒软件隔离，或缺少同目录的 `Rug.Core.dll` / `opencv_world4.dll` / `z.dll` / `vcruntime140.dll` / `coreclr.dll` | 重新完整解压原始便携 ZIP，对照 `release-manifest.json` 核对文件数量与 SHA-256；不要把单个 `.exe` 单独拷走运行 |
| 双击无响应或被系统策略拦截 | Windows SmartScreen / 企业策略阻止未签名可执行文件，或系统低于 Windows 10 21H2 x64 | 确认系统为 Windows 10 21H2+ 或 Windows 11 x64；检查文件属性是否被“锁定（Unblock）”或被安全软件拦截 |

---

## 2. 插件加载与校验问题

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 左侧导航栏找不到插件 | 插件目录层级不对（例如多套了一层 `plugin\`），或 `RUG_PLUGINS_ROOT` 指向了其他目录 | 确认 `%LOCALAPPDATA%\Rug\plugins\<插件名>\manifest.json` 存在；检查是否设置了 `RUG_PLUGINS_ROOT` |
| `rug plugin validate` 返回退出码 `1` | `LUA_SYNTAX_ERROR`、`MANIFEST_PERMISSION_UNKNOWN`、`FILE_ENCODING_INVALID`、`RECOVERY_TEMPLATE_DEGENERATE` 等 | 按 `--json` 输出的 `diagnostics[].code`、`file`、`line`、`column` 逐项修复；所有文本文件必须使用无错 UTF-8，禁止符号链接 |
| 修改 Lua 后运行中实例仍是旧逻辑 | 宿主设计为**不中断运行中实例**，新版本进入「更新待应用」 | 先点击「停止实例」等待退出，再重新保存一次有效文件触发应用，最后手动启动 |

---

## 3. 窗口捕获问题

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 无画面 / 绑定到错误窗口 | 准星松开时落在了遮挡窗口、桌面或其他进程窗口上 | 将目标窗口置于可见且未最小化状态，在「开发工具」重新拖拽准星绑定并核对窗口信息卡片 |
| UWP 窗口（如 Windows 计算器）观察绑定点击报几何未验证 | 未启用精确绑定窗口捕获（`RUG_EXACT_BOUND_CAPTURE=1`） | 启动 `Rug.UI.exe` 前设置环境变量 `RUG_EXACT_BOUND_CAPTURE=1` |
| 捕获画面长期静止 / 超时 | 目标窗口最小化、完全静止未重绘或窗口已关闭 | 恢复目标窗口可见状态；若窗口已重建，重新用准星绑定 |

---

## 4. 视觉与模板匹配

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 随包计算器模板无法命中 | 系统处于**深色主题（Dark）**或非 **150%（144 DPI）**缩放，或窗口尺寸改变 | 随包模板基于浅色主题、144 DPI、标准模式采集；可在「开发工具」冻结帧导出当前环境的新模板，再用 `cli\rug.exe vision match` 离线验证正反例 |
| 误匹配（如 `70` 被误当成 `0`） | 模板裁剪过窄，只包含单个 `0` 字符 | 扩大模板宽度以覆盖完整显示区域（如计算器示例采用 `440×66` 宽幅显示模板），并结合正反例图片做离线验证 |
| 声明式恢复模板被拒（`RECOVERY_TEMPLATE_DEGENERATE`） | 模板图片在匹配颜色通道上为纯黑、纯白或零方差纯色 | 更换具有真实纹理与边缘特征的 PNG 模板 |

---

## 5. 输入与观察绑定点击

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 权限拒绝（`PermissionDenied`） | `manifest.json` 未声明 `input`（`click_observed` 还需同时声明 `vision.capture`），或用户点击了「拒绝权限」 | 补全最小必要权限并重新授权 |
| `click_observed` 返回 `status="rejected", reason="SceneChanged"` | 匹配帧之后、点击落地前，按键附近 ROI 或 `guardRegion` 像素发生变化 | 属于安全保护生效（0 次输入）；检查目标窗口是否有动画、光标遮挡或外部状态变化 |
| `click_observed` 返回 `Stale` / `TimeUnavailable` / `CoordinateInvalid` | 帧年龄超过 `maxAgeMs`（默认上限 `1000ms`）、帧缺少 QPC 时间戳、或 `guardRegion` / 坐标超出客户区整数边界 | 使用刚捕获的新帧并保证同帧定位与点击；确保 `guardRegion` 使用客户区内的合法整数矩形 |

---

## 6. 检查点调试

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 检查点未命中 / 未高亮 | 脚本未调用 `rug.checkpoint.commit`、校验未通过、或未在提交前预约「下一检查点暂停」 | 确认插件声明 `checkpoint` 权限且检查点提交返回 `status="committed"`；仅在 `PausedAtNode` 状态下节点徽章才会高亮 |
| 步进超时 | 超过 `60 秒` 未到达下一个已提交检查点 | 宿主会自动切回普通暂停并清除节点高亮；检查脚本是否卡在等待分支或休眠中 |

---

## 7. 人工介入与异常恢复

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 点击「交还控制」后任务仍停在等待状态 | **预期行为**：交还控制只把仲裁器切回「自动化可用」，不会自动恢复脚本 | 确认现场已修复后，显式点击「验证恢复」 |
| 点击「验证恢复」失败并回到等待 | 1) 未先点击「交还控制」（返回 `ResourceUnavailable`）；2) 现场画面未满足 `recovery.json` 模板阈值（返回 `ValidationRejected`） | 先点「交还控制」确认出现「自动化可用」，再确保目标画面满足恢复条件后点「验证恢复」 |
| 实例已停止无法原地恢复 | 触发了显式 `Stop`、权限撤销、不可恢复 Lua 错误，或普通非恢复输入任务被外部键鼠接管 | 旧实例已结束，不能继续原协程；排查后重新启动新实例 |
| 找不到事故 JSON / PNG | 事故目录默认位于 `<当前工作目录>\logs\anomalies`，而非 `%LOCALAPPDATA%` | 在启动 `Rug.UI.exe` 时的工作目录下查找 `logs\anomalies`，或启动前显式设置 `RUG_ANOMALY_ROOT` |

---

## 8. 执行轨迹查询

| 现象 | 常见原因 | 排查与处理 |
| --- | --- | --- |
| 轨迹查看器显示 `Incomplete` | `Rug.UI.exe` 尚未关闭，当前 session 文件仍处于**未封存**状态 | 属于运行期正常提示（同时核对「已知丢失 0」）；关闭宿主后用 `cli\rug.exe trace inspect --json` 核验应为 `readStatus="Valid"` |
| `trace inspect` 漏看后半段事件 | 默认单页上限 `limit=100`（最大 `256`），`page.hasMore=true` | 读取 `page.nextSequence`，传入 `--after-sequence <nextSequence>` 继续翻页直至 `hasMore=false` |
| `readStatus="Valid"` 但业务失败 | 轨迹完整性仅代表日志文件未损坏，**不代表业务成功** | 需结合具体事件（如 `ClickObserved` 的 `status`/`validationState`、`VerifyRecovery` 阶段事件）判断业务结果 |

---

## 9. MCP、Webhook 与 VLM

- **MCP**：
  - 凭据为**一次性**且有效期仅 `60 秒`，文件在连接、过期或撤销后自动删除。
  - 活动连接被撤销后，工具调用返回 `ScopeClosed`，原凭据重连会失败（退出码 `1`），需在设置页重新创建连接。
  - 同时最多 `4` 个活动连接，超限时 Relay 返回退出码 `1` 并提示连接容量已满。
- **Webhook**：
  - 正式宿主强制 `https://` 且不跟随重定向、不带代理、不落盘保存配置；自签名或无效 TLS 证书会被系统拒绝。
  - 开启重试时仅对 HTTP `429` / `503` 重试，15 秒总预算内最多 3 次；撤销或宿主关闭时立即停止新尝试并取消在途请求（2 秒排空预算）。
- **VLM（`Rug.Agent`）**：
  - 当前桌面宿主 `Rug.UI` **默认未接入** VLM 服务，因此不会自动发起模型请求。
  - 仅在受控本地 `llama.cpp` 路由夹具上验证过非流式 `POST /v1/chat/completions`；若能力状态非 `Verified`（如 `Unknown` / `Unsupported`）或图片超出默认 `4 MiB`（绝对上限 `16 MiB`）预算，请求会被直接拒绝，不会静默降级。
