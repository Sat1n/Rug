# Lua API 参考

本文档严格依据 `Rug.UI.Core\Services\LuaRuntime.cs` 实际注册入口编写，完整覆盖当前全部 **14 个公开插件 API**（4 个同步主机函数、8 个异步网关函数、2 个子表协作接口）。

> **重要声明**：除下表列出的 14 个 API 外，当前插件 Lua 运行时**不存在**其他公开 `rug.*` 接口。请勿根据 C# 内部服务名臆测未注册的 Lua 函数。

---

## API 总览

| 分类 | API | 所需权限 | 是否可 `yield` |
| --- | --- | --- | --- |
| 同步主机函数 | `rug.log` | 无 | 否（同步） |
| 同步主机函数 | `rug.get_config` | 无 | 否（同步） |
| 同步主机函数 | `rug.get_state` | 无 | 否（同步） |
| 同步主机函数 | `rug.set_state` | 无 | 否（同步） |
| 异步网关函数 | `rug.sleep` | `timer` | 是 |
| 异步网关函数 | `rug.capture` | `vision.capture` | 是 |
| 异步网关函数 | `rug.find_image` | `vision.match`（外部路径另需 `filesystem`） | 是 |
| 异步网关函数 | `rug.wait_image` | `vision.capture` + `vision.match` + `timer` | 是 |
| 异步网关函数 | `rug.ocr` | `vision.ocr` | 是 |
| 异步网关函数 | `rug.click` | `input` | 是 |
| 异步网关函数 | `rug.click_observed` | `input` + `vision.capture` | 是 |
| 异步网关函数 | `rug.press_key` | `input` | 是 |
| 检查点子表 | `rug.checkpoint.commit` | `checkpoint`（校验取帧另需 `vision.capture`） | 是 |
| 恢复子表 | `rug.agent.resolve_anomaly` | `agent`（归档/验证取帧另需 `vision.capture` / `vision.match`） | 是 |

---

## 一、同步主机函数

### 1. `rug.log(message)` / `rug.log(level, message)`
- **参数**：
  - 1 参数：`message: string`（`level` 默认 `"info"`）。
  - 2 参数：`level: string`（`"trace"`、`"debug"`、`"warn"`/`"warning"`、`"error"`、`"critical"`，其余均映射为 `Information`），`message: string`。
- **返回值**：`nil`。
- **所需权限**：无。
- **生命周期**：可在 `on_init`、`on_tick`、`on_stop`、`on_restore` 中调用；**禁止**在恢复前的顶层仅定义阶段调用。
- **示例**：
  ```lua
  rug.log("info", "[my-plugin] started")
  ```
- **限制**：参数非字符串时抛出 `'Host API rejected the call'`。

### 2. `rug.get_config(key)`
- **参数**：`key: string`（必填）。
- **返回值**：解码后的 Lua 值（table、string、number、boolean 或 `nil`），永不返回 CLR userdata。
- **所需权限**：无。
- **生命周期**：任意阶段只读读取不可变配置快照（`config.json` 默认值 + 宿主覆盖）。
- **示例**：
  ```lua
  local threshold = rug.get_config("match_threshold") or 0.9
  ```
- **限制**：`key` 非字符串时抛出错误。

### 3. `rug.get_state(key)`
- **参数**：`key: string`（必填）。
- **返回值**：解码后的 Lua 值（table、string、number、boolean 或 `nil`）。
- **所需权限**：无。
- **生命周期**：读取实例级 `CommandBus` 状态（初始包含启动入参）。
- **示例**：
  ```lua
  local enabled = rug.get_state("auto_run")
  ```
- **限制**：`key` 非字符串时抛出错误。

### 4. `rug.set_state(key, value)`
- **参数**：`key: string`（必填），`value: nil | boolean | string | number`（必填；支持 int/long/double）。
- **返回值**：`nil`。
- **所需权限**：无。
- **生命周期**：可在正常生命周期回调中调用；**禁止**在恢复前的顶层仅定义阶段调用。
- **示例**：
  ```lua
  rug.set_state("last_status", "ok")
  ```
- **限制**：**拒绝** Lua `table`、`function` 或 `userdata`（抛出 `'Host API rejected the call'`）。

---

## 二、异步网关函数（所有异步函数均在 `on_stop` 中禁止调用）

