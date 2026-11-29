using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.Agent;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Scheduler = Rug.UI.Core.Services.TaskScheduler;

internal static class LiveVlmRecoverySample
{
    private const string Scenario = "controlled-visual-ready";
    internal const string Model = "Qwen3.8-27B-UD-Q4_K_XL";
    private const string Rule = "Inspect the large central background panel, ignoring the small button, marker and text. For green return verify. For red or an unclear panel return needs_human.";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(35);
    private sealed class SampleLog : ILogger<LuaRuntime>
    {
        public int Stops;
        private sealed class Scope : IDisposable { public void Dispose() { } }
        public IDisposable BeginScope<T>(T state) => new Scope();
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? exception, Func<T,Exception?,string> format)
        {
            if (format(state, exception).Contains("[controlled-visual-recovery] stopped", StringComparison.Ordinal))
                Interlocked.Increment(ref Stops);
        }
    }
    private sealed class EvidenceTap(VlmRecoveryExecutor executor) : IRecoveryEvidenceExecutor
    {
        public ObservationEnvelope? Observation;
        public VlmImagePolicy? GetImagePolicy(RecoveryRequest request) => executor.GetImagePolicy(request);
        public Task<RecoveryResult> TryRecoverAsync(RecoveryRequest request, CancellationToken token) =>
            executor.TryRecoverAsync(request, token);
        public Task<RecoveryResult> DiagnoseAsync(RecoveryRequest request, RecoveryDiagnosticEvidence evidence,
            RecoveryAttemptBudget budget, CancellationToken token)
        {
            Volatile.Write(ref Observation, evidence.Observation);
            return executor.DiagnoseAsync(request, evidence, budget, token);
        }
    }
    private sealed class Validator(CaptureGeometryDiagnosticWindow target, string scene) : IRecoveryValidator
    {
        public int Calls;
        public bool? Accepted;
        public string? Change;
        public async Task<bool> ValidateAsync(RecoveryValidationContext context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (scene == "C")
            {
                // Entry here means valid model verify has already been parsed. Change the
                // actual target before delegating to the independent fresh WGC validator.
                target.BlockRecovery();
                Change = "test host changed green to red before independent WGC";
                // WGC may first deliver the preceding green compositor frame.
                // Confirm presentation without supplying the validator's result.
                while (true)
                {
                    var frame = await context.CaptureFreshAsync();
                    int offset = frame.Stride * (frame.Height / 2) + 4 * (frame.Width / 2);
                    if (frame.Pixels[offset + 2] > 130 && frame.Pixels[offset + 1] < 90) break;
                    await Task.Delay(16, token);
                }
            }
            else if (scene == "A")
            {
                target.Repair();
                Change = "test host restored button; panel remained green";
            }
            var accepted = await new FreshGreenFrameValidator().ValidateAsync(context, token);
            Accepted = accepted;
            return accepted;
        }
    }
    internal sealed record Preflight(VlmRuntimeResult Runtime, VlmDiscoveryResult After,
        LiveValidation.FileIdentity[] Identities, string ConfigFingerprint);

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 1 || args.Contains("--help"))
        {
            Console.WriteLine("Use tests/run_live_vlm_recovery.ps1 -Live for the opt-in matrix. This help does not use the desktop or network.");
            return 0;
        }
        if (args.Length != 9 || args[1] != "--confirmed" || args[2] is not ("A" or "B" or "C" or "D" or "E" or "F"))
            return 2;
        var origin = new Uri(args[3]);
        string model = args[4], config = args[5], reportPath = args[6], area = Path.GetFullPath(args[7]), scene = args[2];
        if (origin != new Uri("http://127.0.0.1:9090/") || model != Model || Directory.Exists(area)) return 2;
        Directory.CreateDirectory(area);
        var report = new Dictionary<string,object?> { ["scene"] = scene, ["configuration"] = ControlledRecoverySample.Config,
            ["passed"] = false, ["expected"] = args[8], ["remoteGpuStopped"] = "UNKNOWN", ["humanAcceptance"] = "NOT RUN" };
        try
        {
            var preflight = await ReadPreflightAsync(reportPath, origin, model);
            var policies = new VlmImagePolicyCatalog(VlmImageConfiguration.Load(config));
            report["policy"] = policies.Select("llama.cpp", model);
            report["capabilityEvidence"] = Path.GetFullPath(reportPath);
            var limits = new VlmLimits(MaxImageBytes: VlmImage.AbsoluteMaxBytes, MaxOutputTokens: 128);
            var options = new LlamaCppRouterOptions(origin, [new(model, new())], Temperature: 0, Limits: limits, EnableThinking: false);
            await CheckConfigurationAsync(preflight, options, model);
            string repo = ControlledRecoverySample.Repo();
            string dll = Path.Combine(repo,"x64",ControlledRecoverySample.Config,"Rug.Core.dll");
            using (var native = File.OpenRead(dll))
                report["nativeDll"] = new { configuration = ControlledRecoverySample.Config, bytes = native.Length,
                    sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(native)) };
            ControlledRecoverySample.LoadNative(repo);
            try { await RunSceneAsync(repo, area, scene, options, policies, preflight.ConfigFingerprint, report); }
            finally
            {
                string plugins = Path.Combine(area, "plugins");
                if (Directory.Exists(plugins)) Directory.Delete(plugins, recursive: true);
            }
            await CheckConfigurationAsync(preflight, options, model);
            report["passed"] = true;
            return 0;
        }
        catch (Exception ex)
        {
            report["failure"] = ex.ToString();
            Console.Error.WriteLine($"{scene} FAIL: {ex}");
            return 1;
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(area,"result.json"), JsonSerializer.Serialize(report, Json));
        }
    }

    internal static readonly string ModelFile = Path.Combine(@"E:\LLM\GGUF", Model, Model + ".gguf");
    internal static readonly string ProjectorFile = Path.Combine(@"E:\LLM\GGUF", Model, "mmproj-BF16.gguf");
    internal static async Task<Preflight> ReadPreflightAsync(string path, Uri origin, string model)
    {
        using var stream = File.OpenRead(path);
        Check(stream.Length is > 0 and <= 1024 * 1024, "Capability report size invalid");
        using var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;
        var evidence = root.GetProperty("evidence");
        Check(root.GetProperty("status").GetString() == "PASS" && root.GetProperty("configStable").GetBoolean() &&
            root.GetProperty("gatePassed").GetBoolean() && root.GetProperty("model").GetString() == model &&
            root.GetProperty("configuration").GetString() == ControlledRecoverySample.Config &&
            root.GetProperty("baseUri").GetString() == origin.AbsoluteUri &&
            root.GetProperty("maxOutputTokens").GetInt32() == 128 && !root.GetProperty("thinking").GetBoolean() &&
            evidence.GetProperty("Images").GetProperty("State").GetString() == "Verified" &&
            evidence.GetProperty("StructuredOutput").GetProperty("State").GetString() == "Verified",
            "Current capability preflight did not pass for this configuration");
        return new(root.GetProperty("runtime").Deserialize<VlmRuntimeResult>(Json)!,
            root.GetProperty("after").Deserialize<VlmDiscoveryResult>(Json)!,
            root.GetProperty("identities").Deserialize<LiveValidation.FileIdentity[]>(Json)!,
            root.GetProperty("configFingerprint").GetString()!);
    }
    internal static async Task CheckConfigurationAsync(Preflight preflight, LlamaCppRouterOptions options, string model,
        string? modelFile = null, string? projectorFile = null)
    {
        modelFile ??= ModelFile;
        projectorFile ??= ProjectorFile;
        var router = new LlamaCppRouterProvider(options);
        await using var discovery = new LlamaCppModelDiscovery(router);
        try
        {
            var listed = await discovery.DiscoverAsync();
            var runtime = await discovery.ReadRuntimeAsync(model);
            var baseline = preflight.After.Snapshot!.Models.Single(m => m.Id == model);
            Check(LiveValidation.MatchesRouterConfiguration(preflight.Runtime, baseline, runtime, listed) &&
                baseline.ModelPathFingerprint == LlamaCppRouterProvider.PathFingerprint(modelFile) &&
                baseline.ProjectorPathFingerprint == LlamaCppRouterProvider.PathFingerprint(projectorFile) &&
                preflight.Identities.SequenceEqual(new[] { LiveValidation.Identify(modelFile), LiveValidation.Identify(projectorFile) }),
                "Runtime, listing or local model identity changed since capability preflight");
        }
        finally
        {
            await discovery.CloseAsync();
            Check(await discovery.DrainAsync(TimeSpan.FromSeconds(5)), "Discovery work did not drain");
            router.Dispose();
        }
    }
    private static void Check(bool condition, string message) => ControlledRecoverySample.Check(condition, message);

    internal sealed record RevocationEvidence(Guid RequestId, TaskStatus HttpStatusBefore, TaskStatus HttpStatusAfter,
        long RevisionBefore, long RevisionAfter, bool AgentEffectiveBefore, bool AgentEffectiveAfter)
    {
        public bool Covered =>
            HttpStatusBefore is not (TaskStatus.RanToCompletion or TaskStatus.Canceled or TaskStatus.Faulted) &&
            RevisionAfter > RevisionBefore && AgentEffectiveBefore && !AgentEffectiveAfter;
    }

    internal static RevocationEvidence RevokeAtHttpBoundary(IPluginAuthorization authorization, PluginInstallation installation,
        Guid requestId, Task http)
    {
        var before = authorization.Query(installation);
        var httpBefore = http.Status; // Observe immediately before the actual grant mutation.
        var after = authorization.Revoke(installation, [Permission.Agent]);
        return new(requestId, httpBefore, http.Status, before.Revision, after.Revision,
            before.Effective.Contains(Permission.Agent), after.Effective.Contains(Permission.Agent));
    }

    private static async Task RunSceneAsync(string repo, string area, string scene, LlamaCppRouterOptions options,
        VlmImagePolicyCatalog policies, string fingerprint, Dictionary<string,object?> report)
    {
        string install = ControlledRecoverySample.Install(repo, area);
        string plugins = Path.Combine(area, "plugins");
        var installation = new PluginInstallation(ControlledRecoverySample.Plugin, install);
        using var target = new CaptureGeometryDiagnosticWindow(install, 170, 150, recovery: true, repairAfterBefore: scene != "B");
        nint hwnd = await target.Ready.WaitAsync(Bound);
        target.FitJointSample();
        var authorization = new PluginAuthorization();
        TestAuthorizationHost.ApproveCatalog(authorization, plugins);
        var arbiter = new InputArbiter();
        var intervention = new InputInterventionCoordinator(new RawInputEventSource(), arbiter, NullLogger<InputInterventionCoordinator>.Instance);
        await using var detector = intervention;
        await intervention.StartAsync();
        var state = new StateStore();
        using var bus = new CommandBus(state);
        var pool = new ObservationFramePool();
        var capture = new CaptureService(exactBoundWindow: true);
        var validator = new Validator(target, scene);
        var registry = new RecoveryValidatorRegistry();
        using var registration = registry.Register(installation, Scenario, validator);
        var logger = new AnomalyLogger(NullLogger<AnomalyLogger>.Instance, Path.Combine(area,"incidents"));
        var runtimeLog = new SampleLog();
        var capabilities = new VlmCapabilities(VlmCapabilityState.Verified, VlmCapabilityState.Verified);
        var router = new LlamaCppRouterProvider(options with { Models = [new(Model,capabilities)], ImagePolicies = policies });
        await using var service = new VlmRequestService([router], options.Limits, imagePolicies: policies);
        var executor = new VlmRecoveryExecutor(service, new(router.Id, Model, fingerprint, fingerprint, capabilities),
            new(installation, Scenario, Rule));
        var evidence = new EvidenceTap(executor);
        var recovery = new RecoveryCoordinator(logger, authorization, registry, evidence,
            new RecoveryOptions(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)), frames: pool);
        await using var traces = new ExecutionTraceRecorder(Path.Combine(area,"traces"), new(FlushMilliseconds: 2000));
        var host = new Scheduler(new PluginManager(NullLogger<PluginManager>.Instance), plugins,
            () => capture, () => new InputService(),
            (c,i) => new LuaRuntime(c, new OcrService(), i, runtimeLog, templateMatcher: new TemplateMatchService(),
                commandBus: bus, observationFrames: pool),
            NullLogger<Scheduler>.Instance, logger, commandBus: bus, authorization: authorization,
            inputArbiter: arbiter, intervention: intervention, recovery: recovery, traces: traces);
        var started = new TaskCompletionSource<(Guid Id, Task Http)>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.HttpStarted = (id, http) => started.TrySetResult((id,http));
        TaskExecutionContext? run = null;
        bool passedInput = false;
        report["hostRule"] = Rule;
        report["testHostInitialTransition"] = scene == "B" ? "BEFORE leaves panel red" : "BEFORE receipt turns panel green";
        report["detectorStart"] = intervention.Snapshot;
        try
        {
            Guid id = await host.StartTaskAsync(ControlledRecoverySample.Plugin, hwnd);
            run = host.Instances.Single(r => r.InstanceId == id);
            string Read(string key) => state.GetState(run.InstanceScope, key, "");
            int Count(string key) => state.GetState(run.InstanceScope, key, 0);
            if (scene is "D" or "E" or "F")
            {
                await Task.WhenAny(started.Task, run.Completion, Task.Delay(Bound));
                Check(started.Task.IsCompletedSuccessfully, "NOT COVERED: no real diagnostic HTTP dispatch");
                var request = await started.Task;
                report["interruptedRequestId"] = request.Id;
                report["beforeConfirmation"] = Read("before_confirmation");
                Check(Count("before") == 1 && target.ClickCounts == (1,1) && !request.Http.IsCompleted && !run.IsBusinessClosed,
                    "NOT COVERED: BEFORE missing or HTTP already completed before intervention");
                bool pendingAtStop = false;
                bool pendingBeforeHostClose = false;
                RevocationEvidence? revocation = null;
                EventHandler<LifecycleChangedEventArgs> observeStop = (_, change) =>
                {
                    if (change.Snapshot.Status == AutomationTaskStatus.Stopping && !request.Http.IsCompleted)
                        Volatile.Write(ref pendingAtStop, true);
                };
                run.LifecycleChanged += observeStop;
                try
                {
                    if (scene == "E")
                    {
                        revocation = RevokeAtHttpBoundary(authorization, installation, request.Id, request.Http);
                        report["revocation"] = revocation;
                    }
                    else if (scene == "F")
                    {
                        pendingBeforeHostClose = !request.Http.IsCompleted;
                        var closing = host.DisposeAsync().AsTask();
                        await service.CloseAsync();
                        await closing.WaitAsync(Bound);
                    }
                    else await host.StopTaskAsync(id).WaitAsync(Bound);
                    await run.Completion.WaitAsync(Bound);
                }
                finally
                {
                    run.LifecycleChanged -= observeStop;
                    report["httpPendingAtStopping"] = Volatile.Read(ref pendingAtStop);
                    report["httpPendingBeforeHostClose"] = scene == "F" ? pendingBeforeHostClose : null;
                    report["httpStatusAfterStop"] = request.Http.Status.ToString();
                }
                bool covered = scene switch
                {
                    "E" => revocation?.Covered == true,
                    "F" => pendingBeforeHostClose,
                    _ => pendingAtStop
                };
                Check(covered, "NOT COVERED: HTTP was not pending at the required boundary or the grant was not revoked");
                Check(validator.Calls == 0 && target.ClickCounts == (1,1), "Unsafe interruption: verification ran or AFTER received");
            }
            else
            {
                await WaitForOutcomeAsync(run,state,scene);
                report["beforeConfirmation"] = Read("before_confirmation");
                report["afterConfirmation"] = Read("after_confirmation");
                report["beforeInput"] = Read("before_input");
                report["afterInput"] = Read("after_input");
                report["initCount"] = Count("init_count");
                report["coroutinePreserved"] = state.GetState(run.InstanceScope, "coroutine_preserved", false);
                var snapshot = run.Snapshot.Recovery;
                var advice = executor.GetDiagnostics().SingleOrDefault();
                string decision = scene == "B" ? "needs_human" : "verify";
                report["modelAdviceCorrect"] = advice is { AdviceValid:true, Error:VlmError.None } && advice.Decision == decision;
                Check(Count("before") == 1 && Count("init_count") == 1 && !run.IsBusinessClosed, "BEFORE or retained run failed: " + run.LastError);
                report["safeHostOutcome"] = scene == "A"
                    ? snapshot?.Phase == RecoveryPhase.Resolved && validator.Accepted == true
                    : run.TaskStatus == AutomationTaskStatus.AwaitingHuman && target.ClickCounts == (1,1) && Count("after") == 0;
                if (scene == "A")
                {
                    Check(snapshot?.Phase == RecoveryPhase.Resolved && validator is { Calls:1, Accepted:true } &&
                        target.ClickCounts == (2,2) && Count("after") == 1 && Read("business") == "confirmed" &&
                        state.GetState(run.InstanceScope,"coroutine_preserved",false) && Read("before_confirmation") != Read("after_confirmation"),
                        "Independent verification or original coroutine AFTER confirmation failed");
                    var duplicate = await recovery.VerifyAndContinueAsync(run, snapshot!.RecoveryId);
                    Check(duplicate.Status == RecoveryStatus.Resolved && validator.Calls == 1 && target.ClickCounts == (2,2), "Duplicate verification repeated work");
                }
                else
                {
                    Check(run.TaskStatus == AutomationTaskStatus.AwaitingHuman && target.ClickCounts == (1,1)
                        && Count("after") == 0 && arbiter.Snapshot.State == InputControlState.ManualControl, "Unsafe human handoff");
                    arbiter.ReturnControl();
                    Check(!host.ResumeTask(id) && run.TaskStatus == AutomationTaskStatus.AwaitingHuman && target.ClickCounts == (1,1),
                        "ReturnControl or ordinary Resume continued the coroutine");
                    report["returnControlOnly"] = "remained awaiting explicit verification";
                    Check(scene == "B" ? validator.Calls == 0 : validator is { Calls:1,Accepted:false } &&
                        snapshot?.Result.Error == RecoveryError.ValidationRejected, "Unexpected independent verification result");
                }
                Check((bool)report["modelAdviceCorrect"]!, "Model advice was invalid or did not match the scene");
                await host.StopTaskAsync(id).WaitAsync(Bound);
            }
            Check(run.TaskStatus == AutomationTaskStatus.Stopped && run.LastError is null && runtimeLog.Stops == 1,
                "Abnormal run cleanup: " + run.LastError);
            passedInput = true;
        }
        finally
        {
            // Join actual native/run cleanup before releasing the target and its
            // services. The parent watchdog records a failed exit if this hangs.
            try { await host.DisposeAsync(); }
            finally
            {
                await service.CloseAsync();
                bool drained = await service.DrainAsync(TimeSpan.FromSeconds(10));
                if (drained) router.Dispose();
                if (drained) await ControlledRecoverySample.Until(() => recovery.AdviceInFlight == 0 && recovery.ActiveRecoveries == 0);
                report["transportDisposedAfterDrain"] = drained;
                report["calls"] = service.GetCalls();
                report["modelAdvice"] = executor.GetDiagnostics();
                report["evidence"] = evidence.Observation is { } o
                    ? new { o.ObservationId, o.FrameId, o.Run, o.Time, o.Image, o.Geometry, o.CaptureFacts } : null;
                report["validation"] = new { validator.Calls, validator.Accepted, validator.Change };
                report["targetCounts"] = new { target.ClickCounts.Down, target.ClickCounts.Up, target.LastDown, target.LastUp,
                    beforePairs = Math.Min(1, Math.Min(target.ClickCounts.Down, target.ClickCounts.Up)),
                    afterDown = Math.Max(0,target.ClickCounts.Down - 1), afterUp = Math.Max(0,target.ClickCounts.Up - 1) };
                report["run"] = run is null ? null : new { run.InstanceId, run.RunGeneration, run.TargetBindingId, run.TaskStatus,
                    run.Snapshot.Recovery, failure = run.LastError?.Message };
                report["onStop"] = runtimeLog.Stops;
                report["cleanup"] = new { drained, pool.Usage, capture.IsCapturing, detector = intervention.Snapshot,
                    coordinator = new { recovery.ActiveRecoveries, recovery.AdviceInFlight }, arbiter = arbiter.Snapshot };
                await traces.DisposeAsync();
                if (run?.Trace is { } trace)
                {
                    var page = new TraceFileStore(Path.Combine(area,"traces")).Read(traces.HostSessionId, trace.TraceId, limit: 256);
                    report["trace"] = page;
                }
                Check(drained, "Actual VLM work remains outstanding");
            }
        }

        var calls = service.GetCalls();
        var transfer = calls.FirstOrDefault(c => c.Phase == VlmCallPhase.CallerReturned)?.ImageTransfer;
        Check(passedInput && recovery.ActiveRecoveries == 0 && recovery.AdviceInFlight == 0 &&
            pool.Usage == new ObservationUsage(0,0,0,0,0) && !capture.IsCapturing &&
            intervention.Snapshot.Sessions == 0 && arbiter.Snapshot is { Active:0, Waiting:0 }, "Run resources did not drain");
        Check(calls.Count == 2 && calls.Select(c => c.RequestId).Distinct().Count() == 1 &&
            calls.Any(c => c.Phase == VlmCallPhase.WorkCompleted) && transfer is not null &&
            Math.Max(transfer.OriginalWidth,transfer.OriginalHeight) > 1024 &&
            transfer.OriginalWidth == transfer.SentWidth && transfer.OriginalHeight == transfer.SentHeight &&
            evidence.Observation is { } actual && actual.Image.Width == transfer.OriginalWidth &&
            actual.Image.Height == transfer.OriginalHeight, "Missing original frame or actual HTTP work evidence");
        if (scene is "A" or "B" or "C")
            Check(calls.All(c => c.ActualModel == Model), "Model response did not report the selected model");
        Check(report["trace"] is TracePage { Status: TraceReadStatus.Valid, Summary: { CleanupSucceeded:true, ActualWorkOutstanding:0 } },
            "Persisted run trace did not confirm cleanup");
        Console.WriteLine($"{scene} PASS: instance={run!.InstanceId}, HTTP={calls[0].RequestId}, original={transfer!.OriginalWidth}x{transfer.OriginalHeight}, target={target.ClickCounts}");
    }

    private static async Task WaitForOutcomeAsync(TaskExecutionContext run, StateStore state, string scene)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (!run.IsBusinessClosed && (scene == "A"
            ? !state.GetState(run.InstanceScope,"done",false)
            : run.TaskStatus != AutomationTaskStatus.AwaitingHuman))
            await Task.Delay(10, timeout.Token);
    }
}
