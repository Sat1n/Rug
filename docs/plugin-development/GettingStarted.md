# 插件开发入门

本指南面向希望编写 Rug 自动化插件的开发者。你只需要一个文本编辑器、Windows 桌面环境以及便携发行包中的 `Rug.UI.exe` 和 `cli\rug.exe`，无需编译 C# 或 C++ 源码。

---

## 1. 最小可运行示例（无需真实输入权限）

下面是一个不申请 `input` 权限的只读观察插件，仅定时捕获已绑定窗口并输出画面尺寸日志。

新建目录 `hello-observer/`，包含两个 UTF-8 文件：

### `hello-observer/manifest.json`
```json
{
  "id": "hello_observer",
  "name": "Hello Observer",
  "version": "1.0.0",
  "entry": "main.lua",
  "targetProcess": "ApplicationFrameHost",
  "permissions": [
    "vision.capture",
    "timer"
  ]
}
```

### `hello-observer/main.lua`
```lua
local tick_count = 0

function on_init()
    rug.log("info", "[hello-observer] initialized")
end

function on_tick()
    local frame = rug.capture()
    if frame ~= nil then
        tick_count = tick_count + 1
        rug.log("info", string.format(
            "[hello-observer] tick=%d size=%dx%d frame=%s",
            tick_count,
            frame.width,
            frame.height,
            tostring(frame.observation and frame.observation.frameId or "none")
        ))
    else
        rug.log("warn", "[hello-observer] no frame captured yet")
    end
    rug.sleep(1000)
end

function on_stop()
    rug.log("info", "[hello-observer] stopped at tick=" .. tostring(tick_count))
end
```

---

## 2. 离线静态校验

在把插件放入宿主之前，先用随包 CLI 校验语法、Manifest 与权限（不会执行 Lua）：

```powershell
.\cli\rug.exe plugin validate .\hello-observer --json
```

看到 `"ok": true` 且退出码为 `0` 即表示静态校验通过。

> **注意**：`rug plugin validate` 只验证目录结构、UTF-8 编码、JSON Schema、恢复模板有效性与 Lua 语法编译，**不替代**在真实绑定窗口上的运行验收。

---

## 3. 在宿主中运行

1. 将 `hello-observer/` 复制到 `%LOCALAPPDATA%\Rug\plugins\hello-observer\`。
2. 启动 `Rug.UI.exe`，在「开发工具」中拖拽准星绑定目标窗口。
3. 在左侧导航栏点击 **Hello Observer** → 点击 **启动绑定任务** → 在权限对话框核对仅包含 `vision.capture`、`timer` 后点击 **允许权限**。
4. 观察宿主日志或完成后打开「查看执行轨迹」核对事件；结束后点击 **停止实例**。

---

## 推荐阅读顺序

1. [插件目录结构与生命周期](PluginStructure.md)
2. [Manifest 与配置规范](Manifest.md)
3. [Lua API 参考（全部 14 个公开接口）](LuaAPI.md)
4. [声明式界面（ui.json）](UI.md)
5. [视觉定位与模板制作](Vision.md) · [安全输入与观察绑定点击](Input.md)
6. [调试、检查点与轨迹查询](Debugging.md) · [声明式异常恢复](Recovery.md)
7. [CLI 工具参考](CLI.md) · [官方示例解析](Examples.md)
8. 如使用 AI 编程 Agent 编写插件：[AI Agent 专用插件开发指南](AI_AGENT_GUIDE.md)
