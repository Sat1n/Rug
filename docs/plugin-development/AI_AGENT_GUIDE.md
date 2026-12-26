# AI 编程 Agent 专用 Rug 插件开发指南

本文档独立面向 **Codex、Claude Code、Cursor** 等 AI 编程 Agent，不依赖 Rug 源码仓库内部构建指令。编写或修复 Rug 插件时，请严格遵守以下规范、CLI 工作流与自检清单。

---

## A. 插件开发强制规范

1. **目录与编码要求**
   - 插件必须位于独立目录，至少包含 `manifest.json` 与入口脚本（默认 `main.lua`）；可选 `ui.json`、`config.json`、`recovery.json` 与 `.png` 模板。
   - 所有文本文件必须为合法 **UTF-8**；禁止符号链接/重解析点、路径穿越（`..`）或目录外引用；单文件 `<= 1 MiB`，总大小 `<= 4 MiB`，文件数 `<= 128`。
2. **权威 API 边界（禁止虚构 API）**
   - 仅允许使用 [Lua API 参考](LuaAPI.md) 中实际注册的 **14 个公开接口**：
     - 同步：`rug.log`、`rug.get_config`、`rug.get_state`、`rug.set_state`
     - 异步：`rug.sleep`、`rug.capture`、`rug.find_image`、`rug.wait_image`、`rug.ocr`、`rug.click`、`rug.click_observed`、`rug.press_key`
     - 子表：`rug.checkpoint.commit`、`rug.agent.resolve_anomaly`
   - 沙箱中 `io`、`os`、`package`、`require`、`dofile`、`loadfile`、`load`、`debug`、`coroutine`、`luanet`、`import`、`collectgarbage` 均不可用。
   - **禁止**猜测不存在的 `rug.*` 函数或根据 C# 类名编造 API。
3. **最小权限原则**
   - 仅从 9 个合法权限中按需声明：`timer`、`vision.capture`、`vision.match`、`vision.ocr`、`input`、`network`、`filesystem`、`agent`、`checkpoint`。
   - 只读监控插件禁止声明 `input`；常规插件禁止声明 `filesystem` 或 `network`。
   - **禁止**未经用户显式授权直接执行真实桌面输入。
4. **视觉前置条件与安全输入闭环**
   - 优先遵循：**`rug.capture()` → 同帧验证完整业务前置条件 → 同帧 `rug.find_image()` 定位目标 → `rug.click_observed()`（以同帧前提命中框 + 模板实际尺寸构造并裁剪的整数 `guardRegion`，不要直接传入宽泛搜索 ROI）→ 点击后捕获新帧确认业务结果**。
   - 针对 Windows 计算器等 UWP 窗口的观察绑定点击，运行条件须明确注明：以进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1` 启动宿主（若已启动需重启）、浅色主题、150%（144 DPI）以及前台 `Win32SendInput` 会真实占用鼠标。
   - 禁止以硬编码固定坐标、盲目重试或纯 `sleep` 替代视觉验证。
   - 前置条件不确定或 `click_observed` 返回 `status="rejected"` 时，必须拒绝鼠标按下/释放并保留真实原因。
5. **生命周期、停止与恢复**
   - `on_stop()` 必须**同步**完成且不可调用任何异步 `rug.*` 函数（`1 秒` 超时上限）。
   - 使用 `recovery.json` 时，模板必须非退化（非纯黑/纯白/纯色），阈值须满足 `float` 有限且在 `(0, 1]` 内。

---

## B. 标准命令行开发流程（便携发行包 `cli\rug.exe`）

所有开发与排障优先使用便携包内置的 `cli\rug.exe`（退出码：`0`=有效/完成，`1`=校验失败/数据异常，`2`=参数用法错误，`3`=文件或原生依赖环境错误）：

```powershell
# 1. 查看权威命令帮助
.\cli\rug.exe --help

# 2. 离线静态校验插件（不执行 Lua）
.\cli\rug.exe plugin validate .\samples\calculator-minimal\plugin --json

# 3. 使用真实截图验证模板匹配（正例应 Matched，反例应 NoMatch）
.\cli\rug.exe vision match `
    --image .\frame.png `
    --template .\key_7.png `
    --threshold 0.9 `
    --json

# 4. 离线核验执行轨迹（若 page.hasMore=true，按 page.nextSequence 传 --after-sequence 翻页）
.\cli\rug.exe trace inspect `
    --root <trace-directory> `
    --session <session-guid> `
    --trace <trace-guid> `
    --json
