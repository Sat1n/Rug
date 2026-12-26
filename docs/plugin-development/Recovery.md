# 声明式异常恢复

当插件检测到业务前置条件异常（例如计算器显示为 `70` 而非 `0`）且希望暂停等待人工修复后**在原 Lua 协程继续执行**，可使用 `recovery.json` 配合 `rug.agent.resolve_anomaly`。

---

## 1. `recovery.json` 严格 Schema

根对象**仅允许**以下 2 个字段：

| 字段 | 类型 | 要求 |
| --- | --- | --- |
| `schemaVersion` | `integer` | 必须为 `1` |
| `validators` | `array` | 长度 `1..32` |

每条验证器对象**仅允许**以下 4 个必填字段：

| 字段 | 类型 | 要求 |
| --- | --- | --- |
| `reason` | `string` | 去空白非空、`<= 256` 字符、忽略大小写唯一；与 Lua `rug.agent.resolve_anomaly(reason, context)` 首个参数对应 |
| `type` | `string` | 当前仅支持 `"template_match"` |
| `template` | `string` | 插件目录内相对 `.png` 路径（`<= 260` 字符，禁止路径穿越、盘符或符号链接）；须为合法非退化 PNG（颜色通道方差非零，禁止纯黑/纯白/纯色） |
| `threshold` | `number` | 转换为 `float` 后须有限且在 `(0, 1]` 内（拒绝 `1e-60` 等下溢为 `0` 的数值） |

### 示例（取自 `samples/calculator-recovery/plugin/recovery.json`）

```json
{
  "schemaVersion": 1,
  "validators": [
    {
      "reason": "calculator-display-not-zero",
      "type": "template_match",
      "template": "display_0.png",
      "threshold": 0.90
    }
  ]
}
```

---

## 2. 事故 JSON、PNG 与 `recoveryId` 关联

触发 `rug.agent.resolve_anomaly` 后，宿主会在事故目录（默认 `<当前工作目录>\logs\anomalies`，可用 `RUG_ANOMALY_ROOT` 覆盖）归档同名的一对文件：

```text
<timestamp>_<ticks>_<pluginId>_<instanceIdNoHyphens>_<hash>.json
<timestamp>_<ticks>_<pluginId>_<instanceIdNoHyphens>_<hash>.png
```

- JSON 中记录 `incidentId`、`instanceId`、`runGeneration`、`recoveryId`、`screenshotPath`（严格指向同前缀 `.png`）、`traceLink`（含 `traceId`）以及恢复验证结果 `verification`（含 `recoveryId`、`generation`、`status`、`error`）。
- 一次完整的“首次错误现场拒验 + 清零后二次验证通过”闭环中：
  - 宿主日志 `RECOVERY_RETURNED`、`CONFIRMED`、事故 JSON 的 `recoveryId`、`verification.recoveryId` 以及轨迹中的 `Validating` / `HandingOff` / `AwaitingHuman` / `Resolved` 事件全部共享同一个 `recoveryId`。
  - 轨迹中可按序列确认 `Validating → HandingOff(ValidationRejected) → AwaitingHuman(ValidationRejected)` → `Validating → Resolved(None)`，随后才允许业务点击，且 `verification.generation == 2`。

---

## 3. 人工恢复与 VLM 辅助恢复的能力边界

- **已验收（默认可用）**：人工处理 + `Return control` + `Verify recovery`（基于 `recovery.json` 确定性 OpenCV 模板匹配）。
- **未默认接入桌面宿主**：`Rug.Agent` 中的 `VlmRecoveryExecutor` 与 `LlamaCppRouterProvider` 仅在受控本地 `llama.cpp` 夹具测试过，当前 `Rug.UI` 桌面宿主**默认不创建 VLM 服务**，因此不会自动发起模型调用；真实外部 VLM 联调留待后续阶段。
