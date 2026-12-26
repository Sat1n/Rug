# 安全输入与观察绑定点击

在 Rug 中编写涉及桌面输入的插件，应严格遵循以下闭环模式，**不得**将固定硬编码坐标、盲目重试或任意延时作为优先方案：

```text
观察当前状态（rug.capture）
  → 判断业务前置条件（同帧 rug.find_image 验证完整显示状态）
  → 定位目标按键（在同一帧上 rug.find_image）
  → 提交观察绑定输入（rug.click_observed + 命中框构造的整数 guardRegion）
  → 获取点击后新帧（rug.capture）
  → 验证业务结果（确认新帧达到预期状态且不再匹配旧状态）
```

---

## 1. 坐标系与投递模式

- **客户区物理像素坐标**：`rug.find_image` 返回匹配矩形左上角 `(x, y)`，点击中心取 `math.floor(hit.x + KEY_HALF_W)`、`math.floor(hit.y + KEY_HALF_H)`。
- **两种软件投递模式**（`Win32InputController`）：
  - `Win32SendInput`（`mode = 0`）：前台输入，点击前会激活目标窗口并**真实移动鼠标光标**。适用于 Windows 计算器等现代 UWP 应用（需要启动宿主时设置进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1`）。
  - `Win32PostMessage`（`mode = 1`）：后台消息输入，坐标须在 signed 16-bit 范围（`<= 32767`）。
- 注：硬件模式 `HardwareKmbox` 当前仅为空骨架，调用会返回 `RUG_ERR_UNSUPPORTED`。

---

## 2. 搜索 ROI vs. 最终匹配命中框（`guardRegion`）

在构造 `guardRegion` 时，必须严格区分两个概念：

1. **搜索 ROI（`display_roi` / `keypad_roi`）**：传给 `rug.find_image(tpl, threshold, roi)` 的大范围候选搜索区域，用于缩小搜索范围、提升速度。
2. **最终匹配命中框（`initial_zero.x`, `initial_zero.y` + 模板宽高）**：`rug.find_image` 在当前帧上实际命中的精确像素矩形。

`guardRegion` **必须基于同帧业务前提的最终匹配命中框与实际模板尺寸构造**，而不是直接把宽泛的搜索 `display_roi` 原样塞进 `guardRegion`：
- 若直接传入过宽的搜索 ROI，容易把无关 UI 区域（如滚动条、时钟或无关高亮）纳入保护而造成误拒，或超出期望的精确显示边界。
- 按实际模板尺寸（如 `display_0.png` 为 `440×66`，来自 DevTools 导出模板的实际像素宽高）叠加 `initial_zero.x`、`initial_zero.y` 并裁剪到 `[0, w]` / `[0, h]` 整数客户区边界，才能精确守卫业务显示区。

### `guardRegion` 整数像素边界、容差与 `after-move` 验证边界

- **整数边界**：`guardRegion` 仅接受精确 4 个整数字段 `{ x, y, width, height }`（`x >= 0, y >= 0, width > 0, height > 0`，须落于目标窗口客户区边界内）。
- **像素差异容差**：
  - `roi-consistency-sendinput-v1`：`MaxAgeMs = 1000`、`Radius = 8`、`MaxChannelDifference = 16`、`MaxMeanDifference = 8`。
  - `roi-consistency-v1`：`MaxAgeMs = 1000`、`Radius = 8`、`MaxChannelDifference = 8`、`MaxMeanDifference = 2`。
  - 只有超出策略容差的像素变化才会触发 `SceneChanged`。
- **`after-move` 验证边界**：前台 `Win32SendInput` 观察绑定点击会依次经历 `lease` → `foreground` → `after-move` 三个验证阶段。若目标画面在光标移动之后、`after-move` 复核时才发生变化，宿主会以 `SceneChanged` 拒绝本次点击并保证 **0 次鼠标按下/释放**，但因为光标移动发生在 `after-move` 复核之前，**不应将“零鼠标按下/释放”泛化为“绝对零鼠标移动”**。

---

## 3. 完整示例（严格对齐 `samples/calculator-minimal/plugin/main.lua`）

以下示例完整保留常量定义（模板尺寸来自 `key_7.png` `32×39` 与 `display_0.png`/`display_7.png` `440×66`）、同帧身份断言、基于 `initial_zero` 命中框构造的整数 `guardRegion`、点击结果判定以及新帧业务确认：

```lua
local KEY_7_HALF_W = 16   -- 32x39 key_7.png 模板的水平中心偏移
local KEY_7_HALF_H = 19   -- 32x39 key_7.png 模板的垂直中心偏移
local DISPLAY_TPL_W = 440 -- 440x66 display_0.png / display_7.png 实际像素宽度
local DISPLAY_TPL_H = 66  -- 440x66 display_0.png / display_7.png 实际像素高度

