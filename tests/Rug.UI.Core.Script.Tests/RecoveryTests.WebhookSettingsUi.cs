using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;

/// <summary>4C-02C: the production WinUI host driven through real SettingsPage controls by
/// Rug.UI.Tests/WebhookSettingsUi.ps1, against one isolated loopback HTTPS receiver owned by this
/// harness. UI Automation is evidence of the UI/host contract, never of human acceptance.</summary>
internal static partial class RecoveryTests
{
    private sealed record UiPhaseResult(string Phase, bool Passed, int? ExitCode, Dictionary<string, int> Counts,
        List<string> Failures, string? ScriptReport);

    public static async Task RunWebhookSettingsUiAsync(string[]? phases = null)
    {
        string repo = ControlledRecoverySample.Repo();
        ControlledRecoverySample.LoadNative(repo);
        string root = Path.Combine(repo, "artifacts", "webhook-settings-ui",
            ControlledRecoverySample.Config + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using X509Certificate2 certificate = CreateTestCertificate();
        // The fixture trusts exactly this certificate and nothing else.
        string pin = Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

        bool passed = true;
        var results = new List<UiPhaseResult>();
        // An empty selection is not a vacuous pass: it means every phase.
        string[] selected = phases is { Length: > 0 } ? phases : ["Trusted", "Restart", "Inherited", "Formal", "Drain"];
        foreach (string phase in selected)
        {
            if (selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
                phase is not ("Trusted" or "Restart" or "Formal" or "Inherited" or "Drain" or
                    "RetryOff" or "RetryOn" or "RetryRevoke" or "RetryLimit" or "RetryBudget"))
                throw new ArgumentException("Unknown or repeated webhook settings UI phase: " + phase);
            (int Status, string? RetryAfter) Response(int attempt) => phase switch
            {
                "RetryOn" or "Restart" when attempt > 1 => (204, null),
                "Restart" => (503, null),
                "RetryRevoke" when attempt == 1 => (503, "12"),
                "RetryBudget" => (503, "15"),
                _ when phase.StartsWith("Retry", StringComparison.Ordinal) => (503, null),
                _ => (200, null)
            };
            await using var receiver = new HttpReceiver { Certificate = certificate, Respond = Response };
            try
            {
                UiPhaseResult result = phase == "Restart"
                    ? await WebhookSettingsRestartAsync(repo, root, receiver, pin)
                    : await WebhookSettingsPhaseAsync(repo, root, phase, receiver, pin);
                results.Add(result);
                passed &= result.Passed;
                Console.WriteLine($"WEBHOOK SETTINGS UI {ControlledRecoverySample.Config} {phase}: passed={result.Passed} exit={result.ExitCode} newRequests={result.Counts["__total"]} " +
                    string.Join(", ", result.Counts.Where(pair => pair.Key != "__total").Select(pair => $"{pair.Key}={pair.Value}")) +
                    (result.Failures.Count == 0 ? "" : "; " + string.Join("; ", result.Failures)));
            }
            catch (Exception error)
            {
                passed = false;
                results.Add(new(phase, false, null, new() { ["__total"] = receiver.RequestCount }, [error.ToString()], null));
                Console.WriteLine($"WEBHOOK SETTINGS UI {ControlledRecoverySample.Config} {phase}: FAILED {error}");
            }
            await File.WriteAllTextAsync(Path.Combine(root, phase.ToLowerInvariant(), "receiver.json"), JsonSerializer.Serialize(
                receiver.Requests.Select((request, index) => new
                {
                    Attempt = index + 1, request.Method, request.Path,
                    BodySha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.Body))),
                    Response = Response(index + 1).Status,
                    RetryAfter = Response(index + 1).RetryAfter
                }), new JsonSerializerOptions { WriteIndented = true }));
        }
        await File.WriteAllTextAsync(Path.Combine(root, "phases.json"), JsonSerializer.Serialize(results,
            new JsonSerializerOptions { WriteIndented = true }));
        if (results.Count != selected.Length || results.Any(result => !result.Passed)) passed = false;
        Console.WriteLine("WEBHOOK SETTINGS UI " + (passed ? "PASS" : "FAIL") + $": {root}");
        if (!passed) throw new InvalidOperationException("Webhook settings UI acceptance failed; see " + root);
    }

    private static async Task<UiPhaseResult> WebhookSettingsRestartAsync(string repo, string root,
        HttpReceiver receiver, string pin)
    {
        // Both launches use the same receiver, endpoint, certificate pin and appdata directory.
        // The first launch must deliver through that TLS connection and exit while still enabled.
        UiPhaseResult before = await WebhookSettingsPhaseAsync(repo, root, "RestartBefore", receiver, pin);
        UiPhaseResult? after = before.Passed
            ? await WebhookSettingsPhaseAsync(repo, root, "Restart", receiver, pin)
            : null;
        var failures = before.Failures.Select(failure => "Before restart: " + failure)
            .Concat(after?.Failures ?? []).ToList();
        if (after is null) failures.Add("Relaunch was not run because the HTTPS positive control failed.");
        int beforePosts = before.Counts["__total"];
        int afterPosts = receiver.RequestCount;
        if (beforePosts != 2 || afterPosts != beforePosts)
            failures.Add($"Expected two baseline POSTs and zero new POSTs; receiver totals were {beforePosts} then {afterPosts}.");
        await File.WriteAllTextAsync(Path.Combine(root, "restart.json"), JsonSerializer.Serialize(
            new { before, after, beforePosts, afterPosts }, new JsonSerializerOptions { WriteIndented = true }));
        var counts = new Dictionary<string, int> { ["before-restart"] = beforePosts, ["after-restart"] = afterPosts };
        if (after is not null)
            foreach (var (name, count) in after.Counts) counts.Add(name, count);
        else counts["__total"] = 0;
        return new("Restart", failures.Count == 0, after?.ExitCode, counts, failures, after?.ScriptReport);
    }

    private static async Task<UiPhaseResult> WebhookSettingsPhaseAsync(string repo, string root, string phase,
        HttpReceiver receiver, string pin)
    {
        int baseline = receiver.RequestCount;
        string area = Path.Combine(root, phase.ToLowerInvariant());
        string marks = Path.Combine(area, "marks");
        Directory.CreateDirectory(marks);
        string install = ControlledRecoverySample.Install(repo, area);
        string config = ControlledRecoverySample.Config;
        using var target = new CaptureGeometryDiagnosticWindow(install, 180, 155, recovery: true);
        nint hwnd = await target.Ready;
        // The target scene is one shot, so the second incident of one host session needs a second
        // target and a real re-binding through the DevTools picker.
        using var secondTarget = new CaptureGeometryDiagnosticWindow(install, 180, 155, recovery: true);
        nint secondHwnd = await secondTarget.Ready;

        string appKind = phase is "Formal" or "Inherited" ? "production" : "fixture";
        // Formal and Inherited exercise the production build, which has no fixture trust code at
        // all. The other phases exercise the isolated acceptance build (WebhookFixtureTrust=true).
        string appExe = appKind == "production"
            ? Path.Combine(repo, "Rug.UI", "bin", "x64", config, "net10.0-windows10.0.22621.0", "win-x64", "Rug.UI.exe")
            : Path.Combine(repo, "Rug.UI", "bin", "fixture", "x64", config, "net10.0-windows10.0.22621.0", "win-x64", "Rug.UI.exe");
        if (!File.Exists(appExe)) throw new FileNotFoundException($"Missing {appKind} app build: {appExe}");
        var start = new ProcessStartInfo(appExe)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["RUG_PLUGINS_ROOT"] = Path.Combine(area, "plugins");
        start.Environment["RUG_TRACE_ROOT"] = Path.Combine(area, "traces");
        start.Environment["RUG_ANOMALY_ROOT"] = Path.Combine(area, "incidents");
        start.Environment["RUG_CHECKPOINT_ROOT"] = Path.Combine(area, "checkpoints");
        // The isolated restart pair shares its own persistent settings, including when run alone.
        string appData = Path.Combine(root, phase is "RestartBefore" or "Restart" ? "restart-appdata" : "appdata");
        start.Environment["LocalSettingsOptions__ApplicationDataFolder"] = appData;
        start.Environment["RUG_EXACT_BOUND_CAPTURE"] = "1";
        start.Environment["RUG_UI_ACTION_DIAGNOSTICS"] = "1";
        start.Environment["Logging__LogLevel__Default"] = "Warning";
        if (phase == "RetryRevoke")
            start.Environment["Logging__LogLevel__Rug.UI.Core.Services.WebhookNotificationSink"] = "Information";
        // Fixture trust is opt-in per run. The Inherited phase deliberately sets the same
        // variables on the production build: they must change nothing there.
        if (phase is "Trusted" or "Drain" or "Inherited" or "RestartBefore" or "Restart" ||
            phase.StartsWith("Retry", StringComparison.Ordinal))
            start.Environment["RUG_WEBHOOK_TEST_CERT_SHA256"] = pin;
        if (phase == "RetryRevoke") start.Environment["RUG_WEBHOOK_TEST_RELEASE_DELAY_MS"] = "3500";
        if (phase == "Drain") start.Environment["RUG_WEBHOOK_TEST_RELEASE_DELAY_MS"] = "8000";
        if (phase == "Inherited") start.Environment["RUG_WEBHOOK_TEST_RELEASE_DELAY_MS"] = "4000";

        using Process app = Process.Start(start) ?? throw new InvalidOperationException("Owned WinUI launch failed.");
        Task<string> stderr = app.StandardError.ReadToEndAsync();
        var lines = new List<string>();
        var audits = new List<(double Seconds, JsonElement Record)>();
        var clock = Stopwatch.StartNew();
        var first503 = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pump = Task.Run(async () =>
        {
            while (await app.StandardOutput.ReadLineAsync() is { } line)
            {
                lock (lines) lines.Add(line);
                if (line.Contains("Webhook attempt ", StringComparison.Ordinal) &&
                    line.Contains(" attempt=1 status=503", StringComparison.Ordinal))
                    first503.TrySetResult(clock.Elapsed.TotalSeconds);
                const string prefix = "ui-action ";
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    try { lock (audits) audits.Add((clock.Elapsed.TotalSeconds, JsonDocument.Parse(line[prefix.Length..]).RootElement.Clone())); }
                    catch (JsonException) { }
                }
            }
        });
        var failures = new List<string>();
        var counts = new Dictionary<string, int>();
        var samples = new Dictionary<string, object>();
        string? scriptReport = null;
        try
        {
            var ready = Stopwatch.StartNew();
            while (app.MainWindowHandle == 0)
            {
                app.Refresh();
                if (app.HasExited) throw new InvalidOperationException("Owned WinUI exited during startup");
                if (ready.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Owned WinUI startup");
                await Task.Delay(40);
            }

            var ps = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-NoProfile", "-File", Path.Combine(repo, "Rug.UI.Tests", "WebhookSettingsUi.ps1"),
                "-AppProcessId", app.Id.ToString(), "-TargetHwnd", hwnd.ToInt64().ToString(),
                "-TargetHwnd2", secondHwnd.ToInt64().ToString(), "-Address", receiver.Endpoint("/hook").ToString(),
                "-MarksDirectory", marks, "-Phase", phase })
                ps.ArgumentList.Add(arg);
            using Process probe = Process.Start(ps)!;
            Task<string> scriptOut = probe.StandardOutput.ReadToEndAsync(), scriptErr = probe.StandardError.ReadToEndAsync();
            Task exited = probe.WaitForExitAsync();
            while (!exited.IsCompleted)
            {
                // The script signals a mark and waits. Sample the receiver 1.5 s later so that an
                // in-flight request cannot be missed, then acknowledge.
                await Task.Delay(100);
                if (exited.IsCompleted) break;
                foreach (string readyFile in Directory.GetFiles(marks, "*.ready"))
                {
                    string name = Path.GetFileNameWithoutExtension(readyFile);
                    string ack = Path.Combine(marks, name + ".ack");
                    if (File.Exists(ack)) continue;
                    if (name == "retry-backoff")
                    {
                        try { await first503.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                        catch (TimeoutException) { failures.Add("No 503 attempt was observed at the revoke barrier"); }
                    }
                    else await Task.Delay(1500);
                    int count = receiver.RequestCount;
                    samples[name] = new { seconds = clock.Elapsed.TotalSeconds, newRequests = count - baseline, receiverTotal = count };
                    counts[name] = count - baseline;
                    File.WriteAllText(ack, name);
                }
            }
            string scriptText = await scriptOut, scriptError = await scriptErr;
            await File.WriteAllTextAsync(Path.Combine(area, "script.stdout.log"), scriptText);
            await File.WriteAllTextAsync(Path.Combine(area, "script.stderr.log"), scriptError);
            string reportPath = Path.Combine(marks, "script-report.json");
            if (File.Exists(reportPath)) scriptReport = await File.ReadAllTextAsync(reportPath);
            Console.Write(scriptText);
            if (probe.ExitCode != 0) failures.Add("script exit " + probe.ExitCode + ": " + First(scriptError));
        }
        finally
        {
            if (!app.HasExited)
            {
                app.CloseMainWindow();
                try { await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
                catch (TimeoutException) { failures.Add("owned WinUI did not exit within 25 s; forced cleanup"); app.Kill(true); await app.WaitForExitAsync(); }
            }
        }
        await pump;
        string stdout = string.Join("\n", lines), errorText = await stderr;
        await File.WriteAllTextAsync(Path.Combine(area, "winui.stdout.log"), stdout);
        await File.WriteAllTextAsync(Path.Combine(area, "winui.stderr.log"), errorText);
        await File.WriteAllTextAsync(Path.Combine(area, "marks.json"), JsonSerializer.Serialize(samples,
            new JsonSerializerOptions { WriteIndented = true }));
        target.Dispose();
        secondTarget.Dispose();
        string plugins = Path.GetFullPath(Path.Combine(area, "plugins"));
        ControlledRecoverySample.Check(plugins.StartsWith(Path.GetFullPath(area) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "unsafe UI installation cleanup");
        Directory.Delete(plugins, true); // Owned host has exited; retain logs, marks and incidents.

        int? exitCode = app.ExitCode;
        if (exitCode != 0) failures.Add("WinUI exit " + exitCode.Value.ToString("X8"));
        if (errorText.Length != 0) failures.Add("WinUI stderr is not empty");
        if (!stdout.Contains("shutdown:complete:container", StringComparison.Ordinal)) failures.Add("container cleanup not confirmed");

        // The destination never reaches a log, an audit record or the persistent settings file.
        string hostAndPort = $"127.0.0.1:{receiver.Port}";
        if (stdout.Contains(hostAndPort, StringComparison.Ordinal) || errorText.Contains(hostAndPort, StringComparison.Ordinal))
            failures.Add("the destination appeared in WinUI output");
        if (Directory.Exists(appData) && Directory.GetFiles(appData, "*", SearchOption.AllDirectories)
            .Any(path => File.ReadAllText(path).Contains(hostAndPort, StringComparison.Ordinal)))
            failures.Add("the destination appeared in the persistent settings file");
        if (scriptReport is { } report && report.Contains(hostAndPort, StringComparison.Ordinal))
            failures.Add("the destination appeared in the script report");
        if (audits.Any(audit => audit.Record.GetRawText().Contains(hostAndPort, StringComparison.Ordinal)))
            failures.Add("the destination appeared in a ui-action record");

        List<Guid> incidents = ReadUiIncidentIds(area);
        var delivered = new List<Guid>();
        Request[] requests = receiver.Requests.Skip(baseline).ToArray();
        foreach (Request request in requests)
        {
            delivered.Add(UiRequestIncident(request, failures));
            if (request.Method != "POST" || request.Path != "/hook") failures.Add("unexpected request line " + request.Method + " " + request.Path);
        }
        counts["__total"] = requests.Length;
        await File.WriteAllTextAsync(Path.Combine(area, "audits.json"), JsonSerializer.Serialize(
            audits.Select(audit => new { audit.Seconds, audit.Record }), new JsonSerializerOptions { WriteIndented = true }));

        int Audit(string action, string stage, string? result = null) => audits.Count(audit =>
            Field(audit.Record, "action") == action && Field(audit.Record, "phase") == stage &&
            (result is null || Field(audit.Record, "result") == result));
        void Expect(string name, int expected)
        {
            if (!counts.TryGetValue(name, out int actual)) failures.Add($"mark '{name}' was not signalled");
            else if (actual != expected) failures.Add($"mark '{name}': receiver count {actual}, expected {expected}");
        }
        void ExpectTrue(bool condition, string message) { if (!condition) failures.Add(message); }

        switch (phase)
        {
            case "Trusted":
                // Opening, editing, an invalid address and enabling itself send nothing.
                foreach (string name in new[] { "opened", "typed", "invalid", "enabled" }) Expect(name, 0);
                Expect("first-incident", 1);
                Expect("revoked", 1);
                Expect("second-incident", 1);
                Expect("reenabled", 1);
                ExpectTrue(delivered.Count == 1 && incidents.Count >= 1 && delivered[0] == incidents[0],
                    "the delivered notification does not match the first archived incident");
                // Three host calls: the invalid address reaches the host and is refused there, the
                // empty address never leaves the page, and both valid enables succeed.
                ExpectTrue(Audit("webhook-enable", "manager") == 3 && Audit("webhook-enable", "completed", "Enabled") == 2,
                    "enable did not reach the host exactly three times with two successes");
                ExpectTrue(Audit("webhook-enable", "completed", "EmptyAddress") == 1 &&
                    Audit("webhook-enable", "completed", "ArgumentException") == 1,
                    "empty and invalid addresses were not refused with the expected results");
                ExpectTrue(Audit("webhook-revoke", "manager") == 1 && Audit("webhook-revoke", "completed", "BudgetReturned") == 1,
                    "a repeated revoke click started a second revoke");
                ExpectTrue(scriptReport is { } masked && masked.Contains("\"addressMasked\": true", StringComparison.Ordinal) &&
                    masked.Contains("\"scopeStatementShown\": true", StringComparison.Ordinal),
                    "the address control was not masked, or the scope statement was not shown");
                break;
            case "Restart":
                Expect("reopened", 0);
                Expect("restart-incident", 0);
                Expect("__total", 0);
                ExpectTrue(Audit("webhook-enable", "manager") == 0 && Audit("webhook-revoke", "manager") == 0,
                    "the restarted host restored a destination");
                ExpectTrue(incidents.Count == 1 && delivered.Count == 0, "the restarted host delivered a notification");
                break;
            case "Formal":
                Expect("formal-enabled", 0);
                Expect("formal-incident", 0);
                ExpectTrue(incidents.Count == 1 && delivered.Count == 0, "the formal client accepted the test certificate");
                break;
            case "Inherited":
                // The production build must ignore inherited fixture variables completely.
                Expect("inherited-enabled", 0);
                Expect("inherited-incident", 0);
                ExpectTrue(incidents.Count == 1 && delivered.Count == 0,
                    "the production build adopted inherited test certificate trust");
                break;
            case "Drain":
                Expect("drain-incident", 1);
                Expect("draining", 1);
                Expect("drained", 1);
                Expect("drain-second-incident", 2);
                ExpectTrue(incidents.Count == 2 && delivered.Count == 2 && delivered[0] == incidents[0] && delivered[1] == incidents[1],
                    "the two delivered notifications do not match the two archived incidents in order");
                ExpectTrue(Audit("webhook-revoke", "manager") == 1 && Audit("webhook-revoke", "completed", "BudgetReturned") == 1,
                    "the revoke did not complete exactly once");
                double? manager = audits.Where(audit => Field(audit.Record, "action") == "webhook-revoke" && Field(audit.Record, "phase") == "manager")
                    .Select(audit => (double?)audit.Seconds).FirstOrDefault();
                double? completed = audits.Where(audit => Field(audit.Record, "action") == "webhook-revoke" && Field(audit.Record, "result") == "BudgetReturned")
                    .Select(audit => (double?)audit.Seconds).FirstOrDefault();
                ExpectTrue(manager is { } from && completed is { } to && to - from <= 3.0,
                    $"the revoke did not return with its budget: manager={manager}, completed={completed}");
                await File.WriteAllTextAsync(Path.Combine(area, "budget.json"), JsonSerializer.Serialize(new { manager, completed, budgetSeconds = 2.0 }));
                break;
            case "RetryOff":
            case "RetryOn":
            case "RestartBefore":
            case "RetryLimit":
            case "RetryBudget":
                int expected = phase switch { "RetryOn" or "RestartBefore" => 2, "RetryLimit" => 3, _ => 1 };
                Expect("option-ready", 0);
                Expect("retry-enabled", 0);
                Expect("retry-incident", expected);
                Expect("__total", expected);
                ExpectTrue(incidents.Count == 1 && delivered.Count == expected && delivered.All(id => id == incidents[0]) &&
                    requests.Select(request => request.Body).Distinct().Count() == 1,
                    "retry chain did not use one unchanged archived incident payload");
                break;
            case "RetryRevoke":
                Expect("option-ready", 0);
                Expect("retry-enabled", 0);
                Expect("retry-backoff", 1);
                Expect("retry-revoked", 1);
                Expect("retry-reenabled", 1);
                Expect("retry-new-incident", 2);
                Expect("__total", 2);
                ExpectTrue(incidents.Count == 2 && delivered.SequenceEqual(incidents),
                    "old event replayed or the new enable did not deliver its own incident exactly once");
                double? revoke = audits.Where(a => Field(a.Record, "action") == "webhook-revoke" &&
                    Field(a.Record, "phase") == "manager").Select(a => (double?)a.Seconds).FirstOrDefault();
                double? rejected = first503.Task.IsCompletedSuccessfully ? first503.Task.Result : null;
                ExpectTrue(rejected is { } startBackoff && revoke is { } revokedAt &&
                    revokedAt >= startBackoff && revokedAt - startBackoff < 12,
                    "revoke did not reach the host inside the 503 Retry-After window");
                await File.WriteAllTextAsync(Path.Combine(area, "backoff.json"),
                    JsonSerializer.Serialize(new { rejected, revoke, retryAfterSeconds = 12 }));
                break;
        }

        return new(phase, failures.Count == 0, exitCode, counts, failures, scriptReport);
    }

    private static string? Field(JsonElement record, string name) =>
        record.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string First(string text) => text.Length <= 600 ? text : text[..600];

    private static List<Guid> ReadUiIncidentIds(string area)
    {
        DirectoryInfo directory = new(Path.Combine(area, "incidents"));
        if (!directory.Exists) return [];
        return [.. directory.GetFiles("*.json").OrderBy(file => file.CreationTimeUtc)
            .Select(file => JsonDocument.Parse(File.ReadAllText(file.FullName)).RootElement.GetProperty("incidentId").GetGuid())];
    }

    /// <summary>One request must be the six-field POST bound to the archived incident. A body
    /// without an incident identity is a run.faulted notification: valid on the wire, but not what
    /// these scenarios expect, so it is reported instead of parsed.</summary>
    private static Guid UiRequestIncident(Request request, List<string> failures)
    {
        using JsonDocument body = JsonDocument.Parse(request.Body);
        JsonElement root = body.RootElement;
        CheckPayloadFields(root);
        if (!root.TryGetProperty("incidentId", out JsonElement incident) || incident.ValueKind != JsonValueKind.String)
        {
            failures.Add($"a notification without an incident identity was delivered: type={Field(root, "type")}");
            return Guid.Empty;
        }
        if (root.GetProperty("type").GetString() != "anomaly.awaiting_human" ||
            root.GetProperty("reasonCode").GetString() != NotificationReasonCodes.AwaitingHuman ||
            root.GetProperty("summary").GetString() != NotificationSummaries.AwaitingHuman)
            failures.Add("unexpected webhook payload content");
        return incident.GetGuid();
    }
}
