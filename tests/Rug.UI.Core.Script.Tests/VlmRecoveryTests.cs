using Rug.Agent;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    private sealed class BrokenModelDiagnostics : IVlmDiagnostics
    { public void Record(VlmCallRecord record) => throw new IOException("diagnostic sink unavailable"); }
    private const string VerifyAdvice = """{"decision":"verify","summary":"Check fresh business state"}""";
    private sealed class DiagnosticProvider : IVlmProvider
    {
        public string Id => "diagnostic";
        public IReadOnlyList<VlmModel> Models { get; } = [new("model", new(VlmCapabilityState.Verified, VlmCapabilityState.Verified))];
        public Func<VlmRequest, CancellationToken, Task<VlmProviderResult>>? Handler;
        public int Calls;
        public VlmRequest? Last;
        public async Task<VlmProviderResult> CompleteAsync(VlmRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls); Last = request;
            var result = Handler is {} h ? await h(request, token) : new(Text: VerifyAdvice, FinishReason: "stop");
            return result with { StructuredJson = result.Text };
        }
    }
    private static VlmRecoveryExecutor Diagnostic(IVlmRequestService service, bool verified = true, bool matching = true) =>
        new(service, new("diagnostic", "model", "active-config", matching ? "active-config" : "old-config",
            verified ? new(VlmCapabilityState.Verified, VlmCapabilityState.Verified) : new()));

    public static async Task RunVlmAsync()
    {
        foreach (bool init in new[] { true, false }) await VlmContinueAsync(init);
        foreach (string scenario in new[] { "rejected", "missing", "human", "unverified", "configuration", "busy", "connection", "json",
            "unknown", "duplicate", "wrapper", "array", "extra", "truncated", "tool", "summary", "wrong-type", "model-mismatch" })
            await VlmHumanAsync(scenario);
        foreach (string stage in new[] { "capture", "model", "verification" })
            foreach (string action in new[] { "stop", "revoke", "target", "shutdown" }) await VlmInterruptAsync(stage, action);
        await VlmLateAsync(); await VlmBudgetAsync(false); await VlmBudgetAsync(true); await VlmTwoAsync();
        await VlmCaptureFaultAsync(); await VlmCapacityAsync(); await VlmOldGenerationAsync(); await VlmDuplicateVerificationAsync();
        await VlmBlockedCancellationAsync();
        await VlmTrustedSceneAsync();
        await VlmRevocationBeforeStoppingNotificationAsync();
        var usage = ObservationFramePool.Shared.Usage;
        Check(usage.ResidentBytes == 0 && usage.ReservedBytes == 0 && usage.Frames == 0 && usage.Operations == 0 && usage.Sessions == 0,
            "shared diagnostic/visual resources did not drain");
        Console.WriteLine("4A-03 PASS: OFFLINE real Lua/coordinator/VLM service; evidence, budgets, strict advice, multi-run capacity, Stop and late work; real model/WGC/input NOT RUN");
    }

    private static async Task VlmRevocationBeforeStoppingNotificationAsync()
    {
        var policies = new VlmImagePolicyCatalog([RecoveryImageDefinition()]);
        using var provider = new LlamaCppRouterProvider(ImageRouter(policies), new ImageHttp(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Fake HTTP must finish only by cancellation.");
        }));
        var started = new TaskCompletionSource<(Guid Id, Task Http)>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.HttpStarted = (id, http) => started.TrySetResult((id, http));
        await using var service = new VlmRequestService([provider], imagePolicies: policies);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service));
        var validator = new Validator();
        using var registration = f.Registry.Register(f.Installation, "controlled-ready", validator);
        var run = await f.StartAsync();
        var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool notifiedAfterCancellation = false;
        // Delay delivery to the measurement observer until fake HTTP cancellation
        // completes. The real authorization and scheduler cancellation path stays intact.
        run.LifecycleChanged += (_, change) =>
        {
            if (change.Snapshot.Status == AutomationTaskStatus.Stopping)
                Task.WhenAny(request.Http, Task.Delay(TimeSpan.FromSeconds(4))).GetAwaiter().GetResult();
        };
        run.LifecycleChanged += (_, change) =>
        {
            if (change.Snapshot.Status == AutomationTaskStatus.Stopping)
                notifiedAfterCancellation = request.Http.IsCanceled;
        };
        var evidence = LiveVlmRecoverySample.RevokeAtHttpBoundary(f.Auth, f.Installation, request.Id, request.Http);
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(6));
        Check(evidence.Covered && evidence.RequestId == request.Id && notifiedAfterCancellation,
            "E should count pending HTTP at revocation even when the Stopping observer sees a cancelled request");
        var completed = LiveVlmRecoverySample.RevokeAtHttpBoundary(f.Auth, f.Installation, request.Id, request.Http);
        Check(!completed.Covered, "Already-cancelled HTTP or unchanged authorization revision counted as coverage");
        Check(await service.DrainAsync(TimeSpan.FromSeconds(5)) && service.GetCalls().Count(c => c.RequestId == request.Id) == 2 &&
            run.TaskStatus == AutomationTaskStatus.Stopped && run.LastError is null && validator.Calls == 0 &&
            f.Read(run, "after") == 0 && f.Logger.Stops == 1 && f.Captures[0].Disposed,
            "Revocation resumed Lua, changed normal Stop semantics or leaked actual work");
        Console.WriteLine("4A-05 offline E PASS: pending at revocation, cancelled before Stopping observer");
    }
    private static async Task VlmTrustedSceneAsync()
    {
        var installation = new PluginInstallation("fixture", AppContext.BaseDirectory);
        const string rule = "Green asks for verify. Red asks for human.";
        var provider = new DiagnosticProvider();
        await using var service = new VlmRequestService([provider]);
        var executor = new VlmRecoveryExecutor(service, new("diagnostic","model","verified","verified",
            new(VlmCapabilityState.Verified,VlmCapabilityState.Verified)), new(installation,"fixture-ready",rule));
        var id = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var request = new RecoveryRequest(Guid.NewGuid(),"fixture",id,1,binding,installation,1,1,"fixture-ready","untrusted fixture context");
        var now = DateTimeOffset.UtcNow;
        var observation = new ObservationEnvelope(1,Guid.NewGuid(),Guid.NewGuid(),"",new("fixture",id,1,binding),
            new(1,1,4,4),new(Guid.NewGuid(),1,"test",now,now,now,1,1,1),new());
        var evidence = new RecoveryDiagnosticEvidence(new VlmImage([1],"image/png",1,1),observation);
        var budget = new RecoveryAttemptBudget(TimeSpan.FromSeconds(20));
        foreach (var wrong in new[] { request with { Scenario = "wrong" }, request with
            { Installation = new("fixture", Path.Combine(AppContext.BaseDirectory, "different")) } })
        {
            var result = await executor.DiagnoseAsync(wrong,evidence,budget,default);
            Check(result is { Status:RecoveryStatus.NeedsHuman, Error:RecoveryError.NoExecutor } && provider.Calls == 0,
                "Trusted rule leaked to a different installation/scenario");
        }
        var match = await executor.DiagnoseAsync(request,evidence,budget,default);
        Check(match.ModelAdvice?.Decision == "verify" && provider.Calls == 1 &&
            provider.Last!.Text.IndexOf(rule,StringComparison.Ordinal) < provider.Last.Text.IndexOf(request.Context,StringComparison.Ordinal) &&
            provider.Last.Text.Contains("scene rule: " + rule,StringComparison.Ordinal),
            "Trusted rule was not attached separately from Lua context");
        Console.WriteLine("4A-05 offline trusted scene scope PASS");
    }
    private static async Task VlmContinueAsync(bool init)
    {
        var provider = new DiagnosticProvider(); await using var service = new VlmRequestService([provider], diagnostics: new BrokenModelDiagnostics());
        var executor = Diagnostic(service);
        await using var traces = new ExecutionTraceRecorder();
        string script = Script(init).Replace("rug.set_state('before',", "rug.press_key(65,1); rug.set_state('before',")
            .Replace("rug.set_state('after',", "rug.press_key(66,1); rug.set_state('after',")
            .Replace("function on_init() ", "function on_init() rug.set_state('init_count', (rug.get_state('init_count') or 0) + 1); ");
        await using var f = await Fixture.CreateAsync(script, input: true, executor: executor, realArchive: true, traces: traces);
        var validator = new Validator { Capture = true }; using var registration = f.Registry.Register(f.Installation, "controlled-ready", validator);
        var c = await f.StartAsync(); await Until(() => f.Read(c, "after") == 1);
        Check(f.Read(c, "before") == 1 && f.Read(c, "init_count") == 1 && provider.Calls == 1 && validator.Calls == 1, "VLM replayed Lua or bypassed independent validation");
        Check(f.Inputs[0].KeyDownCalls == 2 && f.Inputs[0].KeyUpCalls == 2, "before/after physical API actions repeated");
        var d = executor.GetDiagnostics().Single(); var source = provider.Last!.Source!;
        Check(d.AdviceValid && d.Decision == "verify" && d.FrameId == source.FrameId && source.RecoveryGeneration == 1 &&
            source.InstanceId == c.InstanceId && f.Captures[0].Calls == 3, "diagnostic/validator must capture separate fresh images with host provenance");
        Check(ObservationFramePool.Shared.Usage.Frames == 0 && ObservationFramePool.Shared.Usage.Operations == 0,
            "diagnostic frame retained during/after model wait");
        Check(service.GetCalls().Count(r => r.RequestId == d.RequestId) == 2, "caller-return/actual-work evidence missing");
        await Until(() => service.Health.DiagnosticFailures > 0);
        using var incident = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(f.Root, "incidents"), "*.json").Single()));
        Check(incident.RootElement.GetProperty("incidentId").GetGuid() == d.IncidentId && d.TraceId == c.Trace!.TraceId &&
            incident.RootElement.GetProperty("verification").GetProperty("status").GetString() == "resolved", "real archive lost recovery/trace association");
        var trace = traces.Query(d.TraceId!.Value, limit: 256);
        Check(trace.Events.Any(e => e.Recovery?.VlmRequestId == d.RequestId && e.Recovery.Phase == "Resolved") &&
            trace.Events.Any(e => e.Observation?.FrameId == d.FrameId && e.Recovery?.Phase == "Evidence"), "structured recovery trace link missing");
        await f.Scheduler.StopTaskAsync(c.InstanceId); Check(f.Logger.Stops == 1, "on_stop repeated");
        Console.WriteLine("VLM original coroutine PASS: " + (init ? "init" : "tick"));
    }
    private static async Task VlmHumanAsync(string scenario)
    {
        var provider = new DiagnosticProvider();
        string text = scenario switch
        {
            "human" => """{"decision":"needs_human","summary":"Please inspect"}""",
            "json" => "{", "unknown" => """{"decision":"click","summary":"no"}""",
            "duplicate" => """{"decision":"needs_human","decision":"verify","summary":"no"}""",
            "wrapper" => "```json\n" + VerifyAdvice + "\n```", "array" => "[]",
            "extra" => """{"decision":"verify","summary":"no","command":"run"}""",
            "summary" => "{\"decision\":\"verify\",\"summary\":\"" + new string('a', 257) + "\"}",
            "wrong-type" => """{"decision":"verify","summary":true}""", _ => VerifyAdvice
        };
        provider.Handler = (_, _) => Task.FromResult(new VlmProviderResult(Text: text, FinishReason: "stop",
            ActualModel: scenario == "model-mismatch" ? "other-model" : "model",
            Error: scenario == "connection" ? VlmError.ConnectionFailed : scenario == "truncated" ? VlmError.OutputTruncated : VlmError.None,
            ToolSuggestionsJson: scenario == "tool" ? "[]" : null));
        await using var service = new VlmRequestService([provider]);
        Task<VlmResult>? busy = null; var release = new TaskCompletionSource<VlmProviderResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scenario == "busy")
        {
            provider.Handler = (_, _) => release.Task;
            busy = service.ExecuteAsync(new("diagnostic", "model", "occupied")); await Until(() => provider.Calls == 1);
        }
        var executor = Diagnostic(service, scenario != "unverified", scenario != "configuration");
        await using var f = await Fixture.CreateAsync(Script(true), input: scenario == "human", executor: executor);
        var validator = new Validator { Valid = scenario != "rejected" };
        using var registration = scenario == "missing" ? null : f.Registry.Register(f.Installation, "controlled-ready", validator);
        try
        {
            var c = await f.StartAsync(); await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Check(f.Read(c, "after") == 0 && c.LastError is null, "invalid/unavailable advice continued or faulted: " + scenario);
            Check(validator.Calls == (scenario == "rejected" ? 1 : 0), "unexpected business validation: " + scenario);
            if (scenario is "unverified" or "configuration") Check(provider.Calls == 0, "capability bypass");
            if (scenario is "tool" or "duplicate" or "unknown" or "extra" or "wrong-type")
                Check(c.Snapshot.Recovery!.Result.ModelAdvice is { JsonObjectValid: true, AdviceValid: false },
                    "valid JSON object was conflated with valid advice");
            if (scenario == "human")
            {
                Check(f.Arbiter.Snapshot.State == InputControlState.ManualControl, "needs_human did not hand off control");
                f.Arbiter.ReturnControl(); Check(f.Read(c, "after") == 0, "return-control resumed Lua");
                var result = await f.Verify(c); await Until(() => f.Read(c, "after") == 1);
                Check(result.Status == OperationStatus.Success && validator.Calls == 1, "explicit human verification failed");
            }
            await f.Scheduler.StopTaskAsync(c.InstanceId);
        }
        finally { release.TrySetResult(new(Text: "completed")); if (busy is not null) await busy; await service.DrainAsync(TimeSpan.FromSeconds(3)); }
        Console.WriteLine("VLM conservative human PASS: " + scenario);
    }
    private static async Task VlmInterruptAsync(string stage, string action)
    {
        var entered = Signal(); var release = Signal(); var provider = new DiagnosticProvider();
        provider.Handler = async (_, _) => { if (stage == "model") { entered.TrySetResult(); await release.Task; } return new(Text: VerifyAdvice); };
        await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service), configureCapture: capture =>
            capture.AsyncFactory = async (call, _) =>
            {
                if (stage == "capture" && call == 2) { entered.TrySetResult(); await release.Task; }
                return Panel(true);
            });
        var validator = new Validator { Hold = stage == "verification" };
        using var registration = f.Registry.Register(f.Installation, "controlled-ready", validator);
        var c = await f.StartAsync();
        try
        {
            await (stage == "verification" ? validator.Entered.Task : entered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Check(ObservationFramePool.Shared.Usage.Frames == 0 || stage == "capture", "model holds frame");
            Task stop;
            if (action == "revoke")
            {
                f.Auth.Revoke(f.Installation, [Permission.Agent]);
                stop = c.Completion;
            }
            else if (action == "target")
            {
                f.Windows.Valid = false;
                stop = c.Completion; // Do not Stop explicitly: the actual post-work identity check must reject it.
            }
            else if (action == "shutdown") stop = f.Scheduler.DisposeAsync().AsTask();
            else stop = f.Scheduler.StopTaskAsync(c.InstanceId);
            if (stage == "capture") Check(!stop.IsCompleted && !f.Captures[0].Disposed, "noncooperative native capture released early");
            release.TrySetResult(); validator.Release.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5)); await service.DrainAsync(TimeSpan.FromSeconds(3));
            Check(f.Read(c, "after") == 0 && provider.Calls <= 1 && f.Logger.Stops == 1 && !service.Health.Closed,
                "late advice revived stopped run or Stop closed shared service");
            if (action == "target") Check(c.TaskStatus == AutomationTaskStatus.Faulted, "invalid target degraded to human waiting");
        }
        finally { release.TrySetResult(); validator.Release.TrySetResult(); }
        Console.WriteLine("VLM interruption PASS: " + stage + "/" + action);
    }
    private static async Task VlmLateAsync()
    {
        var release = new TaskCompletionSource<VlmProviderResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new DiagnosticProvider { Handler = (_, _) => release.Task };
        await using var service = new VlmRequestService([provider], new(RequestTimeout: TimeSpan.FromMilliseconds(60)));
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service));
        var c = await f.StartAsync(); await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(service.Health.ActualOutstanding == 1 && ObservationFramePool.Shared.Usage.Frames == 0, "logical timeout lost actual work or retained image lease");
        Check((await service.ExecuteAsync(new("diagnostic", "model", "next"))).Response.Error == VlmError.Busy, "late work released capacity");
        await f.Scheduler.StopTaskAsync(c.InstanceId); release.SetResult(new(Text: VerifyAdvice));
        Check(await service.DrainAsync(TimeSpan.FromSeconds(3)) && f.Read(c, "after") == 0, "late result restored Lua");
        Console.WriteLine("VLM noncooperative timeout PASS");
    }
    private static async Task VlmBudgetAsync(bool exhausted)
    {
        var clock = new PanelClock(); var provider = new DiagnosticProvider(); await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service), clock: clock,
            options: new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)), configureCapture: capture =>
            capture.AsyncFactory = (call, _) =>
            { if (call == 2) clock.Advance(TimeSpan.FromSeconds(exhausted ? 21 : 12)); return Task.FromResult<CapturedFrame?>(Panel(true)); });
        var c = await f.StartAsync(); await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(exhausted ? provider.Calls == 0 : provider.Calls == 1 && provider.Last!.Deadline - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(9),
            "capture reset attempt budget");
        Check(exhausted ? c.Snapshot.Recovery!.Result.Error == RecoveryError.AttemptTimedOut : c.Snapshot.Recovery!.Result.Error == RecoveryError.NoValidator,
            "budget/validation failure classification");
        await f.Scheduler.StopTaskAsync(c.InstanceId); Console.WriteLine("VLM shared monotonic budget PASS: " + exhausted);
    }
    private static async Task VlmTwoAsync()
    {
        var entered = Signal(); var release = Signal(); var provider = new DiagnosticProvider();
        provider.Handler = async (_, _) => { entered.TrySetResult(); await release.Task; return new(Text: VerifyAdvice); };
        await using var service = new VlmRequestService([provider]); var executor = Diagnostic(service);
        await using var f = await Fixture.CreateAsync(Script(true), executor: executor);
        var a = await f.StartAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = await f.StartAsync(); await Until(() => b.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(a.InstanceId != b.InstanceId && provider.Calls == 1, "shared Busy queued or crossed instances");
        await f.Scheduler.StopTaskAsync(b.InstanceId); Check(!service.Health.Closed && service.Health.ActualOutstanding == 1, "one Stop closed shared service");
        release.SetResult(); await Until(() => a.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        await f.Scheduler.StopTaskAsync(a.InstanceId); Check(f.Read(a, "after") == 0 && f.Read(b, "after") == 0, "cross-instance resume");
        Console.WriteLine("VLM multi-instance shared service PASS");
    }
    private static async Task VlmCaptureFaultAsync()
    {
        var provider = new DiagnosticProvider(); await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service), configureCapture: capture =>
            capture.AsyncFactory = (call, _) => call == 2 ? Task.FromException<CapturedFrame?>(new IOException("real capture failure")) : Task.FromResult<CapturedFrame?>(Panel(true)));
        var c = await f.StartAsync(); await c.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Check(c.TaskStatus == AutomationTaskStatus.Faulted && c.LastError is IOException && provider.Calls == 0, "capture failure degraded to human");
    }
    private static async Task VlmCapacityAsync()
    {
        var provider = new DiagnosticProvider(); await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service), configureCapture: capture =>
            capture.AsyncFactory = (call, _) => Task.FromResult<CapturedFrame?>(call == 2 ? null : Panel(true)));
        var c = await f.StartAsync(); await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(provider.Calls == 0 && c.Snapshot.Recovery!.Result.Error == RecoveryError.EvidenceUnavailable, "no-frame fabricated evidence");
        await f.Scheduler.StopTaskAsync(c.InstanceId);
        Check(ObservationFramePool.Shared.Usage.Operations == 0 && ObservationFramePool.Shared.Usage.Frames == 0, "frame resources leaked");
    }
    private static async Task VlmOldGenerationAsync()
    {
        var entered = Signal(); var release = Signal(); var provider = new DiagnosticProvider();
        provider.Handler = async (_, _) => { entered.TrySetResult(); await release.Task; return new(Text: VerifyAdvice); };
        await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service));
        using var registration = f.Registry.Register(f.Installation, "controlled-ready", new Validator());
        var a = await f.StartAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Scheduler.StopTaskAsync(a.InstanceId);
        var b = await f.StartAsync(); await Until(() => b.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        release.SetResult(); await service.DrainAsync(TimeSpan.FromSeconds(3));
        Check(a.RunGeneration != b.RunGeneration && a.TargetBindingId != b.TargetBindingId &&
            f.Read(a, "after") == 0 && f.Read(b, "after") == 0 && b.TaskStatus == AutomationTaskStatus.AwaitingHuman,
            "late previous generation advice crossed into replacement run");
        await f.Scheduler.StopTaskAsync(b.InstanceId);
        Console.WriteLine("VLM old generation/binding PASS");
    }
    private static async Task VlmDuplicateVerificationAsync()
    {
        var provider = new DiagnosticProvider { Handler = (_, _) => Task.FromResult(new VlmProviderResult(
            Text: """{"decision":"needs_human","summary":"Inspect"}""")) };
        await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service));
        var validator = new Validator { Hold = true }; using var registration = f.Registry.Register(f.Installation, "controlled-ready", validator);
        var c = await f.StartAsync(); await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        f.Arbiter.ReturnControl();
        var first = f.Verify(c); await validator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = f.Verify(c); validator.Release.SetResult(); await Task.WhenAll(first, second);
        await Until(() => f.Read(c, "after") == 1);
        Check(validator.Calls == 1 && provider.Calls == 1 && f.Read(c, "before") == 1, "duplicate continue repeated validation/Lua");
        await f.Scheduler.StopTaskAsync(c.InstanceId);
        Console.WriteLine("VLM duplicate explicit verification PASS");
    }
    private static async Task VlmBlockedCancellationAsync()
    {
        var entered = Signal(); var release = Signal(); var provider = new DiagnosticProvider();
        provider.Handler = async (_, _) => { entered.TrySetResult(); await release.Task; return new(Text: VerifyAdvice); };
        await using var service = new VlmRequestService([provider]);
        await using var f = await Fixture.CreateAsync(Script(true), executor: Diagnostic(service));
        var validator = new Validator(); using var registration = f.Registry.Register(f.Installation, "controlled-ready", validator);
        var c = await f.StartAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callback = Signal(); using var unblock = new ManualResetEventSlim();
        using var subscription = c.Cancellation.Token.Register(() => { callback.TrySetResult(); unblock.Wait(); });
        var stopping = Task.Run(() => f.Scheduler.StopTaskAsync(c.InstanceId));
        try
        {
            await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
            release.SetResult(); await service.DrainAsync(TimeSpan.FromSeconds(3));
            Check(c.IsBusinessClosed && validator.Calls == 0 && f.Read(c, "after") == 0, "blocked cancellation callbacks allowed late verify");
        }
        finally { unblock.Set(); release.TrySetResult(); }
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("VLM blocked cancellation propagation PASS");
    }
}
