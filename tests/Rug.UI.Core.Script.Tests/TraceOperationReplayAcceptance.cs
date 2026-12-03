using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Scheduler = Rug.UI.Core.Services.TaskScheduler;

/// <summary>
/// 5B-03 real-WinUI + real-rug.exe + live controlled-target acceptance runner.
/// Runs both a business-confirmed success scene ("stable") and a verification-rejected scene ("changed")
/// via the existing controlled visual sample, keeps each live CaptureGeometryDiagnosticWindow open
/// during WinUI read-only operation replay, cross-verifies every step against rug.exe trace inspect,
/// and asserts target input counters and trace file SHA-256 hashes remain unchanged throughout replay.
/// </summary>
internal static class TraceOperationReplayAcceptance
{
    private const string Plugin = "controlled_visual";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed class MatchBarrier : ITemplateMatchService
    {
        private readonly TemplateMatchService _real = new();
        internal readonly TaskCompletionSource Located = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(string target, string template, float threshold = .8f, CancellationToken cancellationToken = default)
            => _real.MatchAsync(target, template, threshold, cancellationToken);

        public async Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(CapturedFrame frame, string template, float threshold = .8f, CancellationToken cancellationToken = default)
        {
            var hits = await _real.MatchFrameAsync(frame, template, threshold, cancellationToken);
            if (Path.GetFileName(template) == "button.bmp")
            {
                Located.TrySetResult();
                await Release.Task;
            }
            return hits;
        }
    }

    public static async Task RunAsync(string outputDir)
    {
        string repo = FindRepoRoot();
        string config = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string root = Path.GetFullPath(outputDir);
        Directory.CreateDirectory(root);

        var assembly = typeof(InputService).Assembly;
        nint module = NativeLibrary.Load(Path.Combine(repo, "x64", config, "Rug.Core.dll"), assembly, DllImportSearchPath.UseDllDirectoryForDependencies);
        NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name is "Rug.Core" or "Rug.Core.dll" ? module : 0);

        string logPath = Path.Combine(root, "run.log");
        await File.WriteAllTextAsync(logPath, string.Empty);
        void Log(string line)
        {
            Console.WriteLine(line);
            File.AppendAllText(logPath, line + Environment.NewLine);
        }

        Log($"5B-03 ACCEPTANCE START config={config} root={root}");
        var sceneResults = new List<object>();

