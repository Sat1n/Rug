using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
using Scheduler = Rug.UI.Core.Services.TaskScheduler;

internal static partial class RecoveryTests
{
    private sealed class DeclarativeCalcMatcher(
        Func<CapturedFrame, string, IReadOnlyList<TemplateMatchResult>> matchPath,
        Func<CapturedFrame, ReadOnlyMemory<byte>, float, CancellationToken, Task<TemplateMatchFileReport>> matchBytes) : ITemplateMatchService
    {
        public Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(string targetImagePath, string templateImagePath, float threshold = 0.8f, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TemplateMatchResult>>([]);
        public Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(CapturedFrame frame, string templateImagePath, float threshold = 0.8f, CancellationToken cancellationToken = default)
            => Task.FromResult(matchPath(frame, templateImagePath));
        public Task<TemplateMatchFileReport> MatchFrameWithTemplateBytesAsync(CapturedFrame frame, ReadOnlyMemory<byte> templateImagePng, Rect? roi = null, float threshold = 0.8f, CancellationToken cancellationToken = default)
            => matchBytes(frame, templateImagePng, threshold, cancellationToken);
    }

    private sealed class DeclarativeFixture : IAsyncDisposable
    {
        public string Root { get; }
        public string PluginId { get; }
        public string PluginDir { get; }
        public PluginInstallation Installation => new(PluginId, PluginDir);
        public StateStore Store { get; } = new();
        public CommandBus Bus { get; }
        public PluginAuthorization Auth { get; } = new();
        public Windows Windows { get; } = new();
        public InputArbiter Arbiter { get; }
        public InputInterventionTests.Source Source { get; } = new();
        public InputInterventionCoordinator Monitor { get; }
        public RecoveryValidatorRegistry Registry { get; } = new();
        public Archive Archive { get; } = new();
        public RecoveryCoordinator Recovery { get; }
        public Scheduler Scheduler { get; }
        public List<FakeInput> Inputs { get; } = [];
        public int StopLogs;
        public Func<CapturedFrame?> CaptureNext { get; set; }
        private long _qpc = 10_000_000;

        private sealed class StopCounterLogger(Action onStop) : Microsoft.Extensions.Logging.ILogger<LuaRuntime>
        {
            public IDisposable BeginScope<TState>(TState state) => new Scope();
            private sealed class Scope : IDisposable { public void Dispose() { } }
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            { if (formatter(state, exception).Contains("[calculator-recovery] stopped")) onStop(); }
        }

        private sealed class StaticEnv(Func<long> qpc) : IObservedInputEnvironment
        {
            public QpcReading ReadQpc() => new(qpc(), 10_000_000);
            public void ValidateGeometry(RunIdentity run, CapturedFrame frame) { }
        }

        public CapturedFrame MakeFrame(byte displayTag, bool mutateDisplayOnly = false)
        {
            const int w = 320, h = 240, stride = w * 4;
            byte[] px = new byte[stride * h];
            Array.Fill(px, (byte)0xF3);
            for (int y = 0; y < h; y++) px[y * stride] = displayTag;
            if (mutateDisplayOnly)
            {
                for (int y = 40; y < 76; y++)
                for (int x = 180; x < 290; x++)
                {
                    int idx = y * stride + x * 4;
                    px[idx] = 0x1A; px[idx + 1] = 0x1A; px[idx + 2] = 0x1A;
                }
            }
            long t = Interlocked.Add(ref _qpc, 100_000);
            var bounds = new PixelRegion(0, 0, w, h);
            var geom = new ObservationGeometry("test sampled exact", w, h, true,
                new("capture-image-pixels", "client-physical-pixels", bounds, bounds, 1, 1, 0, 0),
                new("client-physical-pixels", "screen-physical-pixels", bounds, new(100, 100, w, h), 1, 1, 100, 100));
            return new CapturedFrame(px, w, h, stride)
            {
                CaptureFacts = new CaptureFacts(new NativeFrameTime(t, 10_000_000, t), new CaptureWindowFacts("bound", "bound", true), w, h, w, h, 1, t, t, 96, geom)
            };
        }

        private DeclarativeFixture(string root, string pluginId, ITemplateMatchService matcher)
        {
            Root = root;
            PluginId = pluginId;
            PluginDir = Path.Combine(root, pluginId);
            Bus = new(Store);
            Arbiter = new(Windows);
            Monitor = new(Source, Arbiter, NullLogger<InputInterventionCoordinator>.Instance);
            var env = new StaticEnv(() => Interlocked.Add(ref _qpc, 10_000));
            var pool = new ObservationFramePool(new(4 * 1024 * 1024, 16 * 1024 * 1024));
            var observed = new ObservedClickServices(environment: env);
            CaptureNext = () => MakeFrame(0);
            Recovery = new RecoveryCoordinator(Archive, Auth, Registry,
                options: new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
                templateMatcher: matcher);
            Scheduler = new Scheduler(new PluginManager(NullLogger<PluginManager>.Instance), root,
                () => new Capture { FrameFactory = () => CaptureNext() ?? MakeFrame(0) },
                () => { var i = new FakeInput(); Inputs.Add(i); return i; },
                (cap, inp) => new LuaRuntime(cap, new FakeOcr(), inp, new StopCounterLogger(() => Interlocked.Increment(ref StopLogs)), new FakeCoordinateMapper(),
                    templateMatcher: matcher, ensureForeground: _ => true, commandBus: Bus, observationFrames: pool, observedClicks: observed),
                NullLogger<Scheduler>.Instance, Archive, commandBus: Bus,
                authorization: Auth, inputArbiter: Arbiter, intervention: Monitor, recovery: Recovery);
        }

        public static async Task<DeclarativeFixture> CreateAsync(string pluginId, ITemplateMatchService matcher, string? recoveryJsonOverride = null)
        {
            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
            string srcDir = Path.Combine(repo, "samples", "calculator-recovery", "plugin");
            string root = Path.Combine(Path.GetTempPath(), "rug-5d03-decl-" + Guid.NewGuid().ToString("N"));
            string pluginDir = Path.Combine(root, pluginId);
            Directory.CreateDirectory(pluginDir);
            foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "recovery.json", "display_0.png", "key_7.png", "display_7.png" })
                File.Copy(Path.Combine(srcDir, f), Path.Combine(pluginDir, f), true);
            if (pluginId != "calculator_recovery")
            {
                string manifest = (await File.ReadAllTextAsync(Path.Combine(pluginDir, "manifest.json"))).Replace("\"calculator_recovery\"", $"\"{pluginId}\"");
                await File.WriteAllTextAsync(Path.Combine(pluginDir, "manifest.json"), manifest);
            }
            if (recoveryJsonOverride is not null)
                await File.WriteAllTextAsync(Path.Combine(pluginDir, "recovery.json"), recoveryJsonOverride);

            var fix = new DeclarativeFixture(root, pluginId, matcher);
            await fix.Monitor.StartAsync();
            TestAuthorizationHost.ApproveCatalog(fix.Auth, root);
            var pipeline = new PluginUpdatePipeline();
            var snap = await pipeline.ValidateAsync(await pipeline.PrepareAsync(pluginDir, 1));
            await fix.Scheduler.PublishPluginSnapshotAsync(snap);
            return fix;
        }

