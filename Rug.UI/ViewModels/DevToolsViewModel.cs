using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Helpers;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Rug.UI.Helpers;
using Rug.UI.Models;

namespace Rug.UI.ViewModels;

/// <summary>
/// Backing view-model for the Dev Tools sandbox. Orchestrates window binding,
/// the WGC+OCR live-preview loop, the input self-tests and the 100x full-chain
/// stress run. All native work happens on background threads (the services use
/// Task.Run/MTA); UI-facing updates are pushed through <see cref="Logged"/> and
/// <see cref="FrameReady"/> events that the view marshals onto the UI thread.
/// </summary>
public partial class DevToolsViewModel : ObservableObject
{
    // Virtual-key codes that must NEVER be synthesized (Windows key). Fn is not a
    // VK at all (hardware-only), so it cannot appear in the sequence by construction.
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private readonly ICaptureService _capture;
    private readonly IWindowSpyService _windowSpy;
    private readonly IOcrService _ocr;
    private readonly IInputService _input;
    private readonly IInputArbiter _arbiter;
    private readonly IInputInterventionCoordinator _intervention;
    private readonly ITemplateMatchService? _templateMatcher;
    internal PngValidationLimits TemplateValidationLimits { get; set; } = PngValidationLimits.Default;
    private readonly InputOwner _owner = InputOwner.ForDevTools("host.devtools");
    private InputTarget? _inputTarget;
    public InputTarget? BoundInputTarget => _inputTarget;
    private Action? _validateInput;
    private IInputSession? _inputSession;

    private CancellationTokenSource? _previewCts;
    private Task? _previewTask;
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private volatile bool _previewDesired;
    private long _previewLifecycleEpoch;
    private readonly object _freezeSync = new();
    private CancellationTokenSource? _freezeCts;
    private long _previewSessionGeneration;
    private long _freezeGeneration;
    private long _activeExportId;
    private PreviewFrame? _displayedFrame;
    private readonly List<Task> _inflightExports = new();
    private readonly SemaphoreSlim _matchNativeGate = new(1, 1);
    private readonly object _matchSync = new();
    private CancellationTokenSource? _matchCts;
    private long _matchGeneration;
    private readonly List<Task> _inflightMatches = new();
    private IReadOnlyList<TemplateMatchResult> _currentMatchHits = Array.Empty<TemplateMatchResult>();
    private volatile bool _closing;
    public bool IsClosing => _closing;
    public long PreviewSessionGeneration => Volatile.Read(ref _previewSessionGeneration);
    public long FreezeGeneration => Volatile.Read(ref _freezeGeneration);
    public long MatchGeneration => Volatile.Read(ref _matchGeneration);
    private readonly Rug.UI.Helpers.HostShutdownSequence _shutdown = new();
    public Task<IReadOnlyList<string>> ShutdownAsync()
    {
        _closing = true;
        _previewDesired = false;
        Interlocked.Increment(ref _previewLifecycleEpoch);
        Interlocked.Increment(ref _previewSessionGeneration);
        ClearFreezeState(reason: null, clearDisplayedFrame: true);
        return _shutdown.RunAsync(new (string, Func<Task>)[] {
            ("preview-drain", StopPreviewAsync),
            ("exports-drain", DrainExportsAsync),
            ("match-drain", DrainMatchesAsync),
            ("commands-drain", async () => {
                var tasks = new[] {
                    TestMouseCommand.ExecutionTask,
                    TestKeyboardCommand.ExecutionTask,
                    StressTestCommand.ExecutionTask,
                    TogglePreviewCommand.ExecutionTask,
                    BindCurrentWindowCommand.ExecutionTask,
                    ResumePreviewCommand.ExecutionTask,
                    RunMatchCommand.ExecutionTask,
                };
                await Task.WhenAll(tasks.Where(t => t is not null).Cast<Task>());
            }) }, Console.WriteLine);
    }

    private Task DrainExportsAsync()
    {
        Task[] snapshot;
        lock (_freezeSync)
        {
            snapshot = _inflightExports.ToArray();
        }
        return snapshot.Length == 0 ? Task.CompletedTask : Task.WhenAll(snapshot);
    }

    private Task DrainMatchesAsync()
    {
        Task[] snapshot;
        lock (_matchSync)
        {
            snapshot = _inflightMatches.ToArray();
        }
        return snapshot.Length == 0 ? Task.CompletedTask : Task.WhenAll(snapshot);
    }

    public DevToolsViewModel(
        ICaptureService capture, IWindowSpyService windowSpy, IOcrService ocr, IInputService input, IInputArbiter arbiter,
        IInputInterventionCoordinator intervention, ITemplateMatchService? templateMatcher = null)
    {
        _capture = capture;
        _windowSpy = windowSpy;
        _ocr = ocr;
        _input = input;
        _arbiter = arbiter;
        _intervention = intervention;
        _templateMatcher = templateMatcher;

        try
        {
            foreach (string id in _ocr.ListPaddleModelIds())
            {
                PaddleModelIds.Add(id);
            }
            if (PaddleModelIds.Count > 0)
            {
                SelectedPaddleModelId = PaddleModelIds[0];
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warn, "Init", $"加载 Paddle 模型列表失败: {ex.Message}");
        }
    }

    /// <summary>Raised for every console line; the view appends on the UI thread.</summary>
    public event EventHandler<LogEntry>? Logged;

    /// <summary>Raised for each preview frame + OCR overlay; the view renders it.</summary>
    public event EventHandler<PreviewFrame>? FrameReady;

    /// <summary>Raised whenever frozen snapshot / ROI state is cleared (resume, rebind, leave page, shutdown).</summary>
    public event EventHandler? FreezeStateCleared;

    /// <summary>Raised whenever the committed physical-pixel ROI selection changes.</summary>
    public event EventHandler<Rect?>? SelectedRoiChanged;

    /// <summary>Raised whenever frozen-frame template match overlay results change or are cleared.</summary>
    public event EventHandler<IReadOnlyList<TemplateMatchResult>>? MatchResultsChanged;

    public ObservableCollection<string> PaddleModelIds { get; } = new();

    public ObservableCollection<DevToolsMatchHitItem> MatchResults { get; } = new();

    public IReadOnlyList<TemplateMatchResult> CurrentMatchHits => _currentMatchHits;