所有异步函数在准入前均会响应宿主暂停（`PauseRequested`）与停止（停止时平滑转换为 `Stopped`）。

### 5. `rug.sleep(ms)`
- **参数**：`ms: integer`（必填，`Int32`，范围 `0 .. 2147483647`）。
- **返回值**：`true`。
- **所需权限**：`"timer"`。
- **生命周期**：可取消；停止或撤权时立即中断。
- **示例**：
  ```lua
  rug.sleep(200)
  ```
- **限制**：非整数或负数返回 `InvalidParameters`。

### 6. `rug.capture()`
- **参数**：无。
- **返回值**：无可用帧时返回 `nil`；成功时返回表：
  ```lua
  {
    width = 484,
    height = 753,
    stride = 1936,
    observation = {
      schemaVersion = 1,
      observationId = "<guid>",
      frameId = "<guid>",
      frameReference = "<ref>",
      run = { pluginId = "...", instanceId = "...", runGeneration = 1, targetBindingId = "..." },
      image = { width = 484, height = 753, stride = 1936, byteCount = ..., pixelFormat = "Bgra8", coordinateSpace = "..." },
      time = { ... },
      geometry = { imageToClientRelation = "...", clientWidth = ..., clientHeight = ..., clientGeometryVerified = true }
    }
  }
  ```
- **所需权限**：`"vision.capture"`。
- **生命周期**：仅在绑定有效窗口后返回帧。
- **示例**：
  ```lua
  local frame = rug.capture()
  if frame and frame.observation then
      rug.log("info", "frameId=" .. tostring(frame.observation.frameId))
  end
  ```
- **限制**：单帧上限 `64 MiB`，驻留上限 `256 MiB` / `64` 帧。

### 7. `rug.find_image(path, threshold?, region?)`
- **参数**：
  - `path: string`（必填，非空白）：相对路径按插件目录解析；越出插件目录的路径额外要求 `"filesystem"` 权限。
  - `threshold: number?`（可选，默认 `0.8`）：有限浮点数，范围 `[0, 1]`。
  - `region: table?`（可选）：`{ x = int, y = int, width = int, height = int }`，`x >= 0, y >= 0, width >= 1, height >= 1`，须完全落于最新捕获帧内。
- **返回值**：未命中返回 `nil`；命中返回表：
  `{ x = int, y = int, similarity = number, observation = <ObservationEnvelope> }`
  其中 `x, y` 为匹配矩形左上角像素坐标（已叠加 `region.x`/`region.y` 偏移）。
- **所需权限**：`"vision.match"`（目录外模板另需 `"filesystem"`）。
- **生命周期**：依赖当前已捕获的最新帧（须先调用 `rug.capture()`）。
- **示例**：
  ```lua
  local hit = rug.find_image("key_7.png", 0.90)
  if hit then
      rug.log("info", string.format("hit=(%d,%d) score=%.4f", hit.x, hit.y, hit.similarity))
  end
  ```
- **限制**：尚未捕获帧时触发 `ObservationReferenceException`；模板不可读或非法时触发 `InvalidDataException`。

### 8. `rug.wait_image(path, timeout_ms?, threshold?, interval_ms?)`
- **参数**：
  - `path: string`（必填）
  - `timeout_ms: number?`（可选，默认 `5000`，范围 `0 .. 600000`）
  - `threshold: number?`（可选，默认 `0.8`）
  - `interval_ms: number?`（可选，默认 `100`，范围 `1 .. 60000`）
- **返回值**：命中时返回同 `rug.find_image` 的表；超时返回 `nil`。
- **所需权限**：`"vision.capture"`、`"vision.match"`、`"timer"`（目录外模板另需 `"filesystem"`）。
- **生命周期**：内置 Lua 轮询封装（循环调用 `rug.capture` → `rug.find_image` → `rug.sleep`），可被暂停/停止及时中断。
- **示例**：
  ```lua
  local hit = rug.wait_image("display_7.png", 2000, 0.90, 200)
  ```
- **限制**：`timeout_ms` 或 `interval_ms` 越界抛出 `'wait_image timeout/interval is invalid'`。