```

### 根据 JSON 诊断继续调试
- `plugin validate` 失败（`exit=1`）：读取 `diagnostics[].code`、`file`、`line`、`column`、`message` 定点修复（如 `LUA_SYNTAX_ERROR`、`MANIFEST_PERMISSION_UNKNOWN`、`RECOVERY_TEMPLATE_DEGENERATE`）。
- `vision match` 结果：`result` 为 `"Matched"` 或 `"NoMatch"` 均返回 `exit=0`；坐标空间为 `"image-physical-pixels"`；若 `reachedResultLimit=true`（上限 64），应缩小 `--roi` 或提高模板区分度。
- `trace inspect` 结果：检查 `readStatus == "Valid"` 与 `page.hasMore == false`；按 `operationId` 配对检查 `ClickObserved` 的 `Dispatch` 与 `CallerReturned`（`validationState == "Present"`、`status == "Success"`）；注意 `Valid` 仅代表轨迹未损坏，不代表业务成功。

---

## C. 可直接复制的 Agent 提示词模板

### 模板 1：从零创建一个 Rug 插件
```text
请严格按照 docs/plugin-development/AI_AGENT_GUIDE.md 和 docs/plugin-development/LuaAPI.md，在 <目标目录> 创建一个 Rug 插件：
- 目标进程：<targetProcess>
- 业务目标：<描述观察前提、操作步骤与成功判定条件>
- 仅使用文档中存在的 14 个公开 Lua API，按最小权限原则编写 manifest.json、main.lua、ui.json（如需恢复再加 recovery.json）。
- 所有点击必须使用同帧定位 + rug.click_observed（带整数 guardRegion）+ 点击后新帧业务验证；不确定场景拒绝输入。
- 完成后运行 `.\cli\rug.exe plugin validate <目标目录> --json` 确认 exit=0 且 ok=true，并明确列出未在真实桌面执行的验证项。
```

### 模板 2：根据截图与业务需求制作模板定位逻辑
```text
我提供了正例截图 <positive.png>、反例截图 <negative.png> 和候选模板 <template.png>。
请先使用 `.\cli\rug.exe vision match --image ... --template ... --threshold <t> --json` 分别测试正例（必须 Matched）与反例（必须 NoMatch）：
- 如果反例误匹配，说明原因并提出扩大模板覆盖完整业务区域或增加 ROI 约束的方案，禁止盲目降低阈值。
- 基于验证通过的模板尺寸与坐标，编写同帧验证前置条件、定位目标、构造整数 guardRegion 并调用 rug.click_observed 的 Lua 代码，随后用 `.\cli\rug.exe plugin validate` 校验通过。
```

### 模板 3：根据 CLI 错误诊断修复插件
```text
运行 `.\cli\rug.exe plugin validate <插件目录> --json` 返回了以下错误诊断：
<粘贴完整 JSON 输出>
请仅针对 diagnostics 中报告的 code、file、line、column 进行最小范围修复：
- 不要放宽业务安全前提，不要引入不存在的 Lua API，不要添加无关权限。
- 修复后重新运行 `.\cli\rug.exe plugin validate <插件目录> --json` 确认 exit=0、ok=true、diagnostics 为空。
```

### 模板 4：根据执行轨迹与事故记录分析运行失败
```text
请分析以下 Rug 运行失败现场：
- 轨迹目录：<trace-root>，session=<session-guid>，trace=<trace-guid>
- 事故记录（如有）：<incident.json> 与对应截图 <incident.png>
请先用 `.\cli\rug.exe trace inspect --root <trace-root> --session <session-guid> --trace <trace-guid> --limit 256 --json`（如 page.hasMore=true 请按 nextSequence 翻页读完）检查：
1. 轨迹是否 Valid、是否缺失 Stop、点击派发次数及每个 ClickObserved 的 operationId 配对结果（status/reason/validationState）。
2. 若涉及恢复，核对 recoveryId 是否在日志、事故 JSON、verification 与轨迹阶段事件中一致，以及点击是否严格发生在 Resolved 之后。
3. 给出基于实际证据的根因分析与最小修复建议，不要把未证实的猜测写成确定结论。
```

---

## D. Agent 开发完成自检清单

在向用户交付插件前，逐项核对：

- [ ] `cli\rug.exe plugin validate <插件目录> --json` 返回 `exit=0` 且 `ok=true`（静态校验通过）。
- [ ] 脚本中调用的全部 `rug.*` 函数均在 [Lua API 参考](LuaAPI.md) 的 14 个真实接口列表中。
- [ ] `manifest.json` 仅包含必需的合法权限，无无关权限（如只读插件不含 `input`）。
- [ ] 使用 `cli\rug.exe vision match` 对真实截图完成正例与反例模板验证（非退化 PNG）。
- [ ] 前置条件不满足或观察绑定点击被拒时，插件明确拒绝输入（0 次点击）并记录原因。
- [ ] 输入完成后通过捕获**新帧**验证业务结果，而非把输入返回当作业务成功。
- [ ] `on_stop()` 为纯同步清理；若使用恢复，`recovery.json` 与 `resolve_anomaly` 路径清晰。
- [ ] 在交付说明中明确区分**已完成静态/离线验证项**与**尚未执行的真实桌面实机验证项**。
