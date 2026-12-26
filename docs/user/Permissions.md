# 权限说明与安全使用

Rug 采用显式最小权限模型：插件必须在 `manifest.json` 中声明所需权限，且在首次运行或权限变更时由用户亲自批准。

---

## 1. 全部权限列表

以下为当前源码（`Rug.UI.Core\Models\Permission.cs`）中定义的全部 9 项合法权限；任何未在列表中定义的权限名都会在静态校验阶段被拒绝（`MANIFEST_PERMISSION_UNKNOWN`）：

| 权限名 | 允许的能力 | 典型风险与说明 |
| --- | --- | --- |
| `timer` | `rug.sleep`、`rug.wait_image` | 低风险：仅控制脚本等待时间 |
| `vision.capture` | `rug.capture`、`rug.click_observed`（验证帧）、检查点与恢复取帧 | 读取目标绑定窗口的画面内容 |
| `vision.match` | `rug.find_image`、`rug.wait_image` | 在已捕获画面上执行 OpenCV 模板匹配 |
| `vision.ocr` | `rug.ocr` | 在已捕获画面上执行文字识别 |
| `input` | `rug.click`、`rug.click_observed`、`rug.press_key` | **高风险**：向目标窗口发送模拟鼠标/键盘输入 |
| `checkpoint` | `rug.checkpoint.commit` | 允许插件提交结构化检查点并参与检查点暂停/步进 |
| `agent` | `rug.agent.resolve_anomaly` | 允许插件在异常时触发事故归档、人工接管或恢复流程 |
| `filesystem` | 允许 `rug.find_image` 加载插件目录**之外**的模板文件路径 | **高风险**：突破插件目录文件读取边界；普通插件一般不需要 |
| `network` | 声明网络权限（当前公开 Lua API 中无内置 HTTP 请求函数） | 若插件声称仅做本地窗口自动化却申请此权限，应保持警惕 |

---

## 2. 权限申请、拒绝与撤销

- **首次申请**：点击「启动绑定任务」时，宿主会弹出权限确认窗口，展示该插件声明的所有权限。
- **拒绝权限（Deny permissions）**：任务不会启动，不会执行任何 Lua 代码，也不会发送任何输入。
- **允许权限（Allow permissions）**：宿主签发本次授权租约并启动任务；同会话内后续启动同一未变更权限的插件无需重复弹窗。
- **撤销权限**：可在宿主界面撤销已有授权。撤销后，正在运行的相关实例会立即收到取消并终止，**无法**继续原地恢复。

---

## 3. 如何判断插件需要哪些权限

1. **先做只读静态校验**（不会运行任何 Lua 代码）：
   ```powershell
   .\cli\rug.exe plugin validate <插件目录> --json
   ```
   查看输出的 `plugin.permissions` 数组。
2. **对照插件用途核查**：
   - 纯画面监控/日志插件：通常只需要 `vision.capture`、`vision.match`（或 `vision.ocr`）、`timer`，**不应**申请 `input` 或 `filesystem`。
   - 需要点击目标窗口的插件：才需要 `input`。
   - 需要异常人工恢复的插件：才需要 `agent`。

---

## 4. 使用来源未知插件的注意事项

- **不要盲目点击「允许权限」**：尤其是申请了 `input` 或 `filesystem` 的未知插件。
- **阅读 `main.lua`**：Rug 仅允许文本模式编译 Lua，且默认屏蔽了 `io`、`os`、`package`、`require`、`dofile`、`loadfile`、`load`、`debug`、`luanet`、`import` 等危险全局符号，但仍应人工检查脚本中的点击坐标、按键与业务判断逻辑。
- **随时可人工接管**：运行带有 `input` 权限的插件时，只要你移动鼠标或按下键盘（外部人工输入），宿主的人工介入仲裁器会立即接管控制权并停止普通自动化输入实例。
- **默认关闭外部集成**：MCP 中继与 Webhook 通知默认均为关闭状态，不会在未经你明确启用的情况下对外暴露状态或发送通知。
