using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

namespace Rug.UI.Views;

// Supplies only the generated fields/events; all selection and rendering handlers
// under test come from the production TraceViewerPage.xaml.cs linked by the project.
public sealed partial class TraceViewerPage
{
    private readonly TextBlock Health = new(), TraceStatus = new(), IncidentStatus = new(), OperationStatus = new();
    private readonly TextBox Detail = new(), OperationFilter = new();
    private readonly Button MoreCatalog = new(), MoreEvents = new(), MoreIncidents = new(), Locate = new();
    private readonly Button ViewOperation = new(), PrevStep = new(), NextStep = new(), LoadMoreOperation = new(), ExitOperation = new();
    private readonly ListView Traces = new(), Events = new(), Incidents = new();

    private void InitializeComponent()
    {
        Traces.SelectionChanged += Trace_Changed;
        Events.SelectionChanged += Event_Changed;
        Incidents.SelectionChanged += Incident_Changed;
    }

    private sealed class BarrierReader(bool hold) : ITraceReviewReader
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TraceChoice Choice = new(Guid.NewGuid(), Guid.NewGuid(), null, true, "test", true);
        internal readonly ExecutionTraceEvent Row = new(1, Guid.NewGuid(), Guid.NewGuid(), 7, null, null, null, null, null,
            null, null, "selected-event", null, TraceEventKind.Dispatch, DateTimeOffset.UtcNow, 1, 1, "test",
            null, null, null, null, null, null, TraceDataState.NotApplicable, TraceDataState.NotApplicable);

