# Manifest 与配置规范

## 1. `manifest.json` 字段定义

反序列化时字段名大小写不敏感；以下为 `PluginManifest` 与 `PluginUpdatePipeline` 的全部有效字段：

| 字段 | 类型 | 必填 | 默认值 | 校验规则 |
| --- | --- | --- | --- | --- |
| `id` | `string` | 是 | — | 须匹配 `^[A-Za-z0-9][A-Za-z0-9._-]*$`，同一插件根目录下必须唯一 |
| `name` | `string` | 是 | — | 非空字符串，展示在导航栏与权限弹窗 |
| `version` | `string` | 是 | — | 非空字符串（建议语义化版本，如 `"1.0.0"`） |
| `targetProcess` | `string` | 是 | — | 目标进程名（不含 `.exe`，如 `"ApplicationFrameHost"`） |
| `entry` | `string` | 否 | `"main.lua"` | 插件目录内相对路径；禁止根路径、`.`、`..`、空段或符号链接；文件必须存在 |
| `permissions` | `string[]` | 否 | `[]` | 去重后的非空字符串数组；仅允许下表中的 9 个已知权限名 |
| `inputDelivery` | `string` | 否 | 省略时按后台回退（`Win32PostMessage`） | 仅支持 `"Win32SendInput"`（前台）或 `"Win32PostMessage"`（后台） |

### 合法 `permissions` 枚举（精确匹配，不支持通配符）

- `"timer"`
- `"vision.capture"`
- `"vision.match"`
- `"vision.ocr"`
- `"input"`
- `"network"`
- `"filesystem"`
- `"agent"`
- `"checkpoint"`

声明未知权限名会触发 `MANIFEST_PERMISSION_UNKNOWN` 校验失败。

---

## 2. 可选 `config.json` 字段定义

若插件目录包含 `config.json`，根对象须为 `{ "fields": [ ... ] }`：

| 字段 | 类型 | 必填 | 校验规则 |
| --- | --- | --- | --- |
| `key` | `string` | 是 | 唯一，匹配 `^[A-Za-z][A-Za-z0-9_.-]*$`；Lua 中通过 `rug.get_config(key)` 读取 |
| `label` | `string` | 否 | 展示标签 |
| `type` | `string` | 是 | `"CheckBox"` \| `"TextBox"` \| `"Slider"` \| `"ComboBox"` |
| `default` | 按类型 | 是 | 必须与 `type` 匹配 |
| `min` / `max` / `step` | `number` | `Slider` 必填 `min`/`max` | 有限数，`min < max`，`min <= default <= max`；若提供 `step` 须 `> 0` |
| `options` | `string[]` | `ComboBox` 必填 | 非空、去重非空字符串，且必须包含 `default` |

### `config.json` 最小示例
```json
{
  "fields": [
    {
      "key": "match_threshold",
      "label": "匹配阈值",
      "type": "Slider",
      "default": 0.9,
      "min": 0.5,
      "max": 1.0,
      "step": 0.05
    }
  ]
}
```
