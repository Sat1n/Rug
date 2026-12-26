# 调试、检查点与轨迹查询

## 1. 离线静态校验与模板调试

在启动桌面宿主前，优先使用便携包内置的 `cli\rug.exe` 完成离线验证：

```powershell
# 1) 校验 manifest / ui / config / recovery / Lua 语法
.\cli\rug.exe plugin validate .\my-plugin --json

# 2) 用 DevTools 导出的整帧 PNG 测试模板匹配正反例
.\cli\rug.exe vision match --image .\frame_0.png --template .\my-plugin\key_7.png --threshold 0.90 --json
```

在桌面宿主「开发工具」页面，还可以绑定目标窗口后执行实时抓图、冻结帧、框选导出 ROI 与直接匹配测试。

---

## 2. 检查点暂停、步进与节点高亮

插件若声明 `"checkpoint"` 权限并调用 `rug.checkpoint.commit(nodeId, stateJson, actionIdsJson)`：

- **预约下一检查点暂停**：在运行中点击「下一检查点暂停」（默认等待 `60 秒`）。命中已提交检查点后，实例进入 `PausedAtNode`。
- **节点高亮**：只有确认进入 `PausedAtNode`（且无挂起恢复请求）时，状态栏徽章才会高亮显示 `已暂停 · <nodeId> · #<提交序号>`（UIA `ItemStatus = highlighted`）；同一节点再次命中时提交序号同步更新。
- **步进**：处于 `PausedAtNode` 时点击「步进」，宿主恢复执行并预约下一次检查点暂停（`60 秒`超时）；若超时未命中新检查点，宿主自动转入普通暂停并清除节点高亮。

---

## 3. 轨迹查看器与 CLI 查询

- **宿主只读查看器（`TraceViewerPage`）**：
  - 点击「刷新轨迹列表」分别列出**当前保留窗口**（内存）与**历史文件**（磁盘）。
  - 宿主仍在运行时，未封存的磁盘 session 文件会正常显示 `Incomplete · 完整性与任务结果分开；未封存 session 出现 Incomplete 是正常情况 · 本页 <N> 条 · 已知丢失 0`。
  - 选中单条含 `operationId` 的事件后，可点击「查看本次操作」按 `sequence` 逐步核对（只读回看）。
- **CLI 离线核验（关闭宿主后）**：
  ```powershell
  .\cli\rug.exe trace inspect `
      --root "%LOCALAPPDATA%\Rug\traces" `
      --session <session-guid> `
      --trace <trace-guid> `
      --limit 256 `
      --json
  ```
  - 核对 `readStatus == "Valid"` 与 `page.hasMore == false`（若 `hasMore == true`，传入 `--after-sequence <page.nextSequence>` 继续翻页）。
  - **按 `operationId` 配对核验**：对于一次成功的 `ClickObserved`，应存在同 `operationId` 的 `Dispatch` 与后续更高 `sequence` 的 `CallerReturned`（`validationState == "Present"`、`status == "Success"`）。
  - **注意**：轨迹完整（`Valid`）与业务成功是两个独立维度；`Valid` 仅说明日志文件未截断或损坏。