local capture = rug.capture()
if capture == nil or capture.observation == nil then return end

local w = capture.width
local h = capture.height
-- 搜索 ROI（仅用于缩小 rug.find_image 搜索范围，不直接作为 guardRegion）
local display_roi = { x = 0, y = math.floor(h * 0.14), width = w, height = math.max(1, math.floor(h * 0.24)) }
local keypad_roi  = { x = 0, y = math.floor(h * 0.45), width = w, height = math.max(1, h - math.floor(h * 0.45)) }

local initial_zero = rug.find_image('display_0.png', 0.90, display_roi)
if initial_zero == nil then return end

-- 在同一捕获帧上定位 7 键，防止两帧之间显示值漂移
local hit = rug.find_image('key_7.png', 0.90, keypad_roi)
if hit == nil then return end

local source = hit.observation
assert(source.frameId == initial_zero.observation.frameId, 'display check and key_7 match must share the same frame')

local cx = math.floor(hit.x + KEY_7_HALF_W)
local cy = math.floor(hit.y + KEY_7_HALF_H)

-- 使用同帧 initial_zero 命中框 + 模板实际宽高构造整数 guardRegion，并裁剪在客户区边界内
local guard_x = math.max(0, math.floor(initial_zero.x))
local guard_y = math.max(0, math.floor(initial_zero.y))
local guard_w = math.max(1, math.min(DISPLAY_TPL_W, w - guard_x))
local guard_h = math.max(1, math.min(DISPLAY_TPL_H, h - guard_y))

local request = string.format(
  '{"frameReference":"%s","observationId":"%s","frameId":"%s","runGeneration":%d,"x":%d,"y":%d,"coordinateSpace":"capture-image-pixels","button":0,"mode":0,"policyId":"roi-consistency-sendinput-v1","guardRegion":{"x":%d,"y":%d,"width":%d,"height":%d}}',
  source.frameReference, source.observationId, source.frameId, source.run.runGeneration, cx, cy,
  guard_x, guard_y, guard_w, guard_h
)
local result = rug.click_observed(request)
if result.status ~= 'completed' then
  rug.log('warn', 'click rejected reason=' .. tostring(result.reason))
  return
end

-- 点击后捕获新帧验证业务结果（frameId 必须变化，且 display_7 命中、display_0 消失）
for _ = 1, 10 do
  rug.sleep(200)
  local after_cap = rug.capture()
  if after_cap ~= nil and after_cap.observation ~= nil and after_cap.observation.frameId ~= source.frameId then
    local after_seven = rug.find_image('display_7.png', 0.90, display_roi)
    local after_zero  = rug.find_image('display_0.png', 0.90, display_roi)
    if after_seven ~= nil and after_zero == nil then
      rug.log('info', 'confirmed display=7 confirmFrame=' .. tostring(after_cap.observation.frameId))
      return
    end
  end
end
```

---

## 4. 常见拒绝原因（`status = "rejected"`）

观察校验拒绝时不会抛出 Lua 异常，而是直接返回结果表且不提交鼠标按下/释放：

| `reason` | 含义 | 处理建议 |
| --- | --- | --- |
| `SceneChanged` | 匹配帧之后按键 ROI 或 `guardRegion` 像素变化超过策略容差 | 放弃本次点击，重新捕获新帧并重判业务前提 |
| `Stale` | 帧年龄超过 `maxAgeMs`（内置策略上限 `1000 ms`） | 减少匹配与点击间耗时，使用刚捕获的新帧 |
| `TimeUnavailable` | 捕获帧缺少有效 QPC 时间戳 | 确认使用正常 WGC 捕获路径 |
| `GeometryChanged` / `WindowInvalid` | 窗口移动、缩放、最小化或关闭 | 停止当前输入并检查窗口状态 |
| `CoordinateInvalid` | 目标坐标或 `guardRegion` 超出客户区边界 | 检查客户区尺寸与整数 `guardRegion` 裁剪计算 |
| `PolicyUnavailable` / `ValidationUnavailable` | 未知 `policyId` 或验证帧不可用 | 使用内置 `"roi-consistency-v1"` 或 `"roi-consistency-sendinput-v1"` |
