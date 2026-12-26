# 声明式界面（`ui.json`）

Rug 使用原生 WinUI 3 控件免编译渲染插件界面（**不使用 WebView2**）。若插件目录包含 `ui.json`，宿主会在加载和热重载时通过 `SchemaParser` 校验其结构。

---

## 1. 结构限制

- 严格 UTF-8 JSON。
- 最大嵌套深度：`24`；最大节点总数：`1000`。
- 每个节点必须有 `type` 和全局唯一的 `id`。

---

## 2. 支持的节点类型

### 容器节点
- `"Page"`：页面根节点，可包含 `children`。
- `"Group"`：分组容器，可包含 `children`。
- `"SelectorBarGroup"`：分段标签容器，**必须**包含非空 `tabs` 数组，且其子项只能为 `"Tab"`。
- `"Tab"`：标签页，可包含 `children`。

### 卡片节点（不允许包含 `children` 或 `tabs`）

| 卡片 `type` | 必填专属字段 | 说明 |
| --- | --- | --- |
| `"InfoBanner"` | —（可选 `severity`: `"Informational"` \| `"Success"` \| `"Warning"` \| `"Error"`） | 信息提示横幅 |
| `"ToggleCard"` | `stateKey` | 开关卡片（布尔状态） |
| `"SelectCard"` | `stateKey`、`options`（`[{ key, label }]` 非空且 key 唯一） | 下拉选择卡片 |
| `"SliderCard"` | `stateKey`、`min`、`max`（`min < max`，可选 `step > 0`） | 滑块卡片 |
| `"TextCard"` | `stateKey` | 文本输入卡片 |
| `"NumberCard"` | `stateKey`、`min`、`max`（`min < max`，可选 `step > 0`） | 数值输入卡片 |
| `"ButtonCard"` | `command`（可选 `parameter`） | 触发命令按钮 |
| `"PresetPickerCard"` | `stateKey`、`options`、`openFolderCommand`、`importCommand` | 预设选择与导入卡片 |
| `"TaskSelectorCard"` | `stateKey`、`command`（可选 `tasks: [{ id, title }]`） | 任务选择卡片 |
| `"StepFlowView"` | —（可选 `steps: [{ id, title, status?, thumbnail? }]`，`status` 为 `"Waiting"` \| `"Running"` \| `"Succeeded"` \| `"Failed"`） | 步骤流视图 |

---

## 3. 最小示例（来自 `calculator-minimal`）

```json
{
  "type": "Page",
  "id": "calc-minimal-page",
  "title": "Windows Calculator minimal loop",
  "children": [
    {
      "type": "InfoBanner",
      "id": "calc-minimal-banner",
      "title": "Standard mode 0 -> 7",
      "description": "Bind Windows Calculator (Standard mode, display 0) with RUG_EXACT_BOUND_CAPTURE=1, then start.",
      "severity": "Informational"
    }
  ]
}
```

> **热重载提示**：仅修改 `ui.json` 且静态校验通过时，新文案会在真实 WinUI 界面立即生效，不会中断正在运行的 Lua 实例。
