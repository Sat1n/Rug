using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Schema;
using Rug.UI.Helpers;
using Rug.UI.Views;
using Windows.UI.ViewManagement;

namespace Rug.UI;

public sealed partial class MainWindow : WindowEx
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue;
    private readonly UISettings _settings;
    private string? _activePlugin;
    private DynamicUIHost? _host;
    private ITaskScheduler? _scheduler;
    private IInputArbiter? _inputArbiter;
    private IInputInterventionCoordinator? _intervention;
    private Services.DemoWorkflowCoordinator? _demo;
    private IDisposable? _startSubscription;
    private IDisposable? _stopSubscription;
    private IDisposable? _pauseSubscription;
    private IDisposable? _resumeSubscription;
    private Guid? _selectedInstanceId;
    private RunIdentity? _selectedIdentity;
    private readonly CheckpointHighlightState _checkpointHighlight = new();
    private SolidColorBrush? _highlightBackgroundBrush;
    private SolidColorBrush? _highlightBorderBrush;
    private SolidColorBrush? _highlightForegroundBrush;
    private RunIdentity? _checkpointBreakNoteIdentity;
    private string? _checkpointBreakNote;
    private bool _updatingInstancePicker;
    private int _lifecycleRefreshQueued;
    private bool _initialized;
    private IReadOnlyList<PluginSnapshot> _effectivePlugins = [];
    private volatile bool _closingInput;
    private bool _inputClosed;
    private readonly HostShutdownSequence _shutdown = new();
    private readonly UiCallbackFence _settingsCallbacks=new();
    private IHotReloadService? _reload;
    private EventHandler<HotReloadEventArgs>? _reloaded;
    private EventHandler<HotReloadFailedEventArgs>? _reloadFailed;
    private Window? _traceWindow;
    private Rug.UI.Core.Services.TraceReviewService? _traceReviews;
    private void OpenTraceViewer_Click(object sender,RoutedEventArgs args)
    {
        if(_closingInput)return;
        if(_traceWindow is not null){_traceWindow.Activate();return;}
        try
        {
            _traceReviews=App.GetService<Rug.UI.Core.Services.TraceReviewService>();
            var page=new TraceViewerPage();var window=new Window{Title="Rug · 轨迹与异常（只读）",Content=page};
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1280,1000));
            _traceWindow=window;
            window.Closed+=(_,_)=>{page.CloseQueries();_traceWindow=null;};
            window.Activate();
        }
        catch(Exception error){ReloadStatus.Text="轨迹查看器不可用 · "+error.GetType().Name;}
    }
    private CancellationTokenSource? _checkpointCancellation;
    private sealed record CheckpointItem(CheckpointChoice Choice)
    {
        public string Label => $"{Choice.PluginId} · {Choice.NodeId ?? "未知节点"} · {Choice.SourceInstanceId?.ToString("N")[..8]} · {Choice.TimestampUtc:u} · #{Choice.Sequence} · {Choice.Compatibility}";
    }
    private async void RefreshCheckpoints_Click(object sender, RoutedEventArgs args)
    {
        if (_checkpointCancellation is not null) return;
        string? plugin = _activePlugin;
        RefreshCheckpointsButton.IsEnabled = false;
        try
        {
            if (plugin is null) throw new InvalidOperationException("请先选择插件。");
            var choices = await _scheduler!.QueryCheckpointsAsync(plugin);
            if (_activePlugin != plugin || _closingInput || _checkpointCancellation is not null) return;
            CheckpointPicker.ItemsSource = choices.Select(c => new ComboBoxItem { Content = new CheckpointItem(c).Label, Tag = c }).ToArray();
            CheckpointPicker.SelectedIndex = choices.Count == 0 ? -1 : 0;
            CheckpointStatus.Text = choices.Count == 0 ? "当前安装没有可归属的检查点。" : "请选择检查点；恢复将再次核验记录、代码、配置及当前画面。";
        }
        catch (Exception error) { CheckpointStatus.Text = "检查点查询失败 · " + error.Message; }
        finally { RefreshCheckpointsButton.IsEnabled = _checkpointCancellation is null; }
    }
    private async void RestoreCheckpoint_Click(object sender, RoutedEventArgs args)
    {
        if (_checkpointCancellation is not null) return;
        using var cancellation = new CancellationTokenSource(); _checkpointCancellation = cancellation;
        CheckpointPicker.IsEnabled = RestoreCheckpointButton.IsEnabled = RefreshCheckpointsButton.IsEnabled = false; CancelCheckpointButton.IsEnabled = true;
        try
        {
            string plugin = _activePlugin ?? throw new InvalidOperationException("请先选择插件。");
            var choice = (CheckpointPicker.SelectedItem as ComboBoxItem)?.Tag as CheckpointChoice ?? throw new InvalidOperationException("请先查看并选择检查点。");
            if (choice.PluginId != plugin || choice.Compatibility != "Ready") throw new InvalidOperationException("此检查点不可恢复：" + choice.Compatibility);
            var tools = App.GetService<ViewModels.DevToolsViewModel>();
            var target = tools.BoundInputTarget ?? throw new InvalidOperationException("请先在开发工具中重新绑定目标窗口。");
            if (!await App.GetService<Services.PluginPermissionConsent>().ConfirmStartAsync(plugin, cancellation.Token)) throw new OperationCanceledException();
            var caller = await _scheduler!.CreateCheckpointRestoreContextAsync(plugin, target, token: cancellation.Token);
            CheckpointStatus.Text = "正在准备／验证检查点，尚未开放业务执行…";
            void BindingChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
            { if (e.PropertyName == "BoundWindow") cancellation.Cancel(); }
            tools.PropertyChanged += BindingChanged;
            try
            {
                var request = new OperationRequest(AutomationOperation.RestoreCheckpoint, JsonSerializer.SerializeToElement(new { selectionId = choice.SelectionId }),
                    Guid.NewGuid(), Guid.NewGuid().ToString("N"), new(plugin), DateTimeOffset.UtcNow.AddSeconds(30));
                var result = await _scheduler.Gateway.ExecuteAsync(caller, request, cancellation.Token);
                if (result.Status == OperationStatus.Success && result.Value is RunIdentity run)
                { _selectedInstanceId = run.InstanceId; _selectedIdentity = run; ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(run)); RefreshInstancePicker(); CheckpointStatus.Text = "已从检查点启动新实例 · " + run.InstanceId.ToString("N"); }
                else CheckpointStatus.Text = $"恢复未启动 · {result.Status} / {result.Error}";
            }
            finally { tools.PropertyChanged -= BindingChanged; }
        }
        catch (OperationCanceledException) { CheckpointStatus.Text = "恢复准备已取消；不会续接旧实例。"; }
        catch (Exception error) { CheckpointStatus.Text = "检查点恢复失败 · " + error.Message; }
        finally { _checkpointCancellation = null; CheckpointPicker.IsEnabled = RestoreCheckpointButton.IsEnabled = RefreshCheckpointsButton.IsEnabled = true; CancelCheckpointButton.IsEnabled = false; }
    }
    private void CancelCheckpoint_Click(object sender, RoutedEventArgs args) => _checkpointCancellation?.Cancel();

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets/WindowIcon.ico"));
        Title = "AppDisplayName".GetLocalized();
        _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _settings = new UISettings();
        _settings.ColorValuesChanged += Settings_ColorValuesChanged;
        AppWindow.Closing += async (_, args) =>
        {
            if (_inputClosed) return;
            args.Cancel = true;
            if (_closingInput) return;
            _closingInput = true;
            await ShutdownInputAsync();
            _inputClosed = true;
            Close();
        };
        Closed += (_, _) => Console.WriteLine("shutdown:window-closed");
    }

    public async Task InitializePluginShellAsync()
    {
        if (_initialized || _closingInput) return;
        _initialized = true;
        _scheduler = App.GetService<ITaskScheduler>();
        if (_scheduler.RuntimeUpdates is { } updates) updates.Changed += RuntimeUpdateChanged;
        _inputArbiter = App.GetService<IInputArbiter>();
        _intervention = App.GetService<IInputInterventionCoordinator>();
        _intervention.StateChanged += InputControlChanged;
        _inputArbiter.StateChanged += InputControlChanged;
        RefreshInputControl();
        _scheduler.InstancesChanged += OnInstancesChanged;
        _scheduler.LifecycleChanged += OnLifecycleChanged;
        _demo = App.GetService<Services.DemoWorkflowCoordinator>();
        _demo.TimelineChanged += OnDemoTimelineChanged;
        var bus = App.GetService<ICommandBus>();
        _startSubscription = bus.Subscribe("host.start_windowless", StartWindowlessAsync);
        _stopSubscription = bus.Subscribe("host.stop_selected", StopSelectedAsync);
        _pauseSubscription = bus.Subscribe("host.pause_selected", (_, token) => ControlSelectedAsync(AutomationOperation.Pause, token));
        _resumeSubscription = bus.Subscribe("host.resume_selected", (_, token) => ControlSelectedAsync(AutomationOperation.Resume, token));
        var reload = App.GetService<IHotReloadService>();
        _reload=reload;
        reload.Reloaded += _reloaded = (_, e) => DispatcherQueue.TryEnqueue(async () =>
        {
            if(_closingInput)return;
            if (e.Status == PluginUpdateStatus.Superseded) return;
            if (e.Status == PluginUpdateStatus.Unchanged) { ReloadStatus.Text = e.PluginId + " · 内容未变，未重复应用"; return; }
            ReloadStatus.Text = e.Status == PluginUpdateStatus.RuntimePending ? e.PluginId + " · 更新待应用，旧任务继续运行" :
                e.PluginId + " 已于 " + e.Timestamp.ToString("HH:mm:ss") + " 更新";
            if (e.Status == PluginUpdateStatus.RuntimePending) return;
            _effectivePlugins = await _scheduler.GetPluginSnapshotsAsync();
            if(_closingInput)return;
            RefreshPluginList();
            RefreshInstancePicker();
        });
        reload.ReloadFailed += _reloadFailed = (_, e) => DispatcherQueue.TryEnqueue(() =>
            {if(!_closingInput)ReloadStatus.Text = e.PluginId + " 重载失败：" + e.Error.Message;});
        _effectivePlugins = await _scheduler.GetPluginSnapshotsAsync();
        RefreshPluginList();
        if (PluginNavigation.MenuItems.FirstOrDefault() is NavigationViewItem first)
        {
            PluginNavigation.SelectedItem = first;
            await SelectPluginAsync((string)first.Tag);
        }
        else
        {
            EmptyMessage.Text = "未发现插件。请在插件目录中添加 manifest.json、ui.json 与 main.lua。";
            EmptyMessage.Visibility = Visibility.Visible;
        }
    }

    private void InputControlChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(RefreshInputControl);
    private void RefreshInputControl()
    {
        if(_closingInput)return;
        // Reread instead of applying queued snapshots: stale notifications cannot roll state back.
        var snapshot = _inputArbiter?.Snapshot;
        var detector = _intervention?.Snapshot;
        InputControlStatus.Text = snapshot?.State switch
        {
            InputControlState.TakingOver => "正在接管／等待输入清理",
            InputControlState.ManualControl => "人工控制已生效",
            InputControlState.CleanupFailed => "输入清理失败：" + snapshot.Error,
            _ => detector?.DetectorState == InputEventSourceState.Ready && detector.DetectorError is null
                ? "自动化可用" : "自动输入不可用（检测器未就绪）"
        };
        InputDetectorStatus.Text = detector is null ? "输入检测器尚未就绪" :
            detector.DetectorError is not null ? "输入检测器故障：" + detector.DetectorError :
            detector.DetectorState != InputEventSourceState.Ready ? "输入检测器尚未就绪 · " + detector.DetectorState :
            detector.Monitoring ? $"输入检测器就绪 · 正在监测 {detector.Sessions} 个输入会话" :
            detector.Sessions > 0 ? $"输入检测器就绪 · 接管中 {detector.Sessions} 个输入会话" : "输入检测器就绪 · 无输入会话";
        if (detector?.Reason is not null) InputDetectorStatus.Text += " · " + detector.Reason;
        if (detector?.CleanupError is not null) InputDetectorStatus.Text += " · 清理失败：" + detector.CleanupError;
    }
    private async void ManualTakeover_Click(object sender, RoutedEventArgs args)
    {
        try { if (_inputArbiter is not null) await _inputArbiter.TakeOverAsync(); }
        catch (Exception error) { InputControlStatus.Text = "输入清理失败：" + error.Message; }
        RefreshInputControl();
    }
    private void ReturnControl_Click(object sender, RoutedEventArgs args)
    {
        try { _inputArbiter?.ReturnControl(); }
        catch (Exception error) { InputControlStatus.Text = error.Message; }
        RefreshInputControl();
    }
    private async Task ShutdownInputAsync()
    {
        var app=(App)Application.Current;
        Task settingsCallbacks=_settingsCallbacks.Close();
        Task? bridgeStop = app.CreatedMcpConnections?.CloseAsync();
        _scheduler?.CloseHostAdmission();
        // Preserve admission closure at entry. When a bridge exists, keep its source alive until drain.
        Task? schedulerStop = bridgeStop is null ? _scheduler?.DisposeAsync().AsTask() : null;
        Task<IReadOnlyList<string>>? toolsStop=app.CreatedDevTools?.ShutdownAsync();
        var errors=await _shutdown.RunAsync(new (string,Func<Task>)[] {
            ("ui-admission",()=>{HostShutdownSequence.RunActions(
                ()=>{if(Content is FrameworkElement root)root.IsHitTestVisible=false;},
                ()=>{ApplyCheckpointNodeHighlight(_checkpointHighlight.Close());},
                ()=>_settings.ColorValuesChanged-=Settings_ColorValuesChanged,
                ()=>_startSubscription?.Dispose(),()=>_stopSubscription?.Dispose(),()=>_pauseSubscription?.Dispose(),()=>_resumeSubscription?.Dispose(),
                ()=>{if(_scheduler is not null)_scheduler.InstancesChanged-=OnInstancesChanged;},
                ()=>{if(_scheduler is not null)_scheduler.LifecycleChanged-=OnLifecycleChanged;},
                ()=>{if(_scheduler?.RuntimeUpdates is {} u)u.Changed-=RuntimeUpdateChanged;},
                ()=>{if(_inputArbiter is not null)_inputArbiter.StateChanged-=InputControlChanged;},
                ()=>{if(_intervention is not null)_intervention.StateChanged-=InputControlChanged;},
                ()=>{if(_demo is not null)_demo.TimelineChanged-=OnDemoTimelineChanged;},
                ()=>{if(_reload is not null)_reload.Reloaded-=_reloaded;},
                ()=>{if(_reload is not null)_reload.ReloadFailed-=_reloadFailed;});
                return Task.CompletedTask;}),
            ("cancel-preparations",()=>{_checkpointCancellation?.Cancel();return Task.CompletedTask;}),
            ("theme-callbacks",()=>settingsCallbacks),
            ("notifications",()=>app.CreatedNotifications?.ShutdownAsync()??Task.CompletedTask),
            ("viewer",()=>{HostShutdownSequence.RunActions(()=>_traceWindow?.Close(),()=>_traceReviews?.Dispose());return Task.CompletedTask;}),
            ("mcp",()=>bridgeStop??Task.CompletedTask),
            ("hot-reload",()=>_reload?.DisposeAsync().AsTask()??Task.CompletedTask),
            ("input-sessions",()=>_intervention?.DisposeAsync().AsTask()??Task.CompletedTask),
            ("devtools",async()=>{if(toolsStop is not null){var failures=await toolsStop;if(failures.Count>0)throw new InvalidOperationException(string.Join("; ",failures));}}),
            ("scheduler",()=>schedulerStop??_scheduler?.DisposeAsync().AsTask()??Task.CompletedTask),
            ("dynamic-ui",()=>{HostShutdownSequence.RunActions(()=>{PluginContent.Content=null;_host=null;},()=>_demo?.Dispose());return Task.CompletedTask;}),
            ("host-stop",()=>app.Host.StopAsync()),
            ("container",async()=>{if(app.Host is IAsyncDisposable asyncHost)await asyncHost.DisposeAsync();else app.Host.Dispose();})
        },Console.WriteLine);
        if(errors.Count>0){foreach(string error in errors)Console.Error.WriteLine("Host cleanup failed: "+error);Environment.ExitCode=1;}
    }

    private void RefreshPluginList()
    {
        var plugins = _effectivePlugins.Select(p => p.Manifest).ToArray();
        PluginNavigation.MenuItems.Clear();
        foreach (PluginManifest plugin in plugins)
            PluginNavigation.MenuItems.Add(new NavigationViewItem
            {
                Content = plugin.Name,
                Tag = plugin.Id,
                Icon = new SymbolIcon(Symbol.Document)
            });
        if (_activePlugin is not null)
            PluginNavigation.SelectedItem = PluginNavigation.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(item => (string)item.Tag == _activePlugin);
    }

    private async void PluginNavigation_SelectionChanged(NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (!_closingInput && args.SelectedItem is NavigationViewItem { Tag: "__settings" })
        {
            _checkpointCancellation?.Cancel();
            _host = null;
            _activePlugin = null;
            _selectedInstanceId = null;
            _selectedIdentity = null;
            ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(null));
            EmptyMessage.Visibility = Visibility.Collapsed;
            PluginContent.Content = App.GetService<SettingsPage>();
            RefreshInstancePicker();
            return;
        }
        if (!_closingInput && args.SelectedItem is NavigationViewItem item && item.Tag is string id)
        {
            if (id != _activePlugin) _checkpointCancellation?.Cancel();
            if (id == "__devtools")
            {
                EmptyMessage.Visibility = Visibility.Collapsed;
                PluginContent.Content = App.GetService<DevToolsPage>();
                _host = null;
                _activePlugin = null;
                _selectedInstanceId = null;
                _selectedIdentity = null;
                ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(null));
                RefreshInstancePicker();
                return;
            }
            await SelectPluginAsync(id);
        }
    }

    private async Task SelectPluginAsync(string pluginId)
    {
        if (_closingInput) return;
        if (_activePlugin == pluginId && _host is not null) return;
        var snapshot = (await _scheduler!.GetPluginSnapshotsAsync()).FirstOrDefault(item => item.PluginId == pluginId);
        var plugin = snapshot?.Manifest;
        if (_closingInput || plugin is null ||
            PluginNavigation.SelectedItem is not NavigationViewItem item || item.Tag as string != pluginId) return;
        var next = new DynamicUIHost();
        try { next.LoadJson(snapshot!.UiJson ?? "{\"type\":\"Page\",\"id\":\"empty-plugin-ui\"}", pluginId: plugin.Id); }
        catch (Exception error) { next.ShowLoadError(error); }
        next.AttachHotReload(App.GetService<IHotReloadService>(), pluginId);
        PluginContent.Content = next;
        _host = next;
        _activePlugin = pluginId;
        CheckpointPicker.ItemsSource = null;
        _selectedInstanceId = null;
        _selectedIdentity = null;
        ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(null));
        RefreshInstancePicker();
        EmptyMessage.Visibility = Visibility.Collapsed;
        ReloadStatus.Text = "监控中 · " + plugin.Name;
        _updateView = null;
        await RefreshRuntimeUpdateAsync();
    }

    private async void PluginPermissions_Click(object sender, RoutedEventArgs args)
    {
        if (_activePlugin is null) return;
        try { await App.GetService<Services.PluginPermissionConsent>().ShowGrantsAsync(_activePlugin); }
        catch (Exception error) { ReloadStatus.Text = error.Message; }
    }

    private void OnInstancesChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(RefreshInstancePicker);

    private void OnDemoTimelineChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(RefreshInstancePicker);

    private void RefreshInstancePicker()
    {
        if(_closingInput)return;
        var runs = _activePlugin is null ? [] : _scheduler!.Instances
            .Where(item => string.Equals(item.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.RunGeneration).ToArray();
        TaskExecutionContext? selected = runs.FirstOrDefault(item => item.InstanceId == _selectedInstanceId)
            ?? runs.LastOrDefault();
        _selectedInstanceId = selected?.InstanceId;
        _selectedIdentity = selected?.Identity;
        ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(_selectedIdentity));
        _updatingInstancePicker = true;
        try
        {
            InstancePicker.Items.Clear();
            foreach (TaskExecutionContext run in runs)
                InstancePicker.Items.Add(new ComboBoxItem
                {
                    Content = $"运行 #{run.RunGeneration}",
                    Tag = run.InstanceId
                });
            InstancePicker.IsEnabled = runs.Length > 0;
            NextInstanceButton.IsEnabled = runs.Length > 1;
            InstancePicker.PlaceholderText = "无运行实例";
            InstancePicker.SelectedItem = InstancePicker.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is Guid id && id == _selectedInstanceId);
        }
        finally { _updatingInstancePicker = false; }
        BindSelectedInstance(selected);
    }

    private void InstancePicker_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_updatingInstancePicker) return;
        _selectedInstanceId = (InstancePicker.SelectedItem as ComboBoxItem)?.Tag as Guid?;
        TaskExecutionContext? selected = _scheduler?.Instances.FirstOrDefault(item =>
            item.InstanceId == _selectedInstanceId &&
            string.Equals(item.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase));
        _selectedIdentity = selected?.Identity;
        ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(_selectedIdentity));
        BindSelectedInstance(selected);
    }

    private void NextInstanceButton_Click(object sender, RoutedEventArgs args)
    {
        if (_activePlugin is null || _scheduler is null) return;
        TaskExecutionContext[] runs = _scheduler.Instances
            .Where(item => string.Equals(item.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.RunGeneration).ToArray();
        if (runs.Length < 2) return;
        int index = Array.FindIndex(runs, item => item.InstanceId == _selectedInstanceId);
        var next = runs[(index + 1) % runs.Length];
        _selectedInstanceId = next.InstanceId;
        _selectedIdentity = next.Identity;
        ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(_selectedIdentity));
        RefreshInstancePicker();
    }

    private void BindSelectedInstance(TaskExecutionContext? selected)
    {
        _selectedIdentity = selected?.Identity;
        ApplyCheckpointNodeHighlight(_checkpointHighlight.Select(_selectedIdentity));
        RefreshLifecycle();
        if (_host is null) return;
        IReadOnlyDictionary<string, IReadOnlyList<SchemaStep>>? completedDemo = null;
        if (selected is null && _activePlugin == Services.DemoWorkflowCoordinator.PluginId &&
            _demo is { ActiveInstanceId: not null } demo)
            completedDemo = new Dictionary<string, IReadOnlyList<SchemaStep>>(StringComparer.Ordinal)
            {
                [Services.DemoWorkflowCoordinator.TimelineStateKey] = demo.CurrentSteps
            };
        _host.SetActiveInstance(selected?.Identity, completedDemo);
    }

    private void OnLifecycleChanged(object? sender, LifecycleChangedEventArgs args)
    {
        if (Interlocked.Exchange(ref _lifecycleRefreshQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _lifecycleRefreshQueued, 0);
            RefreshLifecycle(); // Re-query selected identity; never replay delayed event values.
        })) Interlocked.Exchange(ref _lifecycleRefreshQueued, 0);
    }

    private LifecycleSnapshot? _displayedLifecycle;

    private void RefreshLifecycle()
    {
        if (_closingInput) return;
        LifecycleSnapshot? snapshot = _selectedInstanceId is { } id ? _scheduler?.GetLifecycle(id) : null;
        if (snapshot is not null && !string.Equals(snapshot.Identity.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase))
            snapshot = null;
        if (snapshot is not null && _selectedIdentity is null)
        {
            _selectedIdentity = snapshot.Identity;
            _checkpointHighlight.Select(_selectedIdentity);
        }
        if (snapshot is not null && snapshot.Identity != _selectedIdentity)
        {
            ApplyCheckpointNodeHighlight(_checkpointHighlight.Current);
            return;
        }
        _displayedLifecycle = snapshot;
        LifecycleStatus.Text = Rug.UI.Helpers.LifecyclePresentation.Caption(snapshot);
        if (snapshot?.Recovery is { } recovery && snapshot.Status is AutomationTaskStatus.Recovering or AutomationTaskStatus.AwaitingHuman)
            LifecycleStatus.Text += " · " + recovery.Reason;
        VerifyRecoveryButton.IsEnabled = snapshot is { Status: AutomationTaskStatus.AwaitingHuman };
        PauseInstanceButton.IsEnabled = snapshot is { PauseRequested: false,
            Status: AutomationTaskStatus.Starting or AutomationTaskStatus.Running };
        ResumeInstanceButton.IsEnabled = snapshot is { Status: AutomationTaskStatus.Paused, ResumeRequested: false };
        StopInstanceButton.IsEnabled = snapshot is { Status: AutomationTaskStatus.Starting or AutomationTaskStatus.Running or AutomationTaskStatus.Paused or AutomationTaskStatus.Recovering or AutomationTaskStatus.AwaitingHuman };
        bool supportsCheckpointPause = snapshot is not null && _scheduler?.SupportsCheckpointPause(snapshot.Identity) == true;
        if (snapshot?.Identity != _checkpointBreakNoteIdentity || snapshot?.CheckpointBreak is not null)
        { _checkpointBreakNoteIdentity = null; _checkpointBreakNote = null; }
        bool updateBlocksBreak = _updateView is { Stage: RuntimeUpdateStage.WaitingCheckpoint or RuntimeUpdateStage.Frozen or
            RuntimeUpdateStage.PreparingSwitch or RuntimeUpdateStage.StoppingSources or RuntimeUpdateStage.ValidatingStopped or RuntimeUpdateStage.Committed } &&
            snapshot is not null && string.Equals(_updateView.Installation.PluginId, snapshot.Identity.PluginId, StringComparison.OrdinalIgnoreCase);
        PauseAtCheckpointButton.IsEnabled = supportsCheckpointPause && !updateBlocksBreak &&
            snapshot is { Status: AutomationTaskStatus.Running, PauseRequested: false, CheckpointBreak: null };
        CancelCheckpointPauseButton.IsEnabled = snapshot is { CheckpointBreak: { Stage: CheckpointBreakStage.WaitingCheckpoint, IsStep: false } };
        StepCheckpointButton.IsEnabled = supportsCheckpointPause && !updateBlocksBreak &&
            snapshot is { Status: AutomationTaskStatus.Paused, ResumeRequested: false, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode };
        string breakText = Rug.UI.Helpers.LifecyclePresentation.CheckpointBreakCaption(snapshot, supportsCheckpointPause);
        if (_checkpointBreakNote is not null && snapshot?.Identity == _checkpointBreakNoteIdentity)
            breakText = _checkpointBreakNote;
        CheckpointBreakStatus.Text = breakText;
        if (_checkpointHighlight.TryApply(snapshot, out var highlight))
            ApplyCheckpointNodeHighlight(highlight);
        else
            ApplyCheckpointNodeHighlight(_checkpointHighlight.Current);
    }

    private void ApplyCheckpointNodeHighlight(CheckpointNodeHighlight highlight)
    {
        bool hasPrefix = !string.IsNullOrEmpty(highlight.PrefixText);
        bool hasSequence = !string.IsNullOrEmpty(highlight.SequenceText);
        CheckpointNodeHighlightPrefix.Text = highlight.PrefixText;
        CheckpointNodeHighlightPrefix.Visibility = hasPrefix ? Visibility.Visible : Visibility.Collapsed;
        CheckpointNodeHighlightText.Text = highlight.NodeText;
        CheckpointNodeHighlightSequence.Text = highlight.SequenceText;
        CheckpointNodeHighlightSequence.Visibility = hasSequence ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(CheckpointNodeHighlightText, highlight.BadgeText);
        AutomationProperties.SetItemStatus(CheckpointNodeHighlightText, highlight.ItemStatus);
        AutomationProperties.SetName(CheckpointNodeHighlightBadge, highlight.BadgeText);
        AutomationProperties.SetItemStatus(CheckpointNodeHighlightBadge, highlight.ItemStatus);
        ToolTipService.SetToolTip(CheckpointNodeHighlightBadge, highlight.BadgeText);
        Brush? foreground = null;
        if (highlight.IsHighlighted)
        {
            _highlightBackgroundBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x10, 0x7C, 0x10));
            _highlightBorderBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F));
            _highlightForegroundBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
            CheckpointNodeHighlightBadge.Background = _highlightBackgroundBrush;
            CheckpointNodeHighlightBadge.BorderBrush = _highlightBorderBrush;
            CheckpointNodeHighlightBadge.BorderThickness = new Thickness(2);
            foreground = _highlightForegroundBrush;
            CheckpointNodeHighlightPrefix.FontWeight = FontWeights.SemiBold;
            CheckpointNodeHighlightText.FontWeight = FontWeights.SemiBold;
            CheckpointNodeHighlightSequence.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorSecondaryBrush", out var bg) && bg is Brush bgBrush)
                CheckpointNodeHighlightBadge.Background = bgBrush;
            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var border) && border is Brush borderBrush)
                CheckpointNodeHighlightBadge.BorderBrush = borderBrush;
            CheckpointNodeHighlightBadge.BorderThickness = new Thickness(1);
            if (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var fg) && fg is Brush fgBrush)
                foreground = fgBrush;
            CheckpointNodeHighlightPrefix.FontWeight = FontWeights.Normal;
            CheckpointNodeHighlightText.FontWeight = FontWeights.Normal;
            CheckpointNodeHighlightSequence.FontWeight = FontWeights.Normal;
        }
        if (foreground is not null)
        {
            CheckpointNodeHighlightPrefix.Foreground = foreground;
            CheckpointNodeHighlightText.Foreground = foreground;
            CheckpointNodeHighlightSequence.Foreground = foreground;
        }
    }