### 9. `rug.ocr(region?, language?, engine?)`
- **参数**（支持灵活重载）：
  - `region`: `nil` \| `{ x, y, width, height }` 表 \| 引擎/语言简写字符串（`"paddle"`、`"winrt"` 或 BCP-47 语言标签）。
  - `language: string?`（可选；WinRT 下为 BCP-47 语言标签，Paddle 下为模型 ID）。
  - `engine: string?`（可选；`"winrt"` [默认]、`"paddle"` 或 `"paddle:<modelId>"`）。
- **返回值**：表 `{ text = "<换行拼接全文>", observation = <ObservationEnvelope>, blocks = { { text, score, x, y, width, height }, ... }, [1] = ..., [n] = ... }`（1-based 数组同时挂载在根表和 `blocks`）。
- **所需权限**：`"vision.ocr"`。
- **生命周期**：依赖已捕获的最新帧。
- **示例**：
  ```lua
  local res = rug.ocr(nil, "en-US", "winrt")
  rug.log("info", "ocr=" .. tostring(res and res.text or ""))
  ```
- **限制**：便携发行包未打包 ONNX Runtime 与 `models/ocr` 模型，调用 `"paddle"` 将返回 `ErrUnsupported` 或目录不存在错误；WinRT OCR 依赖 Windows 系统语言包。

### 10. `rug.click(x, y, button?, mode?)`
- **参数**：
  - `x: int`, `y: int`（必填，`>= 0`，目标窗口客户区物理像素）。
  - `button: string | int?`（可选，默认 `"left"` / `0`）：`"left"`(0)、`"right"`(1)、`"middle"`(2)、`"x1"`(3)、`"x2"`(4)。
  - `mode: string?`（可选，默认取 `manifest.inputDelivery` 或后台回退）：`"win32sendinput"`/`"sendinput"`/`"foreground"` 或 `"win32postmessage"`/`"postmessage"`/`"background"`。
- **返回值**：`true`。
- **所需权限**：`"input"`。
- **生命周期**：发送前受人工介入仲裁器门禁控制。
- **示例**：
  ```lua
  rug.click(66, 490, "left", "win32sendinput")
  ```
- **限制**：**不执行**观察帧时效、窗口几何与 ROI 一致性复核；正式业务插件强烈建议改用 `rug.click_observed`。

### 11. `rug.click_observed(requestJson)`
- **参数**：`requestJson: string`（必填，严格 JSON 对象，最大 `2048` 字符，禁止重复或未知字段）：
  - `frameReference: string`（必填，`1..128` 字符，取自 `observation.frameReference`）
  - `observationId: string`（必填，非空 GUID）
  - `frameId: string`（必填，非空 GUID）
  - `runGeneration: int64`（必填，`> 0`）
  - `x`, `y: number`（必填，有限浮点数）
  - `coordinateSpace: string`（必填：`"capture-image-pixels"` \| `"roi-local-pixels"` \| `"client-physical-pixels"`）
  - `button: int`（必填，**仅整数** `0..4`）
  - `mode: int`（必填，**仅整数**：`0` = `Win32SendInput`，`1` = `Win32PostMessage`）
  - `policyId: string`（必填，`1..64` 字符；内置策略：`"roi-consistency-v1"` 与 `"roi-consistency-sendinput-v1"`）
  - `maxAgeMs: int?`（可选，`1..2000`，且 `<= policy.MaxAgeMs`，内置策略上限 `1000`）
  - `guardRegion: object?`（可选，精确 4 个整数字段 `{ x, y, width, height }`，`x >= 0, y >= 0, width > 0, height > 0`，须落于客户区边界内）
- **返回值**：表 `{ status = "completed"|"rejected", reason = "...", observationId = "...", frameId = "...", clientPoint = { x, y }, policyId = "...", validationFrames = { ... }, outcomeUncertain = bool }`。
  - 成功：`status == "completed"`，`reason == "RoiConsistent"`。
  - 观察校验拒绝时**不抛 Lua 异常**，直接返回 `status == "rejected"` 与具体 `reason`（`InvalidReference`、`Stale`、`TimeUnavailable`、`GeometryChanged`、`WindowInvalid`、`SceneChanged`、`ValidationUnavailable`、`CoordinateInvalid`、`PolicyUnavailable`）。
