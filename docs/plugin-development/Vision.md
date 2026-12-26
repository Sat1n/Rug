# 视觉定位与模板制作

本页结合 `calculator-minimal` 与 `calculator-recovery` 两个实机验证插件，说明如何可靠地进行 WGC 抓图、制作模板、选择阈值以及排查误匹配。

---

## 1. WGC 捕获与冻结帧

- Rug 通过 Windows Graphics Capture（WGC）捕获目标绑定窗口的 BGRA8 画面。
- 对于 Windows 计算器等 UWP（`ApplicationFrameHost`）窗口，必须在启动 `Rug.UI.exe` 前设置进程级环境变量 `RUG_EXACT_BOUND_CAPTURE=1`（若宿主已打开需重启），以获得精确的客户区几何元数据（`clientGeometryVerified = true`），这是 `rug.click_observed` 的前置条件。
- 在宿主「开发工具」中绑定窗口后，点击**冻结帧**即可定格当前画面，导出整帧 PNG 或拖拽框选导出 ROI 区域 PNG 作为模板。

---

## 2. 模板制作原则与非退化要求

1. **完整表达业务状态，避免过窄单字符模板**：
   - 反例：如果用极窄的单个 `0` 字符模板匹配计算器显示区，当计算器显示 `70` 时仍会以 `1.0` 分数命中尾部的 `0`，导致误点击。
   - 正例：`calculator-minimal` 使用宽幅 `440×66` 的 `display_0.png` 与 `display_7.png` 覆盖完整显示区，确保只有真正显示 `0` 时才会命中，`70` 会被明确拒绝。
2. **禁止退化模板**：
   - 声明式恢复（`recovery.json`）在静态校验阶段会检测模板在匹配颜色通道上的方差；纯黑、纯白、纯色或仅透明度变化的 PNG 会被 `RECOVERY_TEMPLATE_DEGENERATE` 拒绝。
3. **保存位置与规格**：
   - 模板 PNG 应放在插件目录内（单文件 `<= 1 MiB`，边长 `<= 8192 px`，解码像素 `<= 16,777,216`）。

---

## 3. 阈值选择与离线正反例验证

不要盲目调低阈值来“凑通过”。请使用随包 CLI 在真实截图上同时验证**正例**（应当命中）与**反例**（不应命中）：

```powershell
# 正例：初始显示 0 的截图匹配 display_0.png
.\cli\rug.exe vision match --image .\calc_0.png --template .\plugin\display_0.png --threshold 0.90 --json

# 反例：显示 70 的截图匹配 display_0.png（应返回 NoMatch）
.\cli\rug.exe vision match --image .\calc_70.png --template .\plugin\display_0.png --threshold 0.90 --json
```

实机计算器样例中，`display_0.png`、`display_7.png` 与 `key_7.png` 在 `threshold = 0.90` 下正例实测分数为 `0.9997`～`1.0000`，反例（`7`、`70` 匹配 `display_0.png`）均为 `NoMatch`。

---

## 4. DPI、主题与窗口尺寸影响

- 模板匹配工作在**图像物理像素**空间（`image-physical-pixels`）。
- 切换系统浅色/深色主题、更改 Windows DPI 缩放（如 100% vs 150%/144 DPI）或改变目标窗口大小，都会改变像素渲染结果。
- 随包计算器模板基于 **Light 主题、144 DPI（150%）、`484×753` 窗口、标准模式** 采集；若在其它主题/DPI 下使用，应通过「开发工具」重新截取对应模板，而不是强行降低阈值。

---

## 5. OCR 能力边界

- Lua 提供 `rug.ocr(region?, language?, engine?)`：
  - 默认 `winrt` 引擎使用 Windows 内置 WinRT OCR。
  - `paddle` 引擎需要源码构建时设置 `ONNXRUNTIME_ROOT` 并部署 `models/ocr/` 模型，**不包含在便携 x64 发行包中**。
- `cli\rug.exe` 当前**不提供** OCR 子命令。
