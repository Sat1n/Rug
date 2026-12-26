using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
using Scheduler = Rug.UI.Core.Services.TaskScheduler;

internal static partial class RecoveryTests
{
    private sealed class CapturingWebhookLogger : ILogger<WebhookNotificationSink>
    {
        private readonly List<string> _lines = [];
        public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToArray(); } }
        public IDisposable BeginScope<TState>(TState state) => new Scope();
        private sealed class Scope : IDisposable { public void Dispose() { } }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string msg = formatter(state, exception);
            lock (_lines) _lines.Add(msg);
        }
    }

    private sealed class CalcWebhookFixture : IAsyncDisposable
    {
        public string Root { get; }
        public string PluginDir { get; }
        public PluginInstallation Installation => new("calculator_recovery", PluginDir);
        public StateStore Store { get; } = new();
        public CommandBus Bus { get; }
        public PluginAuthorization Auth { get; } = new();
        public Windows Windows { get; } = new();
        public InputArbiter Arbiter { get; }
        public InputInterventionTests.Source Source { get; } = new();
        public InputInterventionCoordinator Monitor { get; }
        public RecoveryValidatorRegistry Registry { get; } = new();
        public Archive Archive { get; } = new();
        public CapturingWebhookLogger WebhookLogger { get; } = new();
        public HostNotificationEntry Notifications { get; }
        public RecoveryCoordinator Recovery { get; }
        public Scheduler Scheduler { get; }
        public List<FakeInput> Inputs { get; } = [];
        public int StopLogs;
        public Func<CapturedFrame?> CaptureNext { get; set; }
        private long _qpc = 10_000_000;

        private sealed class StaticEnv(Func<long> qpc) : IObservedInputEnvironment
        {
            public QpcReading ReadQpc() => new(qpc(), 10_000_000);
            public void ValidateGeometry(RunIdentity run, CapturedFrame frame) { }
        }

        private sealed class StopLogger(Action onStop) : ILogger<LuaRuntime>
        {
            public IDisposable BeginScope<TState>(TState state) => new Scope();
            private sealed class Scope : IDisposable { public void Dispose() { } }
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            { if (formatter(state, exception).Contains("[calculator-recovery] stopped")) onStop(); }
        }

        public CapturedFrame MakeFrame(byte displayTag)
        {
            const int w = 320, h = 240, stride = w * 4;
            byte[] px = new byte[stride * h];
            Array.Fill(px, (byte)0xF3);
            for (int y = 0; y < h; y++) px[y * stride] = displayTag;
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

        private CalcWebhookFixture(string root, ITemplateMatchService matcher, HostNotificationHooks? hooks)
        {
            Root = root;
            PluginDir = Path.Combine(root, "calculator_recovery");
            Bus = new(Store);
            Arbiter = new(Windows);
            Monitor = new(Source, Arbiter, NullLogger<InputInterventionCoordinator>.Instance);
            Notifications = new(NullLogger<HostNotificationEntry>.Instance, WebhookLogger) { Hooks = hooks };
            var env = new StaticEnv(() => Interlocked.Add(ref _qpc, 10_000));
            var pool = new ObservationFramePool(new(4 * 1024 * 1024, 16 * 1024 * 1024));
            var observed = new ObservedClickServices(environment: env);
            CaptureNext = () => MakeFrame(0);
            Recovery = new RecoveryCoordinator(Archive, Auth, Registry,
                options: new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
                notifications: Notifications,
                templateMatcher: matcher);
            Scheduler = new Scheduler(new PluginManager(NullLogger<PluginManager>.Instance), root,
                () => new Capture { FrameFactory = () => CaptureNext() ?? MakeFrame(0) },
                () => { var i = new FakeInput(); Inputs.Add(i); return i; },
                (cap, inp) => new LuaRuntime(cap, new FakeOcr(), inp, new StopLogger(() => Interlocked.Increment(ref StopLogs)), new FakeCoordinateMapper(),
                    templateMatcher: matcher, ensureForeground: _ => true, commandBus: Bus, observationFrames: pool, observedClicks: observed),
                NullLogger<Scheduler>.Instance, Archive, commandBus: Bus,
                authorization: Auth, inputArbiter: Arbiter, intervention: Monitor, recovery: Recovery,
                notifications: Notifications);
        }

        public static async Task<CalcWebhookFixture> CreateAsync(HostNotificationHooks? hooks = null)
        {
            static TemplateMatchFileReport Report(IReadOnlyList<TemplateMatchResult> list) =>
                new(320, 240, new Rect(0, 0, 320, 240), list, false);
            var matcher = new DeclarativeCalcMatcher(
                (frame, path) =>
                {
                    byte tag = frame.Pixels[0];
                    if (path.EndsWith("display_0.png", StringComparison.OrdinalIgnoreCase)) return tag == 0 ? [new TemplateMatchResult(22, 10, 1.0f)] : [];
                    if (path.EndsWith("display_7.png", StringComparison.OrdinalIgnoreCase)) return tag == 7 ? [new TemplateMatchResult(22, 10, 1.0f)] : [];
                    if (path.EndsWith("key_7.png", StringComparison.OrdinalIgnoreCase)) return [new TemplateMatchResult(50, 40, 1.0f)];
                    return [];
                },
                (frame, tpl, thr, ct) => Task.FromResult(Report(frame.Pixels[0] == 0 ? [new TemplateMatchResult(22, 43, 1.0f)] : [])));

            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
            string srcDir = Path.Combine(repo, "samples", "calculator-recovery", "plugin");
            string root = Path.Combine(Path.GetTempPath(), "rug-5d04-wh-" + Guid.NewGuid().ToString("N"));
            string pluginDir = Path.Combine(root, "calculator_recovery");
            Directory.CreateDirectory(pluginDir);
            foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "recovery.json", "display_0.png", "key_7.png", "display_7.png" })
                File.Copy(Path.Combine(srcDir, f), Path.Combine(pluginDir, f), true);

            var fix = new CalcWebhookFixture(root, matcher, hooks);
            await fix.Monitor.StartAsync();
            TestAuthorizationHost.ApproveCatalog(fix.Auth, root);
            var pipeline = new PluginUpdatePipeline();
            var snap = await pipeline.ValidateAsync(await pipeline.PrepareAsync(pluginDir, 1));
            await fix.Scheduler.PublishPluginSnapshotAsync(snap);
            return fix;
        }

        public async Task<TaskExecutionContext> StartAsync()
        {
            var id = await Scheduler.StartTaskAsync("calculator_recovery", 123);
            return Scheduler.Instances.Single(c => c.InstanceId == id);
        }

        public async Task<OperationResult> VerifyAsync(TaskExecutionContext c, Guid recoveryId)
        {
            var caller = await Scheduler.Gateway.CreateContextAsync("calculator_recovery", "wh-test-host", AutomationSource.PluginUI, c.Identity);
            var req = new OperationRequest(AutomationOperation.VerifyRecovery, JsonSerializer.SerializeToElement(new { recoveryId }),
                Guid.NewGuid(), Guid.NewGuid().ToString("N"), OperationTarget.ForRun(c.Identity), DateTimeOffset.UtcNow.AddSeconds(10));
            return await Scheduler.Gateway.ExecuteAsync(caller, req);
        }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.DisposeAsync();
            await Notifications.DisposeAsync();
            await Monitor.DisposeAsync();
            Bus.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    private static void VerifySixFieldPayload(string body, Guid expectedIncidentId)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string[] allowed = ["version", "type", "incidentId", "reasonCode", "summary", "occurredAt"];
        string[] actual = root.EnumerateObject().Select(p => p.Name).ToArray();
        Check(actual.Length == 6 && allowed.All(k => actual.Contains(k, StringComparer.Ordinal)),
            $"Webhook payload must have exact 6 fields, got [{string.Join(",", actual)}]");
        Check(root.GetProperty("version").GetInt32() == 1, "version != 1");
        Check(root.GetProperty("type").GetString() == "anomaly.awaiting_human", "type != anomaly.awaiting_human");
        Check(root.GetProperty("incidentId").GetString() == expectedIncidentId.ToString("D"), "incidentId mismatch");
        Check(root.GetProperty("reasonCode").GetString() == NotificationReasonCodes.AwaitingHuman, "reasonCode mismatch");
        Check(root.GetProperty("summary").GetString() == NotificationSummaries.AwaitingHuman, "summary mismatch");
        Check(DateTimeOffset.TryParse(root.GetProperty("occurredAt").GetString(), out _), "occurredAt invalid");
        Check(!body.Contains("base64", StringComparison.OrdinalIgnoreCase) &&
              !body.Contains("C:\\", StringComparison.OrdinalIgnoreCase) &&
              !body.Contains("F:\\", StringComparison.OrdinalIgnoreCase) &&
              !body.Contains("main.lua", StringComparison.OrdinalIgnoreCase),
            "Webhook payload leaked forbidden content: " + body);
    }

    internal static async Task RunCalculatorWebhookMatrixAsync()
    {
        using X509Certificate2 cert = CreateTestCertificate();
        string pin = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
        HostNotificationHooks TrustedHooks() => new(endpoint =>
        {
            var handler = new SocketsHttpHandler();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, c, _, _) =>
                c is not null && string.Equals(Convert.ToHexString(c.GetCertHash(HashAlgorithmName.SHA256)), pin, StringComparison.OrdinalIgnoreCase);
            return handler;
        });

        // A: Default disabled -> real incident -> 0 requests
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (204, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && f.Notifications.HostSnapshot.DisabledPublishes == 1);
            Check(rx.RequestCount == 0 && f.Inputs[0].MouseDownCalls == 0, "5D-04 A expected 0 requests & 0 clicks");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
        }

        // B: Enabled + normal 0 -> 7 -> 0 requests
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (204, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(new Uri(rx.Endpoint() + "?secret=tok5d04"));
            f.CaptureNext = () => f.MakeFrame(f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0 ? (byte)7 : (byte)0);
            var c = await f.StartAsync();
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false));
            Check(rx.RequestCount == 0 && f.Notifications.Snapshot.Enqueued == 0 &&
                f.Inputs[0].MouseDownCalls == 1 && f.Store.GetState(c.InstanceScope, "business", "") == "confirmed",
                "5D-04 B expected 0 requests & 1 confirmed click");
        }

        // C, D, E, F, G: 70 -> 1 POST (6 fields, no URL leak) -> wrong verify no dup -> clear+ReturnControl no dup -> explicit Verify resumes same coroutine -> new instance G sends new incident POST
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (204, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            string secretUrl = rx.Endpoint() + "?token=secret-5d04-no-leak";
            f.Notifications.Enable(new Uri(secretUrl));
            Check(rx.RequestCount == 0, "Enable itself must send 0 requests");

            byte display = 70;
            f.CaptureNext = () => { if (f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0) display = 7; return f.MakeFrame(display); };
            var c1 = await f.StartAsync();
            await Until(() => c1.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1);
            Guid inc1 = f.Archive.Issued[0];
            VerifySixFieldPayload(rx.Requests[0].Body, inc1);
            Check(!f.WebhookLogger.Lines.Any(l => l.Contains("secret-5d04-no-leak", StringComparison.OrdinalIgnoreCase)),
                "Webhook URL query leaked into logs");

            // D: wrong verify while 70 -> no duplicate POST
            f.Arbiter.ReturnControl();
            var bad = await f.VerifyAsync(c1, c1.Snapshot.Recovery!.RecoveryId);
            Check(bad.Value is RecoveryResult { Status: RecoveryStatus.NeedsHuman, Error: RecoveryError.ValidationRejected } && rx.RequestCount == 1,
                "5D-04 D expected rejected & 1 total POST");

            // E: clear to 0 + ReturnControl only -> still waiting, no duplicate POST
            display = 0;
            f.Arbiter.ReturnControl();

            Check(c1.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1 && f.Inputs[0].MouseDownCalls == 0,
                "5D-04 E expected still waiting & 1 total POST");

            // F: explicit Verify -> same coroutine resumes -> 1 click -> confirm 7
            Guid rec1 = c1.Snapshot.Recovery!.RecoveryId;
            var ok = await f.VerifyAsync(c1, rec1);
            Check(ok.Value is RecoveryResult { Status: RecoveryStatus.Resolved }, "5D-04 F verify failed");
            await Until(() => f.Store.GetState(c1.InstanceScope, "done", false));
            Check(f.Store.GetState(c1.InstanceScope, "init_count", 0) == 1 &&
                f.Store.GetState(c1.InstanceScope, "before_recovery_count", 0) == 1 &&
                f.Store.GetState(c1.InstanceScope, "after_recovery_count", 0) == 1 &&
                f.Store.GetState(c1.InstanceScope, "locals_preserved", false) &&
                f.Store.GetState(c1.InstanceScope, "recovery_id", "") == rec1.ToString() &&
                f.Inputs[0].MouseDownCalls == 1 && f.Inputs[0].MouseUpCalls == 1 && rx.RequestCount == 1,
                "5D-04 F continuity failed");
            await f.Scheduler.StopTaskAsync(c1.InstanceId);

            // G: new instance -> new incident -> 2nd POST with new incidentId
            display = 70;
            f.CaptureNext = () => f.MakeFrame(display);
            var c2 = await f.StartAsync();
            await Until(() => c2.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 2);
            Guid inc2 = f.Archive.Issued[1];
            Check(inc2 != inc1, "5D-04 G expected distinct incidentId");
            VerifySixFieldPayload(rx.Requests[1].Body, inc2);
            await f.Scheduler.StopTaskAsync(c2.InstanceId);
        }

        // H: Retry OFF, 503 -> strictly 1 attempt
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (503, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint(), WebhookOptions.Default with { RetryEnabled = false });
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && f.WebhookLogger.Lines.Any(l => l.Contains("attempts=1")));
            Check(rx.RequestCount == 1, $"5D-04 H expected 1 attempt, got {rx.RequestCount}");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
        }

        // I: Retry ON, 503 -> 204 -> 1 event, 2 attempts, identical payload SHA-256, same deliveryId
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = attempt => attempt == 1 ? (503, null) : (204, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint(), WebhookOptions.Default with { RetryEnabled = true });
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && f.WebhookLogger.Lines.Any(l => l.Contains("attempts=2")));
            Check(rx.RequestCount == 2, $"5D-04 I expected 2 attempts, got {rx.RequestCount}");
            string h1 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rx.Requests[0].Body)));
            string h2 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rx.Requests[1].Body)));
            Check(h1 == h2, "5D-04 I retry payload hash drifted");
            Check(f.Notifications.HostSnapshot.Webhook is { LastOutcome: WebhookDeliveryOutcome.Success, LastHttpStatus: 204 } &&
                  f.WebhookLogger.Lines.Any(l => l.Contains("status=204") && l.Contains("attempts=2")),
                  "5D-04 I did not record Success/204/attempts=2");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
        }

        // J: Retry ON, 500 -> refused retry (1 attempt)
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (500, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint(), WebhookOptions.Default with { RetryEnabled = true });
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && f.WebhookLogger.Lines.Any(l => l.Contains("attempts=1")));
            Check(rx.RequestCount == 1, $"5D-04 J expected 1 attempt on 500, got {rx.RequestCount}");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
        }

        // K: let the real request deadline expire with the response still gated.
        {
            await using var rx = new HttpReceiver { Certificate = cert, Hold = true };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint(), new WebhookOptions(TimeSpan.FromSeconds(1), RetryEnabled: true));
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => f.WebhookLogger.Lines.Any(l => l.Contains("Webhook delivery timeout ") && l.EndsWith("attempts=1")));
            Check(c.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1 && !rx.Release.Task.IsCompleted &&
                f.Notifications.HostSnapshot.Webhook is { LastOutcome: WebhookDeliveryOutcome.TimedOut, TimedOut: 1, RequestAttempts: 1 },
                "5D-04 K expected one timed-out POST");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(f.StopLogs == 1 && f.Inputs[0].MouseDownCalls == 0, "5D-04 K stop failed");
        }

        // L: intercept only the retry timer, after the real TLS response was processed.
        {
            await using var rx1 = new HttpReceiver { Certificate = cert, StatusCode = 503 };
            await using var rx2 = new HttpReceiver { Certificate = cert, StatusCode = 204 };
            var hooks = TrustedHooks();
            await using var f = await CalcWebhookFixture.CreateAsync(hooks);
            var clock = new RetryClock();
            var options = WebhookOptions.Default with { RetryEnabled = true };
            f.Notifications.SinkFactoryForTest = () => new WebhookNotificationSink(rx1.Endpoint(), options,
                false, f.WebhookLogger, hooks.HandlerFactory!(rx1.Endpoint()), clock);
            f.Notifications.Enable(rx1.Endpoint(), options);
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            var delay = await clock.NextAsync();
            Check(c.TaskStatus == AutomationTaskStatus.AwaitingHuman && delay.Duration == TimeSpan.FromMilliseconds(500) &&
                f.WebhookLogger.Lines.Any(l => l.EndsWith("attempt=1 status=503")), "5D-04 L missing backoff");
            await f.Notifications.RevokeAsync();
            delay.Fire();
            Check(rx1.RequestCount == 1 && f.Notifications.HostSnapshot is { CanEnable: true,
                State: HostNotificationState.Revoked, Webhook: { LastOutcome: WebhookDeliveryOutcome.HostCancelled, RequestAttempts: 1 } },
                "5D-04 L revoked retry still fired");
            f.Notifications.SinkFactoryForTest = null;
            f.Notifications.Enable(rx2.Endpoint());
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(rx2.RequestCount == 0 && f.Notifications.Snapshot.Enqueued == 0, "5D-04 M incident replayed");
        }

        // N: stop directly from AwaitingHuman, then allow the independent POST to finish.
        {
            await using var rx = new HttpReceiver { Certificate = cert, Hold = true, StatusCode = 204 };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint());
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1);
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            Check(f.StopLogs == 1 && f.Inputs.Single() is { MouseDownCalls: 0, MouseUpCalls: 0, MoveCalls: 0, KeyDownCalls: 0, KeyUpCalls: 0 } &&
                !rx.Release.Task.IsCompleted && f.Notifications.HostSnapshot.Webhook is { LastOutcome: null },
                "5D-04 N stop must precede HTTP completion");
            rx.Release.TrySetResult();
            await Until(() => f.Notifications.HostSnapshot.Webhook is { LastOutcome: WebhookDeliveryOutcome.Success, LastHttpStatus: 204 });
        }

        // O: independent recovery while held.
        {
            await using var rx = new HttpReceiver { Certificate = cert, Hold = true, Respond = _ => (204, null) };
            await using var f = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            f.Notifications.Enable(rx.Endpoint(), WebhookOptions.Default with { RequestTimeout = TimeSpan.FromSeconds(5) });
            byte display = 70;
            f.CaptureNext = () => { if (f.Inputs.Count > 0 && f.Inputs[0].MouseUpCalls > 0) display = 7; return f.MakeFrame(display); };
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1);

            // O: Verify & recover while HTTP is STILL blocked!
            display = 0;
            f.Arbiter.ReturnControl();
            var ok = await f.VerifyAsync(c, c.Snapshot.Recovery!.RecoveryId);
            Check(ok.Value is RecoveryResult { Status: RecoveryStatus.Resolved }, "5D-04 O blocked HTTP delayed recovery");
            await Until(() => f.Store.GetState(c.InstanceScope, "done", false));
            Check(f.Inputs[0].MouseDownCalls == 1 && f.Store.GetState(c.InstanceScope, "locals_preserved", false) &&
                !rx.Release.Task.IsCompleted && f.Notifications.HostSnapshot.Webhook is { LastOutcome: null },
                "5D-04 O did not complete while HTTP held");
            await f.Scheduler.StopTaskAsync(c.InstanceId);
            rx.Release.TrySetResult();
            await Until(() => f.Notifications.HostSnapshot.Webhook is { LastOutcome: WebhookDeliveryOutcome.Success, LastHttpStatus: 204 });
        }

        // Q: close a fresh enabled host without releasing the HTTP gate.
        {
            await using var rx = new HttpReceiver { Certificate = cert, Hold = true };
            var hooks = TrustedHooks();
            using var handler = hooks.HandlerFactory!(rx.Endpoint())!;
            await using var f = await CalcWebhookFixture.CreateAsync(hooks with { HandlerFactory = _ => handler });
            f.Notifications.Enable(rx.Endpoint());
            f.CaptureNext = () => f.MakeFrame(70);
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && rx.RequestCount == 1);
            var budget = NotificationOptions.Default.ShutdownTimeout + TimeSpan.FromMilliseconds(500);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            await f.Scheduler.DisposeAsync().AsTask().WaitAsync(budget);
            Check(elapsed.Elapsed < budget && !rx.Release.Task.IsCompleted && rx.RequestCount == 1 &&
                f.Notifications.HostSnapshot is { State: HostNotificationState.Closed, CanEnable: false,
                    Queue.ShutdownTimedOut: 0, Webhook: { LastOutcome: WebhookDeliveryOutcome.HostCancelled, RequestAttempts: 1 } },
                "5D-04 Q cancellation or close budget failed");
            await Until(() =>
            {
                try { handler.AllowAutoRedirect = false; }
                catch (ObjectDisposedException) { return true; }
                catch (InvalidOperationException) { }
                return false;
            });
            Check(f.StopLogs == 1 && !f.Scheduler.Instances.Any() && f.Inputs[0].MouseDownCalls == 0, "5D-04 Q business cleanup");
        }

        // P and R
        {
            await using var rx = new HttpReceiver { Certificate = cert, Respond = _ => (204, null) };
            // R: Formal TLS (hooks = null) rejects self-signed cert -> receiver sees 0 HTTP requests
            await using var fFormal = await CalcWebhookFixture.CreateAsync(hooks: null);
            fFormal.Notifications.Enable(rx.Endpoint());
            fFormal.CaptureNext = () => fFormal.MakeFrame(70);
            var cFormal = await fFormal.StartAsync();
            await Until(() => cFormal.TaskStatus == AutomationTaskStatus.AwaitingHuman && fFormal.Notifications.HostSnapshot.Webhook?.LastOutcome == WebhookDeliveryOutcome.TransportFailed);
            Check(rx.RequestCount == 0, $"5D-04 R formal TLS expected 0 requests, got {rx.RequestCount}");
            // P: Revoke plugin permission while AwaitingHuman -> verify rejected, 0 clicks
            fFormal.Auth.Revoke(fFormal.Installation, [Permission.Agent]);
            var revRes = await fFormal.VerifyAsync(cFormal, cFormal.Snapshot.Recovery!.RecoveryId);
            Check(revRes.Status != OperationStatus.Success && fFormal.Inputs[0].MouseDownCalls == 0, "5D-04 P revoke failed");
            await fFormal.Scheduler.StopTaskAsync(cFormal.InstanceId);

        }

        // S: dispose the enabled host before constructing the next one.
        {
            await using var oldRx = new HttpReceiver { Certificate = cert, StatusCode = 204 };
            await using var newRx = new HttpReceiver { Certificate = cert, StatusCode = 204 };
            Guid previous;
            await using (var old = await CalcWebhookFixture.CreateAsync(TrustedHooks()))
            {
                old.Notifications.Enable(oldRx.Endpoint());
                old.CaptureNext = () => old.MakeFrame(70);
                var c = await old.StartAsync();
                await Until(() => old.Notifications.HostSnapshot.Webhook?.Succeeded == 1);
                previous = old.Archive.Issued.Single();
                VerifySixFieldPayload(oldRx.Requests.Single().Body, previous);
                await old.Scheduler.StopTaskAsync(c.InstanceId);
            }
            await using var fresh = await CalcWebhookFixture.CreateAsync(TrustedHooks());
            Check(fresh.Notifications.HostSnapshot.State == HostNotificationState.Disabled, "5D-04 S default off");
            fresh.CaptureNext = () => fresh.MakeFrame(70);
            var disabled = await fresh.StartAsync();
            await Until(() => fresh.Notifications.HostSnapshot.DisabledPublishes == 1);
            await fresh.Scheduler.StopTaskAsync(disabled.InstanceId);
            fresh.Arbiter.ReturnControl();
            fresh.Notifications.Enable(newRx.Endpoint());
            var next = await fresh.StartAsync();
            await Until(() => fresh.Notifications.HostSnapshot.Webhook?.Succeeded == 1);
            await fresh.Scheduler.StopTaskAsync(next.InstanceId);
            Guid current = fresh.Archive.Issued.Last();
            Check(current != previous && current != fresh.Archive.Issued.First() && oldRx.RequestCount == 1 &&
                fresh.Notifications.Snapshot.Enqueued == 1, "5D-04 S replay or wrong destination");
            VerifySixFieldPayload(newRx.Requests.Single().Body, current);
        }

        Console.WriteLine("Calculator webhook matrix (5D-04 A-S) PASS: default-off/normal-0/6-field-payload/dedup/retry-503-204/no-retry-500/revoke-backoff/in-flight-stop-verify-dispose/formal-TLS/restart");
    }
}