- **所需权限**：`"input"` **且** `"vision.capture"`。
- **生命周期**：要求 `observation.geometry.clientGeometryVerified == true`（UWP 窗口需以进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1` 启动宿主）。`guardRegion` 应由同帧前提匹配命中框与模板实际像素宽高构造并裁剪到客户区整数边界；在 `Win32SendInput` 的 `after-move` 阶段触发 `SceneChanged` 时保证 0 次鼠标按下/释放（光标移动发生在 `after-move` 之前）。
- **示例**：参见 [安全输入与观察绑定点击](Input.md) 与 `samples/calculator-minimal/plugin/main.lua`。
- **限制**：`Win32PostMessage` 模式下坐标须 `<= 32767`；`guardRegion` 仅接受整数像素矩形。

### 12. `rug.press_key(key, duration_ms?)`
- **参数**：
  - `key: int`（必填，Win32 Virtual-Key 码，`1..255`）。
  - `duration_ms: int?`（可选，默认 `0`，范围 `0..60000`；`0` 表示单次击键，`> 0` 表示按下保持后释放）。
- **返回值**：`true`。
- **所需权限**：`"input"`。
- **生命周期**：使用插件默认投递模式（不接受单次调用的 `mode` 参数）；保持期间若取消会在 `finally` 释放按键。
- **示例**：
  ```lua
  rug.press_key(0x1B, 0) -- ESC
  ```
- **限制**：`key` 超出 `1..255` 或 `duration_ms` 超出 `0..60000` 返回 `InvalidParameters`。

---

## 三、检查点与异常恢复子表

### 13. `rug.checkpoint.commit(nodeId, stateJson, actionIdsJson)`
- **参数**（3 个必填字符串）：
  - `nodeId: string`（`1..64` 字符，仅允许 ASCII `[A-Za-z0-9._-]`）。
  - `stateJson: string`（合法 JSON，UTF-8 `<= 64 KiB`，深度 `<= 16`，仅有限数，无重复键，禁止包含敏感键名：`password`、`secret`、`apiKey`、`api_key`、`accessToken`、`refreshToken`、`credentials`、`authorization`、`hwnd`、`nativeHandle`、`luaStack`、`clrObject`）。
  - `actionIdsJson: string`（JSON 字符串数组，`<= 128` 个去重 ID，须与已注册检查点节点的 `ActionIds` 集合匹配）。
- **返回值**：表 `{ status = "committed"|"rejected"|"cancelled"|"timed_out", error = "<CheckpointError>", checkpointId = "<guid>|nil", submissionSequence = <int64>|nil }`。
- **所需权限**：`"checkpoint"`（宿主校验取帧另需 `"vision.capture"`）。
- **生命周期**：提交成功后若宿主已预约检查点暂停/步进，则在该节点暂停并高亮显示。
- **示例**：
  ```lua
  local res = rug.checkpoint.commit("panel-ready", '{"step":1}', '["verify"]')
  ```
- **限制**：校验超时默认 `5 秒`（最大 `1 分钟`）；单实例最多 `16` 并发等待者，全局最多 `32` 并发校验器。

### 14. `rug.agent.resolve_anomaly(reason, context)`
- **参数**：
  - `reason: string`（必填，非空白，`<= 256` 字符；须与 `recovery.json` 中的 `reason` 对应）。
  - `context: string`（必填，`<= 2048` 字符；用于记录上下文信息）。
- **返回值**：表 `{ status = "resolved"|"needs_human"|"failed", recoveryId = "<guid>", reason = "...", error = "<RecoveryError>" }`。
- **所需权限**：`"agent"`（归档与视觉验证另需 `"vision.capture"`、`"vision.match"`）。
- **生命周期**：挂起当前协程并进入恢复流程（归档事故 JSON+PNG → `AwaitingHuman`）；人工交还控制且验证通过后返回 `status = "resolved"` 并**在原协程继续执行**，局部变量完整保留。
- **示例**：
  ```lua
  local r = rug.agent.resolve_anomaly("calculator-display-not-zero", "initial_display_not_0")
  if r and r.status == "resolved" then
      rug.log("info", "resumed recoveryId=" .. tostring(r.recoveryId))
  end
  ```
- **限制**：`status == "failed"` 或期间触发 `Stop`/撤权时，实例终止，无法继续原协程。
