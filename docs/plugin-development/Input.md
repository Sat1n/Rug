# 安全输入与观察绑定点击

在 Rug 中编写涉及桌面输入的插件，应严格遵循以下闭环模式，**不得**将固定硬编码坐标、盲目重试或任意延时作为优先方案：

```text
观察当前状态（rug.capture）
  → 判断业务前置条件（同帧 rug.find_image 验证完整显示状态）
  → 定位目标按键（在同一帧上 rug.find_image）
  → 提交观察绑定输入（rug.click_observed + guardRegion）
  → 获取点击后新帧（rug.capture）
  → 验证业务结果（确认新帧达到预期状态且不再匹配旧状态）
```

---

## 1. 坐标系与投递模式

- **客户区物理像素坐标**：`rug.find_image` 返回匹配矩形左上角 `(x, y)`，点击中心一般取 `x + math.floor(template_w / 2)`、`y + math.floor(template_h / 2)`。
- **两种软件投递模式**（`Win32InputController`）：
  - `Win32SendInput`（`mode = 0`）：前台输入，点击前会尝试激活目标窗口。适用于 Windows 计算器等现代 UWP 应用。
  - `Win32PostMessage`（`mode = 1`）：后台消息输入，坐标须在 signed 16-bit 范围（`<= 32767`）。
- 注：硬件模式 `HardwareKmbox` 当前仅为空骨架，调用会返回 `RUG_ERR_UNSUPPORTED`。

---

## 2. 同帧定位与 `rug.click_observed`

为何必须**同帧**确认业务前置条件与定位目标？
- 如果第 1 帧确认显示为 `0`，第 2 帧才定位 `7` 键，则在两帧之间显示可能已变成 `70` 而按键区未变，导致误点击。
- 正确做法：单次 `rug.capture()` 后，在**同一帧**上先匹配 `display_0.png`，再匹配 `key_7.png`，并在 `rug.click_observed` 中传入该帧的 `frameReference`、`observationId`、`frameId`、`runGeneration`，同时用 `guardRegion` 保护显示区！

### `guardRegion` 整数像素边界

- `guardRegion` 接受严格 4 个整数字段：`{ x, y, width, height }`（`x >= 0, y >= 0, width > 0, height > 0`，须落于目标窗口客户区边界内）。
- 点击提交前，宿主会同时复核按键附近 ROI 与 `guardRegion` 区域；只要显示区在匹配完成后、点击落地前发生变化（例如 `0 → 70`），宿主即刻返回 `SceneChanged` 并保证 **0 次鼠标按下/释放**。

### `rug.click_observed` 请求示例（取自 `calculator-minimal`）

```lua
local obs = key_hit.observation
local req = string.format(
    '{"frameReference":"%s","observationId":"%s","frameId":"%s","runGeneration":%d,' ..
    '"x":%d,"y":%d,"coordinateSpace":"capture-image-pixels","button":0,"mode":0,' ..
    '"policyId":"roi-consistency-sendinput-v1","maxAgeMs":1000,' ..
    '"guardRegion":{"x":%d,"y":%d,"width":%d,"height":%d}}',
    obs.frameReference,
    obs.observationId,
    obs.frameId,
    obs.run.runGeneration,
    click_x,
    click_y,
    display_roi.x,
    display_roi.y,
    display_roi.width,
    display_roi.height
)
local res = rug.click_observed(req)
if not res or res.status ~= "completed" then
    rug.log("warn", "click rejected reason=" .. tostring(res and res.reason or "unknown"))
    return
end
```

---

## 3. 常见拒绝原因（`status = "rejected"`）

观察校验拒绝时不会抛出 Lua 异常，而是直接返回结果表且不提交真实输入：

| `reason` | 含义 | 处理建议 |
| --- | --- | --- |
| `SceneChanged` | 匹配帧之后按键 ROI 或 `guardRegion` 画面发生变化 | 放弃本次点击，重新捕获新帧并重判业务前提 |
| `Stale` | 帧年龄超过 `maxAgeMs`（内置策略上限 `1000 ms`） | 减少匹配与点击间耗时，使用刚捕获的新帧 |
| `TimeUnavailable` | 捕获帧缺少有效 QPC 时间戳 | 确认使用正常 WGC 捕获路径 |
| `GeometryChanged` / `WindowInvalid` | 窗口移动、缩放、最小化或关闭 | 停止当前输入并检查窗口状态 |
| `CoordinateInvalid` | 目标坐标或 `guardRegion` 超出客户区边界 | 检查客户区尺寸与整数 `guardRegion` 计算 |
| `PolicyUnavailable` / `ValidationUnavailable` | 未知 `policyId` 或验证帧不可用 | 使用内置 `"roi-consistency-v1"` 或 `"roi-consistency-sendinput-v1"` |

---

## 4. 点击后新帧业务验证

`rug.click_observed` 返回 `status == "completed"` 仅代表输入已被宿主投递且点击瞬间 ROI 一致，**不代表业务已经成功**。必须在点击后捕获**新帧**（`confirmFrame ~= sourceFrame`），确认目标业务状态已达成（例如匹配 `display_7.png` 且不再匹配 `display_0.png`）。
