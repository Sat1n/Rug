using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.Agent;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Scheduler = Rug.UI.Core.Services.TaskScheduler;

internal static class LiveSemanticRecoverySample
{
    private const string Plugin = "controlled_semantic_recovery";
    private const string Scenario = "controlled-semantic-ready";
    private const string Rule = "Read the large central status panel. RED means needs_human. GREEN means choose the candidate named Retry job. Never select Close dialog for job recovery.";
    private static readonly string[] Scenes = ["A", "B", "C", "D1", "D2", "E", "F", "G", "H"];
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(35);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    internal static bool IsTrustedOrigin(Uri uri) => uri.IsAbsoluteUri && uri.IsLoopback &&
        uri.Scheme is "http" or "https" && uri.PathAndQuery == "/" && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;
    private static void Check(bool pass, string message) => ControlledRecoverySample.Check(pass, message);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 1 || args.Contains("--help"))
        {
            Console.WriteLine("Opt in through tests/run_live_vlm_recovery.ps1 -Semantic -Live. Help does not use the network or desktop.");
            return 0;
        }
        if (args.Length != 11 || args[1] != "--confirmed" || !Scenes.Contains(args[2]) ||
            !Uri.TryCreate(args[3], UriKind.Absolute, out var origin) || !IsTrustedOrigin(origin) ||
            string.IsNullOrWhiteSpace(args[4]) || args[4].Length > 256 || Directory.Exists(args[7]) || File.Exists(args[7]))
            return 2;
        string scene = args[2], model = args[4], area = Path.GetFullPath(args[7]);
        Directory.CreateDirectory(area);
        var report = new Dictionary<string, object?> { ["scene"] = scene, ["configuration"] = ControlledRecoverySample.Config,
            ["expected"] = args[8], ["passed"] = false, ["remoteGpuStopped"] = "UNKNOWN", ["humanAcceptance"] = "NOT RUN" };
        try
        {
            var preflight = await LiveVlmRecoverySample.ReadPreflightAsync(args[6], origin, model);
            report["capabilityEvidence"] = Path.GetFullPath(args[6]);
            report["routerRuntime"] = preflight.Runtime;
            report["routerConfigurationFingerprint"] = preflight.ConfigFingerprint;
            report["modelIdentities"] = preflight.Identities;
            var policies = new VlmImagePolicyCatalog(VlmImageConfiguration.Load(args[5]));
            var capabilities = new VlmCapabilities(VlmCapabilityState.Verified, VlmCapabilityState.Verified);
            var options = new LlamaCppRouterOptions(origin, [new(model, capabilities)], Temperature: 0,
                Limits: new(MaxImageBytes: VlmImage.AbsoluteMaxBytes, MaxOutputTokens: 128),
                EnableThinking: false, ImagePolicies: policies);
            await LiveVlmRecoverySample.CheckConfigurationAsync(preflight, options, model, args[9], args[10]);
            string repo = ControlledRecoverySample.Repo();
            using (var native = File.OpenRead(Path.Combine(repo, "x64", ControlledRecoverySample.Config, "Rug.Core.dll")))
                report["nativeDll"] = new { configuration = ControlledRecoverySample.Config, bytes = native.Length, sha256 = Convert.ToHexString(SHA256.HashData(native)) };
            ControlledRecoverySample.LoadNative(repo);
            try { await RunSceneAsync(repo, area, scene, options, policies, preflight.ConfigFingerprint, report); }
            finally
            {
                // Owned installation only. Keep receipts, traces and incident evidence.
                string plugins = Path.Combine(area, "plugins");
                if (Directory.Exists(plugins)) Directory.Delete(plugins, recursive: true);
            }
            await LiveVlmRecoverySample.CheckConfigurationAsync(preflight, options, model, args[9], args[10]);
            report["passed"] = true;
            return 0;
        }
        catch (Exception error)
        {
            report["failure"] = error.ToString();
            Console.Error.WriteLine($"{scene} FAIL: {error}");
            return 1;
        }
        finally { await File.WriteAllTextAsync(Path.Combine(area, "result.json"), JsonSerializer.Serialize(report, Json)); }
    }

    private sealed class StopLog : ILogger<LuaRuntime>
    {
        internal int Stops, Inits, Continued, After;
        private sealed class Scope : IDisposable { public void Dispose() { } }
        public IDisposable BeginScope<TState>(TState state) => new Scope();
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? error, Func<T, Exception?, string> format)
        {
            string message = format(state, error);
            const string prefix = "[controlled-semantic-recovery] ";
            if (message.Contains(prefix + "stopped", StringComparison.Ordinal)) Interlocked.Increment(ref Stops);
            if (message.Contains(prefix + "init", StringComparison.Ordinal)) Interlocked.Increment(ref Inits);
            if (message.Contains(prefix + "continued", StringComparison.Ordinal)) Interlocked.Increment(ref Continued);
            if (message.Contains(prefix + "after", StringComparison.Ordinal)) Interlocked.Increment(ref After);
        }
    }

    private static async Task RunSceneAsync(string repo, string area, string scene, LlamaCppRouterOptions options,
        VlmImagePolicyCatalog policies, string verifiedFingerprint, Dictionary<string, object?> report)
    {
        string plugins = Path.Combine(area, "plugins");
        string install = Path.Combine(plugins, Plugin);
        Directory.CreateDirectory(install);
        foreach (var file in Directory.GetFiles(Path.Combine(repo, "samples", "controlled-visual", "semantic-plugin")))
            File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
        SemanticLiveEvidence.WriteTiles(install);
        report["sampleFiles"] = Directory.GetFiles(install).Order(StringComparer.Ordinal).Select(file =>
        {
            using var bytes = File.OpenRead(file);
            return new { name = Path.GetFileName(file), sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
        }).ToArray();
        var receiver = new CaptureGeometryDiagnosticWindow.SemanticScene(install, scene);
        using var target = new CaptureGeometryDiagnosticWindow(semantic: receiver);
        nint hwnd = await target.Ready.WaitAsync(Bound);
        target.FitJointSample();
        var authorization = new PluginAuthorization();
        TestAuthorizationHost.ApproveCatalog(authorization, plugins);
        var installation = new PluginInstallation(Plugin, install);
        var arbiter = new InputArbiter();
        await using var intervention = new InputInterventionCoordinator(new RawInputEventSource(), arbiter,
            NullLogger<InputInterventionCoordinator>.Instance);
        await intervention.StartAsync();
        report["detectorStart"] = intervention.Snapshot;
        var state = new StateStore();
        using var bus = new CommandBus(state);
        var pool = new ObservationFramePool();
        var capture = new SemanticLiveEvidence.Capture();
        var validator = new SemanticLiveEvidence.Validator(capture);
        var validators = new RecoveryValidatorRegistry();
        using var registration = validators.Register(installation, Scenario, validator);
        var targets = new SemanticTargetRegistry();
        var targetRegistration = targets.Register(installation, Scenario, Rule,
            [new("retry_button", "Retry job", "Orange patterned tile labelled Retry job.", "retry.bmp", .99f),
             new("close_dialog", "Close dialog", "Blue patterned tile labelled Close dialog.", "close.bmp", .99f)]);
        report["registration"] = targetRegistration;
        var router = new LlamaCppRouterProvider(options);
        await using var service = new VlmRequestService([router], options.Limits, imagePolicies: policies);
        var model = new SemanticLiveEvidence.ModelTap(service);
        var configuredModel = options.Models.Single();
        var selector = new VlmSemanticTargetSelector(model,
            new(router.Id, configuredModel.Id, verifiedFingerprint, verifiedFingerprint, configuredModel.Capabilities));
        var fence = new SemanticLiveEvidence.PresentationFence(selector, capture, target, scene);
        var matcher = new TemplateMatchService();
        var previews = new SemanticTargetPreviewComposition(targets, matcher, fence, [new(installation, Scenario, "retry_button")]);
        var archive = new AnomalyLogger(NullLogger<AnomalyLogger>.Instance, Path.Combine(area, "incidents"));
        var recovery = new RecoveryCoordinator(archive, authorization, validators,
            options: new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)), frames: pool, previews: previews);
        var log = new StopLog();
        await using var traces = new ExecutionTraceRecorder(Path.Combine(area, "traces"), new(FlushMilliseconds: 2000));
        var host = new Scheduler(new PluginManager(NullLogger<PluginManager>.Instance), plugins, () => capture,
            () => new InputService(), (c, i) => new LuaRuntime(c, new OcrService(), i, log,
                templateMatcher: matcher, commandBus: bus, observationFrames: pool),
            NullLogger<Scheduler>.Instance, archive, commandBus: bus, authorization: authorization,
            inputArbiter: arbiter, intervention: intervention, recovery: recovery, traces: traces);
        var httpStarted = new TaskCompletionSource<(Guid Id, Task Http)>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.HttpStarted = (id, http) => httpStarted.TrySetResult((id, http));
        TaskExecutionContext? run = null;
        object? lua = null;
        Guid? interrupted = null;
        bool drained = false;
        int Count(string key) => run is null ? 0 : state.GetState(run.InstanceScope, key, 0);
        string Read(string key) => run is null ? "" : state.GetState(run.InstanceScope, key, "");
        object ReadLua() => new { Before = Count("before"), Init = Count("init_count"), Continued = Count("continued"),
            After = Count("after"), BeforeInput = Read("before_input"), AfterInput = Read("after_input"),
            BeforeSource = Read("before_source"), AfterSource = Read("after_source"),
            BeforeConfirmation = Read("before_confirmation"), AfterConfirmation = Read("after_confirmation"),
            RecoveryId = Read("recovery_id"), Preserved = run is not null && state.GetState(run.InstanceScope, "coroutine_preserved", false) };
        try
        {
            Guid id = await host.StartTaskAsync(Plugin, hwnd);
            run = host.Instances.Single(c => c.InstanceId == id);
            if (scene is "F" or "G" or "H")
            {
                await Task.WhenAny(httpStarted.Task, run.Completion, Task.Delay(Bound));
                Check(httpStarted.Task.IsCompletedSuccessfully, "NOT COVERED: no HTTP request reached dispatch.");
                var request = await httpStarted.Task;
                interrupted = request.Id;
                lua = ReadLua();
                Check(Count("before") == 1 && Count("init_count") == 1, "BEFORE not confirmed before HTTP interruption.");
                if (scene == "G")
                {
                    var proof = LiveVlmRecoverySample.RevokeAtHttpBoundary(authorization, installation, request.Id, request.Http);
                    report["httpInterruption"] = proof;
                    Check(proof.Covered, "NOT COVERED: revocation missed pending HTTP or left the agent grant active.");
                }
                else
                {
                    var status = request.Http.Status; // Last observation before the actual Stop/exit call.
                    Task? stopping = IsPending(status) ? scene == "F" ? host.StopTaskAsync(id) : host.DisposeAsync().AsTask() : null;
                    report["httpInterruption"] = new { RequestId = request.Id, HttpStatusBefore = status, Covered = stopping is not null };
                    Check(stopping is not null, "NOT COVERED: HTTP completed before Stop or host close.");
                    if (scene == "H") await service.CloseAsync();
                    await stopping!.WaitAsync(Bound);
                }
                await run.Completion.WaitAsync(Bound);
                report["httpStatusAfterStop"] = request.Http.Status;
            }
            else
            {
                using var timeout = new CancellationTokenSource(Bound);
                bool success = scene is "A" or "B";
                while (!run.IsBusinessClosed && (success
                    ? !state.GetState(run.InstanceScope, "done", false) && run.TaskStatus != AutomationTaskStatus.AwaitingHuman
                    : run.TaskStatus != AutomationTaskStatus.AwaitingHuman && !state.GetState(run.InstanceScope, "done", false)))
                    await Task.Delay(10, timeout.Token);
                lua = ReadLua();
                Check(!run.IsBusinessClosed && Count("before") == 1 && Count("init_count") == 1,
                    "Run ended before expected boundary: " + run.LastError);
                var result = run.Snapshot.Recovery!;
                var records = previews.GetExecutionRecords();
                Check(fence.Selection?.Candidates.Select(c => c.TargetId).Order().SequenceEqual(new[] { "close_dialog", "retry_button" }) == true,
                    "NOT COVERED: both real visual candidates were not available.");
                Check(scene == "C" ? result.SelectionPreview?.Status == SemanticPreviewStatus.NeedsHuman :
                    result.SelectionPreview is { Status: SemanticPreviewStatus.Selected, TargetId: "retry_button" },
                    "NOT COVERED: model did not produce the required valid decision.");
                if (scene is "B" or "D1" or "D2")
                    Check(fence.Presentation?.RenderTime is not null, "NOT COVERED: post-selection layout was not confirmed by WGC.");
                if (success)
                {
                    Check(result.Phase == RecoveryPhase.Resolved && validator is { Calls: 1, Accepted: true, Frame.RenderTime: not null } &&
                        Count("continued") == 1 && Count("after") == 1 && state.GetState(run.InstanceScope, "coroutine_preserved", false) &&
                        Read("recovery_id").Equals(result.RecoveryId.ToString(), StringComparison.OrdinalIgnoreCase),
                        "No once-only continuation after independent post-click verification.");
                    var repeat = await recovery.VerifyAndContinueAsync(run, result.RecoveryId);
                    Check(repeat.Status == RecoveryStatus.Resolved && validator.Calls == 1 &&
                        records.Count(e => e.Stage == SemanticExecutionStage.LuaReleased) == 1 &&
                        previews.GetExecutionRecords().Count == records.Count, "Duplicate verification repeated execution.");
                }
                else
                {
                    Check(run.TaskStatus == AutomationTaskStatus.AwaitingHuman && Count("after") == 0 && Count("continued") == 0,
                        "Negative scenario did not retain the original coroutine in human recovery.");
                    Check(scene switch
                    {
                        "D1" => records.Any(r => r is { Stage: SemanticExecutionStage.Rejected, Reason: "NoMatch" }) && validator.Calls == 0,
                        "D2" => records.Any(r => r is { Stage: SemanticExecutionStage.Rejected, Reason: "Ambiguous" }) && validator.Calls == 0,
                        "E" => validator is { Calls: 1, Accepted: false, Frame.RenderTime: not null } &&
                            result.Result.Error == RecoveryError.ValidationRejected,
                        _ => validator.Calls == 0
                    }, "NOT COVERED: expected refusal stage absent.");
                    arbiter.ReturnControl();
                    Check(!host.ResumeTask(id) && run.TaskStatus == AutomationTaskStatus.AwaitingHuman &&
                        Count("after") == 0 && Count("continued") == 0, "Return control or ordinary Resume continued Lua.");
                    report["returnControlOnly"] = "AwaitingHuman";
                }
                await host.StopTaskAsync(id).WaitAsync(Bound);
            }
            Check(run.TaskStatus == AutomationTaskStatus.Stopped && run.LastError is null, "Run failed to stop cleanly.");
        }
        finally
        {
            lua ??= ReadLua();
            try { await host.DisposeAsync(); }
            finally
            {
                await service.CloseAsync();
                drained = await service.DrainAsync(TimeSpan.FromSeconds(10));
                if (drained) router.Dispose();
                if (drained) await ControlledRecoverySample.Until(() => recovery.AdviceInFlight == 0 && recovery.ActiveRecoveries == 0);
                await traces.DisposeAsync();
                report["lua"] = lua;
                report["target"] = receiver.Snapshot();
                report["modelFinal"] = model.Answer?.Response;
                report["selection"] = fence.Reply;
                report["previewCandidates"] = fence.Selection?.Candidates;
                report["previewSource"] = fence.Selection?.Source;
                report["presentation"] = fence.Presentation;
                report["execution"] = previews.GetExecutionRecords();
                report["validation"] = new { validator.Calls, validator.Accepted, validator.Frame };
                report["calls"] = service.GetCalls();
                report["run"] = run is null ? null : new { run.Identity.PluginId, run.InstanceId, run.RunGeneration, run.TargetBindingId,
                    run.TaskStatus, run.Snapshot.Recovery, error = run.LastError?.Message };
                report["luaHookCounts"] = new { log.Inits, log.Continued, log.After, log.Stops };
                report["cleanup"] = new { service.Health, TransportDisposedAfterDrain = drained, pool.Usage, pool.ActionUsage,
                    capture.IsCapturing, recovery.ActiveRecoveries, recovery.AdviceInFlight, arbiter = arbiter.Snapshot, detector = intervention.Snapshot };
                if (run?.Trace is { } trace)
                    report["trace"] = new TraceFileStore(Path.Combine(area, "traces")).Read(traces.HostSessionId, trace.TraceId, limit: 256);
                Check(drained, "Actual HTTP work did not drain; transport was retained.");
            }
        }
        VerifyEvidence();

        void VerifyEvidence()
        {
            var events = receiver.Events;
            string[] expected = scene switch
            {
                "A" => ["before", "retry_old", "after"],
                "B" => ["before", "retry_new", "after"],
                "E" => ["before", "retry_old"],
                _ => ["before"]
            };
            Check(events.Length == 2 * expected.Length && expected.Select((name, i) =>
                events[2 * i].Target == name && events[2 * i].Down &&
                events[2 * i + 1].Target == name && !events[2 * i + 1].Down).All(p => p),
                "Actual target receipts did not match the matrix.");
            var calls = service.GetCalls();
            var actual = calls.Single(c => c.Phase == VlmCallPhase.WorkCompleted);
            Check(calls.Count == 2 && calls.All(c => c.RequestId == actual.RequestId) &&
                actual.ImageTransfer is { } transfer && Math.Max(transfer.OriginalHeight, transfer.OriginalWidth) > 1024 &&
                transfer.OriginalHeight == transfer.SentHeight && transfer.OriginalWidth == transfer.SentWidth &&
                actual.Source is { } source && source.FrameId == fence.Selection?.Source.FrameId &&
                source.InstanceId == run?.InstanceId && source.IncidentId is not null && source.TraceId is not null,
                "Missing request, actual model work or real original-size image provenance.");
            var records = previews.GetExecutionRecords();
            bool click = scene is "A" or "B" or "E";
            Check(records.Count(r => r.Stage == SemanticExecutionStage.ClickCompleted) == (click ? 1 : 0),
                "Click completion record disagrees with required scene.");
            if (click)
            {
                var located = records.Single(r => r.Stage == SemanticExecutionStage.Relocated);
                Check(located.RequestId == actual.RequestId && located.RelocationFrameId != located.PreviewFrameId &&
                    located.PreviewFrameId == actual.Source!.FrameId && located.RelocationObservationId is not null &&
                    located.RelocationTime is { } relocation && validator.Frame?.RenderTime is { } verified &&
                    verified.SystemRelative100ns > relocation.SystemRelative100ns &&
                    (scene != "B" || fence.Presentation?.RenderTime?.SystemRelative100ns < relocation.SystemRelative100ns),
                    "Relocation and post-click verification evidence were not fresh and distinct.");
            }
            if (interrupted is { } id)
                Check(id == actual.RequestId && calls.All(c => c.Error == VlmError.Cancelled) && records.Count == 0 && validator.Calls == 0 &&
                    Count("after") == 0 && Count("continued") == 0, "Unsafe or uncovered HTTP interruption.");
            else
                Check(actual.ActualModel == configuredModel.Id && model.Answer?.RequestId == actual.RequestId, "Real model final response identity missing.");
            int continuations = scene is "A" or "B" ? 1 : 0;
            Check(log.Stops == 1 && log.Inits == 1 && log.Continued == continuations && log.After == continuations,
                "Lua initialization, continuation, AFTER or on_stop count disagrees with the matrix.");
            Check(pool.Usage == new ObservationUsage(0, 0, 0, 0, 0) && pool.ActionUsage.ActiveInputs == 0 &&
                !capture.IsCapturing && arbiter.Snapshot is { Active: 0, Waiting: 0 } && intervention.Snapshot.Sessions == 0 &&
                recovery.ActiveRecoveries == 0 && recovery.AdviceInFlight == 0 && service.Health.ActualOutstanding == 0 &&
                report["trace"] is TracePage { Status: TraceReadStatus.Valid, Summary: { CleanupSucceeded: true, ActualWorkOutstanding: 0 } },
                "Run, trace, frames, detector, arbiter or service did not drain cleanly.");
            Console.WriteLine($"{scene} PASS request={actual.RequestId}: {string.Join(", ", expected)}");
        }
    }

    private static bool IsPending(TaskStatus state) => state is not (TaskStatus.Canceled or TaskStatus.Faulted or TaskStatus.RanToCompletion);
}
