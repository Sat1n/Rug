using Rug.Agent;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    private sealed class SemanticSceneValidator(bool hold, bool skipCapture) : IRecoveryValidator
    {
        public readonly TaskCompletionSource Entered = Signal(), Release = Signal();
        public int Calls;
        public async Task<bool> ValidateAsync(RecoveryValidationContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            if (hold) await Release.Task;
            if (skipCapture) return true;
            var frame = await context.CaptureFreshAsync();
            return frame.Pixels[0] == 200;
        }
    }

    private sealed class SemanticCommitBarrier(RecoveryValidatorRegistry inner, int blockedCommit,
        TaskCompletionSource entered, TaskCompletionSource release) : IRecoveryValidatorRegistry
    {
        private int _commits;
        public IRecoveryValidator? Find(PluginInstallation installation, string scenario) => inner.Find(installation, scenario);
        public RecoveryValidatorBinding? FindBinding(PluginInstallation installation, string scenario) => inner.FindBinding(installation, scenario);
        public bool TryCommitCurrent(PluginInstallation installation, string scenario, RecoveryValidatorBinding expected, Func<bool> commit) =>
            inner.TryCommitCurrent(installation, scenario, expected, () =>
            {
                // Commit 1 publishes the source, 2 admits movement, and 3 admits MouseDown.
                // The real registration lock is held here, after the transaction's outer checks.
                if (Interlocked.Increment(ref _commits) == blockedCommit)
                {
                    entered.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Test commit gate was not released.");
                }
                return commit();
            });
    }

    public static async Task RunSemanticActionAsync()
    {
        foreach (var scene in new[]
        {
            "success", "moved", "miss", "low", "ambiguous", "full", "changed-roi", "stale-relocation", "invalid-extent",
            "replaced", "template", "forged", "human", "invalid-json", "busy", "disabled", "other-target",
            "no-input", "no-agent", "no-capture", "no-match-permission", "no-validator",
            "validation-rejected", "no-new-evidence", "stale-evidence", "validation-timeout", "validator-replaced",
            "capture-stop", "match-revoke", "capture-window", "queued-stop", "move-takeover",
            "down-stop", "release-failure", "budget", "action-timeout", "commit-revoke", "commit-shutdown",
            "stale-at-move-commit", "stale-at-down-commit"
        })
            await SemanticActionCaseAsync(scene);
        Check(ObservationFramePool.Shared.Usage is { Frames: 0, Operations: 0, Sessions: 0, ReservedBytes: 0, ResidentBytes: 0 }
            && ObservationFramePool.Shared.ActionUsage.ActiveInputs == 0, "Leaked semantic action resources");
        Console.WriteLine("4A-06B PASS: OFFLINE semantic action and recovery matrix; model, desktop and human NOT RUN");
    }

    private static async Task SemanticActionCaseAsync(string scene)
    {
        var clock = new CheckpointTests.ClickEnvironment();
        var attemptClock = new PanelClock();
        var targets = new SemanticTargetRegistry();
        var modelEntered = Signal();
        var modelRelease = Signal();
        var boundary = Signal();
        var release = Signal();
        int staleCommit = scene switch { "stale-at-move-commit" => 2, "stale-at-down-commit" => 3, _ => 0 };
        var provider = new DiagnosticProvider();
        if (scene == "busy")
            provider.Handler = async (_, _) => { modelEntered.TrySetResult(); await modelRelease.Task; return new(Text: HumanSelection); };
        else
            provider.Handler = async (request, _) =>
            {
                modelEntered.TrySetResult();
                await modelRelease.Task;
                return new(Text: scene switch
                {
                    "human" => HumanSelection,
                    "invalid-json" => Selection(CandidateIds(request)[0]).Insert(1, "\"x\":27,"),
                    "forged" => Selection(Guid.NewGuid()),
                    "other-target" => Selection(CandidateIds(request)[1]),
                    _ => Selection(CandidateIds(request)[0])
                });
            };
        await using var service = new VlmRequestService([provider]);
        Task<VlmResult>? busyOwner = null;
        if (scene == "busy")
        {
            busyOwner = service.ExecuteAsync(new("diagnostic", "model", "occupy the real host slot"));
            await Bound(modelEntered.Task);
        }
        int matches = 0;
        var matcher = new PreviewMatcher
        {
            Handle = async (_, path, _, _) =>
            {
                int call = Interlocked.Increment(ref matches);
                if (call <= 2) return [Hit(12)];
                Check(call == 3 && Path.GetFileName(path).Equals("retry.png", StringComparison.OrdinalIgnoreCase),
                    "Relocation retried, changed targets or reran candidate selection");
                if (scene is "match-revoke" or "budget") { boundary.TrySetResult(); await release.Task; }
                return scene switch
                {
                    "miss" => [],
                    "low" => [Hit(21) with { Score = .2 }],
                    "ambiguous" => [Hit(21), Hit(40)],
                    "full" => Enumerable.Repeat(Hit(21), 64).ToArray(),
                    "invalid-extent" => [Hit(55) with { Width = 32 }],
                    _ => [Hit(scene == "moved" ? 32 : 12)]
                };
            }
        };
        static TemplateMatchResult Hit(int x) => new(x, 24, .97) { Width = 11, Height = 9 };
        SemanticTargetPreviewComposition? composition = null;
        bool input = scene != "no-input";
        string script = Script(true).Replace("function on_init() recover()", "function on_init() rug.set_state('init', (rug.get_state('init') or 0) + 1); recover()");
        if (input) script = script.Replace("rug.set_state('before',", "rug.press_key(65,1); rug.set_state('before',")
            .Replace("rug.set_state('after',", "rug.press_key(66,1); rug.set_state('after',");
        CapturedFrame? relocation = null;
        CapturedFrame? previewFrame = null;
        await using var f = await Fixture.CreateAsync(script, input: input, agent: scene != "no-agent",
            visionMatch: scene != "no-match-permission", captureAllowed: scene != "no-capture",
            options: new(TimeSpan.FromSeconds(scene == "action-timeout" ? 2 : 6), TimeSpan.FromMilliseconds(600)),
            clock: attemptClock,
            wrapRegistry: staleCommit == 0 ? null : registry => new SemanticCommitBarrier(registry, staleCommit, boundary, release),
            configureCapture: capture => capture.AsyncFactory = async (call, _) =>
            {
                if (call == 3 && scene is "capture-stop" or "capture-window") { boundary.TrySetResult(); await release.Task; }
                Interlocked.Increment(ref clock.Now);
                var frame = clock.Frame(call switch
                {
                    5 when scene == "changed-roi" => 230,
                    >= 6 when scene != "validation-rejected" => 200,
                    _ => 80
                });
                if (call == 2) previewFrame = frame;
                if (call == 3) relocation = frame;
                return scene == "stale-evidence" && call >= 6 ? relocation :
                    scene == "stale-relocation" && call == 3 ? previewFrame : frame;
            },
            createPreviews: install =>
            {
                foreach (var target in Targets) File.WriteAllText(Path.Combine(install.Directory, target.TemplateResource), "template-v1");
                targets.Register(install, PreviewScenario, PreviewRule, Targets);
                return composition = new(targets, matcher, PreviewSelector(service),
                    scene == "disabled" ? [] : [new(install, PreviewScenario, "retry_button")],
                    new(environment: clock));
            });
        var validator = new SemanticSceneValidator(scene is "validation-timeout" or "validator-replaced",
            scene == "no-new-evidence");
        IDisposable? registration = scene == "no-validator" ? null : f.Registry.Register(f.Installation, PreviewScenario, validator);
        if (scene is "commit-shutdown" or "commit-revoke")
            f.Archive.BeforeUpdate = async () => { boundary.TrySetResult(); await release.Task; };
        try
        {
            var run = await f.StartAsync();
            var device = f.Inputs[0];
            if (scene is "move-takeover" or "down-stop" or "action-timeout")
            {
                Func<Task> hold = async () => { boundary.TrySetResult(); await release.Task; };
                if (scene == "move-takeover") device.OnMove = hold; else device.OnDown = hold;
            }
            if (scene == "release-failure") device.OnUp = () => Task.FromException(new IOException("test MouseUp failure"));
            bool earlyReject = scene is "busy" or "no-agent" or "no-capture" or "no-match-permission";
            IInputLease? queueOwner = null;
            try
            {
                if (!earlyReject)
                {
                    await Bound(modelEntered.Task);
                    if (scene == "success")
                    {
                        var ordinary = await f.Operation(run, AutomationOperation.PressKey, new { virtualKey = 75, durationMs = 1 });
                        Check(ordinary is { Status: OperationStatus.Rejected, Error: OperationError.InvalidLifecycleState },
                            "Recovery opened ordinary Gateway input: " + ordinary);
                    }
                    if (scene == "replaced") targets.Register(f.Installation, PreviewScenario, "replacement", Targets);
                    if (scene == "template") File.WriteAllText(Path.Combine(f.Installation.Directory, "retry.png"), "template-v2");
                    if (scene == "budget") attemptClock.Advance(TimeSpan.FromSeconds(5));
                    if (scene == "queued-stop")
                        queueOwner = await f.Arbiter.AcquireAsync(InputOwner.ForDevTools("queue-fixture"), f.Arbiter.BindTarget(123),
                            InputDeliveryMode.Win32PostMessage, () => { });
                    modelRelease.TrySetResult();
                }
                await FinishSemanticSceneAsync();
            }
            finally { queueOwner?.Dispose(); }

            async Task FinishSemanticSceneAsync()
            {
                bool success = scene is "success" or "moved";
                bool validationBlocked = scene is "validation-rejected" or "no-new-evidence" or "stale-evidence" or "validation-timeout" or "validator-replaced";
                bool inputStarted = scene is "move-takeover" or "down-stop" or "release-failure" or "changed-roi" or "stale-at-down-commit";
                bool interruptions = scene is "capture-stop" or "match-revoke" or "capture-window" or "queued-stop" or
                    "move-takeover" or "down-stop" or "commit-shutdown" or "commit-revoke" or "release-failure";
                int expectedClicks = success || validationBlocked ||
                    scene is "down-stop" or "action-timeout" or "release-failure" or "commit-shutdown" or "commit-revoke" ? 1 : 0;
                Task? stop = null;
                if (staleCommit != 0)
                {
                    await Bound(boundary.Task);
                    Check(device.MoveCalls == (inputStarted ? 1 : 0) && device.MouseDownCalls == 0 && device.MouseUpCalls == 0,
                        "Barrier intercepted the wrong input commit");
                    Interlocked.Add(ref clock.Now, 2 * TimeSpan.TicksPerSecond);
                    release.TrySetResult();
                }
                if (scene == "budget")
                {
                    await Bound(boundary.Task);
                    attemptClock.Advance(TimeSpan.FromSeconds(2));
                    release.TrySetResult();
                }
                if (scene == "action-timeout")
                {
                    await Bound(boundary.Task);
                    await Until(() => composition!.GetExecutionRecords().Any(r => r is
                        { Stage: SemanticExecutionStage.Cancelled, OutcomeUncertain: true }));
                    Check(device.MouseUpCalls == 0 && !f.Captures[0].Disposed && f.Arbiter.Snapshot.Active == 1,
                        "Logical deadline discarded actual input resources");
                    release.TrySetResult();
                }
                if (scene == "validator-replaced")
                {
                    await Bound(validator.Entered.Task);
                    registration!.Dispose();
                    registration = f.Registry.Register(f.Installation, PreviewScenario, validator); // Same object, different registration.
                    validator.Release.TrySetResult();
                }
                if (interruptions && scene != "release-failure")
                {
                    if (scene == "queued-stop") await Until(() => f.Arbiter.Snapshot.Waiting == 1);
                    else await Bound(boundary.Task);
                    var active = run.Snapshot.Recovery!;
                    if (scene == "capture-stop")
                    {
                        var identity = new RecoveryRequest(active.RecoveryId, run.PluginId, run.InstanceId, run.RunGeneration,
                            run.TargetBindingId, f.Installation, active.Generation, 1, PreviewScenario, "");
                        Check(!run.ClaimSemanticAttempt(identity), "Duplicate action claimed the active recovery");
                    }
                    if (scene == "move-takeover")
                    {
                        var propagationEntered = Signal();
                        var propagate = Signal();
                        using var callback = f.Arbiter.AutomationToken.Register(() =>
                        {
                            propagationEntered.TrySetResult();
                            propagate.Task.Wait(TimeSpan.FromSeconds(8));
                        });
                        stop = f.Arbiter.TakeOverAsync();
                        try
                        {
                            await Bound(propagationEntered.Task);
                            release.TrySetResult();
                            await Until(() => run.LifetimeToken.IsCancellationRequested);
                            Check(run.LastError is null && composition!.GetExecutionRecords().Any(r => r is
                                { Stage: SemanticExecutionStage.Cancelled, Reason: "InputControlRevoked", OutcomeUncertain: true }),
                                "Takeover depended on linked cancellation callbacks or became a fault");
                        }
                        finally { propagate.TrySetResult(); }
                        await Bound(stop);
                    }
                    else
                    {
                        stop = scene switch
                        {
                            "capture-window" => InvalidateWindow(),
                            "match-revoke" or "commit-revoke" => RevokeMatch(),
                            "commit-shutdown" => f.Scheduler.DisposeAsync().AsTask(),
                            _ => f.Scheduler.StopTaskAsync(run.InstanceId)
                        };
                        if (scene is "capture-stop" or "match-revoke" or "down-stop" or "commit-shutdown" or "commit-revoke")
                            Check(!run.Completion.IsCompleted && !f.Captures[0].Disposed, "Released actual I/O before its barrier completed");
                        release.TrySetResult();
                        await Bound(stop);
                    }
                }
                if (success) await Until(() => f.Read(run, "after") == 1);
                else if (interruptions || earlyReject && scene != "busy") await Bound(run.Completion);
                else await Until(() => run.TaskStatus == AutomationTaskStatus.AwaitingHuman);
                if (scene == "human")
                {
                    f.Arbiter.ReturnControl();
                    Check(f.Read(run, "after") == 0 && device.MoveCalls == 0, "Return control replayed a model action");
                    await f.Verify(run);
                    Check(run.TaskStatus == AutomationTaskStatus.AwaitingHuman && device.MoveCalls == 0,
                        "Manual validation launched an automatic click");
                }
                var records = composition!.GetExecutionRecords();
                var rejection = scene switch
                {
                    "miss" => "NoMatch", "low" => "BelowThreshold", "ambiguous" => "Ambiguous", "full" => "Incomplete",
                    "changed-roi" => "SceneChanged", "stale-relocation" => "NoFreshFrameTime",
                    "invalid-extent" => "InvalidTemplateExtent", "replaced" => "RegistrationSuperseded",
                    "template" => "TemplateChanged", "no-input" => "InputNotAuthorized", "no-validator" => "NoCommitCapableValidator",
                    "stale-at-move-commit" or "stale-at-down-commit" => "Stale",
                    _ => null
                };
                if (rejection is not null)
                    Check(records.Any(r => r is { Stage: SemanticExecutionStage.Rejected } && r.Reason == rejection),
                        $"Wrong action rejection for {scene}: " + string.Join(", ", records.Select(r => r.Stage + "/" + r.Reason)));
                if (staleCommit != 0)
                    Check(records.Single(r => r.Stage == SemanticExecutionStage.Rejected).OutcomeUncertain == inputStarted,
                        "Stale commit lost input-side-effect history");
                Check(device.MouseDownCalls == expectedClicks && device.MouseUpCalls == expectedClicks &&
                    (expectedClicks == 0 || device.Button == MouseButton.Left) &&
                    device.TargetModes.All(background => background) && device.MoveCalls == (expectedClicks > 0 || inputStarted ? 1 : 0),
                    $"Wrong effects {scene} move={device.MoveCalls} down={device.MouseDownCalls} up={device.MouseUpCalls}; " +
                    string.Join(", ", records.Select(r => r.Stage + "/" + r.Reason)));
                Check(f.Read(run, "after") == (success ? 1 : 0) &&
                    records.Count(r => r.Stage == SemanticExecutionStage.LuaReleased) == (success ? 1 : 0),
                    "Wrong Lua continuation for " + scene);
                Check(validator.Calls == (success || validationBlocked || scene is "commit-shutdown" or "commit-revoke" or "human" ? 1 : 0),
                    "Unexpected validator for " + scene);
                if (success)
                {
                    var selected = records.Single(r => r.Stage == SemanticExecutionStage.Selected);
                    var relocated = records.Single(r => r.Stage == SemanticExecutionStage.Relocated);
                    Check(device.X == (scene == "moved" ? 37 : 17) && device.Y == 28 &&
                        selected.PreviewFrameId != relocated.RelocationFrameId && selected.RequestId == provider.Last!.RequestId &&
                        records.Any(r => r.Stage == SemanticExecutionStage.ClickCompleted && !r.OutcomeUncertain) &&
                        records.Any(r => r.Stage == SemanticExecutionStage.ValidationPassed) &&
                        f.Read(run, "init") == 1 && f.Read(run, "before") == 1 && device.KeyDownCalls == 2,
                        "Expected exactly one new-coordinate click and continuation with retained init/locals");
                    var preview = run.Snapshot.Recovery!.SelectionPreview!;
                    var binding = targets.Find(f.Installation, PreviewScenario)!;
                    var permit = composition.PermissionFor(binding, preview.TargetId)!;
                    var wrong = new RecoveryRequest(selected.RecoveryId, run.PluginId, run.InstanceId, run.RunGeneration,
                        run.TargetBindingId, f.Installation, selected.RecoveryGeneration, 1, PreviewScenario, "");
                    Check(composition.BindSelection(binding, wrong with { RecoveryId = Guid.NewGuid() }, preview, permit) is null &&
                        composition.BindSelection(binding, wrong with { InstanceId = Guid.NewGuid() }, preview, permit) is null,
                        "An old selection was reusable in a different run/recovery");
                }
                if (scene is "move-takeover" or "down-stop" or "release-failure" or "changed-roi")
                    Check(records.Any(r => r.OutcomeUncertain &&
                        r.Stage is SemanticExecutionStage.Rejected or SemanticExecutionStage.Cancelled or SemanticExecutionStage.Failed),
                        "Input side effects were hidden by logical failure");
                if (scene == "release-failure")
                    Check(run.LastError is InputCleanupException && f.Arbiter.Snapshot.State == InputControlState.CleanupFailed,
                        "Release failure lost quarantine");
                if (interruptions)
                    Check(run.TaskStatus == (scene is "release-failure" or "capture-window"
                        ? AutomationTaskStatus.Faulted : AutomationTaskStatus.Stopped), "Wrong stop classification for " + scene);
                if (scene is "commit-shutdown" or "commit-revoke")
                    Check(records.Any(r => r.Stage == SemanticExecutionStage.ValidationPassed),
                        "The final-commit interruption did not reach independent validation");
                if (scene == "budget")
                    Check(records.Any(r => r.Stage == SemanticExecutionStage.Cancelled) && matches == 3,
                        "Relocation reset the model attempt budget or retried");
                if (busyOwner is not null) { modelRelease.TrySetResult(); await busyOwner; }
                validator.Release.TrySetResult();
                await f.Scheduler.StopTaskAsync(run.InstanceId);
                Check(await service.DrainAsync(TimeSpan.FromSeconds(4)) && f.Captures[0].Disposed && f.Logger.Stops == 1,
                    "Cleanup or shared service drain failed for " + scene);
                if (staleCommit != 0)
                    Console.WriteLine($"Commit wait {scene}: Stale, move/down/up={device.MoveCalls}/{device.MouseDownCalls}/{device.MouseUpCalls}, " +
                        $"AFTER={f.Read(run, "after")}, OutcomeUncertain={inputStarted}");
                Console.WriteLine("4A-06B PASS " + scene);

                Task InvalidateWindow() { f.Windows.Valid = false; return run.Completion; }
                Task RevokeMatch() { f.Auth.Revoke(f.Installation, [Permission.VisionMatch]); return run.Completion; }
            }
        }
        finally
        {
            modelRelease.TrySetResult();
            release.TrySetResult();
            validator.Release.TrySetResult();
            registration?.Dispose();
        }
    }
}
