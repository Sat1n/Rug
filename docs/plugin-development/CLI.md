# CLI 工具参考（`cli\rug.exe`）

便携发行包内置自包含命令行工具 `cli\rug.exe`，无需安装 .NET SDK 或配置 `PATH`，可在任意工作目录下直接调用。

---

## 1. 完整命令树

当前 `rug.exe` 仅包含以下 3 个功能子命令与帮助命令（不存在 OCR 或运行插件子命令）：

```powershell
.\cli\rug.exe --help
.\cli\rug.exe help [plugin [validate] | vision [match] | trace [inspect]]
.\cli\rug.exe plugin validate <directory> [--json]
.\cli\rug.exe vision match --image <screenshot.png> --template <template.png> [--roi <x,y,w,h>] [--threshold <0..1>] [--json]
.\cli\rug.exe trace inspect --root <dir> --session <GUID> --trace <GUID> [--operation-id <GUID>] [--after-sequence <n>] [--limit <1..256>] [--json]
```

> 所有子命令均支持 `-h` / `--help`；重复传同一选项会返回退出码 `2`；`vision match` 与 `trace inspect` 支持 `--option=value` 写法。

---

## 2. 统一退出码

| 退出码 | 语义 | 典型场景 |
| --- | --- | --- |
| `0` | 成功 / 有效 | 显示帮助；插件校验通过；轨迹 `readStatus == "Valid"`；模板匹配正常完成（包括 `Matched` 与 `NoMatch`） |
| `1` | 校验失败 / 数据异常 | 插件存在任意错误诊断；轨迹为 `Incomplete` / `Corrupt` / `UnsupportedFormat` / `CapacityExceeded`；图片损坏、超限或 ROI 越界 |
| `2` | 用法错误 | 未知命令/选项、缺少必填参数、重复选项、非法 GUID / ROI / threshold / limit |
| `3` | 环境或 IO 错误 | 目录/文件/轨迹不存在、权限不足、缺少原生依赖 DLL（`Rug.Core.dll` / `opencv_world4.dll` 等） |

---

## 3. 子命令详解与 JSON 输出结构

所有 `--json` 输出均为单对象驼峰格式（`schemaVersion: 1`），均包含顶层 `ok`、`exitCode` 与 `diagnostics: [{ severity, code, stage, file, line, column, message }]`。

### 3.1 `rug plugin validate <directory> [--json]`
- 只读静态校验 `manifest.json`、可选 `config.json`、`ui.json`、`recovery.json` 及 Lua 语法编译，**绝不执行 Lua 代码**。
- 关键 JSON 字段：`targetDirectory`、`plugin: { id, name, version, entry, targetProcess, permissions[], contentVersion, runtimeVersion, files: { captured, luaCompiled, hasConfig, hasUi } }`、`diagnostics[]`。

### 3.2 `rug vision match --image <png> --template <png> [--roi x,y,w,h] [--threshold 0..1] [--json]`
- 参数：
  - `--roi <x,y,w,h>`：可选，4 个十进制整数（`x>=0, y>=0, w>0, h>0`），须位于图像物理边界内。
  - `--threshold <0..1>`：可选，有限浮点数，默认 `0.8`。
- 硬限制：单文件 `<= 16 MiB`、单边 `<= 8192 px`、解码像素 `<= 16,777,216`（`64 MiB` BGRA8）、单次最多返回 `64` 个匹配（达到上限设 `reachedResultLimit=true` 并输出 `MATCH_RESULT_LIMIT_REACHED`）。
- 关键 JSON 字段：`result`（`"Matched"` \| `"NoMatch"` \| `"Error"`）、`coordinateSpace`（`"image-physical-pixels"`）、`matchCount`、`matches: [{ x, y, width, height, score }]`。

### 3.3 `rug trace inspect --root <dir> --session <GUID> --trace <GUID> [--operation-id <GUID>] [--after-sequence <n>] [--limit <1..256>] [--json]`
- 参数：
  - `--after-sequence <n>`：可选整数 `>= 0`，默认 `0`（用于分页）。
  - `--limit <n>`：可选整数 `1..256`，默认 `100`。
  - `--operation-id <GUID>`：可选，仅过滤指定操作 ID 的事件。
- 关键 JSON 字段：`readStatus`、`integrity`、`summary`、`page: { returned, afterSequence, limit, nextSequence, hasMore }`、`events[]`。
- **分页规则**：当 `page.hasMore == true` 时，使用 `--after-sequence <page.nextSequence>` 继续读取，直到 `hasMore == false`。