        try
        {
            sceneResults.Add(await RunSceneAndReplayAsync(repo, root, config, "stable", expectedReason: "RoiConsistent", ordinal: 0, Log));
            sceneResults.Add(await RunSceneAndReplayAsync(repo, root, config, "changed", expectedReason: "SceneChanged", ordinal: 1, Log));

            string summaryPath = Path.Combine(root, "acceptance-summary.json");
            await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                task = "5B-03",
                configuration = config,
                passed = true,
                scenes = sceneResults
            }, Json));
            Log($"RESULT=PASS configuration={config} summary={summaryPath}");
        }
        catch (Exception ex)
        {
            Log($"ERROR ({config}): {ex}");
            throw;
        }
    }

    private static async Task<object> RunSceneAndReplayAsync(
        string repo,
        string root,
        string config,
        string scene,
        string expectedReason,
        int ordinal,
        Action<string> log)
    {
        string sceneDir = Path.Combine(root, scene);
        if (Directory.Exists(sceneDir)) Directory.Delete(sceneDir, recursive: true);
        string traceRoot = Path.Combine(sceneDir, "traces");
        string scratch = Path.Combine(sceneDir, "work");
        string install = Path.Combine(scratch, "plugins", Plugin);
        string emptyPlugins = Path.Combine(sceneDir, "empty-plugins");
        Directory.CreateDirectory(traceRoot);
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(emptyPlugins);

        string source = Path.Combine(repo, "samples", "controlled-visual", "plugin");
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(install, Path.GetFileName(file)), overwrite: true);
        }

        int x = 145 + ordinal * 11;
        int y = 125 + ordinal * 7;

        // Keep live target window ALIVE across both execution AND read-only WinUI replay!
        using var target = new CaptureGeometryDiagnosticWindow(install, x, y, completeOnClick: true);
        nint hwnd = await target.Ready;

        Guid sessionId;
        Guid traceId;
        Guid operationId;
        string api;
        string reason;
        string business;

        var matcher = new MatchBarrier();
        var pool = new ObservationFramePool();
        var arbiter = new InputArbiter();
        var authorization = new PluginAuthorization();
        TestAuthorizationHost.ApproveCatalog(authorization, Path.Combine(scratch, "plugins"));
        var state = new StateStore();
        using var bus = new CommandBus(state);

        await using (var traces = new ExecutionTraceRecorder(traceRoot, new(FlushMilliseconds: 500)))
        {
            sessionId = traces.HostSessionId;
            await using var host = new Scheduler(
                new PluginManager(NullLogger<PluginManager>.Instance),
                Path.Combine(scratch, "plugins"),
                () => new CaptureService(exactBoundWindow: true),
                () => new InputService(),
                (c, i) => new LuaRuntime(c, new OcrService(), i, NullLogger<LuaRuntime>.Instance, templateMatcher: matcher, commandBus: bus, observationFrames: pool),
                NullLogger<Scheduler>.Instance,
                new AnomalyLogger(NullLogger<AnomalyLogger>.Instance, Path.Combine(scratch, "incidents")),
                commandBus: bus,
                authorization: authorization,
                inputArbiter: arbiter,
                traces: traces);

            try
            {
                Guid instance = await host.StartTaskAsync(Plugin, hwnd);
                var run = host.Instances.Single(r => r.InstanceId == instance);
                traceId = run.Trace!.TraceId;

                await matcher.Located.Task.WaitAsync(TimeSpan.FromSeconds(15));
                if (scene == "changed")
                {
                    target.ChangeMarker();
                }
                matcher.Release.TrySetResult();

                await Until(() => state.GetState(run.InstanceScope, "done", false) || run.IsBusinessClosed);
                if (run.IsBusinessClosed) throw new InvalidOperationException("Sample Lua fault: " + run.LastError);

                api = state.GetState(run.InstanceScope, "input_status", "");
                reason = state.GetState(run.InstanceScope, "input_reason", "");
                business = state.GetState(run.InstanceScope, "business", "");

                await host.StopTaskAsync(instance);
                await run.DrainOperationsAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally
            {
                matcher.Release.TrySetResult();
            }
        }

        // Remove temporary plugin install copy before launching WinUI so viewer is strictly isolated.
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);

        // Verify generated trace & locate ClickObserved operationId
        var store = new TraceFileStore(traceRoot);
        TracePage checkPage = store.Read(sessionId, traceId, limit: 256);
        if (checkPage.Status != TraceReadStatus.Valid)
        {
            throw new InvalidOperationException($"Scene '{scene}' trace not Valid: {checkPage.Status}");
        }
        ExecutionTraceEvent clickReturned = checkPage.Events.Single(e => e.Operation == "ClickObserved" && e.Kind == TraceEventKind.CallerReturned);
        operationId = clickReturned.OperationId ?? throw new InvalidOperationException("ClickObserved missing OperationId");

        var (downBefore, upBefore) = target.ClickCounts;
        if (scene == "stable" && (api != "completed" || reason != "RoiConsistent" || business != "confirmed" || downBefore != 1 || upBefore != 1))
        {
            throw new InvalidOperationException($"Unexpected stable result: api={api} reason={reason} business={business} clicks=({downBefore},{upBefore})");
        }
        if (scene == "changed" && (api != "rejected" || reason != "SceneChanged" || business != "not_confirmed" || downBefore != 0 || upBefore != 0))
        {
            throw new InvalidOperationException($"Unexpected changed result: api={api} reason={reason} business={business} clicks=({downBefore},{upBefore})");
        }

        log($"SCENE {scene} GENERATED session={sessionId} trace={traceId} op={operationId} api={api}/{reason} business={business} targetClicksBeforeReplay=({downBefore},{upBefore})");

        // Snapshot historical trace file hashes BEFORE WinUI replay
        Dictionary<string, string> hashesBefore = SnapshotHistoricalTraceHashes(traceRoot);

        // Launch REAL Rug.UI.exe + run TraceOperationReplayUi.ps1 + cross-check with REAL rug.exe
        string appPath = Path.Combine(repo, "Rug.UI", "bin", "x64", config, "net10.0-windows10.0.22621.0", "win-x64", "Rug.UI.exe");
        string cliPath = Path.Combine(repo, "Rug.Cli", "bin", "x64", config, "net10.0", "rug.exe");
        string uiScriptPath = Path.Combine(repo, "Rug.UI.Tests", "TraceOperationReplayUi.ps1");
        string uiReportPath = Path.Combine(sceneDir, "ui-replay-report.json");
        string cliJsonPath = Path.Combine(sceneDir, "cli-op-inspect.json");

        var appStart = new ProcessStartInfo(appPath)
        {
            WorkingDirectory = Path.GetDirectoryName(appPath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        appStart.Environment["RUG_PLUGINS_ROOT"] = emptyPlugins;
        appStart.Environment["RUG_TRACE_ROOT"] = traceRoot;
        appStart.Environment["RUG_ANOMALY_ROOT"] = Path.Combine(sceneDir, "incidents");
        appStart.Environment["RUG_CHECKPOINT_ROOT"] = Path.Combine(sceneDir, "checkpoints");

        using var app = Process.Start(appStart) ?? throw new InvalidOperationException("Failed to start Rug.UI.exe");
        Task<string> appStdOut = app.StandardOutput.ReadToEndAsync();
        Task<string> appStdErr = app.StandardError.ReadToEndAsync();

        try
        {
            // Give WinUI a brief moment to initialize before UIA probe starts polling
            await Task.Delay(500);
            if (app.HasExited) throw new InvalidOperationException($"Rug.UI.exe exited prematurely: {app.ExitCode}");

            var psStart = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            foreach (string arg in new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", uiScriptPath,
                "-AppProcessId", app.Id.ToString(),
                "-TraceRoot", traceRoot,
                "-SessionId", sessionId.ToString(),
                "-TraceId", traceId.ToString(),
                "-OperationId", operationId.ToString(),
                "-ExpectedReason", expectedReason,
                "-CliPath", cliPath,
                "-ReportPath", uiReportPath,
                "-CliJsonPath", cliJsonPath
            })
            {
                psStart.ArgumentList.Add(arg);
            }

            using var ps = Process.Start(psStart) ?? throw new InvalidOperationException("Failed to start TraceOperationReplayUi.ps1");
            Task<string> psOut = ps.StandardOutput.ReadToEndAsync();
            Task<string> psErr = ps.StandardError.ReadToEndAsync();
            await ps.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            string outText = (await psOut).Trim();
            string errText = (await psErr).Trim();
            if (!string.IsNullOrEmpty(outText)) log($"SCENE {scene} UI: {outText}");
            if (ps.ExitCode != 0)
            {
                throw new InvalidOperationException($"TraceOperationReplayUi.ps1 failed for '{scene}' (exit {ps.ExitCode}): {errText}\n{outText}");
            }

            await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (app.ExitCode != 0)
            {
                string err = await appStdErr;
                throw new InvalidOperationException($"Rug.UI.exe exited with non-zero code {app.ExitCode}: {err}");
            }
        }
        finally
        {
            if (!app.HasExited)
            {
                try { app.CloseMainWindow(); } catch { }
                if (!app.WaitForExit(3000))
                {
                    try { app.Kill(true); } catch { }
                }
            }
            _ = await appStdOut;
            _ = await appStdErr;
        }

        // CRITICAL ASSERTION 1: Target window input counts MUST NOT change during read-only replay!
        var (downAfter, upAfter) = target.ClickCounts;
        if (downAfter != downBefore || upAfter != upBefore)
        {
            throw new InvalidOperationException(
                $"Target input count changed during read-only replay for '{scene}'! before=({downBefore},{upBefore}) after=({downAfter},{upAfter})");
        }

        // CRITICAL ASSERTION 2: Every historical trace file (.events/.summary/.closed from before replay) MUST remain byte-for-byte identical!
        // (Rug.UI.exe runs in default production mode and may write its own separate HostClosing session files in the same root.)
        Dictionary<string, string> hashesAfter = SnapshotHistoricalTraceHashes(traceRoot);
        if (hashesBefore.Count == 0 || !hashesBefore.All(kv => hashesAfter.TryGetValue(kv.Key, out string? h) && h == kv.Value))
        {
            throw new InvalidOperationException($"Historical trace files changed during read-only replay for '{scene}'!");
        }

        log($"SCENE {scene} VERIFIED targetClicksAfterReplay=({downAfter},{upAfter}) unchanged=true traceFileHashesUnchanged=true uiExitCode=0");

        using JsonDocument uiDoc = JsonDocument.Parse(await File.ReadAllTextAsync(uiReportPath));
        return new
        {
            scene,
            expectedReason,
            hostSessionId = sessionId,
            traceId,
            operationId,
            inputApi = api,
            reason,
            businessConfirmation = business,
            targetClicksBeforeReplay = new { down = downBefore, up = upBefore },
            targetClicksAfterReplay = new { down = downAfter, up = upAfter },
            targetInputCountUnchanged = true,
            traceFileHashesUnchanged = true,
            uiProcessExitCode = 0,
            stepCount = uiDoc.RootElement.GetProperty("stepCount").GetInt32(),
            prevStepVerified = uiDoc.RootElement.GetProperty("prevStepVerified").GetBoolean(),
            cliParityExact = uiDoc.RootElement.GetProperty("cliParityExact").GetBoolean(),
            uiReportPath,
            cliJsonPath,
        };
    }

    private static Dictionary<string, string> SnapshotHistoricalTraceHashes(string directory)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".events", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".summary", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".closed", StringComparison.OrdinalIgnoreCase))
            {
                map[Path.GetRelativePath(directory, file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            }
        }
        return map;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Rug.slnx")))
        {
            d = d.Parent;
        }
        return d?.FullName ?? throw new DirectoryNotFoundException("Unable to locate Rug.slnx");
    }

    private static async Task Until(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Timed out waiting for controlled visual sample");
            await Task.Delay(5);
        }
    }
}