    public IReadOnlyList<OcrEngineType> OcrEngines { get; } = new[] { OcrEngineType.WinRt, OcrEngineType.Paddle };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BoundHwndText))]
    [NotifyPropertyChangedFor(nameof(BoundTitleText))]
    [NotifyPropertyChangedFor(nameof(BoundProcessText))]
    [NotifyPropertyChangedFor(nameof(BoundSizeText))]
    [NotifyPropertyChangedFor(nameof(BoundDpiText))]
    [NotifyPropertyChangedFor(nameof(BoundMonitorText))]
    [NotifyPropertyChangedFor(nameof(HasBoundWindow))]
    private WindowInfo? boundWindow;

    public bool HasBoundWindow => BoundWindow is not null;
    public string BoundHwndText => BoundWindow?.HexHwnd ?? "—";
    public string BoundTitleText => string.IsNullOrEmpty(BoundWindow?.Title) ? "—" : BoundWindow!.Title;
    public string BoundProcessText => string.IsNullOrEmpty(BoundWindow?.ProcessName) ? "—" : BoundWindow!.ProcessName;
    public string BoundSizeText => BoundWindow is null ? "—" : $"{BoundWindow.Width} × {BoundWindow.Height}";
    public string BoundDpiText => BoundWindow is null ? "—" : $"{BoundWindow.DpiPercent}%";
    public string BoundMonitorText => BoundWindow?.MonitorDescription ?? "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewToggleText))]
    [NotifyPropertyChangedFor(nameof(HasVisualFrame))]
    [NotifyPropertyChangedFor(nameof(FreezeStatusText))]
    [NotifyPropertyChangedFor(nameof(CanTogglePreview))]
    private bool isPreviewRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFreeze))]
    [NotifyPropertyChangedFor(nameof(FreezeStatusText))]
    private bool hasDisplayedFrame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFreeze))]
    [NotifyPropertyChangedFor(nameof(CanResumePreview))]
    [NotifyPropertyChangedFor(nameof(CanTogglePreview))]
    [NotifyPropertyChangedFor(nameof(HasVisualFrame))]
    [NotifyPropertyChangedFor(nameof(HasSelectedRoi))]
    [NotifyPropertyChangedFor(nameof(CanCopyRoi))]
    [NotifyPropertyChangedFor(nameof(CanClearRoi))]
    [NotifyPropertyChangedFor(nameof(CanSaveFullFrame))]
    [NotifyPropertyChangedFor(nameof(CanExportRoi))]
    [NotifyPropertyChangedFor(nameof(CanRunMatch))]
    [NotifyPropertyChangedFor(nameof(CanBrowseTemplate))]
    [NotifyPropertyChangedFor(nameof(FreezeStatusText))]
    [NotifyPropertyChangedFor(nameof(RoiDisplayText))]
    [NotifyPropertyChangedFor(nameof(RoiCliArgument))]
    private bool isFrozen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRoi))]
    [NotifyPropertyChangedFor(nameof(CanCopyRoi))]
    [NotifyPropertyChangedFor(nameof(CanClearRoi))]
    [NotifyPropertyChangedFor(nameof(CanSaveFullFrame))]
    [NotifyPropertyChangedFor(nameof(CanExportRoi))]
    [NotifyPropertyChangedFor(nameof(CanRunMatch))]
    [NotifyPropertyChangedFor(nameof(FreezeStatusText))]
    private FrozenFrameSnapshot? frozenSnapshot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRoi))]
    [NotifyPropertyChangedFor(nameof(CanCopyRoi))]
    [NotifyPropertyChangedFor(nameof(CanClearRoi))]
    [NotifyPropertyChangedFor(nameof(CanExportRoi))]
    [NotifyPropertyChangedFor(nameof(RoiDisplayText))]
    [NotifyPropertyChangedFor(nameof(RoiCliArgument))]
    private Rect? selectedRoi;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveFullFrame))]
    [NotifyPropertyChangedFor(nameof(CanExportRoi))]
    private bool isExporting;

    [ObservableProperty]
    private string exportStatusText = string.Empty;

    [ObservableProperty]
    private string matchTemplatePath = string.Empty;

    [ObservableProperty]
    private bool matchUseSelectedRoi;

    [ObservableProperty]
    private string matchThresholdText = "0.8";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunMatch))]
    private bool isMatching;

    [ObservableProperty]
    private DevToolsMatchOutcomeKind matchOutcomeKind = DevToolsMatchOutcomeKind.None;

    [ObservableProperty]
    private string matchStatusText = string.Empty;

    [ObservableProperty]
    private string matchLimitWarningText = string.Empty;

    [ObservableProperty]
    private string matchResultSummaryText = string.Empty;

    [ObservableProperty]
    private bool isOcrOverlayEnabled = true;

    [ObservableProperty]
    private bool useBackgroundInput = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPaddleSelected))]
    private OcrEngineType selectedOcrEngine = OcrEngineType.WinRt;

    [ObservableProperty]
    private string? selectedPaddleModelId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool isBusy;

    public bool IsIdle => !IsBusy;

    public bool IsPaddleSelected => SelectedOcrEngine == OcrEngineType.Paddle;

    public string PreviewToggleText => IsPreviewRunning ? "暂停预览" : "开启实时预览";

    public bool CanTogglePreview => !_closing && !IsFrozen;
    public bool CanFreeze => !_closing && !IsFrozen && HasDisplayedFrame;
    public bool CanResumePreview => !_closing && IsFrozen;
    public bool HasVisualFrame => IsPreviewRunning || IsFrozen;
    public bool HasSelectedRoi => IsFrozen && FrozenSnapshot is not null && SelectedRoi is not null;
    public bool CanCopyRoi => HasSelectedRoi;
    public bool CanClearRoi => HasSelectedRoi;
    public bool CanSaveFullFrame => !_closing && !IsExporting && IsFrozen && FrozenSnapshot is not null;
    public bool CanExportRoi => !_closing && !IsExporting && IsFrozen && FrozenSnapshot is not null && SelectedRoi is not null;
    public bool CanRunMatch => !_closing && !IsMatching && IsFrozen && FrozenSnapshot is not null;
    public bool CanBrowseTemplate => !_closing && IsFrozen;

    public string FreezeStatusText
    {
        get
        {
            if (IsFrozen && FrozenSnapshot is { } snap)
            {
                return $"已冻结 {snap.Frame.Width}×{snap.Frame.Height}（快照 #{snap.Generation}）";
            }
            if (IsPreviewRunning)
            {
                return HasDisplayedFrame ? "实时预览中（可冻结当前帧）" : "实时预览中（等待首帧…）";
            }
            return "未冻结";
        }
    }

    public string RoiDisplayText => IsFrozen
        ? DevToolsFreezeRoi.FormatRoiSummary(SelectedRoi)
        : "未冻结（先冻结当前帧后拖拽框选 ROI）";

    public string RoiCliArgument => SelectedRoi is { } r && IsFrozen
        ? DevToolsFreezeRoi.FormatCliRoiArgument(r)
        : string.Empty;

    partial void OnSelectedRoiChanged(Rect? value)
    {
        SelectedRoiChanged?.Invoke(this, value);
        if (MatchUseSelectedRoi)
        {
            InvalidateMatchResults();
        }
    }

    partial void OnMatchTemplatePathChanged(string value) => InvalidateMatchResults();

    partial void OnMatchUseSelectedRoiChanged(bool value) => InvalidateMatchResults();

    partial void OnMatchThresholdTextChanged(string value) => InvalidateMatchResults();

    /// <summary>Called by the view once it has subscribed to <see cref="Logged"/>.</summary>
    public void OnViewReady()
    {
        Log(LogLevel.Info, "Init", "Dev Tools 沙箱就绪。请把右上角准星拖到目标窗口完成绑定。");
        Log(LogLevel.Info, "Init", PaddleModelIds.Count > 0
            ? $"发现 Paddle 模型: [{string.Join(", ", PaddleModelIds)}]"
            : "未发现 Paddle 模型（Paddle 引擎将不可用）。");
    }

    // --- Window binding (Spy++-style crosshair) -------------------------------

    /// <summary>Live highlight helper the view calls during the crosshair drag.</summary>
    public WindowInfo? SpyCurrentWindow() => _windowSpy.ResolveAtCurrentCursor();

    [RelayCommand]
    private async Task BindCurrentWindowAsync()
    {
        WindowInfo? info = _windowSpy.ResolveAtCurrentCursor();
        if (info is null || info.Hwnd == 0)
        {
            Log(LogLevel.Warn, "Spy", "未在光标下找到窗口，绑定取消。");
            return;
        }

        bool hadFreeze = IsFrozen || SelectedRoi is not null;
        Interlocked.Increment(ref _previewSessionGeneration);
        ClearFreezeState(reason: null, clearDisplayedFrame: true);
        if (hadFreeze)
        {
            Log(LogLevel.Info, "Freeze", "换绑窗口已清理冻结快照与 ROI 选区。");
        }

        BoundWindow = info;
        _inputTarget = null;
        Log(LogLevel.Success, "Spy",
            $"已绑定 {info.HexHwnd} \"{info.Title}\" 进程={info.ProcessName} " +
            $"尺寸={info.Width}x{info.Height} DPI={info.DpiPercent}%");

        await ApplyInputTargetAsync();

        // Keep a running preview pointed at the newly bound window.
        if (IsPreviewRunning)
        {
            await RestartCaptureAsync();
        }
    }

    // --- Coordinate picker (client-space point for scripting) -----------------

    [ObservableProperty]
    private string pickedClientText = "—";

    private PointInt? _lastPickedPoint;

    /// <summary>Live client-space coord under the cursor, for the picker drag readout.</summary>
    public string SpyClientPointText()
    {
        if (BoundWindow is null)
        {
            return "未绑定窗口";
        }
        PointInt? p = _windowSpy.ClientPointUnderCursor(BoundWindow.Hwnd);
        return p is null ? "无法取点" : $"({p.Value.X}, {p.Value.Y})";
    }

    /// <summary>Commit the client-space point currently under the cursor (called on drag release).</summary>
    public void PickClientPoint()
    {
        if (BoundWindow is null)
        {
            Log(LogLevel.Warn, "Picker", "请先绑定窗口再取坐标。");
            return;
        }

        PointInt? p = _windowSpy.ClientPointUnderCursor(BoundWindow.Hwnd);
        if (p is null)
        {
            Log(LogLevel.Warn, "Picker", "取点失败。");
            return;
        }

        _lastPickedPoint = p;
        PickedClientText = $"({p.Value.X}, {p.Value.Y})";

        // Also give the logical DIP equivalent — WinUI/XAML-side scripts reason in DIPs,
        // while the input API consumes the physical client coordinate.
        double dpi = BoundWindow.DpiScale * 96.0;
        PointInt logical = DpiHelper.PhysicalToLogical(p.Value, dpi);

        Log(LogLevel.Success, "Picker",
            $"客户区物理坐标 {PickedClientText} · 逻辑(DIP) ({logical.X}, {logical.Y}) " +
            $"@ {BoundWindow.DpiPercent}% [{BoundWindow.MonitorName}]（客户区 {ClientWidth}x{ClientHeight}）");
    }

    /// <summary>The last picked point as "x,y" for clipboard/script use, or empty.</summary>
    public string PickedPointRaw => _lastPickedPoint is { } p ? $"{p.X},{p.Y}" : string.Empty;

    // --- Freeze frame, ROI selection, and on-demand PNG export ---------------

    /// <summary>
    /// Records the frame that has actually been rendered on the DevTools preview surface.
    /// Ignored while frozen, closing, or when the frame belongs to an older preview session.
    /// </summary>
    public bool RecordDisplayedFrame(PreviewFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_closing || IsFrozen || frame.SessionGeneration != PreviewSessionGeneration)
        {
            return false;
        }
        if (frame.TargetHwnd != 0 && BoundWindow?.Hwnd != frame.TargetHwnd)
        {
            return false;
        }

        CapturedFrame f = frame.Frame;
        if (f.Pixels is null || f.Width <= 0 || f.Height <= 0 ||
            f.Stride < checked(f.Width * 4) ||
            f.Pixels.Length < checked(f.Stride * f.Height))
        {
            return false;
        }

        _displayedFrame = frame;
        HasDisplayedFrame = true;
        return true;
    }

    [RelayCommand]
    private void FreezeFrame() => FreezeDisplayedFrame();

    /// <summary>
    /// Freezes the currently displayed frame into an immutable deep-cloned snapshot.
    /// Subsequent incoming preview frames do not overwrite this snapshot until resumed/cleared.
    /// </summary>
    public bool FreezeDisplayedFrame()
    {
        if (_closing || IsFrozen || _displayedFrame is not { } displayed)
        {
            return false;
        }

        CapturedFrame cloned = FramePngEncoder.CloneFrame(displayed.Frame);
        IReadOnlyList<OcrTextBlock> boxesCopy = displayed.Boxes.Count == 0
            ? Array.Empty<OcrTextBlock>()
            : displayed.Boxes.ToArray();

        long gen;
        lock (_freezeSync)
        {
            CancelFreezeCtsNoLock();
            _freezeCts = new CancellationTokenSource();
            gen = Interlocked.Increment(ref _freezeGeneration);
        }

        FrozenSnapshot = new FrozenFrameSnapshot(gen, cloned, boxesCopy);
        SelectedRoi = null;
        ExportStatusText = string.Empty;
        InvalidateMatchResults();
        IsFrozen = true;

        Log(LogLevel.Success, "Freeze",
            $"已冻结当前帧 {cloned.Width}×{cloned.Height}（快照 #{gen}）。拖拽画面可框选物理像素 ROI。");
        return true;
    }

    [RelayCommand]
    public async Task ResumePreviewAsync()
    {
        if (_closing)
        {
            return;
        }

        bool wasFrozen = IsFrozen || SelectedRoi is not null || FrozenSnapshot is not null;
        Interlocked.Increment(ref _previewSessionGeneration);
        ClearFreezeState(reason: null, clearDisplayedFrame: true);

        if (wasFrozen)
        {
            Log(LogLevel.Info, "Freeze", "已恢复实时预览，选区与冻结快照已清理。");
        }

        if (BoundWindow is not null)
        {
            if (IsPreviewRunning)
            {
                _previewDesired = true;
                await RestartCaptureAsync();
            }
            else
            {
                await StartPreviewAsync();
            }
        }
    }

    public bool SetSelectedRoi(Rect? roi)
    {
        if (_closing || !IsFrozen || FrozenSnapshot is not { } snap)
        {
            SelectedRoi = null;
            return false;
        }

        if (roi is not { } r)
        {
            SelectedRoi = null;
            return false;
        }

        if (r.Width <= 0 || r.Height <= 0 ||
            r.X < 0 || r.Y < 0 ||
            (long)r.X + r.Width > snap.Frame.Width ||
            (long)r.Y + r.Height > snap.Frame.Height)
        {
            SelectedRoi = null;
            return false;
        }

        SelectedRoi = r;
        return true;
    }

    [RelayCommand]
    private void ClearRoi()
    {
        SelectedRoi = null;
        ExportStatusText = string.Empty;
    }

    public void ClearFreezeState(string? reason = null, bool clearDisplayedFrame = true)
    {
        lock (_freezeSync)
        {
            CancelFreezeCtsNoLock();
            Interlocked.Increment(ref _freezeGeneration);
            Interlocked.Increment(ref _activeExportId);
        }

        IsExporting = false;
        InvalidateMatchResults();
        FrozenSnapshot = null;
        SelectedRoi = null;
        IsFrozen = false;
        if (clearDisplayedFrame)
        {
            _displayedFrame = null;
            HasDisplayedFrame = false;
        }
        ExportStatusText = reason ?? string.Empty;
        FreezeStateCleared?.Invoke(this, EventArgs.Empty);
    }

    // --- Frozen-frame template matching (5B-02) -------------------------------

    /// <summary>
    /// Cancels any active match generation and clears previous match overlays and results.
    /// Called whenever match inputs (template, threshold, scope/ROI) change or when freeze state clears.
    /// </summary>
    public void InvalidateMatchResults()
    {
        lock (_matchSync)
        {
            CancelMatchCtsNoLock();
            Interlocked.Increment(ref _matchGeneration);
        }

        IsMatching = false;
        ClearDisplayedMatchResults();
    }

    private void ClearDisplayedMatchResults()
    {
        _currentMatchHits = Array.Empty<TemplateMatchResult>();
        if (MatchResults.Count > 0)
        {
            MatchResults.Clear();
        }
        MatchOutcomeKind = DevToolsMatchOutcomeKind.None;
        MatchStatusText = string.Empty;
        MatchLimitWarningText = string.Empty;
        MatchResultSummaryText = string.Empty;
        MatchResultsChanged?.Invoke(this, _currentMatchHits);
    }

    /// <summary>
    /// Opens a template PNG picker via the caller-supplied delegate, fencing both completion and
    /// failure against freeze-generation changes and host shutdown so picker exceptions (such as
    /// COMException 0x80004005 when Windows.Storage.Pickers runs elevated) never escape UI handlers.
    /// </summary>
    public async Task<bool> BrowseTemplateAsync(Func<Task<string?>> pickTemplatePathAsync)
    {
        ArgumentNullException.ThrowIfNull(pickTemplatePathAsync);
        if (_closing || !IsFrozen || FrozenSnapshot is not { } snapshot)
        {
            return false;
        }

        long expectedFreezeGen = snapshot.Generation;
        try
        {
            string? pickedPath = await pickTemplatePathAsync();
            if (_closing || !IsFrozen || FreezeGeneration != expectedFreezeGen || !ReferenceEquals(FrozenSnapshot, snapshot))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(pickedPath))
            {
                return false;
            }

            MatchTemplatePath = pickedPath;
            return true;
        }
        catch (Exception ex)
        {
            if (_closing || !IsFrozen || FreezeGeneration != expectedFreezeGen || !ReferenceEquals(FrozenSnapshot, snapshot))
            {
                return false;
            }

            ReportTemplatePickerFailure(ex);
            return false;
        }
    }

    public void ReportTemplatePickerFailure(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (_closing)
        {
            return;
        }

        ClearDisplayedMatchResults();
        string msg = $"选择模板失败：{ex.Message}（若以管理员身份运行，系统文件选择器不可用，可直接输入或粘贴本地 PNG 路径）";
        ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.Failed, msg);
        Log(LogLevel.Error, "Match", msg);
    }

    [RelayCommand]
    private Task RunMatchAsync() => RunTemplateMatchAsync();

    /// <summary>
    /// Runs bounded OpenCV template matching on the immutable frozen snapshot using a single-read
    /// validated template PNG byte snapshot. Pins snapshot, template path, search scope, ROI, and
    /// threshold at invocation time, serializes native execution (at most one active match at a time),
    /// and discards stale results if inputs or lifecycle state change while running.
    /// </summary>
    public Task<DevToolsMatchOutcome> RunTemplateMatchAsync(CancellationToken cancellationToken = default)
    {
        Task<DevToolsMatchOutcome> task = RunTemplateMatchCoreAsync(cancellationToken);
        lock (_matchSync)
        {
            _inflightMatches.Add(task);
        }
        _ = task.ContinueWith(t =>
        {
            lock (_matchSync)
            {
                _inflightMatches.Remove(t);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, System.Threading.Tasks.TaskScheduler.Default);
        return task;
    }

    private async Task<DevToolsMatchOutcome> RunTemplateMatchCoreAsync(CancellationToken cancellationToken)
    {
        if (_closing || !IsFrozen || FrozenSnapshot is not { } snapshot)
        {
            const string msg = "输入无效：请先冻结当前帧后再运行模板匹配。";
            if (!_closing)
            {
                ClearDisplayedMatchResults();
                MatchOutcomeKind = DevToolsMatchOutcomeKind.InvalidInput;
                MatchStatusText = msg;
            }
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.InvalidInput, msg);
        }

        if (IsMatching)
        {
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "正在执行匹配，请稍候。");
        }

        // Pin all parameters at the exact moment "Run Match" is triggered.
        long expectedFreezeGen = snapshot.Generation;
        string templatePath = MatchTemplatePath?.Trim() ?? string.Empty;
        bool useRoi = MatchUseSelectedRoi;
        Rect? pinnedRoi = SelectedRoi;
        string thresholdRaw = MatchThresholdText;

        long expectedMatchGen;
        CancellationToken matchToken;
        lock (_matchSync)
        {
            CancelMatchCtsNoLock();
            _matchCts = new CancellationTokenSource();
            matchToken = _matchCts.Token;
            expectedMatchGen = Interlocked.Increment(ref _matchGeneration);
        }

        ClearDisplayedMatchResults();

        // Synchronous input validation (template presence, threshold [0,1], ROI mode bounds).
        if (string.IsNullOrEmpty(templatePath))
        {
            const string msg = "输入无效：请先选择本地 PNG 模板文件。";
            ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.InvalidInput, msg);
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.InvalidInput, msg);
        }

        if (!DevToolsFreezeRoi.TryParseThreshold(thresholdRaw, out float threshold, out string? thresholdErr))
        {
            string msg = $"输入无效：{thresholdErr}";
            ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.InvalidInput, msg);
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.InvalidInput, msg);
        }

        Rect? requestedRoi = null;
        if (useRoi)
        {
            if (pinnedRoi is not { } r ||
                r.Width <= 0 || r.Height <= 0 ||
                r.X < 0 || r.Y < 0 ||
                (long)r.X + r.Width > snapshot.Frame.Width ||
                (long)r.Y + r.Height > snapshot.Frame.Height)
            {
                const string msg = "输入无效：选区模式需要先在冻结画面上框选有效的 ROI。";
                ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.InvalidInput, msg);
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.InvalidInput, msg);
            }
            requestedRoi = r;
        }

        Rect effectiveRoi = requestedRoi ?? new Rect(0, 0, snapshot.Frame.Width, snapshot.Frame.Height);
        string scopeDesc = requestedRoi is { } sr
            ? $"ROI({DevToolsFreezeRoi.FormatRoiValue(sr)})"
            : $"全帧({snapshot.Frame.Width}×{snapshot.Frame.Height})";

        if (_templateMatcher is null)
        {
            const string msg = "匹配失败：模板匹配服务不可用。";
            ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.Failed, msg);
            Log(LogLevel.Error, "Match", msg);
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Failed, msg, effectiveRoi);
        }

        IsMatching = true;
        MatchStatusText = "正在校验模板并执行匹配…";

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, matchToken);
        CancellationToken token = linkedCts.Token;
        bool acquiredGate = false;

        try
        {
            // 1. Bounded single-read + structural PNG validation on background thread.
            PngValidationLimits limits = TemplateValidationLimits;
            PngSnapshotResult templateSnapshot = await Task.Run(
                () => PngSnapshotValidator.ReadAndValidate(templatePath, "Template", limits, token),
                token);

            if (!IsMatchStillValid(expectedFreezeGen, snapshot, expectedMatchGen))
            {
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "匹配条件或冻结状态已变更，已忽略过期结果。");
            }

            if (!templateSnapshot.IsValid)
            {
                bool isInvalidInput = templateSnapshot.ErrorKind is
                    PngSnapshotErrorKind.InvalidPath or
                    PngSnapshotErrorKind.FileNotFound or
                    PngSnapshotErrorKind.PathIsDirectory or
                    PngSnapshotErrorKind.FileTooLarge or
                    PngSnapshotErrorKind.InvalidPng or
                    PngSnapshotErrorKind.PixelsExceeded;
                DevToolsMatchOutcomeKind kind = isInvalidInput
                    ? DevToolsMatchOutcomeKind.InvalidInput
                    : DevToolsMatchOutcomeKind.Failed;
                string prefix = isInvalidInput ? "输入无效" : "匹配失败";
                string msg = $"{prefix}：{templateSnapshot.ErrorMessage}";
                ApplyMatchTerminalStatus(kind, msg);
                Log(isInvalidInput ? LogLevel.Warn : LogLevel.Error, "Match", msg);
                return new DevToolsMatchOutcome(kind, msg, effectiveRoi);
            }

            if (templateSnapshot.Width > effectiveRoi.Width || templateSnapshot.Height > effectiveRoi.Height)
            {
                string msg = $"输入无效：模板尺寸（{templateSnapshot.Width}×{templateSnapshot.Height}）大于搜索范围（{effectiveRoi.Width}×{effectiveRoi.Height}）。";
                ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind.InvalidInput, msg);
                Log(LogLevel.Warn, "Match", msg);
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.InvalidInput, msg, effectiveRoi);
            }

            // 2. Serialize native matching so strictly one actual match runs at a time.
            await _matchNativeGate.WaitAsync(token);
            acquiredGate = true;

            if (!IsMatchStillValid(expectedFreezeGen, snapshot, expectedMatchGen))
            {
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "匹配条件或冻结状态已变更，已忽略过期结果。");
            }

            TemplateMatchFileReport report = await _templateMatcher.MatchFrameWithTemplateBytesAsync(
                snapshot.Frame,
                templateSnapshot.PngBytes!,
                requestedRoi,
                threshold,
                token);

            if (!IsMatchStillValid(expectedFreezeGen, snapshot, expectedMatchGen))
            {
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "匹配条件或冻结状态已变更，已忽略过期结果。");
            }

            IReadOnlyList<TemplateMatchResult> hits = report.Matches ?? Array.Empty<TemplateMatchResult>();
            bool reachedLimit = report.ReachedResultLimit || hits.Count >= ITemplateMatchService.ResultCapacity;

            _currentMatchHits = hits;
            MatchResults.Clear();
            for (int i = 0; i < hits.Count; i++)
            {
                TemplateMatchResult h = hits[i];
                MatchResults.Add(new DevToolsMatchHitItem(i + 1, h.X, h.Y, h.Width, h.Height, h.Score));
            }
            MatchResultsChanged?.Invoke(this, _currentMatchHits);

            if (hits.Count == 0)
            {
                string msg = string.Create(CultureInfo.InvariantCulture, $"未命中（0 处；范围 {scopeDesc}，阈值 {threshold:0.###}）");
                MatchOutcomeKind = DevToolsMatchOutcomeKind.NoMatch;
                MatchStatusText = msg;
                MatchLimitWarningText = string.Empty;
                MatchResultSummaryText = "无命中";
                Log(LogLevel.Info, "Match", msg);
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.NoMatch, msg, report.EffectiveRoi, hits, false);
            }

            string warning = reachedLimit
                ? $"已达到 {ITemplateMatchService.ResultCapacity} 条结果上限，实际命中可能未全部列出。"
                : string.Empty;
            string statusMsg = reachedLimit
                ? string.Create(CultureInfo.InvariantCulture, $"命中 {hits.Count} 处（已达 {ITemplateMatchService.ResultCapacity} 条上限，结果可能不完整；范围 {scopeDesc}，阈值 {threshold:0.###}）")
                : string.Create(CultureInfo.InvariantCulture, $"命中 {hits.Count} 处（范围 {scopeDesc}，阈值 {threshold:0.###}）");
            string summary = DevToolsFreezeRoi.FormatMatchHitLine(1, hits[0]);
            if (hits.Count > 1)
            {
                summary += $"（共 {hits.Count} 处）";
            }

            MatchOutcomeKind = DevToolsMatchOutcomeKind.Matched;
            MatchStatusText = statusMsg;
            MatchLimitWarningText = warning;
            MatchResultSummaryText = summary;
            Log(reachedLimit ? LogLevel.Warn : LogLevel.Success, "Match", $"{statusMsg} · 首命中 {DevToolsFreezeRoi.FormatMatchHitLine(1, hits[0])}");
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Matched, statusMsg, report.EffectiveRoi, hits, reachedLimit);
        }
        catch (OperationCanceledException) when (!IsMatchStillValid(expectedFreezeGen, snapshot, expectedMatchGen))
        {
            return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "匹配条件或冻结状态已变更，已取消旧匹配。");
        }
        catch (Exception ex)
        {
            if (!IsMatchStillValid(expectedFreezeGen, snapshot, expectedMatchGen))
            {
                return new DevToolsMatchOutcome(DevToolsMatchOutcomeKind.Stale, "匹配条件或冻结状态已变更，已忽略过期失败。");
            }

            string msg = ex switch
            {
                DllNotFoundException or BadImageFormatException => $"匹配失败：缺少原生匹配依赖（Rug.Core / OpenCV）：{ex.Message}",
                RugNativeException rne when rne.Status == RugStatus.ErrUnsupported => $"匹配失败：原生匹配引擎不可用（{rne.Function} 返回 {rne.Status}）。",
                RugNativeException rne when rne.Status == RugStatus.ErrInvalidParam => $"输入无效：模板 PNG 无法被 OpenCV 解码（{rne.Message}）。",
                ArgumentOutOfRangeException => $"输入无效：{ex.Message}",
                _ => $"匹配失败：{ex.Message}",
            };
            DevToolsMatchOutcomeKind kind = msg.StartsWith("输入无效", StringComparison.Ordinal)
                ? DevToolsMatchOutcomeKind.InvalidInput
                : DevToolsMatchOutcomeKind.Failed;
            ApplyMatchTerminalStatus(kind, msg);
            Log(kind == DevToolsMatchOutcomeKind.InvalidInput ? LogLevel.Warn : LogLevel.Error, "Match", msg);
            return new DevToolsMatchOutcome(kind, msg, effectiveRoi);
        }
        finally
        {
            if (acquiredGate)
            {
                _matchNativeGate.Release();
            }
            if (Volatile.Read(ref _matchGeneration) == expectedMatchGen)
            {
                IsMatching = false;
            }
        }
    }

    private void ApplyMatchTerminalStatus(DevToolsMatchOutcomeKind kind, string message)
    {
        MatchOutcomeKind = kind;
        MatchStatusText = message;
        MatchLimitWarningText = string.Empty;
        MatchResultSummaryText = string.Empty;
    }

    private bool IsMatchStillValid(long expectedFreezeGen, FrozenFrameSnapshot snapshot, long expectedMatchGen)
        => !_closing &&
           IsFrozen &&
           FreezeGeneration == expectedFreezeGen &&
           ReferenceEquals(FrozenSnapshot, snapshot) &&
           Volatile.Read(ref _matchGeneration) == expectedMatchGen;

    private void CancelMatchCtsNoLock()
    {
        if (_matchCts is not null)
        {
            try { _matchCts.Cancel(); }
            catch { /* already disposed/canceled */ }
            _matchCts.Dispose();
            _matchCts = null;
        }
    }

    public Task OnPageUnloadedAsync()
    {
        _previewDesired = false;
        Interlocked.Increment(ref _previewLifecycleEpoch);
        Interlocked.Increment(ref _previewSessionGeneration);
        ClearFreezeState(reason: null, clearDisplayedFrame: true);
        return StopPreviewAsync();
    }

    public Task<DevToolsExportOutcome> ExportFullFrameAsync(
        Func<string, Task<string?>> pickSavePathAsync,
        CancellationToken cancellationToken = default)
        => ExportSnapshotCoreAsync(pickSavePathAsync, exportRoiOnly: false, cancellationToken);

    public Task<DevToolsExportOutcome> ExportSelectedRoiAsync(
        Func<string, Task<string?>> pickSavePathAsync,
        CancellationToken cancellationToken = default)
        => ExportSnapshotCoreAsync(pickSavePathAsync, exportRoiOnly: true, cancellationToken);

    private Task<DevToolsExportOutcome> ExportSnapshotCoreAsync(
        Func<string, Task<string?>> pickSavePathAsync,
        bool exportRoiOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pickSavePathAsync);
        Task<DevToolsExportOutcome> task = RunExportAsync(pickSavePathAsync, exportRoiOnly, cancellationToken);
        lock (_freezeSync)
        {
            _inflightExports.Add(task);
        }
        _ = task.ContinueWith(t =>
        {
            lock (_freezeSync)
            {
                _inflightExports.Remove(t);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, System.Threading.Tasks.TaskScheduler.Default);
        return task;
    }

    private async Task<DevToolsExportOutcome> RunExportAsync(
        Func<string, Task<string?>> pickSavePathAsync,
        bool exportRoiOnly,
        CancellationToken cancellationToken)
    {
        if (_closing || !IsFrozen || FrozenSnapshot is not { } snapshot)
        {
            return new DevToolsExportOutcome(DevToolsExportStatus.Unavailable, "请先冻结当前帧后再保存。");
        }

        Rect? roi = null;
        if (exportRoiOnly)
        {
            if (SelectedRoi is not { } selected)
            {
                return new DevToolsExportOutcome(DevToolsExportStatus.Unavailable, "请先在冻结画面上框选有效区域后再导出。");
            }
            roi = selected;
        }

        if (IsExporting)
        {
            return new DevToolsExportOutcome(DevToolsExportStatus.Unavailable, "正在保存文件，请稍候。");
        }

        long expectedFreezeGen = snapshot.Generation;
        long exportId = Interlocked.Increment(ref _activeExportId);
        CancellationToken freezeToken;
        lock (_freezeSync)
        {
            if (_freezeCts is null || FreezeGeneration != expectedFreezeGen)
            {
                return new DevToolsExportOutcome(DevToolsExportStatus.Stale, "冻结状态已变更，已忽略过期保存操作。");
            }
            freezeToken = _freezeCts.Token;
        }

        string suggestedName = roi is { } r
            ? DevToolsFreezeRoi.BuildSuggestedRoiFileName(r)
            : DevToolsFreezeRoi.BuildSuggestedFullFrameFileName(snapshot.Frame.Width, snapshot.Frame.Height);

        IsExporting = true;
        ExportStatusText = "等待选择保存路径…";

        try
        {
            string? path = await pickSavePathAsync(suggestedName);

            if (!IsExportStillValid(expectedFreezeGen, snapshot, exportId))
            {
                return new DevToolsExportOutcome(DevToolsExportStatus.Stale, "冻结状态已变更，已忽略过期保存操作。");
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                const string canceled = "已取消保存。";
                ExportStatusText = canceled;
                Log(LogLevel.Info, "Export", canceled);
                return new DevToolsExportOutcome(DevToolsExportStatus.Canceled, canceled);
            }

            ExportStatusText = "正在写入 PNG…";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, freezeToken);
            CancellationToken writeToken = linkedCts.Token;

            await Task.Run(
                () => FramePngEncoder.WritePngAtomicallyAsync(path, snapshot.Frame, roi, writeToken),
                writeToken);

            if (!IsExportStillValid(expectedFreezeGen, snapshot, exportId))
            {
                return new DevToolsExportOutcome(DevToolsExportStatus.Stale, "冻结状态已变更，已忽略过期保存操作。");
            }

            int width = roi?.Width ?? snapshot.Frame.Width;
            int height = roi?.Height ?? snapshot.Frame.Height;
            string message = roi is { } crop
                ? $"已导出选区 PNG（{width}×{height}，ROI={DevToolsFreezeRoi.FormatRoiValue(crop)}）：{path}"
                : $"已保存整帧 PNG（{width}×{height}）：{path}";
            ExportStatusText = message;
            Log(LogLevel.Success, "Export", message);
            return new DevToolsExportOutcome(DevToolsExportStatus.Succeeded, message, path, width, height);
        }
        catch (OperationCanceledException) when (!IsExportStillValid(expectedFreezeGen, snapshot, exportId))
        {
            return new DevToolsExportOutcome(DevToolsExportStatus.Stale, "冻结状态已变更，已忽略过期保存操作。");
        }
        catch (Exception ex)
        {
            if (!IsExportStillValid(expectedFreezeGen, snapshot, exportId))
            {
                return new DevToolsExportOutcome(DevToolsExportStatus.Stale, "冻结状态已变更，已忽略过期保存操作。");
            }

            string message = $"保存失败: {ex.Message}";
            ExportStatusText = message;
            Log(LogLevel.Error, "Export", message);
            return new DevToolsExportOutcome(DevToolsExportStatus.Failed, message);
        }
        finally
        {
            if (Volatile.Read(ref _activeExportId) == exportId)
            {
                IsExporting = false;
            }
        }
    }

    private bool IsExportStillValid(long expectedFreezeGen, FrozenFrameSnapshot snapshot, long exportId)
        => !_closing &&
           IsFrozen &&
           FreezeGeneration == expectedFreezeGen &&
           ReferenceEquals(FrozenSnapshot, snapshot) &&
           Volatile.Read(ref _activeExportId) == exportId;

    private void CancelFreezeCtsNoLock()
    {
        if (_freezeCts is not null)
        {
            try { _freezeCts.Cancel(); }
            catch { /* already disposed/canceled */ }
            _freezeCts.Dispose();
            _freezeCts = null;
        }
    }

    // --- Live preview ---------------------------------------------------------

    [RelayCommand]
    private async Task TogglePreviewAsync()
    {
        if (IsFrozen)
        {
            return;
        }
        if (IsPreviewRunning)
        {
            await StopPreviewAsync();
        }
        else
        {
            await StartPreviewAsync();
        }
    }

    public async Task StartPreviewAsync()
    {
        long requestEpoch = Volatile.Read(ref _previewLifecycleEpoch);
        await _previewGate.WaitAsync();
        try
        {
            if (_closing || requestEpoch != Volatile.Read(ref _previewLifecycleEpoch))
            {
                return;
            }
            if (IsPreviewRunning)
            {
                return;
            }
            if (BoundWindow is null)
            {
                Log(LogLevel.Warn, "Capture", "请先用准星绑定一个窗口再开启预览。");
                return;
            }

            _previewDesired = true;
            await StartOrSwitchCaptureLockedAsync(requestEpoch, isSwitch: false);
        }
        finally { _previewGate.Release(); }
    }

    public async Task StopPreviewAsync()
    {
        _previewDesired = false;
        Interlocked.Increment(ref _previewLifecycleEpoch);
        Interlocked.Increment(ref _previewSessionGeneration);
        await _previewGate.WaitAsync();
        try
        {
            Interlocked.Increment(ref _previewSessionGeneration);
            if (_previewCts is not null)
            {
                _previewCts.Cancel();
            }
            if (IsPreviewRunning || _previewTask is not null || _capture.IsCapturing)
            {
                IsPreviewRunning = false;
                try { if (_previewTask is not null) await _previewTask; }
                finally { await _capture.StopAsync(); _previewTask = null; _previewCts?.Dispose(); _previewCts = null; }
                if (!IsFrozen)
                {
                    _displayedFrame = null;
                    HasDisplayedFrame = false;
                }
                Log(LogLevel.Info, "Capture", "已暂停实时预览。");
            }
        }
        finally { _previewGate.Release(); }
    }

    private async Task RestartCaptureAsync()
    {
        long requestEpoch = Volatile.Read(ref _previewLifecycleEpoch);
        await _previewGate.WaitAsync();
        try
        {
            if (_closing || !_previewDesired || requestEpoch != Volatile.Read(ref _previewLifecycleEpoch))
            {
                if (_capture.IsCapturing)
                {
                    IsPreviewRunning = false;
                    await _capture.StopAsync();
                }
                return;
            }

            Interlocked.Increment(ref _previewSessionGeneration);
            IsPreviewRunning = false;
            if (_previewCts is not null)
            {
                _previewCts.Cancel();
            }
            if (_previewTask is not null)
            {
                try { await _previewTask; }
                finally
                {
                    _previewTask = null;
                    _previewCts?.Dispose();
                    _previewCts = null;
                    await _capture.StopAsync();
                }
            }
            else if (_capture.IsCapturing)
            {
                await _capture.StopAsync();
            }

            if (_closing || !_previewDesired || requestEpoch != Volatile.Read(ref _previewLifecycleEpoch) ||
                BoundWindow is null || BoundWindow.Hwnd == 0)
            {
                return;
            }

            await StartOrSwitchCaptureLockedAsync(requestEpoch, isSwitch: true);
        }
        finally { _previewGate.Release(); }
    }

    private async Task StartOrSwitchCaptureLockedAsync(long requestEpoch, bool isSwitch)
    {
        while (!_closing && _previewDesired && requestEpoch == Volatile.Read(ref _previewLifecycleEpoch))
        {
            WindowInfo? target = BoundWindow;
            if (target is null || target.Hwnd == 0)
            {
                IsPreviewRunning = false;
                _previewDesired = false;
                return;
            }

            nint targetHwnd = target.Hwnd;
            long sessionGen = Interlocked.Increment(ref _previewSessionGeneration);
            _displayedFrame = null;
            HasDisplayedFrame = false;

            try
            {
                await _capture.StartAsync(targetHwnd);
            }
            catch (Exception ex)
            {
                if (!_closing && _previewDesired && requestEpoch == Volatile.Read(ref _previewLifecycleEpoch) &&
                    BoundWindow is { Hwnd: not 0 } latest && latest.Hwnd != targetHwnd)
                {
                    Log(LogLevel.Warn, "Capture", $"旧目标 {target.HexHwnd} 启动失败，已切换到最新绑定目标: {ex.Message}");
                    continue;
                }

                IsPreviewRunning = false;
                _previewDesired = false;
                Log(LogLevel.Error, "Capture", isSwitch ? $"切换捕获窗口失败: {ex.Message}" : $"启动预览失败: {ex.Message}");
                return;
            }

            // Re-verify lifecycle and current binding AFTER StartAsync completes:
            // never launch a preview loop for a closing/stopped/unloaded host or a superseded target.
            if (_closing || !_previewDesired || requestEpoch != Volatile.Read(ref _previewLifecycleEpoch))
            {
                IsPreviewRunning = false;
                await _capture.StopAsync();
                return;
            }

            if (sessionGen != PreviewSessionGeneration || BoundWindow?.Hwnd != targetHwnd)
            {
                IsPreviewRunning = false;
                await _capture.StopAsync();
                isSwitch = true;
                continue;
            }

            _previewCts = new CancellationTokenSource();
            IsPreviewRunning = true;
            Log(isSwitch ? LogLevel.Info : LogLevel.Success, "Capture",
                isSwitch
                    ? $"预览已切换到 {targetHwnd:X}"
                    : $"开始实时预览 {target.HexHwnd}（OCR 叠加 {(IsOcrOverlayEnabled ? "开" : "关")}）");
            CancellationToken token = _previewCts.Token;
            _previewTask = Task.Run(() => RunPreviewLoopAsync(token, sessionGen, targetHwnd));
            return;
        }

        IsPreviewRunning = false;
    }

    private async Task RunPreviewLoopAsync(CancellationToken ct, long sessionGen, nint targetHwnd)
    {
        Stopwatch sw = Stopwatch.StartNew();
        long lastOcrMs = -10_000;
        IReadOnlyList<OcrTextBlock> cached = Array.Empty<OcrTextBlock>();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_closing || sessionGen != PreviewSessionGeneration || BoundWindow?.Hwnd != targetHwnd)
                {
                    break;
                }

                CapturedFrame? frame = await _capture.GrabFrameAsync(ct);
                if (frame is not null && !IsFrozen &&
                    sessionGen == PreviewSessionGeneration &&
                    BoundWindow?.Hwnd == targetHwnd)
                {
                    if (!IsOcrOverlayEnabled)
                    {
                        cached = Array.Empty<OcrTextBlock>();
                    }
                    else if (sw.ElapsedMilliseconds - lastOcrMs >= 300)  // throttle OCR to ~3 Hz
                    {
                        lastOcrMs = sw.ElapsedMilliseconds;
                        try
                        {
                            cached = await _ocr.RecognizeFrameAsync(frame, SelectedOcrEngine, SelectedPaddleModelId, ct);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            cached = Array.Empty<OcrTextBlock>();
                            Log(LogLevel.Warn, "OCR", $"实时识别失败: {ex.Message}");
                        }
                    }

                    if (!ct.IsCancellationRequested && !_closing && !IsFrozen &&
                        sessionGen == PreviewSessionGeneration &&
                        BoundWindow?.Hwnd == targetHwnd)
                    {
                        FrameReady?.Invoke(this, new PreviewFrame(frame, cached, sessionGen, targetHwnd));
                    }
                }

                await Task.Delay(33, ct);  // ~30 fps cap
            }
        }
        catch (OperationCanceledException) { /* normal stop */ }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "Capture", $"预览循环异常: {ex.Message}");
        }
    }

    // --- Input self-tests -----------------------------------------------------

    [RelayCommand]
    private async Task TestMouseAsync()
    {
        if (IsBusy || !EnsureBoundForInput())
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ExecuteInputTestAsync(async token =>
            {
                Log(LogLevel.Info, "Input", $"开始鼠标全功能测试（客户区 {ClientWidth}x{ClientHeight} 内：左/右/中/侧键X1/X2 + 贝塞尔拖拽）...");

                (string Name, MouseButton Button)[] clicks =
                {
                    ("左键", MouseButton.Left),
                    ("右键", MouseButton.Right),
                    ("中键", MouseButton.Middle),
                    ("侧键1 (X1)", MouseButton.XButton1),
                    ("侧键2 (X2)", MouseButton.XButton2),
                };

                int w = ClientWidth, h = ClientHeight;
                for (int i = 0; i < clicks.Length; i++)
                {
                    // Spread the clicks across the client area so each lands inside the window.
                    int cx = (int)(w * (0.30 + 0.10 * i));
                    int cy = (int)(h * 0.45);
                    Log(LogLevel.Info, "Input", $"移动到客户区 ({cx},{cy}) 并点击 {clicks[i].Name} ...");
                    _validateInput!();
                    await _input.MoveMouseAsync(cx, cy, TrajectoryType.CubicBezier, true, token);
                    await ClickWithCleanupAsync(clicks[i].Button, token);
                    await Task.Delay(150, token);
                }

                GetDragRegion(out int sx, out int sy, out int ex, out int ey);
                Log(LogLevel.Info, "Input", $"贝塞尔缓动拖拽 ({sx},{sy}) → ({ex},{ey}) ...");
                _validateInput!();
                try { await _input.DragAndDropAsync(sx, sy, ex, ey, TrajectoryType.CubicBezier, true, token); }
                finally { await ReleaseInputAsync(() => _input.MouseUpAsync(MouseButton.Left)); }

                Log(LogLevel.Success, "Input", "鼠标全功能测试完成（全程限制在绑定窗口客户区内）。");
            });
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "Input", $"鼠标测试失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestKeyboardAsync()
    {
        if (IsBusy || !EnsureBoundForInput())
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ExecuteInputTestAsync(async token =>
            {
            List<(string Name, int Vk)> keys = BuildKeySequence();
            Log(LogLevel.Info, "Input", $"开始键盘覆盖测试（{keys.Count} 个按键，已严格屏蔽 Win/Fn）...");

            int sent = 0;
            foreach ((string name, int vk) in keys)
            {
                if (vk == VK_LWIN || vk == VK_RWIN)
                {
                    Log(LogLevel.Error, "Input", $"检测到 Win 键 (VK=0x{vk:X2})，已跳过。");
                    continue;
                }
                await KeyWithCleanupAsync(vk, token);
                await Task.Delay(40, token);
                if (++sent % 20 == 0)
                {
                    Log(LogLevel.Info, "Input", $"已发送 {sent}/{keys.Count} 个按键...");
                }
            }

            Log(LogLevel.Success, "Input", $"键盘覆盖测试完成，共发送 {sent} 个按键。");
            });
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "Input", $"键盘测试失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StressTestAsync()
    {
        if (IsBusy || !EnsureBoundForInput())
        {
            return;
        }

        IsBusy = true;
        try
        {
            using var session = await _intervention.BeginSessionAsync(_owner);
            _inputSession = session;
            var sessionToken = session.Token;
            if (!_capture.IsCapturing)
            {
                await _capture.StartAsync(BoundWindow!.Hwnd, sessionToken);
            }

            Log(LogLevel.Info, "Stress", "开始 100 次全链路压测（WGC 截图 → OCR → 贝塞尔点击）...");
            long memBefore = GC.GetTotalMemory(false);
            int handlesBefore = Process.GetCurrentProcess().HandleCount;

            OcrEngineType engine = SelectedOcrEngine;
            string? model = SelectedPaddleModelId;

            for (int i = 1; i <= 100; i++)
            {
                sessionToken.ThrowIfCancellationRequested();
                CapturedFrame? frame = await _capture.GrabFrameAsync(sessionToken);
                if (frame is not null)
                {
                    try
                    {
                        IReadOnlyList<OcrTextBlock> boxes = await _ocr.RecognizeFrameAsync(frame, engine, model, sessionToken);

                        int cx = frame.Width / 2, cy = frame.Height / 2;
                        if (boxes.Count > 0)
                        {
                            Rect b = boxes[0].BoundingBox;
                            cx = b.X + b.Width / 2;
                            cy = b.Y + b.Height / 2;
                        }
                        await ExecuteInputTestAsync(async token =>
                        {
                            _validateInput!();
                            await _input.MoveMouseAsync(cx, cy, TrajectoryType.CubicBezier, true, token);
                            await ClickWithCleanupAsync(MouseButton.Left, token);
                        });
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (InputCleanupException) { throw; }
                    catch (InputUnavailableException) { throw; }
                    catch (Exception ex)
                    {
                        Log(LogLevel.Warn, "Stress", $"第 {i} 次迭代异常: {ex.Message}");
                    }
                }

                if (i % 10 == 0)
                {
                    Log(LogLevel.Info, "Stress", $"进度 {i}/100");
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long memAfter = GC.GetTotalMemory(false);
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Log(LogLevel.Success, "Stress",
                $"压测完成：托管内存 {memBefore / 1024}KB → {memAfter / 1024}KB " +
                $"(Δ{(memAfter - memBefore) / 1024}KB)，句柄 {handlesBefore} → {handlesAfter} " +
                $"(Δ{handlesAfter - handlesBefore})。");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "Stress", $"压测失败: {ex.Message}");
        }
        finally
        {
            _inputSession = null;
            IsBusy = false;
        }
    }

    // --- Input-mode toggle ----------------------------------------------------

    partial void OnUseBackgroundInputChanged(bool value)
    {
        Log(LogLevel.Info, "Input", value
            ? "投递方式：后台 PostMessage（发往绑定 HWND，不抢焦点、不动真实光标）。"
            : "投递方式：前台 SendInput（移动真实光标，测试前会激活目标窗口）。");
        _ = ApplyInputTargetAsync();
    }

    // --- Helpers --------------------------------------------------------------

    private bool EnsureBoundForInput()
    {
        if(_closing)return false;
        if (BoundWindow is null)
        {
            Log(LogLevel.Warn, "Input", "请先用准星绑定一个目标窗口再运行输入测试。");
            return false;
        }
        return true;
    }

    /// <summary>Point the native controller at the bound window per the current mode.</summary>
    private Task ApplyInputTargetAsync()
    {
        if (BoundWindow is not null && !IsBusy)
        {
            try { _inputTarget = _arbiter.BindTarget(BoundWindow.Hwnd); }
            catch (Exception error) { _inputTarget = null; Log(LogLevel.Warn, "Input", error.Message); }
        }
        // Native rebinding happens only inside the compound action's shared lease.
        return Task.CompletedTask;
    }

    private async Task PrepareInputTargetAsync(nint hwnd, bool background, CancellationToken token)
    {
        _validateInput!();
        await _input.SetTargetAsync(hwnd, background, token);
        _validateInput!();
        if (background) return;
        if (!_windowSpy.BringToFront(hwnd)) throw new InvalidOperationException("Foreground activation was refused.");
        await Task.Delay(150, token);
        _validateInput!();
    }

    private async Task ExecuteInputTestAsync(Func<CancellationToken, Task> action)
    {
        if(_closing)throw new OperationCanceledException("Host closing");
        // Whole test sequences own one session; stress owns it across capture/OCR gaps.
        using var createdSession = _inputSession is null ? await _intervention.BeginSessionAsync(_owner) : null;
        var session = _inputSession ?? createdSession!;
        var window = BoundWindow ?? throw new InvalidOperationException("No target window.");
        var target = _inputTarget ??= _arbiter.BindTarget(window.Hwnd);
        bool background = UseBackgroundInput;
        using var lease = await _arbiter.AcquireAsync(_owner, target,
            background ? InputDeliveryMode.Win32PostMessage : InputDeliveryMode.Win32SendInput,
            () => { if (BoundWindow?.Hwnd != target.Hwnd || UseBackgroundInput != background || _inputTarget != target)
                throw new InputUnavailableException("DevTools target was rebound while queued."); }, session.Token);
        _validateInput = () => { if(_closing)throw new OperationCanceledException("Host closing");lease.Validate(); };
        using var observationInput = ObservationFramePool.Shared.BeginExternalInput();
        try { await PrepareInputTargetAsync(window.Hwnd, background, lease.Token); await action(lease.Token); }
        catch (InputCleanupException error) { lease.CleanupFailed(error); throw; }
        finally { _validateInput = null; }
    }
    private async Task ClickWithCleanupAsync(MouseButton button, CancellationToken token)
    {
        _validateInput!();
        try { await _input.ClickAsync(button, cancellationToken: token); }
        finally { await ReleaseInputAsync(() => _input.MouseUpAsync(button)); }
    }
    private async Task KeyWithCleanupAsync(int key, CancellationToken token)
    {
        _validateInput!();
        try { await _input.KeyPressAsync(key, cancellationToken: token); }
        finally { await ReleaseInputAsync(() => _input.KeyUpAsync(key)); }
    }
    private static async Task ReleaseInputAsync(Func<Task> release)
    {
        try { await release(); }
        catch (Exception error) { throw new InputCleanupException("DevTools release failed.", error); }
    }

    private void GetDragRegion(out int sx, out int sy, out int ex, out int ey)
    {
        int w = ClientWidth;
        int h = ClientHeight;
        sx = (int)(w * 0.30); sy = (int)(h * 0.35);
        ex = (int)(w * 0.65); ey = (int)(h * 0.60);
    }

    // Client-area size of the bound window (falls back to the window rect, then a
    // default). All test coordinates are client-space; native clamps them anyway.
    private int ClientWidth => BoundWindow is { ClientWidth: > 0 } w ? w.ClientWidth : (BoundWindow?.Width ?? 800);
    private int ClientHeight => BoundWindow is { ClientHeight: > 0 } h ? h.ClientHeight : (BoundWindow?.Height ?? 600);

    private static List<(string Name, int Vk)> BuildKeySequence()
    {
        var keys = new List<(string, int)>();

        for (int c = 0x41; c <= 0x5A; c++) keys.Add((((char)c).ToString(), c));  // A-Z
        for (int d = 0x30; d <= 0x39; d++) keys.Add((((char)d).ToString(), d));  // 0-9

        keys.Add(("Left", 0x25));
        keys.Add(("Up", 0x26));
        keys.Add(("Right", 0x27));
        keys.Add(("Down", 0x28));

        keys.Add(("Shift", 0x10));
        keys.Add(("Ctrl", 0x11));
        keys.Add(("Alt", 0x12));

        for (int f = 0x70; f <= 0x7B; f++) keys.Add(("F" + (f - 0x6F), f));    // F1-F12

        // Deliberately NO Win keys (0x5B/0x5C) and NO Fn (not a virtual key).
        return keys;
    }

    private void Log(LogLevel level, string tag, string message)
        => Logged?.Invoke(this, new LogEntry(DateTime.Now, level, tag, message));
}