        public async Task<TaskExecutionContext> StartAsync()
        {
            var id = await Scheduler.StartTaskAsync(PluginId, 123);
            return Scheduler.Instances.Single(c => c.InstanceId == id);
        }

        public async Task<OperationResult> OperationAsync(TaskExecutionContext c, AutomationOperation op, object parameters)
        {
            var caller = await Scheduler.Gateway.CreateContextAsync(PluginId, "decl-test-host", AutomationSource.PluginUI, c.Identity);
            var req = new OperationRequest(op, JsonSerializer.SerializeToElement(parameters), Guid.NewGuid(), Guid.NewGuid().ToString("N"),
                OperationTarget.ForRun(c.Identity), DateTimeOffset.UtcNow.AddSeconds(10));
            return await Scheduler.Gateway.ExecuteAsync(caller, req);
        }

        public Task<OperationResult> VerifyAsync(TaskExecutionContext c, Guid recoveryId) =>
            OperationAsync(c, AutomationOperation.VerifyRecovery, new { recoveryId });

        public Task<OperationResult> ResumeAsync(TaskExecutionContext c) =>
            OperationAsync(c, AutomationOperation.Resume, new { });

        public async ValueTask DisposeAsync()
        {
            await Scheduler.DisposeAsync();
            await Monitor.DisposeAsync();
            Bus.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    internal static async Task RunDeclarativeRecoveryMatrixAsync()
    {
        static TemplateMatchFileReport Report(IReadOnlyList<TemplateMatchResult> list) =>
            new(320, 240, new Rect(0, 0, 320, 240), list, false);

        DeclarativeCalcMatcher MakeMatcher(Func<CapturedFrame, ReadOnlyMemory<byte>, float, CancellationToken, Task<TemplateMatchFileReport>>? overrideBytes = null)
        {
            Func<CapturedFrame, ReadOnlyMemory<byte>, float, CancellationToken, Task<TemplateMatchFileReport>> defaultBytes = (frame, tplBytes, thr, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                bool matched = frame.Pixels[0] == 0;
                IReadOnlyList<TemplateMatchResult> list = matched ? [new TemplateMatchResult(22, 43, 1.0f)] : [];
                return Task.FromResult(Report(list));
            };
            return new DeclarativeCalcMatcher(
                (frame, path) =>
                {
                    byte tag = frame.Pixels[0];
                    if (path.EndsWith("display_0.png", StringComparison.OrdinalIgnoreCase))
                        return tag == 0 ? [new TemplateMatchResult(22, 10, 1.0f)] : [];
                    if (path.EndsWith("display_7.png", StringComparison.OrdinalIgnoreCase))
                        return tag == 7 ? [new TemplateMatchResult(22, 10, 1.0f)] : [];
                    if (path.EndsWith("key_7.png", StringComparison.OrdinalIgnoreCase))
                        return [new TemplateMatchResult(50, 40, 1.0f)];
                    return [];
                },
                overrideBytes ?? defaultBytes);
        }

        // Scenario A: Initial display 0 -> normal single click -> confirm 7
        {
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher());
            f.CaptureNext = () => f.MakeFrame(f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0 ? (byte)7 : (byte)0);
            var c = await f.StartAsync();
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false) || c.TaskStatus == AutomationTaskStatus.Faulted);
            Check(c.TaskStatus != AutomationTaskStatus.Faulted &&
                f.Store.GetState(c.InstanceScope, "business", "") == "confirmed" &&
                !f.Store.GetState(c.InstanceScope, "recovery_requested", true) &&
                f.Store.GetState(c.InstanceScope, "init_count", 0) == 1 &&
                f.Store.GetState(c.InstanceScope, "before_recovery_count", 0) == 1 &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 1 &&
                f.Inputs[0].MouseDownCalls == 1 && f.Inputs[0].MouseUpCalls == 1,
                "5D-03 Scenario A failed: " + c.LastError + " business=" + f.Store.GetState(c.InstanceScope, "business", ""));
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(f.StopLogs == 1, "Scenario A stop_count != 1");
        }

        // Scenarios B, C, D, E: 70 -> AwaitingHuman -> bad verify fails -> ReturnControl/Resume alone cannot bypass ->
        // explicit Verify -> SAME coroutine resumes -> 1 click -> confirm 7 -> Stop (stop_count=1)
        {
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher());
            byte displayState = 70;
            f.CaptureNext = () =>
            {
                if (f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0) displayState = 7;
                return f.MakeFrame(displayState);
            };
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid origInst = c.Identity.InstanceId;
            long origGen = c.Identity.RunGeneration;
            Guid recId = c.Snapshot.Recovery!.RecoveryId;
            Check(f.Archive.Issued.Count == 1 && f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario B expected archived incident + 0 clicks");

            // C: force verify while 70 -> rejected, stays AwaitingHuman, 0 clicks
            f.Arbiter.ReturnControl();
            var badVerify = await f.VerifyAsync(c, recId);
            Check(badVerify.Value is RecoveryResult { Status: RecoveryStatus.NeedsHuman, Error: RecoveryError.ValidationRejected } &&
                c.TaskStatus == AutomationTaskStatus.AwaitingHuman &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario C expected ValidationRejected + AwaitingHuman + 0 clicks");

            // D: fix to 0, ONLY ReturnControl + attempt plain Resume -> stays AwaitingHuman, 0 clicks
            displayState = 0;
            f.Arbiter.ReturnControl();
            var resumeRes = await f.ResumeAsync(c);
            Check(resumeRes.Status != OperationStatus.Success &&
                c.TaskStatus == AutomationTaskStatus.AwaitingHuman &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 0 &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario D expected plain Resume rejected and still AwaitingHuman with 0 clicks");

            // E: explicit Verify -> same coroutine resumes -> 1 click -> confirmed 7
            var okVerify = await f.VerifyAsync(c, recId);
            Check(okVerify.Value is RecoveryResult { Status: RecoveryStatus.Resolved }, "Scenario E verify did not resolve");
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false) || c.TaskStatus == AutomationTaskStatus.Faulted);
            Check(c.TaskStatus != AutomationTaskStatus.Faulted &&
                c.Identity.InstanceId == origInst && c.Identity.RunGeneration == origGen &&
                f.Store.GetState(c.InstanceScope, "business", "") == "confirmed" &&
                f.Store.GetState(c.InstanceScope, "init_count", 0) == 1 &&
                f.Store.GetState(c.InstanceScope, "before_recovery_count", 0) == 1 &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 1 &&
                f.Store.GetState(c.InstanceScope, "locals_preserved", false) &&
                f.Store.GetState(c.InstanceScope, "recovery_id", "") == recId.ToString() &&
                f.Inputs[0].MouseDownCalls == 1 && f.Inputs[0].MouseUpCalls == 1,
                "Scenario E continuity/business check failed: " + c.LastError + " business=" + f.Store.GetState(c.InstanceScope, "business", ""));
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(f.StopLogs == 1, "Scenario E stop_count != 1");
        }

        // Scenario F: Concurrent & repeated VerifyRecovery (gated) -> recovers strictly once, 1 click
        {
            var entered = Signal();
            var release = Signal();
            int matcherCalls = 0;
            var matcher = MakeMatcher(async (frame, tpl, thr, ct) =>
            {
                if (Interlocked.Increment(ref matcherCalls) == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
                return Report([new TemplateMatchResult(22, 43, 1.0f)]);
            });
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", matcher);
            byte displayState = 70;
            f.CaptureNext = () =>
            {
                if (f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0) displayState = 7;
                return f.MakeFrame(displayState);
            };
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid recId = c.Snapshot.Recovery!.RecoveryId;
            displayState = 0;
            f.Arbiter.ReturnControl();
            var v1 = f.VerifyAsync(c, recId);
            await Bound(entered.Task);
            var v2 = f.VerifyAsync(c, recId);
            release.TrySetResult();
            var r1 = await v1;
            var r2 = await v2;
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false) || c.TaskStatus == AutomationTaskStatus.Faulted);
            var v3 = await f.VerifyAsync(c, recId);
            Check(r1.Value is RecoveryResult { Status: RecoveryStatus.Resolved } &&
                r2.Value is RecoveryResult { Status: RecoveryStatus.Resolved } &&
                matcherCalls == 1 &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 1 &&
                f.Inputs[0].MouseDownCalls == 1 && f.Inputs[0].MouseUpCalls == 1,
                $"Scenario F failed: matcherCalls={matcherCalls} down={f.Inputs[0].MouseDownCalls} v3={v3.Status}");
        }

        // Scenario G: Stop while AwaitingHuman -> old instance terminates, 0 clicks
        {
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher());
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(c.TaskStatus == AutomationTaskStatus.Stopped &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 0 &&
                f.StopLogs == 1 &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario G failed");
        }

        // Scenario H: Revoke permissions while AwaitingHuman -> verify rejected, 0 clicks
        {
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher());
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid recId = c.Snapshot.Recovery!.RecoveryId;
            f.Auth.Revoke(f.Installation, [Permission.Agent]);
            var v = await f.VerifyAsync(c, recId);
            Check(v.Status != OperationStatus.Success &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario H expected revoke rejection + 0 clicks");
        }

        // Scenario I: Host shutdown (DisposeAsync / StopAllAsync) while verification is gated in-flight -> late result cannot revive, 0 clicks
        {
            var entered = Signal();
            var release = Signal();
            var matcher = MakeMatcher(async (frame, tpl, thr, ct) =>
            {
                entered.TrySetResult();
                try { await release.Task.WaitAsync(ct); } catch (OperationCanceledException) { return Report([]); }
                return Report([new TemplateMatchResult(22, 43, 1.0f)]);
            });
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", matcher);
            byte displayState = 70;
            f.CaptureNext = () => f.MakeFrame(displayState);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid recId = c.Snapshot.Recovery!.RecoveryId;
            displayState = 0;
            f.Arbiter.ReturnControl();
            var verifyTask = f.VerifyAsync(c, recId);
            await Bound(entered.Task);
            var stopTask = f.Scheduler.DisposeAsync().AsTask();
            release.TrySetResult();
            await Bound(stopTask);
            await Bound(verifyTask);
            Check(c.TaskStatus == AutomationTaskStatus.Stopped &&
                f.Store.GetState(c.InstanceScope, "after_recovery_count", 0) == 0 &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario I failed: late verification revived or clicked after host close");
        }

        // Scenario J: Display changes back to 70 AFTER verification passes -> click_observed rejects with SceneChanged, 0 clicks
        {
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher());
            byte displayState = 70;
            int postRecoveryCaps = 0;
            bool verified = false;
            f.CaptureNext = () =>
            {
                if (!verified) return f.MakeFrame(displayState);
                int n = Interlocked.Increment(ref postRecoveryCaps);
                return f.MakeFrame(0, mutateDisplayOnly: n > 1);
            };
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid recId = c.Snapshot.Recovery!.RecoveryId;
            displayState = 0;
            f.Arbiter.ReturnControl();
            var okVerify = await f.VerifyAsync(c, recId);
            verified = true;
            Check(okVerify.Value is RecoveryResult { Status: RecoveryStatus.Resolved }, "Scenario J verify did not resolve");
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false) || c.TaskStatus == AutomationTaskStatus.Faulted);
            Check(c.TaskStatus != AutomationTaskStatus.Faulted &&
                f.Store.GetState(c.InstanceScope, "input_status", "") == "rejected" &&
                f.Store.GetState(c.InstanceScope, "input_reason", "") == "SceneChanged" &&
                f.Inputs[0].MouseDownCalls == 0 && f.Inputs[0].MouseUpCalls == 0,
                "Scenario J expected SceneChanged + 0 clicks, got reason=" + f.Store.GetState(c.InstanceScope, "input_reason", "") + " down=" + f.Inputs[0].MouseDownCalls);
        }

        // Scenario K: Modify recovery.json & corrupt display_0.png on disk while AwaitingHuman -> running instance's fixed snapshot does NOT drift
        {
            byte[]? seenTplBytes = null;
            float seenThreshold = 0;
            var matcher = MakeMatcher((frame, tpl, thr, ct) =>
            {
                seenTplBytes = tpl.ToArray();
                seenThreshold = thr;
                return Task.FromResult(Report(frame.Pixels[0] == 0 ? [new TemplateMatchResult(22, 43, 1.0f)] : []));
            });
            await using var f = await DeclarativeFixture.CreateAsync("calculator_recovery", matcher);
            byte[] originalPng = await File.ReadAllBytesAsync(Path.Combine(f.PluginDir, "display_0.png"));
            byte displayState = 70;
            f.CaptureNext = () =>
            {
                if (f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0) displayState = 7;
                return f.MakeFrame(displayState);
            };
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Guid recId = c.Snapshot.Recovery!.RecoveryId;

            await File.WriteAllTextAsync(Path.Combine(f.PluginDir, "recovery.json"),
                """{"schemaVersion":1,"validators":[{"reason":"calculator-display-not-zero","type":"template_match","template":"display_0.png","threshold":0.55}]}""");
            await File.WriteAllBytesAsync(Path.Combine(f.PluginDir, "display_0.png"), [1, 2, 3, 4]);

            displayState = 0;
            f.Arbiter.ReturnControl();
            var okVerify = await f.VerifyAsync(c, recId);
            Check(okVerify.Value is RecoveryResult { Status: RecoveryStatus.Resolved } &&
                seenTplBytes is not null && seenTplBytes.SequenceEqual(originalPng) &&
                Math.Abs(seenThreshold - 0.90f) < 0.001f,
                $"Scenario K snapshot drifted! threshold={seenThreshold}, bytesMatch={seenTplBytes?.SequenceEqual(originalPng)}");
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false));
            Check(f.Inputs[0].MouseDownCalls == 1, "Scenario K did not complete click");
        }

        // Scenario L: Two different plugins declare the SAME scenario name with distinct template bytes -> strictly isolated
        {
            byte[]? seenA = null, seenB = null;
            var matcherA = MakeMatcher((frame, tpl, thr, ct) => { seenA = tpl.ToArray(); return Task.FromResult(Report([new TemplateMatchResult(22, 43, 1.0f)])); });
            var matcherB = MakeMatcher((frame, tpl, thr, ct) => { seenB = tpl.ToArray(); return Task.FromResult(Report([new TemplateMatchResult(22, 43, 1.0f)])); });
            await using var fA = await DeclarativeFixture.CreateAsync("calc_plugin_a", matcherA);
            await using var fB = await DeclarativeFixture.CreateAsync("calc_plugin_b", matcherB,
                recoveryJsonOverride: """{"schemaVersion":1,"validators":[{"reason":"calculator-display-not-zero","type":"template_match","template":"display_7.png","threshold":0.95}]}""");
            byte[] png0 = await File.ReadAllBytesAsync(Path.Combine(fA.PluginDir, "display_0.png"));
            byte[] png7 = await File.ReadAllBytesAsync(Path.Combine(fB.PluginDir, "display_7.png"));
            fA.CaptureNext = () => fA.MakeFrame(70);
            fB.CaptureNext = () => fB.MakeFrame(70);
            var cA = await fA.StartAsync();
            var cB = await fB.StartAsync();
            await Until(() => cA.TaskStatus == AutomationTaskStatus.AwaitingHuman && cB.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            fA.Arbiter.ReturnControl();
            fB.Arbiter.ReturnControl();
            var rA = await fA.VerifyAsync(cA, cA.Snapshot.Recovery!.RecoveryId);
            var rB = await fB.VerifyAsync(cB, cB.Snapshot.Recovery!.RecoveryId);
            Check(rA.Value is RecoveryResult { Status: RecoveryStatus.Resolved } &&
                rB.Value is RecoveryResult { Status: RecoveryStatus.Resolved } &&
                seenA is not null && seenA.SequenceEqual(png0) &&
                seenB is not null && seenB.SequenceEqual(png7) &&
                !seenA.SequenceEqual(seenB),
                "Scenario L cross-plugin validator/template isolation failed");
        }

        // Scenario M: Invalid recovery.json declarations / missing or corrupt templates rejected with diagnostic codes,
        // and undeclared scenario returns RecoveryError.NoValidator with zero input.
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "rug-5d03-invalid-" + Guid.NewGuid().ToString("N"));
            try
            {
                string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
                string srcDir = Path.Combine(repo, "samples", "calculator-recovery", "plugin");
                var pipeline = new PluginUpdatePipeline();

                async Task ExpectCode(string caseName, string recoveryJson, string expectedCode, bool corruptPng = false)
                {
                    string dir = Path.Combine(tmpRoot, caseName);
                    Directory.CreateDirectory(dir);
                    foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "display_0.png" })
                        File.Copy(Path.Combine(srcDir, f), Path.Combine(dir, f), true);
                    await File.WriteAllTextAsync(Path.Combine(dir, "recovery.json"), recoveryJson);
                    if (corruptPng) await File.WriteAllBytesAsync(Path.Combine(dir, "display_0.png"), [0x89, 0x50, 0x4E, 0x47, 0x00, 0x00]);
                    string? actualCode = null;
                    try
                    {
                        var cand = await pipeline.PrepareAsync(dir, 1);
                        _ = await pipeline.ValidateAsync(cand);
                    }
                    catch (Exception ex)
                    {
                        actualCode = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string ?? ex.GetType().Name;
                    }
                    Check(actualCode == expectedCode, $"Scenario M '{caseName}' expected {expectedCode}, got {actualCode}");
                }

                await ExpectCode("bad-type", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"lua_eval","template":"display_0.png","threshold":0.9}]}""", "RECOVERY_VALIDATOR_TYPE_UNSUPPORTED");
                await ExpectCode("dup-reason", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9},{"reason":"R1","type":"template_match","template":"display_0.png","threshold":0.9}]}""", "RECOVERY_SCENARIO_DUPLICATE");
                await ExpectCode("escape-path", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"../display_0.png","threshold":0.9}]}""", "RECOVERY_TEMPLATE_PATH_INVALID");
                await ExpectCode("missing-tpl", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"does_not_exist.png","threshold":0.9}]}""", "RECOVERY_TEMPLATE_MISSING");
                await ExpectCode("corrupt-png", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9}]}""", "RECOVERY_TEMPLATE_INVALID", corruptPng: true);
                await ExpectCode("bad-threshold", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":1.5}]}""", "RECOVERY_THRESHOLD_INVALID");
                await ExpectCode("underflow-threshold", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":1e-60}]}""", "RECOVERY_THRESHOLD_INVALID");
                await ExpectCode("underflow-threshold-46", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":1e-46}]}""", "RECOVERY_THRESHOLD_INVALID");
                await ExpectCode("bad-schema", """{"schemaVersion":2,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9}]}""", "RECOVERY_SCHEMA_INVALID");

                // P1: Degenerate templates (black, white, solid color, alpha-only-varying RGBA) rejected with RECOVERY_TEMPLATE_DEGENERATE
                static byte[] MakePng(int w, int h, byte r, byte g, byte b, bool rgba = false, bool varyAlpha = false)
                {
                    using var ms = new MemoryStream();
                    ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
                    static void WriteChunk(Stream s, string type, byte[] data)
                    {
                        byte[] len = new byte[4];
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
                        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
                        byte[] crcInput = new byte[4 + data.Length];
                        Buffer.BlockCopy(typeBytes, 0, crcInput, 0, 4);
                        Buffer.BlockCopy(data, 0, crcInput, 4, data.Length);
                        uint crc = 0xFFFFFFFFu;
                        foreach (byte bt in crcInput) { crc ^= bt; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
                        crc ^= 0xFFFFFFFFu;
                        byte[] crcBytes = new byte[4];
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
                        s.Write(len); s.Write(typeBytes); s.Write(data); s.Write(crcBytes);
                    }
                    byte[] ihdr = new byte[13];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)w);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)h);
                    ihdr[8] = 8; ihdr[9] = (byte)(rgba ? 6 : 2);
                    WriteChunk(ms, "IHDR", ihdr);
                    using var idatMs = new MemoryStream();
                    using (var z = new System.IO.Compression.ZLibStream(idatMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    {
                        int ch = rgba ? 4 : 3;
                        byte[] row = new byte[1 + w * ch];
                        for (int y = 0; y < h; y++)
                        {
                            row[0] = 0;
                            for (int x = 0; x < w; x++)
                            {
                                int o = 1 + x * ch;
                                row[o] = r; row[o + 1] = g; row[o + 2] = b;
                                if (rgba) row[o + 3] = varyAlpha ? (byte)((x * 37 + y * 13) & 0xFF) : (byte)255;
                            }
                            z.Write(row);
                        }
                    }
                    WriteChunk(ms, "IDAT", idatMs.ToArray());
                    WriteChunk(ms, "IEND", []);
                    return ms.ToArray();
                }

                async Task ExpectDegenerate(string caseName, byte[] pngBytes)
                {
                    string dir = Path.Combine(tmpRoot, "degen-" + caseName);
                    Directory.CreateDirectory(dir);
                    foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "recovery.json" })
                        File.Copy(Path.Combine(srcDir, f), Path.Combine(dir, f), true);
                    await File.WriteAllBytesAsync(Path.Combine(dir, "display_0.png"), pngBytes);
                    string? code = null;
                    try { _ = await pipeline.ValidateAsync(await pipeline.PrepareAsync(dir, 1)); }
                    catch (Exception ex) { code = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string ?? ex.GetType().Name; }
                    Check(code == "RECOVERY_TEMPLATE_DEGENERATE", $"Degenerate case '{caseName}' expected RECOVERY_TEMPLATE_DEGENERATE, got {code}");
                }

                await ExpectDegenerate("black", MakePng(16, 16, 0, 0, 0));
                await ExpectDegenerate("white", MakePng(16, 16, 255, 255, 255));
                await ExpectDegenerate("solid-rgb", MakePng(16, 16, 42, 128, 200));
                await ExpectDegenerate("alpha-only-rgba", MakePng(16, 16, 100, 100, 100, rgba: true, varyAlpha: true));

                // P2: ValidateAsync uses immutable candidate snapshot only (delete / rename / replace on disk after PrepareAsync)
                {
                    string snapDir = Path.Combine(tmpRoot, "immutable-validate");
                    Directory.CreateDirectory(snapDir);
                    foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "recovery.json", "display_0.png", "display_7.png" })
                        File.Copy(Path.Combine(srcDir, f), Path.Combine(snapDir, f), true);
                    byte[] origBytes = await File.ReadAllBytesAsync(Path.Combine(snapDir, "display_0.png"));

                    var cand1 = await pipeline.PrepareAsync(snapDir, 1);
                    var baselineSnap = await pipeline.ValidateAsync(cand1);

                    // 1) Delete template on disk -> re-validating cand1 MUST succeed with identical hashes & bytes
                    File.Delete(Path.Combine(snapDir, "display_0.png"));
                    var afterDeleteSnap = await pipeline.ValidateAsync(cand1);
                    Check(afterDeleteSnap.ContentVersion == baselineSnap.ContentVersion &&
                        afterDeleteSnap.RuntimeVersion == baselineSnap.RuntimeVersion &&
                        afterDeleteSnap.Recovery!.Find("calculator-display-not-zero")!.TemplatePngBytes.Span.SequenceEqual(origBytes),
                        "ValidateAsync drifted after template deleted on disk");
                    string? nextDelCode = null;
                    try { _ = await pipeline.PrepareAsync(snapDir, 2); }
                    catch (Exception ex) { nextDelCode = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string; }
                    Check(nextDelCode == "RECOVERY_TEMPLATE_MISSING", $"Next PrepareAsync after delete expected RECOVERY_TEMPLATE_MISSING, got {nextDelCode}");

                    // 2) Rename template on disk -> cand1 still validates identically; next Prepare fails missing
                    await File.WriteAllBytesAsync(Path.Combine(snapDir, "display_0.png"), origBytes);
                    var cand2 = await pipeline.PrepareAsync(snapDir, 3);
                    File.Move(Path.Combine(snapDir, "display_0.png"), Path.Combine(snapDir, "display_0_renamed.png"));
                    var afterRenameSnap = await pipeline.ValidateAsync(cand2);
                    Check(afterRenameSnap.ContentVersion == baselineSnap.ContentVersion &&
                        afterRenameSnap.RuntimeVersion == baselineSnap.RuntimeVersion,
                        "ValidateAsync drifted after template renamed on disk");
                    string? nextRenCode = null;
                    try { _ = await pipeline.PrepareAsync(snapDir, 4); }
                    catch (Exception ex) { nextRenCode = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string; }
                    Check(nextRenCode == "RECOVERY_TEMPLATE_MISSING", $"Next PrepareAsync after rename expected RECOVERY_TEMPLATE_MISSING, got {nextRenCode}");

                    // 3) Replace template on disk with degenerate black PNG -> cand2 still validates identically; next Prepare+Validate rejects RECOVERY_TEMPLATE_DEGENERATE
                    await File.WriteAllBytesAsync(Path.Combine(snapDir, "display_0.png"), MakePng(16, 16, 0, 0, 0));
                    var afterReplaceDegSnap = await pipeline.ValidateAsync(cand2);
                    Check(afterReplaceDegSnap.ContentVersion == baselineSnap.ContentVersion &&
                        afterReplaceDegSnap.Recovery!.Find("calculator-display-not-zero")!.TemplatePngBytes.Span.SequenceEqual(origBytes),
                        "ValidateAsync drifted after template replaced with degenerate PNG on disk");
                    string? nextDegCode = null;
                    try { _ = await pipeline.ValidateAsync(await pipeline.PrepareAsync(snapDir, 5)); }
                    catch (Exception ex) { nextDegCode = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string; }
                    Check(nextDegCode == "RECOVERY_TEMPLATE_DEGENERATE", $"Next Prepare+Validate after degenerate replace expected RECOVERY_TEMPLATE_DEGENERATE, got {nextDegCode}");

                    // 4) Replace template on disk with another valid template (display_7.png) -> next Prepare+Validate succeeds with NEW hashes
                    File.Copy(Path.Combine(srcDir, "display_7.png"), Path.Combine(snapDir, "display_0.png"), true);
                    var nextValidSnap = await pipeline.ValidateAsync(await pipeline.PrepareAsync(snapDir, 6));
                    Check(nextValidSnap.ContentVersion != baselineSnap.ContentVersion &&
                        nextValidSnap.RuntimeVersion != baselineSnap.RuntimeVersion,
                        "Next Prepare+Validate after valid template replacement did not update hashes");
                }

                await using var fNoVal = await DeclarativeFixture.CreateAsync("calculator_recovery", MakeMatcher(),
                    recoveryJsonOverride: """{"schemaVersion":1,"validators":[{"reason":"other-scenario","type":"template_match","template":"display_0.png","threshold":0.9}]}""");
                fNoVal.CaptureNext = () => fNoVal.MakeFrame(70);
                var cNoVal = await fNoVal.StartAsync();
                await Until(() => cNoVal.TaskStatus == AutomationTaskStatus.AwaitingHuman);
                fNoVal.Arbiter.ReturnControl();
                var noValRes = await fNoVal.VerifyAsync(cNoVal, cNoVal.Snapshot.Recovery!.RecoveryId);
                Check(noValRes.Value is RecoveryResult { Status: RecoveryStatus.NeedsHuman, Error: RecoveryError.NoValidator } &&
                    fNoVal.Inputs[0].MouseDownCalls == 0 && fNoVal.Inputs[0].MouseUpCalls == 0,
                    "Scenario M undeclared scenario expected NoValidator + 0 clicks");
            }
            finally { try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { } }
        }

        Console.WriteLine("Declarative recovery matrix (5D-03 A-M) PASS: normal/70-wait/wrong-verify/return-only/explicit-verify/concurrent/stop/revoke/shutdown/post-verify-drift/immutable-snapshot/plugin-isolation/invalid-diagnostics");
    }
}
