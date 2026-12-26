# 插件目录结构与生命周期

## 1. 标准目录结构

插件是插件根目录（默认 `%LOCALAPPDATA%\Rug\plugins`）下的独立子目录：

```text
my-plugin/
├── manifest.json     # 必需：元数据、入口、目标进程、权限、默认输入方式
├── main.lua          # 必需（或 manifest.entry 指定的相对路径）：Lua 逻辑
├── config.json       # 可选：声明式配置项与默认值
├── ui.json           # 可选：原生 WinUI 3 声明式页面布局
├── recovery.json     # 可选：声明式视觉恢复验证器配置
└── *.png             # 可选：模板图片资源（须位于插件目录内）
```

## 2. 打包与编码约束（`PluginUpdatePipeline`）

宿主加载与 CLI `plugin validate` 共用同一套不可变快照抓取与校验管线，受以下硬限制约束：

- **编码**：所有文本文件（JSON / Lua）必须为合法 **UTF-8**（支持并自动剥离 UTF-8 BOM）；非法字节序列会触发 `FILE_ENCODING_INVALID`。
- **路径边界与符号链接**：禁止插件目录或内部任何文件/子目录使用符号链接或重解析点（`PLUGIN_DIR_SYMLINK_REJECTED` / `FILE_SYMLINK_REJECTED`）；禁止路径穿越（`..`）或绝对路径。
- **容量上限**：
  - 单文件 `<= 1 MiB`（`FILE_SIZE_EXCEEDED`）
  - 插件总大小 `<= 4 MiB`
  - 文件数 `<= 128`（`FILE_COUNT_EXCEEDED`），目录数 `<= 128`，最大递归深度 `8`，单目录条目 `<= 4096`。

---

## 3. Lua 沙箱环境

脚本以文本模式编译（`load(..., '@plugin', 't', _ENV)`），在执行前宿主会清除以下危险全局符号（置为 `nil`）：

```text
coroutine, io, os, package, require, dofile, loadfile, load,
debug, luanet, import, load_assembly, collectgarbage
```

同时，每条协程均安装了协作指令看门狗（每 `10,000` 条 Lua VM 指令检查一次取消/超时信号），防止死循环阻塞宿主。

---

## 4. 生命周期回调

`LuaRuntime` 识别以下 4 个全局 Lua 函数：

| 回调 | 调用时机 | 允许 `yield`（调用异步 API）？ | 说明与限制 |
| --- | --- | --- | --- |
| `on_init()` | 顶层代码执行完毕后调用一次 | **允许** | 用于初始化状态或记录启动标记 |
| `on_tick()` | `on_init` 或 `on_restore` 完成后由调度器周期调用（默认间隔 `50 ms`） | **允许** | 主业务循环体；应在每次迭代中做好休眠或条件退出 |
| `on_stop()` | 在途操作排空后的清理阶段调用 | **禁止** | **必须同步完成**，超时上限默认 `1 秒`；在 `on_stop` 中调用异步 API 或抛错会导致清理钩子失败 |
| `on_restore(checkpointJson)` | 从检查点恢复时替代 `on_init` 调用 | **允许** | 恢复前顶层代码以“仅定义模式”运行（`5 秒`上限，禁止 yield、`rug.log`、`rug.set_state`），随后调用 `on_restore` |

---

## 5. 热重载与不可变运行快照

- 每次扫描或文件变更时，宿主在 `PrepareAsync` 阶段一次性将插件文件抓取为内存中的**不可变快照**，随后在 `ValidateAsync` 仅基于该快照完成校验并计算 `contentVersion` 与 `runtimeVersion` 哈希。
- **仅 `ui.json` 变化**（`contentVersion` 变、`runtimeVersion` 不变）：UI 实时刷新，运行中实例不受影响。
- **Lua 或运行时相关文件变化**（`runtimeVersion` 变化）：若存在运行中实例，旧实例继续在其启动快照上运行，界面显示「更新待应用」；待旧实例显式停止后再次触发有效候选并手动启动，新实例才会加载新版快照。
- **候选校验失败**：自动保留上一有效版本，不影响旧界面与旧实例。
