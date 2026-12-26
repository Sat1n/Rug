# 官方示例插件解析

便携发行包 `samples/` 目录下提供两个经实机端到端验收的 Windows 计算器插件样例，覆盖「基础视觉+观察绑定点击」与「声明式视觉恢复+人工介入」。

---

## 1. `samples/calculator-minimal/plugin`

- **目标**：标准模式 Windows 计算器从 `0` 开始，视觉定位 `7` 键，提交一次 `rug.click_observed`，再用点击后的新帧确认显示变为 `7`。
- **权限**：`["vision.capture", "vision.match", "input", "timer"]`（`inputDelivery: "Win32SendInput"`）。
- **核心设计要点**：
  1. **完整显示模板**：使用 `440×66` 的 `display_0.png` 与 `display_7.png`，防止 `70` 被单个 `0` 误匹配。
  2. **同帧前提与定位**：单次 `rug.capture()` 后在同一帧上先验证 `display_0.png`，不满足则输出 `REJECT reason=unexpected_initial_display` 并保证 0 次输入；满足后再在同一帧定位 `key_7.png`。
  3. **带命中框 `guardRegion` 的观察绑定点击**：以同帧 `initial_zero` 命中坐标和模板实际像素尺寸（`440×66`）构造整数 `guardRegion` 并裁剪在客户区边界内；若匹配后点击前显示变为 `70` 且超出策略容差，宿主返回 `SceneChanged` 并保证 0 次鼠标按下/释放（需以 `RUG_EXACT_BOUND_CAPTURE=1` 启动宿主，且匹配浅色主题、150% DPI）。
  4. **新帧业务确认**：点击成功后轮询获取新帧，确认 `display_7.png` 命中且 `display_0.png` 不再命中。

---

## 2. `samples/calculator-recovery/plugin`

- **目标**：在 `calculator-minimal` 基础上增加声明式异常恢复。
- **权限**：比 `calculator-minimal` 多声明 `"agent"`；新增 `recovery.json` 声明 `calculator-display-not-zero` → `display_0.png`（阈值 `0.90`）。
- **核心设计要点**：
  1. 初始显示为 `0` 时走正常 `0 → 7` 路径。
  2. 初始显示非 `0`（如 `70`）时，调用 `rug.agent.resolve_anomaly("calculator-display-not-zero", ...)` 挂起协程、归档事故 JSON+PNG 并等待人工。
  3. 人工修好现场（清零为 `0`）、点击「交还控制」并点击「验证恢复」通过后，**同一个挂起的 Lua 协程恢复执行**（局部变量 `coroutine_token`、`init_count=1`、`before_recovery_count=1`、`after_recovery_count=1` 完整保留），重新捕获新帧并完成 `0 → 7`。

---

## 3. 快速离线校验命令（便携包根目录执行）

```powershell
.\cli\rug.exe plugin validate .\samples\calculator-minimal\plugin --json
.\cli\rug.exe plugin validate .\samples\calculator-recovery\plugin --json
```

> 如需无输入权限的最简只读示例，请参见 [插件开发入门](GettingStarted.md#1-最小可运行示例无需真实输入权限)。