#if HIGHLIGHT_LAYOUT_PROBE
    internal async Task<string> RunHighlightLayoutProbeAsync()
    {
        if (Content is not FrameworkElement root) throw new InvalidOperationException("MainWindow content missing.");
        double scale = root.XamlRoot?.RasterizationScale ?? 1.0;
        int minWidthPx = (int)Math.Ceiling(500.0 * scale);
        int heightPx = Math.Max(AppWindow.Size.Height, (int)Math.Ceiling(720.0 * scale));
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(minWidthPx, heightPx));
        root.UpdateLayout();
        for (int i = 0; i < 40 && root.ActualWidth > 505; i++)
        {
            await Task.Delay(25);
            root.UpdateLayout();
        }

        var report = new List<string>();
        string node60 = "checkpoint_node_segment_0123456789_abcdefghijklmnopqrstuvwxy";
        string node64 = "node_01234567890123456789012345678901234567890123456789012345678";
        if (node60.Length != 60 || node64.Length != 64)
            throw new InvalidOperationException($"Unexpected test ID lengths: {node60.Length}, {node64.Length}");

        var run = new RunIdentity("layout-probe", Guid.NewGuid(), 1, null, 0);
        ElementTheme originalTheme = root.RequestedTheme;
        try
        {
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                foreach (string nodeId in new[] { "panel-ready", node60, node64 })
                {
                    var snapshot = new LifecycleSnapshot(run, AutomationTaskStatus.Paused, true, false, 2, false,
                        CheckpointBreak: new(Guid.NewGuid(), CheckpointBreakStage.PausedAtNode, nodeId, 2));
                    var hl = Rug.UI.Helpers.LifecyclePresentation.CheckpointNodeHighlight(snapshot);
                    ApplyCheckpointNodeHighlight(hl);
                    CheckpointBreakStatus.Text = Rug.UI.Helpers.LifecyclePresentation.CheckpointBreakCaption(snapshot, true);
                    root.UpdateLayout();

                    double rootW = root.ActualWidth;
                    double rowW = CheckpointHighlightRow.ActualWidth;
                    double badgeW = CheckpointNodeHighlightBadge.ActualWidth;
                    double nodeW = CheckpointNodeHighlightText.ActualWidth;
                    double seqW = CheckpointNodeHighlightSequence.ActualWidth;
                    double statusW = CheckpointBreakStatus.ActualWidth;
                    var seqPtRow = CheckpointNodeHighlightSequence.TransformToVisual(CheckpointHighlightRow)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    var seqPtBadge = CheckpointNodeHighlightSequence.TransformToVisual(CheckpointNodeHighlightBadge)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    string uiaName = AutomationProperties.GetName(CheckpointNodeHighlightText);
                    string uiaStatus = AutomationProperties.GetItemStatus(CheckpointNodeHighlightText);

                    if (rowW <= 0 || rowW > 468.5 || badgeW > rowW + 0.5 || statusW > rowW + 0.5 ||
                        CheckpointNodeHighlightSequence.Visibility != Visibility.Visible ||
                        CheckpointNodeHighlightSequence.Text != "· #2" || seqW <= 0 ||
                        seqPtBadge.X < -0.5 || seqPtBadge.X + seqW > badgeW + 0.5 ||
                        seqPtRow.X + seqW > rowW + 0.5 ||
                        uiaName != hl.BadgeText || uiaStatus != "highlighted")
                    {
                        throw new InvalidOperationException(
                            $"Layout check failed theme={theme} nodeLen={nodeId.Length}: rootW={rootW}, rowW={rowW}, badgeW={badgeW}, nodeW={nodeW}, seqW={seqW}, statusW={statusW}, seqXRow={seqPtRow.X}, seqXBadge={seqPtBadge.X}, uiaName='{uiaName}', uiaStatus='{uiaStatus}'");
                    }

                    report.Add($"PASS theme={theme} nodeLen={nodeId.Length} rootW={rootW:F2} row={rowW:F2} badge={badgeW:F2} nodeW={nodeW:F2} trimmed={CheckpointNodeHighlightText.IsTextTrimmed} seqW={seqW:F2} statusW={statusW:F2} seqRightRow={seqPtRow.X + seqW:F2} seqRightBadge={seqPtBadge.X + seqW:F2} seqText='{CheckpointNodeHighlightSequence.Text}' uiaNameLen={uiaName.Length} itemStatus={uiaStatus}");
                }

                ApplyCheckpointNodeHighlight(Rug.UI.Helpers.LifecyclePresentation.InactiveHighlight());
                root.UpdateLayout();
                if (CheckpointNodeHighlightSequence.Visibility != Visibility.Collapsed ||
                    AutomationProperties.GetItemStatus(CheckpointNodeHighlightText) != "inactive")
                    throw new InvalidOperationException($"Clear check failed for theme={theme}");
                report.Add($"CLEAR theme={theme} badge={CheckpointNodeHighlightBadge.ActualWidth:F2} seqVis={CheckpointNodeHighlightSequence.Visibility} itemStatus={AutomationProperties.GetItemStatus(CheckpointNodeHighlightText)}");
            }
        }
        finally
        {
            root.RequestedTheme = originalTheme;
        }
        return string.Join(Environment.NewLine, report);
    }