        public TraceReviewResult Read(TraceReviewRequest request)
        {
            if (request.Kind == TraceReviewKind.Incident)
            {
                Entered.TrySetResult();
                if (hold) Release.Task.GetAwaiter().GetResult();
                return new(request, null, Incident: new(request.IncidentKey!, IncidentReadStatus.Corrupt, null));
            }
            if (request.Kind == TraceReviewKind.Catalog) return new(request, null, Choices: [Choice]);
            if (request.Kind == TraceReviewKind.Incidents) return new(request, null, Incidents: new([], null, false));
            return new(request, null, Page: new(TraceReadStatus.Incomplete, [Row], 8, null, false));
        }
    }

    public static async Task RunSelectionRegressionAsync()
    {
        foreach (bool hold in new[] { true, false })
        {
            var reader = new BarrierReader(hold);
            using var broker = new TraceReviewService(reader);
            App.TestService = broker;
            var page = new TraceViewerPage();
            page.Load();
            async Task DrainRead()
            {
                await Until(() => !broker.Usage.Reading);
                page.DispatcherQueue.Drain();
            }
            try
            {
                await DrainRead();
                page.Traces.SelectedIndex = 0;
                await DrainRead();
                page.Incidents.ItemsSource = new[] { new ListViewItem { Tag = new IncidentEntry("old.json", IncidentReadStatus.Valid, null, null, null, null, null, false) } };
                page.Incidents.SelectedIndex = 0;
                await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
                if (!hold) await Until(() => !broker.Usage.Reading && page.DispatcherQueue.Count > 0);
                page.Events.SelectedIndex = 0;
                string selected = page.Detail.Text;
                Check(selected.Contains("selected-event"), "event selection did not render its own detail");
                reader.Release.TrySetResult();
                await DrainRead();
                Check(page.Detail.Text == selected && page.Events.SelectedIndex == 0 && page.Incidents.SelectedIndex == -1,
                    "late incident read/queued delivery overwrote the selected event");
                page.Received(new(new(TraceReviewKind.Incident, IncidentKey: "old.json"), null,
                    Incident: new("old.json", IncidentReadStatus.Corrupt, null)));
                Check(page.Detail.Text == selected, "detail ownership accepted an already-entered stale callback");
                Check(!page.Locate.IsEnabled, "event retained stale incident navigation");
                page.Events.SelectedIndex = -1;
                Check(page.Detail.Text == "", "cleared event kept stale detail");
                page.Events.SelectedIndex = 0;
                page.MoreEvents_Click(page, new());
                Check(page.Detail.Text == "", "event page request retained previous detail");
                await DrainRead();
                Check(page.Detail.Text == "" && page.Events.SelectedIndex == -1, "page replacement retained old detail/selection");
                page.Events.SelectedIndex = 0;
                page.Catalog_Click(page, new());
                await DrainRead();
                Check(page.Detail.Text == "" && page.Events.SelectedIndex == -1, "catalog replacement retained old event detail");
                page.Traces.SelectedIndex = 0;
                await DrainRead();
                page.Events.SelectedIndex = 0;
                page.Incidents_Click(page, new());
                await DrainRead();
                Check(page.Detail.Text == "", "incident list refresh retained old detail");
                page.Incidents.ItemsSource = new[] { new ListViewItem { Tag = new IncidentEntry("new.json", IncidentReadStatus.Corrupt, null, null, null, null, null, false) } };
                page.Incidents.SelectedIndex = 0;
                await DrainRead();
                Check(page.Detail.Text == "Corrupt" && page.Events.SelectedIndex == -1, "current incident detail did not replace event ownership");
                page.Incidents.SelectedIndex = -1;
                Check(page.Detail.Text == "", "cleared incident kept stale detail");
            }
            finally
            {
                reader.Release.TrySetResult();
                page.Unload();
                App.TestService = null;
            }
        }
        Console.WriteLine("Actual trace page selection regression passed: blocked/queued incident cannot overwrite event; clear/page/catalog discard stale details");

        await RunOperationReplayRegressionsAsync();
    }

    private sealed class OperationSwitchBarrierReader(ITraceReviewReader inner) : ITraceReviewReader
    {
        private Func<TraceReviewRequest, bool>? _predicate;
        internal TaskCompletionSource BlockedEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource BlockedRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(Func<TraceReviewRequest, bool> predicate)
        {
            BlockedEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            BlockedRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _predicate = predicate;
        }

        public void Disarm()
        {
            _predicate = null;
            BlockedRelease.TrySetResult();
        }

        public TraceReviewResult Read(TraceReviewRequest request)
        {
            var pred = _predicate;
            if (pred is not null && pred(request))
            {
                TaskCompletionSource entered = BlockedEntered;
                TaskCompletionSource release = BlockedRelease;
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return inner.Read(request);
        }
    }

    private static async Task RunOperationReplayRegressionsAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "rug-5b03-replay-" + Guid.NewGuid().ToString("N"));
        string traceRoot = Path.Combine(tempRoot, "traces");
        string incidentRoot = Path.Combine(tempRoot, "incidents");
        Directory.CreateDirectory(traceRoot);
        Directory.CreateDirectory(incidentRoot);

        try
        {
            var run = new TraceRun("controlled_visual", Guid.NewGuid(), 1, Guid.NewGuid());
            Guid opA = Guid.NewGuid();
            Guid opB = Guid.NewGuid();
            Guid execA = Guid.NewGuid();
            Guid execB = Guid.NewGuid();
            Guid srcObsA = Guid.NewGuid();
            Guid srcFrameA = Guid.NewGuid();
            Guid valFrameA1 = Guid.NewGuid();
            Guid valFrameA2 = Guid.NewGuid();
            Guid srcObsB = Guid.NewGuid();
            Guid srcFrameB = Guid.NewGuid();
            Guid valFrameB1 = Guid.NewGuid();

            // 1. Write a real sealed Valid trace with TWO interleaved operations (opA: 8 events confirmed; opB: 6 events rejected)
            Guid validSessionId = Guid.NewGuid();
            Guid validTraceId = Guid.NewGuid();
            var target = new TraceTarget(run.PluginId, run.InstanceId, run.RunGeneration, run.TargetBindingId);
            var obsA1 = new TraceObservation(srcObsA, srcFrameA, "roi-consistency-v1", new PointInt(161, 141), [valFrameA1]);
            var obsA2 = new TraceObservation(srcObsA, srcFrameA, "roi-consistency-v1", new PointInt(161, 141), [valFrameA1, valFrameA2]);
            var obsB1 = new TraceObservation(srcObsB, srcFrameB, "roi-consistency-v1", new PointInt(172, 148), [valFrameB1]);

            long seq = 0;
            ExecutionTraceEvent MakeEv(
                Guid sId, Guid tId, Guid? opId, string? corr, Guid? execId, string? opName,
                TraceEventKind kind, string? status = null, string? err = null, string? reason = null,
                bool? uncertain = null, TraceAuthorization? auth = null, TraceObservation? obs = null,
                TraceDataState obsState = TraceDataState.NotCollected, TraceDataState valState = TraceDataState.NotCollected) =>
                new(1, sId, tId, ++seq, run, null, opId, corr, execId, opId is null ? null : "lua:test",
                    opId is null ? null : AutomationSource.Lua, opName, opId is null ? null : target,
                    kind, DateTimeOffset.UtcNow, seq * 1000, 10_000_000, "test-clock",
                    status, err, reason, uncertain, auth, obs, obsState, valState);

            var validEvents = new List<ExecutionTraceEvent>
            {
                MakeEv(validSessionId, validTraceId, null, null, null, null, TraceEventKind.RunCreated, reason: "Host-created run"),
                // Interleave opA (9 events) and opB (7 events) across sequence numbers, with balanced WorkStarted/WorkCompleted!
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.Request),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.Request),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.WorkStarted),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.WorkStarted),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.Authorized,
                    auth: new TraceAuthorization("allowed", ["input", "vision.capture"], 7, null)),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.Authorized,
                    auth: new TraceAuthorization("allowed", ["input", "vision.capture"], 7, null)),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.Validation,
                    reason: "SourceResolved", obs: new TraceObservation(srcObsA, srcFrameA, "roi-consistency-v1", new PointInt(161, 141), []),
                    obsState: TraceDataState.Present, valState: TraceDataState.Absent),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.Validation,
                    reason: "lease", obs: obsB1, obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.Validation,
                    reason: "lease:roi-passed", obs: obsA1, obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.Rejected,
                    status: "Rejected", err: "SceneChanged", reason: "SceneChanged", uncertain: false, obs: obsB1,
                    obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.InputSideEffect,
                    reason: "Input side effect begins; not business success", uncertain: true),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.Validation,
                    reason: "after-move:roi-passed", obs: obsA2, obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.WorkCompleted,
                    status: "completed", reason: "Actual work ended", uncertain: false),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.WorkCompleted,
                    status: "completed", reason: "Actual work ended", uncertain: true),
                MakeEv(validSessionId, validTraceId, opB, "corr-b", execB, "ClickObserved", TraceEventKind.CallerReturned,
                    status: "Rejected", err: "SceneChanged", reason: "SceneChanged", uncertain: false, obs: obsB1,
                    obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, opA, "corr-a", execA, "ClickObserved", TraceEventKind.CallerReturned,
                    status: "Success", err: "None", reason: "RoiConsistent", uncertain: false, obs: obsA2,
                    obsState: TraceDataState.Present, valState: TraceDataState.Present),
                MakeEv(validSessionId, validTraceId, null, null, null, null, TraceEventKind.CleanupCompleted,
                    status: "Stopped", reason: "HostStop"),
            };
            await WriteSignedTraceAsync(traceRoot, validSessionId, validTraceId, validEvents, runCleanupCompleted: true, cleanupSucceeded: true, writeSeal: true);

            // 2. Write an Incomplete (unsealed!) trace with missing frame/coord/auth fields!
            Guid incompleteSessionId = Guid.NewGuid();
            Guid incompleteTraceId = Guid.NewGuid();
            Guid opMissing = Guid.NewGuid();
            seq = 0;
            var incompleteEvents = new List<ExecutionTraceEvent>
            {
                MakeEv(incompleteSessionId, incompleteTraceId, opMissing, null, null, "ClickObserved", TraceEventKind.Rejected,
                    status: "Rejected", err: "InvalidReference", reason: "InvalidReference", uncertain: null, auth: null, obs: null,
                    obsState: TraceDataState.NotCollected, valState: TraceDataState.NotCollected),
            };
            await WriteSignedTraceAsync(traceRoot, incompleteSessionId, incompleteTraceId, incompleteEvents, runCleanupCompleted: false, cleanupSucceeded: null, writeSeal: false);

            // Capture SHA-256 of EVERY historical trace file BEFORE replay
            Dictionary<string, string> hashesBefore = SnapshotDirectoryHashes(traceRoot);

            var store = new TraceFileStore(traceRoot);
            var incidents = new IncidentStore(incidentRoot);
            await using var disabledRec = ExecutionTraceRecorder.Disabled();
            var realReader = new TraceReviewReader(disabledRec, store, incidents);
            var barrierReader = new OperationSwitchBarrierReader(realReader);
            using var broker = new TraceReviewService(barrierReader);
            App.TestService = broker;
            var page = new TraceViewerPage { TracePageLimit = 3 }; // Force cross-page operation pagination (8 events = 3 + 3 + 2)
            page.Load();

            async Task DrainRead()
            {
                await Until(() => !broker.Usage.Reading);
                page.DispatcherQueue.Drain();
            }

            try
            {
                // A. Load catalog and select the Valid interleaved trace
                await DrainRead();
                var choices = ((Array)page.Traces.ItemsSource!).Cast<ListViewItem>().ToArray();
                int validIdx = Array.FindIndex(choices, item => ((TraceChoice)item.Tag!).TraceId == validTraceId);
                int incompleteIdx = Array.FindIndex(choices, item => ((TraceChoice)item.Tag!).TraceId == incompleteTraceId);
                Check(validIdx >= 0 && incompleteIdx >= 0, "expected both valid and incomplete traces in catalog");

                page.Traces.SelectedIndex = validIdx;
                await DrainRead();

                // Event 0 is RunCreated (OperationId == null) -> ViewOperation must be disabled
                page.Events.SelectedIndex = 0;
                Check(!page.ViewOperation.IsEnabled, "ViewOperation must be disabled when event has no OperationId");

                // Event 1 is opA Request -> ViewOperation enabled!
                page.Events.SelectedIndex = 1;
                Check(page.ViewOperation.IsEnabled, "ViewOperation must be enabled when event has OperationId");

                // B. Enter Operation Replay on opA with BLOCKED initial page read (P2 regression #1):
                //    While page 1 of opA is in-flight, old trace list must be cleared so stepping cannot jump into opB
                //    or cancel opA's initial read!
                barrierReader.Arm(r => r.OperationId == opA && r.AfterSequence == 0);
                page.ViewOperation_Click(page, new());
                // Simulate WinUI 3 delayed async TextBox.TextChanged firing after programmatic OperationFilter update
                page.Filter_Changed(page, new());
                await barrierReader.BlockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(8));

                Check(page.OperationFilter.Text == opA.ToString(), "OperationFilter must show opA while loading page 1");
                Check(((Array?)page.Events.ItemsSource)?.Length is null or 0,
                    "Old trace list must be cleared immediately when starting operation replay so other operations cannot be stepped into");
                Check(!page.PrevStep.IsEnabled && !page.NextStep.IsEnabled && !page.ViewOperation.IsEnabled && !page.LoadMoreOperation.IsEnabled && page.ExitOperation.IsEnabled,
                    "Step/LoadMore/ViewOperation buttons must be disabled while initial operation page is loading");

                // Attempt stepping while blocked: must be a no-op and MUST NOT cancel opA's in-flight initial read!
                page.NextStep_Click(page, new());
                page.PrevStep_Click(page, new());
                Check(page.Events.SelectedItem is null, "Stepping during initial operation load must not select any stale event");

                barrierReader.Disarm();
                await DrainRead();
                // Simulate delayed TextChanged firing again even after page 1 loaded
                page.Filter_Changed(page, new());

                Check(!page.TraceStatus.Text.Contains("查询中"), $"TraceStatus stuck after initial opA page loaded: {page.TraceStatus.Text}");
                Check(page.OperationFilter.Text == opA.ToString(), "OperationFilter must show active operationId");
                Check(page.ExitOperation.IsEnabled && page.LoadMoreOperation.IsEnabled, "Page 1 of opA must enable ExitOperation and LoadMoreOperation");
                Check(!page.PrevStep.IsEnabled && page.NextStep.IsEnabled, "Step 1 must disable PrevStep and enable NextStep");
                Check(page.Events.SelectedIndex == 0, "Entering operation replay must select step 1");
                Check(page.Detail.Text.Contains("【轨迹完整性】Valid") &&
                      page.Detail.Text.Contains("【授权决定】") &&
                      page.Detail.Text.Contains("decision=allowed") &&
                      page.Detail.Text.Contains("【源帧 ID】") &&
                      page.Detail.Text.Contains("--- 原始事件详情（只读核对） ---"),
                    "Structured evidence + raw detail missing on opA page 1:\n" + page.Detail.Text);

                // Step forward through page 1 (steps 1 -> 2 -> 3: Request, WorkStarted, Authorized)
                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 1 && page.PrevStep.IsEnabled, "Step 2 selection failed");
                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 2 && !page.NextStep.IsEnabled, "Step 3 (end of page 1) must disable NextStep");
                Check(page.Detail.Text.Contains("decision=allowed") && page.Detail.Text.Contains("revision=7"), "Step 3 authorization detail missing");

                // B2. Load page 2 via 「继续翻页」 with BLOCKED append read (P2 regression #2):
                //     Stepping backward/forward within opA's already-loaded steps MUST NOT cancel the in-flight append query!
                barrierReader.Arm(r => r.OperationId == opA && r.AfterSequence > 0);
                page.LoadMoreOperation_Click(page, new());
                await barrierReader.BlockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(8));

                Check(!page.LoadMoreOperation.IsEnabled && !page.MoreEvents.IsEnabled,
                    "LoadMoreOperation/MoreEvents must be disabled while append page is in-flight");
                Check(page.PrevStep.IsEnabled, "PrevStep must remain enabled while append page is in-flight");

                // Step backward (step 3 -> 2 -> 1) and forward (1 -> 2) within opA while page 2 is blocked!
                page.PrevStep_Click(page, new());
                Check(page.Events.SelectedIndex == 1 && page.Detail.Text.Contains("WorkStarted"),
                    "PrevStep during blocked append did not render step 2");
                Check(page.OperationStatus.Text.Contains("正在加载下一页"),
                    $"OperationStatus should indicate append loading during step: {page.OperationStatus.Text}");
                page.PrevStep_Click(page, new());
                Check(page.Events.SelectedIndex == 0 && page.Detail.Text.Contains("Request"),
                    "Second PrevStep during blocked append did not render step 1");
                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 1 && !page.LoadMoreOperation.IsEnabled,
                    "NextStep during blocked append prematurely re-enabled LoadMoreOperation");

                barrierReader.Disarm();
                await DrainRead();

                Check(!page.TraceStatus.Text.Contains("查询中"), $"TraceStatus stuck after append page loaded: {page.TraceStatus.Text}");
                Check(page.Events.SelectedIndex == 3 && page.PrevStep.IsEnabled && page.NextStep.IsEnabled && page.LoadMoreOperation.IsEnabled,
                    "Page 2 append after in-flight stepping must advance to step 4 with Prev/Next/LoadMore enabled");
                Check(page.Detail.Text.Contains("(161, 141)") &&
                      page.Detail.Text.Contains("目标窗口客户区物理像素（ClientPoint）") &&
                      page.Detail.Text.Contains("SourceResolved") &&
                      page.Detail.Text.Contains(srcFrameA.ToString()),
                    "Step 4 source/coord detail missing:\n" + page.Detail.Text);

                // Step backward across page boundary (step 4 -> step 3) and forward to step 5 (lease:roi-passed)
                page.PrevStep_Click(page, new());
                Check(page.Events.SelectedIndex == 2, "PrevStep across page boundary failed");
                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 3, "NextStep across page boundary failed");
                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 4 &&
                      page.Detail.Text.Contains("通过（lease:roi-passed）") &&
                      page.Detail.Text.Contains(valFrameA1.ToString()),
                    "Step 5 ROI passed validation detail missing:\n" + page.Detail.Text);

                // Load page 3 (final 3 events: after-move:roi-passed, WorkCompleted, CallerReturned -> total 9 events, LoadMore disabled)
                page.LoadMoreOperation_Click(page, new());
                await DrainRead();
                Check(page.Events.SelectedIndex == 6 && !page.LoadMoreOperation.IsEnabled,
                    "Final page 3 must select step 7 (after-move:roi-passed) and disable LoadMoreOperation");

                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 7 && page.Detail.Text.Contains("【实际工作结束】seq=#"), "Step 8 (WorkCompleted) section missing");

                page.NextStep_Click(page, new());
                Check(page.Events.SelectedIndex == 8 && !page.NextStep.IsEnabled, "Step 9 (CallerReturned) failed");
                Check(page.Detail.Text.Contains("【调用方返回】seq=#") &&
                      page.Detail.Text.Contains("RoiConsistent") &&
                      page.Detail.Text.Contains(valFrameA2.ToString()) &&
                      page.Detail.Text.Contains("清理成功=true"),
                    "Step 9 CallerReturned/cleanup evidence missing:\n" + page.Detail.Text);

                // Verify strict isolation from opB and exact parity with TraceFileStore.Read
                var loadedOpA = ((Array)page.Events.ItemsSource!).Cast<ListViewItem>().Select(i => (ExecutionTraceEvent)i.Tag!).ToArray();
                var storeOpA = store.Read(validSessionId, validTraceId, opA, 0, 100).Events;
                Check(loadedOpA.Length == 9 &&
                      loadedOpA.All(e => e.OperationId == opA) &&
                      loadedOpA.Select(e => e.Sequence).SequenceEqual(storeOpA.Select(e => e.Sequence)),
                    "Interleaved opA events did not match TraceFileStore.Read sequence exactly");

                // C. Rapidly switch operations with delayed stale read on opA while switching to opB!
                page.TracePageLimit = 100;
                page.ExitOperation_Click(page, new());
                await DrainRead();
                var fullItems = ((Array)page.Events.ItemsSource!).Cast<ListViewItem>().ToArray();
                int opAIdx = Array.FindIndex(fullItems, i => ((ExecutionTraceEvent)i.Tag!).OperationId == opA);
                int opBIdx = Array.FindIndex(fullItems, i => ((ExecutionTraceEvent)i.Tag!).OperationId == opB);
                Check(opAIdx >= 0 && opBIdx >= 0, "both interleaved operations must appear in full trace");

                // Arm barrier on opA, click ViewOperation(opA), wait until background read enters opA,
                // then immediately switch to opB before releasing opA!
                barrierReader.Arm(r => r.OperationId == opA);
                page.Events.SelectedIndex = opAIdx;
                page.ViewOperation_Click(page, new());
                await barrierReader.BlockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(8));

                // Switch immediately to opB while opA is blocked!
                page.StartOperationReplay(opB);
                barrierReader.Disarm();
                await DrainRead();

                var loadedOpB = ((Array)page.Events.ItemsSource!).Cast<ListViewItem>().Select(i => (ExecutionTraceEvent)i.Tag!).ToArray();
                Check(loadedOpB.Length == 7 &&
                      loadedOpB.All(e => e.OperationId == opB) &&
                      page.OperationFilter.Text == opB.ToString(),
                    $"Switching from blocked opA to opB failed: count={loadedOpB.Length}, filter={page.OperationFilter.Text}");

                // Even if an already-entered stale opA callback is delivered directly, it MUST NOT overwrite opB!
                TracePage staleOpAPage = store.Read(validSessionId, validTraceId, opA, 0, 100);
                page.Received(new(new(TraceReviewKind.Disk, validSessionId, validTraceId, opA, 0, Limit: 100), null, Page: staleOpAPage));
                var afterStale = ((Array)page.Events.ItemsSource!).Cast<ListViewItem>().Select(i => (ExecutionTraceEvent)i.Tag!).ToArray();
                Check(afterStale.Length == 7 && afterStale.All(e => e.OperationId == opB),
                    "Already-entered stale opA page callback overwrote active opB replay!");

                // Step to opB CallerReturned and verify SceneChanged rejection reason & validation frame!
                page.Events.SelectedIndex = 6;
                Check(page.Detail.Text.Contains("SceneChanged") &&
                      page.Detail.Text.Contains(srcFrameB.ToString()) &&
                      page.Detail.Text.Contains(valFrameB1.ToString()) &&
                      page.Detail.Text.Contains("(172, 148)"),
                    "opB rejection detail missing SceneChanged / frames / coords:\n" + page.Detail.Text);

                // D. Inspect Incomplete trace with missing frame/coord/auth fields -> must show Incomplete & 未采集/未知
                barrierReader.Disarm();
                page.Traces.SelectedIndex = incompleteIdx;
                await DrainRead();
                var incItems = ((Array)page.Events.ItemsSource!).Cast<ListViewItem>().ToArray();
                int missingOpIdx = Array.FindIndex(incItems, i => ((ExecutionTraceEvent)i.Tag!).OperationId == opMissing);
                Check(missingOpIdx >= 0, "incomplete trace missing expected operation event");
                page.Events.SelectedIndex = missingOpIdx;
                page.ViewOperation_Click(page, new());
                await DrainRead();
                Check(page.Detail.Text.Contains("【轨迹完整性】Incomplete") &&
                      page.Detail.Text.Contains("【授权决定】未采集") &&
                      page.Detail.Text.Contains("【源帧 ID】未采集") &&
                      page.Detail.Text.Contains("【验证帧 ID】未采集") &&
                      page.Detail.Text.Contains("【已记录坐标与坐标空间】未采集 · 坐标空间：未采集") &&
                      page.Detail.Text.Contains("InvalidReference") &&
                      page.Detail.Text.Contains("outcomeUncertain=未知") &&
                      page.Detail.Text.Contains("【调用方返回】未知") &&
                      page.Detail.Text.Contains("【实际工作结束】未知") &&
                      !page.Detail.Text.Contains("(0, 0)"),
                    "Incomplete / missing-field detail fabricated values or missed labels:\n" + page.Detail.Text);

                // E. Close queries -> late page callback must not resurrect anything
                page.CloseQueries();
                page.Received(new(new(TraceReviewKind.Disk, validSessionId, validTraceId, opA, 0, Limit: 100), null, Page: staleOpAPage));
                Check(page.OperationFilter.Text == opMissing.ToString(), "Closed viewer accepted late callback");
            }
            finally
            {
                barrierReader.Disarm();
                page.Unload();
                App.TestService = null;
            }

            // F. Verify read-only guarantee: every trace file's SHA-256 & set of files unchanged!
            Dictionary<string, string> hashesAfter = SnapshotDirectoryHashes(traceRoot);
            Check(hashesBefore.Count == hashesAfter.Count &&
                  hashesBefore.All(kv => hashesAfter.TryGetValue(kv.Key, out string? h) && h == kv.Value),
                "Trace directory files or SHA-256 hashes changed during read-only operation replay!");

            Console.WriteLine("5B-03 operation replay regression passed: interleaved ops, cross-page step-through, Incomplete/missing fields, rapid switch stale fencing, and read-only file hash invariance");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static readonly JsonSerializerOptions StoreJson = new(JsonSerializerDefaults.Web);

    private static byte[] EncodeEnvelope<T>(T value)
    {
        JsonElement payload = JsonSerializer.SerializeToElement(value, StoreJson);
        string checksum = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, StoreJson)));
        return JsonSerializer.SerializeToUtf8Bytes(new { checksum, payload }, StoreJson);
    }

    private static async Task WriteSignedTraceAsync(
        string root,
        Guid sessionId,
        Guid traceId,
        IReadOnlyList<ExecutionTraceEvent> events,
        bool runCleanupCompleted,
        bool? cleanupSucceeded,
        bool writeSeal)
    {
        string stem = Path.Combine(root, $"rugtrace-{sessionId:N}-{traceId:N}");
        await using (var fs = new FileStream(stem + ".events", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            foreach (ExecutionTraceEvent ev in events)
            {
                byte[] line = EncodeEnvelope(ev);
                await fs.WriteAsync(line);
                fs.WriteByte((byte)'\n');
            }
        }

        var summary = new TraceSummary(
            SchemaVersion: 1,
            HostSessionId: sessionId,
            TraceId: traceId,
            Run: events[0].Run,
            FirstPersisted: events[0].Sequence,
            LastPersisted: events[^1].Sequence,
            PersistedEvents: events.Count,
            DroppedEvents: 0,
            RunCleanupCompleted: runCleanupCompleted,
            RecordingClosed: writeSeal,
            Incomplete: !writeSeal,
            ActualWorkOutstanding: 0,
            RecordedEvents: events.Count,
            LastRecorded: events[^1].Sequence,
            CleanupSucceeded: cleanupSucceeded);
        await File.WriteAllBytesAsync(stem + ".summary", EncodeEnvelope(summary));

        if (writeSeal)
        {
            string sealPath = Path.Combine(root, $"rugtrace-{sessionId:N}-{Guid.Empty:N}.closed");
            var seal = new { schemaVersion = 1, hostSessionId = sessionId, closed = true, droppedEvents = 0L };
            await File.WriteAllBytesAsync(sealPath, EncodeEnvelope(seal));
        }
    }

    private static Dictionary<string, string> SnapshotDirectoryHashes(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            result[Path.GetRelativePath(directory, file)] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        return result;
    }

    private static async Task Until(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Trace page barrier");
            await Task.Yield();
        }
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
