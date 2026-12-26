using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rug.UI.Core.Native;

internal static class CheckpointBreakUiAcceptance
{
    public static async Task RunAsync(string outputRoot, bool step = false)
    {
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Rug.UI", "Rug.UI.csproj")))
            repo = repo.Parent;
        if (repo is null) throw new DirectoryNotFoundException("Repository root not found.");

        string config = AppContext.BaseDirectory.Contains("\\Release\\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string root = Path.GetFullPath(outputRoot);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("Use an empty evidence directory.");
        Directory.CreateDirectory(root);

        var logLines = new List<string>();
        var checkpoints = new List<JsonElement>();
        void Log(string text)
        {
            logLines.Add(text);
            Console.WriteLine(text);
        }

        string pluginDir = Path.Combine(root, "plugins", "checkpoint_break_probe");
        Directory.CreateDirectory(pluginDir);
        foreach (string file in new[] { "manifest.json", "main.lua", "ui.json" })
            File.Copy(Path.Combine(repo.FullName, "plugins", "checkpoint_break_probe", file), Path.Combine(pluginDir, file));
        if (step)
            await File.WriteAllTextAsync(Path.Combine(pluginDir, "config.json"),
                """
                {"fields":[{"key":"checkpoint_step_demo","type":"CheckBox","default":true},
                {"key":"probe_marker","type":"TextBox","default":"5c02"}]}
                """);

        string appPath = Path.Combine(repo.FullName, "Rug.UI", "bin", "x64", config, "net10.0-windows10.0.22621.0", "win-x64", "Rug.UI.exe");
        if (!File.Exists(appPath)) throw new FileNotFoundException("Built Rug.UI.exe not found: " + appPath);

        string task = step ? "5C-02" : "5C-01";
        Log($"{task} ACCEPTANCE START config={config} root={root}");

        using var target = new RecoveryDiagnosticWindow();
        nint hwnd = await target.Ready;
        target.SetReady(true);

        var start = new ProcessStartInfo(appPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["RUG_PLUGINS_ROOT"] = Path.Combine(root, "plugins");
        start.Environment["RUG_CHECKPOINT_ROOT"] = Path.Combine(root, "records");
        start.Environment["RUG_TRACE_ROOT"] = Path.Combine(root, "traces");
        start.Environment["RUG_ANOMALY_ROOT"] = Path.Combine(root, "anomalies");
        start.Environment["LocalSettingsOptions__ApplicationDataFolder"] = Path.Combine(root, "appdata");
        start.Environment["Logging__LogLevel__Rug.UI.Core.Services.LuaRuntime"] = "Information";

        var allHostLines = new ConcurrentQueue<string>();
        var probeLines = new ConcurrentQueue<string>();
        using var app = Process.Start(start) ?? throw new InvalidOperationException("Rug.UI.exe launch failed.");

        async Task Forward(StreamReader reader, string stream)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                allHostLines.Enqueue($"[{stream}] {line}");
                if (line.Contains("[checkpoint-break-probe]", StringComparison.Ordinal) ||
                    line.Contains("faulted", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("shutdown:", StringComparison.Ordinal))
                {
                    probeLines.Enqueue(line);
                }
            }
        }

        Task outTask = Forward(app.StandardOutput, "out");
        Task errTask = Forward(app.StandardError, "err");

        string pausedSignal = Path.Combine(root, "paused.signal");
        string pausedVerifiedSignal = Path.Combine(root, "paused-verified.signal");
        string resumedSignal = Path.Combine(root, "resumed.signal");
        string afterVerifiedSignal = Path.Combine(root, "after-verified.signal");

        string uiStdout = "";
        string uiStderr = "";
        int uiExitCode = -1;
        int hostExitCode = -1;
        int beforeWhilePaused = -1;
        int afterWhilePaused = -1;
        int initWhilePaused = -1;

        try
        {
            using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                app.Refresh();
                if (app.HasExited) throw new InvalidOperationException($"Rug.UI.exe exited before readiness (code={app.ExitCode}).");
                if (app.MainWindowHandle != 0) break;
                await Task.Delay(25, readyCts.Token);
            }

            string scriptPath = Path.Combine(repo.FullName, "Rug.UI.Tests", "CheckpointBreakUi.ps1");
            var ps = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            ps.Environment["RUG_CHECKPOINT_STEP_PROBE"] = step ? "1" : "0";
            foreach (string arg in new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
                "-AppProcessId", app.Id.ToString(),
                "-TargetHwnd", hwnd.ToString(),
                "-SignalDirectory", root
            })
            {
                ps.ArgumentList.Add(arg);
            }

            using var probe = Process.Start(ps) ?? throw new InvalidOperationException("Failed to start CheckpointBreakUi.ps1.");
            Task<string> psOut = probe.StandardOutput.ReadToEndAsync();
            Task<string> psErr = probe.StandardError.ReadToEndAsync();

            try
            {
                // Wait for UIA to confirm PausedAtNode, then verify BEFORE=1, AFTER=0 while paused.
                await WaitForFileAsync(pausedSignal, probe, psOut, psErr, TimeSpan.FromSeconds(35));
                await Task.Delay(1200);
                var pausedSnapshot = probeLines.ToArray();
                beforeWhilePaused = pausedSnapshot.Count(l => l.Contains("[checkpoint-break-probe] BEFORE count=1", StringComparison.Ordinal));
                afterWhilePaused = pausedSnapshot.Count(l => l.Contains("[checkpoint-break-probe] AFTER ", StringComparison.Ordinal));
                initWhilePaused = pausedSnapshot.Count(l => l.Contains("[checkpoint-break-probe] INIT count=1", StringComparison.Ordinal));
                Log($"PAUSED_ASSERT before={beforeWhilePaused} after={afterWhilePaused} init={initWhilePaused}");
                if (beforeWhilePaused != 1 || afterWhilePaused != 0 || initWhilePaused != 1)
                    throw new InvalidOperationException($"Unexpected counts while paused: before={beforeWhilePaused}, after={afterWhilePaused}, init={initWhilePaused}\n{string.Join("\n", pausedSnapshot)}");
                if (step) RecordCheckpoint(1);
                await File.WriteAllTextAsync(pausedVerifiedSignal, "ok", Encoding.UTF8);

                if (step)
                {
                    foreach (int sequence in new[] { 2, 3 })
                    {
                        await WaitForFileAsync(Path.Combine(root, $"step-{sequence}.signal"), probe, psOut, psErr, TimeSpan.FromSeconds(20));
                        var current = probeLines.ToArray();
                        int delivered = current.Count(line => line.Contains("STEP_DELIVERED", StringComparison.Ordinal));
                        int ready = current.Count(line => line.Contains($"STEP_READY seq={sequence}", StringComparison.Ordinal));
                        if (ready != 1 || delivered != sequence - 2 ||
                            current.Count(line => line.Contains("AFTER count=1 seq=1", StringComparison.Ordinal)) != 1)
                            throw new InvalidOperationException($"Unexpected Lua progress at checkpoint #{sequence}: ready={ready}, delivered={delivered}");
                        RecordCheckpoint(sequence);
                        Log($"STEP_ASSERT seq={sequence} ready={ready} delivered={delivered} after-final=0");
                        await File.WriteAllTextAsync(Path.Combine(root, $"step-{sequence}-verified.signal"), "ok", Encoding.UTF8);
                    }
                }

                // Wait for UIA to click Resume, then wait for AFTER count=1 with preserved locals.
                await WaitForFileAsync(resumedSignal, probe, psOut, psErr, TimeSpan.FromSeconds(25));
                var afterWatch = Stopwatch.StartNew();
                while (afterWatch.Elapsed < TimeSpan.FromSeconds(10))
                {
                    if (probeLines.Any(l => l.Contains(step ? "STEP_DELIVERED seq=3 count=3 token=keep-local-5c01 config=5c02" :
                        "[checkpoint-break-probe] AFTER count=1 seq=1 token=keep-local-5c01 status=committed init=1", StringComparison.Ordinal)))
                        break;
                    await Task.Delay(50);
                }
                var resumedSnapshot = probeLines.ToArray();
                int afterResumed = resumedSnapshot.Count(l => l.Contains("[checkpoint-break-probe] AFTER count=1 seq=1 token=keep-local-5c01 status=committed init=1", StringComparison.Ordinal));
                Log($"RESUMED_ASSERT afterMatched={afterResumed}");
                if (afterResumed != 1 || step && !resumedSnapshot.Any(l => l.Contains("STEP_DELIVERED seq=3 count=3 token=keep-local-5c01 config=5c02", StringComparison.Ordinal)))
                    throw new InvalidOperationException($"Expected AFTER with preserved locals after Resume, got {afterResumed}\n{string.Join("\n", resumedSnapshot)}");
                await File.WriteAllTextAsync(afterVerifiedSignal, "ok", Encoding.UTF8);

                await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                if (!probe.HasExited)
                {
                    try { probe.Kill(true); } catch { }
                    try { await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
                uiStdout = await psOut;
                uiStderr = await psErr;
                uiExitCode = probe.HasExited ? probe.ExitCode : -1;
            }
            foreach (string line in uiStdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                Log("UI: " + line);
            if (uiExitCode != 0)
                throw new InvalidOperationException($"CheckpointBreakUi.ps1 failed (exit={uiExitCode}):\nSTDOUT:\n{uiStdout}\nSTDERR:\n{uiStderr}");
        }
        finally
        {
            if (!app.HasExited)
            {
                app.CloseMainWindow();
                try { await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException)
                {
                    app.Kill(true);
                    await app.WaitForExitAsync();
                }
            }
            hostExitCode = app.ExitCode;
            await Task.WhenAll(outTask, errTask);
            await File.WriteAllLinesAsync(Path.Combine(root, "host.log"), allHostLines, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, "ui.stdout.log"), uiStdout, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, "ui.stderr.log"), uiStderr, Encoding.UTF8);
        }

        var finalProbe = probeLines.ToArray();
        int initFinal = finalProbe.Count(l => l.Contains("[checkpoint-break-probe] INIT count=1", StringComparison.Ordinal));
        int beforeFinal = finalProbe.Count(l => l.Contains("[checkpoint-break-probe] BEFORE count=1 after=0 token=keep-local-5c01", StringComparison.Ordinal));
        int afterFinal = finalProbe.Count(l => l.Contains("[checkpoint-break-probe] AFTER count=1 seq=1 token=keep-local-5c01 status=committed init=1", StringComparison.Ordinal));
        int stopFinal = finalProbe.Count(l => l.Contains($"[checkpoint-break-probe] STOP before=1 after={(step ? 3 : 1)} init=1", StringComparison.Ordinal));
        int faultedFinal = finalProbe.Count(l => l.Contains("faulted", StringComparison.OrdinalIgnoreCase));

        var match = Regex.Match(uiStdout, @"CHECKPOINT_BREAK_UI_PASS\s+node=(?<node>\S+)\s+seq=(?<seq>\d+)\s+status='(?<status>[^']+)'");
        if (!match.Success)
            throw new InvalidOperationException("Missing CHECKPOINT_BREAK_UI_PASS summary line from UI probe.");
        string uiNode = match.Groups["node"].Value;
        long uiSeq = long.Parse(match.Groups["seq"].Value);
        string uiStatus = match.Groups["status"].Value;

        var highlightWaiting = Regex.Match(uiStdout, @"STAGE highlight_waiting\s+text='(?<text>[^']+)'\s+itemStatus='(?<item>[^']+)'");
        var highlightPaused1 = Regex.Match(uiStdout, @"STAGE highlight_paused\s+seq=1\s+text='(?<text>[^']+)'\s+itemStatus='(?<item>[^']+)'");
        var highlightResumed = Regex.Match(uiStdout, @"STAGE highlight_resumed\s+text='(?<text>[^']+)'\s+itemStatus='(?<item>[^']+)'");
        if (!highlightWaiting.Success || highlightWaiting.Groups["item"].Value != "inactive" ||
            !highlightPaused1.Success || highlightPaused1.Groups["text"].Value != "已暂停 · panel-ready · #1" || highlightPaused1.Groups["item"].Value != "highlighted" ||
            !highlightResumed.Success || highlightResumed.Groups["item"].Value != "inactive")
            throw new InvalidOperationException("Missing or invalid checkpoint highlight transitions in UI output:\n" + uiStdout);

        var highlightRecords = new List<object>
        {
            new { stage = "waiting", text = highlightWaiting.Groups["text"].Value, itemStatus = highlightWaiting.Groups["item"].Value },
            new { stage = "paused#1", text = highlightPaused1.Groups["text"].Value, itemStatus = highlightPaused1.Groups["item"].Value }
        };
        if (step)
        {
            foreach (int seq in new[] { 2, 3 })
            {
                var stepWait = Regex.Match(uiStdout, $@"STAGE highlight_stepping\s+target={seq}\s+text='(?<text>[^']+)'\s+itemStatus='(?<item>[^']+)'");
                var stepHit = Regex.Match(uiStdout, $@"STAGE highlight_paused\s+seq={seq}\s+text='(?<text>[^']+)'\s+itemStatus='(?<item>[^']+)'");
                if (!stepWait.Success || stepWait.Groups["item"].Value != "inactive" ||
                    !stepHit.Success || stepHit.Groups["text"].Value != $"已暂停 · panel-ready · #{seq}" || stepHit.Groups["item"].Value != "highlighted")
                    throw new InvalidOperationException($"Missing or invalid step #{seq} checkpoint highlight transitions in UI output:\n" + uiStdout);
                highlightRecords.Add(new { stage = $"stepping#{seq}", text = stepWait.Groups["text"].Value, itemStatus = stepWait.Groups["item"].Value });
                highlightRecords.Add(new { stage = $"paused#{seq}", text = stepHit.Groups["text"].Value, itemStatus = stepHit.Groups["item"].Value });
            }
        }
        highlightRecords.Add(new { stage = "resumed", text = highlightResumed.Groups["text"].Value, itemStatus = highlightResumed.Groups["item"].Value });

        if (initFinal != 1 || beforeFinal != 1 || afterFinal != 1 || stopFinal != 1 || faultedFinal != 0 || hostExitCode != 0)
            throw new InvalidOperationException(
                $"Final verification failed: init={initFinal}, before={beforeFinal}, after={afterFinal}, stop={stopFinal}, faulted={faultedFinal}, hostExitCode={hostExitCode}");
        if (step && new[] { 2, 3 }.Any(seq => finalProbe.Count(l =>
            l.Contains($"STEP_DELIVERED seq={seq} count={seq} token=keep-local-5c01 config=5c02", StringComparison.Ordinal)) != 1))
            throw new InvalidOperationException("A stepped continuation did not execute exactly once.");

        Log($"FINAL_VERIFIED config={config} node={uiNode} seq={uiSeq} uiStatus='{uiStatus}' paused=(before={beforeWhilePaused},after={afterWhilePaused}) final=(init={initFinal},before={beforeFinal},after={afterFinal},stop={stopFinal}) localsPreserved=true hostExitCode={hostExitCode}");
        Log($"{task} ACCEPTANCE PASS config={config}");

        await File.WriteAllLinesAsync(Path.Combine(root, "acceptance.log"), logLines, Encoding.UTF8);
        var summary = new
        {
            config,
            node = uiNode,
            submissionSequence = uiSeq,
            uiStatus,
            beforeWhilePaused,
            afterWhilePaused,
            initWhilePaused,
            initFinal,
            beforeFinal,
            afterFinal,
            stopFinal,
            localsPreserved = true,
            uiExitCode,
            hostExitCode,
            highlights = highlightRecords,
            checkpoints,
            probeLogs = finalProbe
        };
        await File.WriteAllTextAsync(Path.Combine(root, "result.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

        void RecordCheckpoint(int sequence)
        {
            string file = Directory.GetFiles(Path.Combine(root, "records"), "*.json").Single();
            using var envelope = JsonDocument.Parse(File.ReadAllText(file));
            var record = envelope.RootElement.GetProperty("record");
            if (record.GetProperty("submissionSequence").GetInt64() != sequence ||
                record.GetProperty("nodeId").GetString() != "panel-ready" ||
                checkpoints.Count > 0 && new[] { "sourceInstanceId", "sourceRunGeneration", "configHash", "configRevision" }
                    .Any(name => record.GetProperty(name).GetRawText() != checkpoints[0].GetProperty(name).GetRawText()))
                throw new InvalidOperationException($"Checkpoint #{sequence} had the wrong node, identity, or config.");
            checkpoints.Add(record.Clone());
        }
    }

    private static async Task WaitForFileAsync(string path, Process probe, Task<string> psOut, Task<string> psErr, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (File.Exists(path)) return;
            if (probe.HasExited)
            {
                string stdout = await psOut;
                string err = await psErr;
                throw new InvalidOperationException($"CheckpointBreakUi.ps1 exited early (exit={probe.ExitCode}) before creating {Path.GetFileName(path)}.\nSTDOUT:\n{stdout}\nSTDERR:\n{err}");
            }
            await Task.Delay(40);
        }
        throw new TimeoutException($"Timed out waiting for signal file {Path.GetFileName(path)}.");
    }
}
