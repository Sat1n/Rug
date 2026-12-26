using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
using Rug.UI.Helpers;

namespace Rug.UI.Views;

/// <summary>One bounded page replaces, rather than accumulates, query results (operation replay
/// supports bounded sequential pagination up to 1024 events). No live subscriptions.</summary>
public sealed partial class TraceViewerPage : Page
{
    private const int OperationReplayCap = 1024;
    internal int TracePageLimit { get; set; } = 100;

    private TraceReviewService.Session? _session;
    private bool _active, _setting;
    private int? _nextCatalog, _nextIncidents;
    private long? _nextEvents;
    private IncidentDetail? _incident;
    private IncidentTraceLink? _locating;

    private TracePage? _currentPage;
    private Guid? _operationReplayId;
    private bool _operationCapReached;
    private string? _programmaticFilterText;
    private readonly List<ExecutionTraceEvent> _operationEvents = [];
    private ExpectedPageQuery? _expectedPageQuery;

    private sealed record ExpectedPageQuery(
        TraceReviewKind Kind,
        Guid SessionId,
        Guid TraceId,
        Guid? OperationId,
        long AfterSequence,
        bool AppendOperation);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private sealed record EventItem(ExecutionTraceEvent Event)
    {
        public string Label => $"#{Event.Sequence} · {Event.Utc:u} · {Event.Kind} · {Event.Operation ?? "—"} · execution {Event.ExecutionId?.ToString() ?? "未采集"} · {Event.Status ?? "—"} · OutcomeUncertain={Uncertain(Event.OutcomeUncertain)}";
    }

    private sealed record IncidentItem(IncidentEntry Entry)
    {
        public string Label => $"{Entry.Status} · {Entry.PluginId ?? "未知插件"} · {Entry.InstanceId?.ToString() ?? "未知实例"} · {Entry.Timestamp:u} · {Entry.IncidentId?.ToString() ?? "无新格式身份"} · {Entry.Reason ?? Entry.FileKey}";
    }

    public TraceViewerPage()
    {
        InitializeComponent();
        Loaded += Open;
        Unloaded += (_, _) => CloseQueries();
    }

    private void Open(object sender, RoutedEventArgs args)
    {
        if (_active) return;
        _active = true;
        var queue = DispatcherQueue;
        _session = App.GetService<TraceReviewService>().Open(action => queue.TryEnqueue(() => action()));
        _session.Completed += Received;
        Submit(new(TraceReviewKind.Catalog));
    }

    public void CloseQueries()
    {
        _active = false;
        _expectedPageQuery = null;
        _session?.Dispose();
        _session = null;
        // No wait/cancellation claim for the broker's real physical read.
    }

    private void Submit(TraceReviewRequest request)
    {
        if (!_active) return;
        TraceStatus.Text = "查询中（最多一个后台实际读取；旧磁盘读取可能仍在进行）…";
        _session?.Submit(request);
    }

    private void Catalog_Click(object sender, RoutedEventArgs e)
    {
        ResetOperationReplay();
        _expectedPageQuery = null;
        Submit(new(TraceReviewKind.Catalog));
    }