#endif
    private void PauseAtCheckpoint_Click(object sender, RoutedEventArgs args)
    {
        if (_closingInput || _scheduler is null || _selectedInstanceId is not { } id) return;
        var snapshot = _scheduler.GetLifecycle(id);
        if (snapshot is null || !string.Equals(snapshot.Identity.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase)) return;
        var outcome = _scheduler.ArmPauseAtNextCheckpoint(snapshot.Identity, TimeSpan.FromSeconds(60));
        if (outcome.Status is not (CheckpointBreakRequestStatus.Accepted or CheckpointBreakRequestStatus.AlreadyWaiting))
        {
            _checkpointBreakNoteIdentity = snapshot.Identity;
            _checkpointBreakNote = outcome.Status switch
            {
                CheckpointBreakRequestStatus.Unavailable => "当前实例不支持已验证检查点暂停",
                CheckpointBreakRequestStatus.Busy => "当前实例正处于更新或暂停流程中，无法设置检查点暂停",
                CheckpointBreakRequestStatus.NotFound => "所选实例已失效，无法设置检查点暂停",
                _ => "仅运行中实例可设置检查点暂停"
            };
        }
        else { _checkpointBreakNoteIdentity = null; _checkpointBreakNote = null; }
        RefreshLifecycle();
    }

    private void CancelCheckpointPause_Click(object sender, RoutedEventArgs args)
    {
        if (_closingInput || _scheduler is null || _selectedInstanceId is not { } id) return;
        var snapshot = _scheduler.GetLifecycle(id);
        if (snapshot is null || !string.Equals(snapshot.Identity.PluginId, _activePlugin, StringComparison.OrdinalIgnoreCase)) return;
        bool cancelled = _scheduler.CancelPauseAtNextCheckpoint(snapshot.Identity, snapshot.CheckpointBreak?.BreakId);
        if (cancelled)
        {
            _checkpointBreakNoteIdentity = snapshot.Identity;
            _checkpointBreakNote = "已取消等待检查点";
        }
        RefreshLifecycle();
    }

    private async void VerifyRecovery_Click(object sender, RoutedEventArgs args)
    {
        if (_scheduler is null || _selectedInstanceId is not { } id || _scheduler.GetLifecycle(id) is not { Recovery: { } recovery } snapshot) return;
        VerifyRecoveryButton.IsEnabled = false;
        try
        {
            var caller = await _scheduler.Gateway.CreateContextAsync(snapshot.Identity.PluginId, "host-ui", AutomationSource.PluginUI, snapshot.Identity);
            var request = new OperationRequest(AutomationOperation.VerifyRecovery,
                JsonSerializer.SerializeToElement(new { recoveryId = recovery.RecoveryId }), Guid.NewGuid(),
                recovery.RecoveryId.ToString("N"), OperationTarget.ForRun(snapshot.Identity), DateTimeOffset.UtcNow.AddSeconds(30));
            var result = await _scheduler.Gateway.ExecuteAsync(caller, request);
            if (result.Status != OperationStatus.Success) ReloadStatus.Text = "验证未完成 · " + result.Error;
            else if (result.Value is RecoveryResult outcome) ReloadStatus.Text = outcome.Status == RecoveryStatus.Resolved ? "验证通过，原协程继续" : "仍需人工处理 · " + outcome.Error;
        }
        catch (Exception error) { ReloadStatus.Text = "验证失败 · " + error.Message; }
        finally { RefreshLifecycle(); }
    }

    private async void PauseInstance_Click(object sender, RoutedEventArgs args) => await LifecycleCommandAsync(AutomationOperation.Pause);
    private async void ResumeInstance_Click(object sender, RoutedEventArgs args)
    {
        if (_displayedLifecycle is { CheckpointBreak: { Stage: CheckpointBreakStage.PausedAtNode } paused } snapshot)
        {
            ApplyCheckpointDecision(snapshot, paused.BreakId, step: false);
            return;
        }
        await LifecycleCommandAsync(AutomationOperation.Resume);
    }

    private void StepCheckpoint_Click(object sender, RoutedEventArgs args)
    {
        if (_displayedLifecycle is { CheckpointBreak: { Stage: CheckpointBreakStage.PausedAtNode } paused } snapshot)
            ApplyCheckpointDecision(snapshot, paused.BreakId, step: true);
    }

    private void ApplyCheckpointDecision(LifecycleSnapshot snapshot, Guid breakId, bool step)
    {
        if (_closingInput || _scheduler is null || _selectedInstanceId != snapshot.Identity.InstanceId ||
            !string.Equals(_activePlugin, snapshot.Identity.PluginId, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            bool accepted = step
                ? _scheduler.StepToNextCheckpoint(snapshot.Identity, breakId, TimeSpan.FromSeconds(60))
                : _scheduler.ResumeCheckpoint(snapshot.Identity, breakId);
            if (!accepted) ReloadStatus.Text = "检查点暂停已变化，或当前无法继续";
        }
        catch (Exception error) { ReloadStatus.Text = "检查点继续失败 · " + error.Message; }
        finally { RefreshLifecycle(); }
    }
    private async void StopInstance_Click(object sender, RoutedEventArgs args)
    {
        Guid action = Guid.NewGuid();
        var selected = _selectedInstanceId is { } id ? _scheduler?.GetLifecycle(id)?.Identity : null;
        UiActionAudit.Write(action, "stop", "entry", Inspect(selected), result: selected is null ? "NoSelection" : null);
        await LifecycleCommandAsync(AutomationOperation.Stop, action);
    }
    private static InspectionIdentity? Inspect(RunIdentity? run) => run is null ? null :
        new(run.PluginId, run.InstanceId, run.RunGeneration, run.TargetBindingId);

    private async Task LifecycleCommandAsync(AutomationOperation operation, Guid? action = null)
    {
        try { await ControlSelectedAsync(operation, CancellationToken.None, action); }
        catch (Exception error)
        {
            if (action is { } audit) UiActionAudit.Write(audit, "stop", "completed", result: error.GetType().Name);
            ReloadStatus.Text = "生命周期请求失败 · " + error.Message;
        }
        finally { RefreshLifecycle(); }
    }

    private async Task StartWindowlessAsync(object? parameter, CancellationToken cancellationToken)
    {
        string pluginId = _activePlugin ?? throw new InvalidOperationException("No plugin is selected.");
        var inputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (parameter is string json)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Launch inputs must be a JSON object.", nameof(parameter));
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
                inputs.Add(property.Name, property.Value.Clone());
        }
        else if (parameter is not null)
            throw new ArgumentException("Launch inputs must be a JSON object.", nameof(parameter));
        ReloadStatus.Text = "正在启动 · " + pluginId;
        try
        {
            var identity = (RunIdentity)(await Services.PluginAutomationCommands.ExecuteAsync(_scheduler!, pluginId,
                AutomationOperation.Start, inputs: inputs, cancellationToken: cancellationToken))!;
            Guid id = identity.InstanceId;
            RefreshInstancePicker();
            ReloadStatus.Text = "运行中 · " + id.ToString("N")[..8];
        }
        catch (Exception error)
        {
            ReloadStatus.Text = "启动失败 · " + error.Message;
            throw;
        }
    }

    private async Task StopSelectedAsync(object? parameter, CancellationToken cancellationToken)
        => await ControlSelectedAsync(AutomationOperation.Stop, cancellationToken);

    private async void StartBoundTask_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            string plugin = _activePlugin ?? throw new InvalidOperationException("请先选择插件。");
            var window = App.GetService<ViewModels.DevToolsViewModel>().BoundWindow ??
                throw new InvalidOperationException("请先在开发工具中用准星绑定目标窗口。");
            _inputArbiter!.BindTarget(window.Hwnd);
            await Services.PluginAutomationCommands.ExecuteAsync(_scheduler!, plugin, AutomationOperation.Start, startHwnd: window.Hwnd);
            RefreshInstancePicker();
        }
        catch (Exception error) { ReloadStatus.Text = "启动失败 · " + error.Message; }
    }

    private async Task ControlSelectedAsync(AutomationOperation operation, CancellationToken cancellationToken, Guid? action = null)
    {
        TaskExecutionContext? run = _scheduler?.Instances.FirstOrDefault(item => item.InstanceId == _selectedInstanceId);
        if (run is not null)
        {
            if (action is { } audit) UiActionAudit.Write(audit, "stop", "manager", Inspect(run.Identity));
            await Services.PluginAutomationCommands.ExecuteAsync(_scheduler!, run.PluginId, operation,
                run.Identity, cancellationToken: cancellationToken);
        }
        if (action is { } ended) UiActionAudit.Write(ended, "stop", "completed", Inspect(run?.Identity),
            result: run is null ? "NotAdmitted" : "Completed");
    }

    private void Settings_ColorValuesChanged(UISettings sender, object args)
    {using var callback=_settingsCallbacks.Enter();if(callback is not null&&!_closingInput)_dispatcherQueue.TryEnqueue(()=>{if(!_closingInput)TitleBarHelper.ApplySystemThemeToCaptionButtons();});}
}