    private void MoreCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (_nextCatalog is { } n)
        {
            ResetOperationReplay();
            _expectedPageQuery = null;
            Submit(new(TraceReviewKind.Catalog, Offset: n));
        }
    }

    private void Trace_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_setting) return;
        _locating = null;
        _session?.Invalidate();
        if (_operationReplayId is not null)
        {
            SetFilterTextProgrammatically("");
        }
        ResetOperationReplay();
        _expectedPageQuery = null;
        _currentPage = null;
        Events.ItemsSource = null;
        Detail.Text = "";
        MoreEvents.IsEnabled = false;
        UpdateOperationControls();
        ReadTrace(0);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_operationReplayId is { } opId)
        {
            StartOperationReplay(opId);
            return;
        }
        ReadTrace(0);
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        if (_setting) return;
        // WinUI 3 delivers TextBox.TextChanged asynchronously after programmatic Text updates;
        // ignore that echo so StartOperationReplay / ExitOperation / Locate are never wiped.
        if (_programmaticFilterText is not null && OperationFilter.Text == _programmaticFilterText)
        {
            return;
        }
        _programmaticFilterText = null;
        _session?.Invalidate();
        ResetOperationReplay();
        _expectedPageQuery = null;
        _currentPage = null;
        if (MoreEvents is not null) MoreEvents.IsEnabled = false;
        _nextEvents = null;
        if (Events is not null) Events.ItemsSource = null;
        if (Detail is not null) Detail.Text = "";
        UpdateOperationControls();
    }

    private void MoreEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_nextEvents is { } n)
        {
            if (_operationReplayId is { } opId)
            {
                if (!_operationCapReached && !IsOperationInitialLoadPending && !IsOperationAppendPending)
                {
                    RequestOperationPage(opId, n, append: true);
                }
            }
            else
            {
                ReadTrace(n);
            }
        }
    }

    private void ViewOperation_Click(object sender, RoutedEventArgs e)
    {
        if ((Events.SelectedItem as ListViewItem)?.Tag is not ExecutionTraceEvent row || row.OperationId is not { } opId)
        {
            return;
        }
        StartOperationReplay(opId);
    }

    private void PrevStep_Click(object sender, RoutedEventArgs e)
    {
        if (IsOperationInitialLoadPending) return;
        int idx = Events.SelectedIndex;
        if (idx > 0)
        {
            Events.SelectedIndex = idx - 1;
        }
    }

    private void NextStep_Click(object sender, RoutedEventArgs e)
    {
        if (IsOperationInitialLoadPending) return;
        int count = GetLoadedEventCount();
        int idx = Events.SelectedIndex;
        if (idx >= 0 && idx + 1 < count)
        {
            Events.SelectedIndex = idx + 1;
        }
    }

    private void LoadMoreOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_operationReplayId is { } opId && _nextEvents is { } nextSeq && !_operationCapReached && !IsOperationAppendPending)
        {
            RequestOperationPage(opId, nextSeq, append: true);
        }
    }

    private void ExitOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_operationReplayId is null) return;
        _session?.Invalidate();
        ResetOperationReplay();
        SetFilterTextProgrammatically("");
        ReadTrace(0);
    }

    private void StartOperationReplay(Guid operationId)
    {
        if ((Traces.SelectedItem as ListViewItem)?.Tag is not TraceChoice) return;
        _session?.Invalidate();
        _operationReplayId = operationId;
        _operationCapReached = false;
        _operationEvents.Clear();
        _nextEvents = null;
        MoreEvents.IsEnabled = false;
        SetFilterTextProgrammatically(operationId.ToString());
        _setting = true;
        Events.ItemsSource = null;
        Incidents.SelectedIndex = -1;
        _setting = false;
        ClearDetail();
        RequestOperationPage(operationId, afterSequence: 0, append: false);
        UpdateOperationControls();
    }

    private void SetFilterTextProgrammatically(string text)
    {
        _programmaticFilterText = text;
        _setting = true;
        OperationFilter.Text = text;
        _setting = false;
    }

    private void RequestOperationPage(Guid operationId, long afterSequence, bool append)
    {
        if ((Traces.SelectedItem as ListViewItem)?.Tag is not TraceChoice choice) return;
        TraceReviewKind kind = choice.Memory ? TraceReviewKind.Memory : TraceReviewKind.Disk;
        _expectedPageQuery = new ExpectedPageQuery(kind, choice.SessionId, choice.TraceId, operationId, afterSequence, append);
        UpdateOperationControls();
        Submit(new(kind, choice.SessionId, choice.TraceId, operationId, afterSequence, Limit: TracePageLimit));
    }

    private void ReadTrace(long after)
    {
        ClearDetail();
        if ((Traces.SelectedItem as ListViewItem)?.Tag is not TraceChoice choice) return;
        Guid? operation = null;
        if (!string.IsNullOrWhiteSpace(OperationFilter.Text))
        {
            if (!Guid.TryParse(OperationFilter.Text, out var id))
            {
                TraceStatus.Text = "operationId 必须是 GUID。";
                _expectedPageQuery = null;
                _session?.Invalidate();
                return;
            }
            operation = id;
        }
        TraceReviewKind kind = choice.Memory ? TraceReviewKind.Memory : TraceReviewKind.Disk;
        _expectedPageQuery = new ExpectedPageQuery(kind, choice.SessionId, choice.TraceId, operation, after, AppendOperation: false);
        Submit(new(kind, choice.SessionId, choice.TraceId, operation, after, Limit: TracePageLimit));
    }

    private void Event_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_setting) return;
        ExecutionTraceEvent? selected = (Events.SelectedItem as ListViewItem)?.Tag as ExecutionTraceEvent;
        bool preserveActiveAppend =
            IsOperationAppendPending &&
            selected is not null &&
            selected.OperationId == _operationReplayId;
        if (!preserveActiveAppend)
        {
            _session?.Invalidate();
            _expectedPageQuery = null;
        }
        ClearDetail();
        _setting = true;
        Incidents.SelectedIndex = -1;
        _setting = false;
        if (selected is not null)
        {
            RenderSelectedEvent(selected);
        }
        UpdateOperationControls();
    }

    private void Incidents_Click(object sender, RoutedEventArgs e)
    {
        _expectedPageQuery = null;
        Submit(new(TraceReviewKind.Incidents));
    }

    private void MoreIncidents_Click(object sender, RoutedEventArgs e)
    {
        if (_nextIncidents is { } n)
        {
            _expectedPageQuery = null;
            Submit(new(TraceReviewKind.Incidents, Offset: n));
        }
    }

    private void Incident_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_setting) return;
        _session?.Invalidate();
        _expectedPageQuery = null;
        ClearDetail();
        _setting = true;
        Events.SelectedIndex = -1;
        _setting = false;
        UpdateOperationControls();
        if ((Incidents.SelectedItem as ListViewItem)?.Tag is IncidentEntry item)
        {
            Submit(new(TraceReviewKind.Incident, IncidentKey: item.FileKey));
        }
    }

    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        var link = _incident?.Record?.TraceLink;
        if (link?.HostSessionId is not { } session || link.TraceId is not { } trace) return;
        _locating = link;
        ResetOperationReplay();
        var choice = new TraceChoice(session, trace, link.Run, false, "异常关联 · " + link.Status);
        _setting = true;
        Traces.ItemsSource = new[] { TraceItem(choice) };
        Traces.SelectedIndex = 0;
        _setting = false;
        SetFilterTextProgrammatically(link.OperationId?.ToString() ?? "");
        // Boundary upper bound is not an exact fault event. Show a bounded neighborhood.
        long after = Math.Max(0, (link.SequenceUpperBound ?? 1) - 40);
        ReadTrace(after);
    }

    private void Received(TraceReviewResult result)
    {
        if (!_active) return;
        // The broker revision rejects queued reads; selection ownership also guards
        // the shared detail pane, including callbacks already entering delivery.
        if (result.Incident is { } incoming &&
            (Events.SelectedItem is not null || (Incidents.SelectedItem as ListViewItem)?.Tag is not IncidentEntry owner || owner.FileKey != incoming.FileKey))
        {
            return;
        }
        try
        {
            var h = result.Health;
            Health.Text = h is null ? "本次健康信息未采集" : $"记录器启用={Uncertain(result.RecorderEnabled)}；关闭中={h.Closing}；丢失 {h.DroppedEvents}；写入失败 {h.WriteFailures}；待写 {h.QueuedEvents} / {h.QueuedBytes}B；关闭刷新不完整 {h.FlushIncomplete}；writer忙 {h.WriterBusy}；{h.LastWriterError ?? "无已知写入错误"}";
            if (result.Error is { } error)
            {
                _expectedPageQuery = null;
                UpdateOperationControls();
                TraceStatus.Text = error;
                return;
            }
            if (result.Choices is { } choices)
            {
                ClearDetail();
                ResetOperationReplay();
                _currentPage = null;
                _setting = true;
                Events.ItemsSource = null;
                Traces.ItemsSource = choices.Select(TraceItem).ToArray();
                Traces.SelectedIndex = -1;
                _setting = false;
                _nextCatalog = result.NextOffset;
                MoreCatalog.IsEnabled = _nextCatalog is not null;
                MoreEvents.IsEnabled = false;
                UpdateOperationControls();
                TraceStatus.Text = $"本页 {choices.Count} 个轨迹选项；请选择当前窗口或历史文件。";
            }
            if (result.Page is { } page)
            {
                // Fence late/mismatched page callbacks (e.g. rapid operation switching, refresh, trace change, close).
                if (_expectedPageQuery is not { } expected || !MatchesExpectedPage(result.Request, expected))
                {
                    return;
                }
                _expectedPageQuery = null;
                _currentPage = page;

                if (_operationReplayId is { } opId && expected.OperationId == opId)
                {
                    ApplyOperationReplayPage(page, opId, expected.AppendOperation);
                }
                else
                {
                    ClearDetail();
                    _nextEvents = page.NextSequence;
                    MoreEvents.IsEnabled = _nextEvents is not null;
                    _setting = true;
                    Events.ItemsSource = page.Events.OrderBy(x => x.Sequence).Select(x => new ListViewItem { Content = new EventItem(x).Label, Tag = x }).ToArray();
                    _setting = false;
                    UpdateOperationControls();
                }

                TraceStatus.Text = $"{TracePresentation.Integrity(page)} · 本页 {page.Events.Count} 条；任务结果另见事件。" +
                    $" 已知丢失 {page.Summary?.DroppedEvents.ToString() ?? "未知"}；session丢失 {page.SessionDroppedEvents?.ToString() ?? "未确认"}；清理尝试 {page.Summary?.RunCleanupCompleted.ToString() ?? "未知"}；清理成功 {Uncertain(page.Summary?.CleanupSucceeded)}。";
                if (_locating is not null)
                {
                    TraceStatus.Text += $" 异常关联上界 #{_locating.SequenceUpperBound?.ToString() ?? "未知"}（不是精确故障瞬间）。" +
                        (page.Status == TraceReadStatus.NotFound ? " 关联轨迹不可用；异常本身仍可查看。" : "");
                }
            }
            if (result.Incidents is { } incidents)
            {
                ClearDetail();
                _setting = true;
                Incidents.ItemsSource = incidents.Entries.Select(x => new ListViewItem { Content = new IncidentItem(x).Label, Tag = x }).ToArray();
                Incidents.SelectedIndex = -1;
                _setting = false;
                _nextIncidents = incidents.NextOffset;
                MoreIncidents.IsEnabled = _nextIncidents is not null;
                _incident = null;
                Locate.IsEnabled = false;
                IncidentStatus.Text = $"本页异常 {incidents.Entries.Count} 条；扫描上限 {IncidentStore.MaxScan}；达到扫描上限={incidents.ScanLimited}。";
            }
            if (result.Incident is { } incident)
            {
                _incident = incident;
                var r = incident.Record;
                Locate.IsEnabled = r?.TraceLink?.HostSessionId is not null && r.TraceLink.TraceId is not null;
                IncidentStatus.Text = $"{incident.Status} · {incident.Diagnostic ?? ""} · " + (r?.TraceLink is { } link ? $"关联 {link.Status} / 持久化 {link.Persistence}" : "legacy／无关联记录，不能猜测最后一次操作。");
                Show(r is null ? incident.Status.ToString() : $"incidentId={r.IncidentId?.ToString() ?? "legacy 无新身份"}\nschemaVersion={r.SchemaVersion?.ToString() ?? "legacy"}\nplugin={r.PluginId}\ninstance={r.InstanceId}\nreason={r.Reason}\nscriptContext={r.ScriptContext}\nPNG引用={incident.ScreenshotReference ?? "引用不可用"}\n截图类型={r.ScreenshotCaptureKind ?? "legacy 未知"}\ntrace={JsonSerializer.Serialize(r.TraceLink, Json)}\nrecoveryId={r.RecoveryId}\nverification={JsonSerializer.Serialize(r.Verification, Json)}\nagent_resolution={JsonSerializer.Serialize(r.AgentResolution, Json)}");
            }
        }
        catch (Exception error)
        {
            TraceStatus.Text = "显示失败 · " + error.GetType().Name;
        }
    }

    private void ApplyOperationReplayPage(TracePage page, Guid operationId, bool append)
    {
        int previousCount = append ? _operationEvents.Count : 0;
        if (!append)
        {
            _operationEvents.Clear();
            _operationCapReached = false;
        }

        var existingSeqs = new HashSet<long>(_operationEvents.Select(x => x.Sequence));
        foreach (ExecutionTraceEvent ev in page.Events.OrderBy(x => x.Sequence))
        {
            if (ev.OperationId != operationId) continue;
            if (!existingSeqs.Add(ev.Sequence)) continue;
            if (_operationEvents.Count >= OperationReplayCap)
            {
                _operationCapReached = true;
                break;
            }
            _operationEvents.Add(ev);
        }
        _operationEvents.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));

        _nextEvents = _operationCapReached ? null : page.NextSequence;
        MoreEvents.IsEnabled = _nextEvents is not null;

        int targetIndex = _operationEvents.Count == 0
            ? -1
            : append && previousCount < _operationEvents.Count
                ? previousCount
                : 0;

        _setting = true;
        Events.ItemsSource = _operationEvents.Select(x => new ListViewItem { Content = new EventItem(x).Label, Tag = x }).ToArray();
        Events.SelectedIndex = targetIndex;
        Incidents.SelectedIndex = -1;
        _setting = false;

        ClearDetail();
        if (targetIndex >= 0 && targetIndex < _operationEvents.Count)
        {
            RenderSelectedEvent(_operationEvents[targetIndex]);
        }
        UpdateOperationControls();
    }

    private void RenderSelectedEvent(ExecutionTraceEvent row)
    {
        bool inOperationMode = _operationReplayId is { } opId && row.OperationId == opId && _operationEvents.Count > 0;
        int? stepIndex = inOperationMode ? Events.SelectedIndex : null;
        IReadOnlyList<ExecutionTraceEvent>? opContext = inOperationMode ? _operationEvents : null;
        bool hasMore = inOperationMode && _nextEvents is not null && !_operationCapReached;
        Show(TracePresentation.FormatEventDetail(row, _currentPage, opContext, stepIndex, hasMore));
    }

    private void ResetOperationReplay()
    {
        _operationReplayId = null;
        _operationCapReached = false;
        _operationEvents.Clear();
    }

    private bool IsOperationInitialLoadPending =>
        _operationReplayId is { } opId &&
        _expectedPageQuery is { AppendOperation: false } pending &&
        pending.OperationId == opId;

    private bool IsOperationAppendPending =>
        _operationReplayId is { } opId &&
        _expectedPageQuery is { AppendOperation: true } pending &&
        pending.OperationId == opId;

    private void UpdateOperationControls()
    {
        ExecutionTraceEvent? selected = (Events.SelectedItem as ListViewItem)?.Tag as ExecutionTraceEvent;
        bool hasTrace = (Traces.SelectedItem as ListViewItem)?.Tag is TraceChoice;
        int count = GetLoadedEventCount();
        int idx = Events.SelectedIndex;
        bool initialPending = IsOperationInitialLoadPending;
        bool appendPending = IsOperationAppendPending;

        if (ViewOperation is not null)
        {
            ViewOperation.IsEnabled = !initialPending && hasTrace && selected?.OperationId is not null;
        }
        if (PrevStep is not null)
        {
            PrevStep.IsEnabled = !initialPending && idx > 0;
        }
        if (NextStep is not null)
        {
            NextStep.IsEnabled = !initialPending && idx >= 0 && idx + 1 < count;
        }
        if (LoadMoreOperation is not null)
        {
            LoadMoreOperation.IsEnabled = _operationReplayId is not null && _nextEvents is not null && !_operationCapReached && !initialPending && !appendPending;
        }
        if (MoreEvents is not null && _operationReplayId is not null)
        {
            MoreEvents.IsEnabled = _nextEvents is not null && !_operationCapReached && !initialPending && !appendPending;
        }
        if (ExitOperation is not null)
        {
            ExitOperation.IsEnabled = _operationReplayId is not null;
        }
        if (OperationStatus is not null)
        {
            if (_operationReplayId is { } opId)
            {
                if (initialPending)
                {
                    OperationStatus.Text = $"操作回看查询中（只读） · operationId={opId}…";
                }
                else if (_operationEvents.Count == 0)
                {
                    OperationStatus.Text = $"操作回看（只读） · operationId={opId} · 本页 0 条记录。";
                }
                else
                {
                    string stepInfo = idx >= 0 && idx < _operationEvents.Count
                        ? $"第 {idx + 1}/{_operationEvents.Count} 步 · seq=#{_operationEvents[idx].Sequence}"
                        : $"已加载 {_operationEvents.Count} 步";
                    string pageInfo = appendPending
                        ? "正在加载下一页…"
                        : _operationCapReached
                            ? $"已达回看上限（{OperationReplayCap} 条）"
                            : _nextEvents is not null
                                ? "还有后续分页（可点击「继续翻页」）"
                                : "已加载至当前记录末尾";
                    OperationStatus.Text = $"操作回看（只读，仅移动选择） · operationId={opId} · {stepInfo} · {pageInfo}";
                }
            }
            else if (selected?.OperationId is { } candidateOp)
            {
                OperationStatus.Text = $"已选事件含 operationId={candidateOp} · 点击「查看本次操作」按 sequence 逐步核对（只读，仅移动选择）。";
            }
            else
            {
                OperationStatus.Text = "操作回看：选中含 operationId 的事件后，点击「查看本次操作」按 sequence 逐步核对（只读，仅移动选择）。";
            }
        }
    }

    private int GetLoadedEventCount()
    {
        if (Events.ItemsSource is Array arr) return arr.Length;
        if (Events.ItemsSource is System.Collections.ICollection col) return col.Count;
        return 0;
    }

    private static bool MatchesExpectedPage(TraceReviewRequest actual, ExpectedPageQuery expected) =>
        actual.Kind == expected.Kind &&
        actual.SessionId == expected.SessionId &&
        actual.TraceId == expected.TraceId &&
        actual.OperationId == expected.OperationId &&
        actual.AfterSequence == expected.AfterSequence;

    private void ClearDetail()
    {
        _incident = null;
        Detail.Text = "";
        Locate.IsEnabled = false;
    }

    private void Show(string text) => Detail.Text = text.Length <= 65536 ? text : text[..65536] + "\n[显示已截断；原文件未修改]";

    private static ListViewItem TraceItem(TraceChoice choice) => new() { Content = choice.Label, Tag = choice };

    private static string Uncertain(bool? value) => TracePresentation.Boolean(value);
}
