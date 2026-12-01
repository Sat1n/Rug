#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rug.Cli;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static class TraceInspectTests
{
    private static readonly JsonSerializerOptions StoreJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Guid SampleSessionId = Guid.Parse("24965bef-6638-4ff3-b61a-1ee030bc0b39");
    private static readonly Guid SampleRunTraceId = Guid.Parse("10c54170-f37a-4923-b3b6-12109863cdad");
    private static readonly Guid SampleControlTraceId = Guid.Parse("059ccb85-7c7d-4fd5-a406-0f696979d8f9");
    private static readonly Guid SampleClickOpId = Guid.Parse("ef71caad-7231-4230-8caa-715990f9e085");

    public static async Task<int> RunAsync(string repoRoot, string tempRoot)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) throw new InvalidOperationException("5A-02 CLI test failed: " + message);
        }

        static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(params string[] cliArgs)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int code = await CliApp.RunAsync(cliArgs, stdout, stderr);
            return (code, stdout.ToString(), stderr.ToString());
        }

        static JsonDocument ParseSingleJson(string stdout, string stderr, string context)
        {
            if (!string.IsNullOrEmpty(stderr))
                throw new InvalidOperationException($"{context}: expected empty stderr under --json, got: {stderr}");
            string trimmed = stdout.Trim();
            if (string.IsNullOrEmpty(trimmed))
                throw new InvalidOperationException($"{context}: empty stdout under --json");
            return JsonDocument.Parse(trimmed);
        }

        string sampleRoot = Path.Combine(repoRoot, "tests", "samples", "execution-trace");
        string traceWorkRoot = Path.Combine(tempRoot, "trace-5a02");
        Directory.CreateDirectory(traceWorkRoot);

        // 1. Help and CLI usage errors (exit 0 / exit 2)
        {
            var h0 = await RunCliAsync("--help");
            Check(h0.ExitCode == 0 && h0.StdOut.Contains("rug trace inspect"), "root --help missing rug trace inspect");

            var h1 = await RunCliAsync("trace", "--help");
            Check(h1.ExitCode == 0 && h1.StdOut.Contains("inspect --root"), "trace --help mismatch");

            var h2 = await RunCliAsync("trace", "help", "inspect");
            Check(h2.ExitCode == 0 && h2.StdOut.Contains("TraceFileStore.Read"), "trace help inspect mismatch");

            var h3 = await RunCliAsync("trace", "inspect", "--help");
            Check(h3.ExitCode == 0 && h3.StdOut.Contains("--after-sequence") && h3.StdOut.Contains("--limit"), "trace inspect --help mismatch");

            string s = SampleSessionId.ToString();
            string t = SampleRunTraceId.ToString();
            string[][] badInvocations =
            [
                ["trace"],
                ["trace", "unknown"],
                ["trace", "help", "unknown"],
                ["trace", "inspect"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s],
                ["trace", "inspect", "--root", sampleRoot, "--trace", t],
                ["trace", "inspect", "--session", s, "--trace", t],
                ["trace", "inspect", "--root", sampleRoot, "--session", "not-a-guid", "--trace", t],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", "not-a-guid"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--operation-id", "bad-guid"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "0"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "257"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "abc"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--after-sequence", "-1"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--after-sequence", "xyz"],
                ["trace", "inspect", "--root", sampleRoot, "--root", sampleRoot, "--session", s, "--trace", t],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "10", "--limit", "20"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--unknown-flag"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "extra-pos"],
                ["trace", "inspect", "--root", "--session", s, "--trace", t],
                ["trace", "inspect", "--session", s, "--trace", t, "--root", "--unknown-flag"],
                ["trace", "inspect", "--session", s, "--trace", t, "--root", "--help"],
                ["trace", "inspect", "--session", s, "--trace", t, "--root", "-h"],
                ["trace", "inspect", "--root=", "--session", s, "--trace", t],
            ];

            foreach (string[] bad in badInvocations)
            {
                var r = await RunCliAsync(bad);
                Check(r.ExitCode == CliExitCodes.UsageError && r.StdErr.Contains(CliErrorCodes.UsageError),
                    $"expected usage error exit 2 for [{string.Join(' ', bad)}], got exit={r.ExitCode}, stderr={r.StdErr}");
            }

            string[][] badJsonInvocations =
            [
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "300", "--json"],
                ["trace", "inspect", "--session", s, "--trace", t, "--root", "--json"],
                ["trace", "inspect", "--root", "--session", s, "--trace", t, "--json"],
                ["trace", "inspect", "--root=", "--session", s, "--trace", t, "--json"],
                ["trace", "inspect", "--root", sampleRoot, "--session", "--json", "--trace", t],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", "--json"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--operation-id", "--json"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--after-sequence", "--json"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--limit", "--json"],
                ["trace", "inspect", "--root", sampleRoot, "--session", s, "--trace", t, "--json", "--json"],
            ];

            foreach (string[] badJsonArgs in badJsonInvocations)
            {
                var badJson = await RunCliAsync(badJsonArgs);
                string label = string.Join(' ', badJsonArgs);
                Check(badJson.ExitCode == CliExitCodes.UsageError, $"usage --json must exit 2 for [{label}], got {badJson.ExitCode}");
                using JsonDocument doc = ParseSingleJson(badJson.StdOut, badJson.StdErr, label);
                Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
                      doc.RootElement.GetProperty("command").GetString() == TraceInspectReport.CommandName &&
                      !doc.RootElement.GetProperty("ok").GetBoolean() &&
                      doc.RootElement.GetProperty("exitCode").GetInt32() == 2 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UsageError,
                    $"trace usage --json payload mismatch for [{label}]");
            }

            // Duplicate --json on plugin validate must also return 2 / CLI_USAGE_ERROR in single JSON
            string validPluginDir = Path.Combine(repoRoot, "plugins", "recovery_probe");
            var dupPluginJson = await RunCliAsync("plugin", "validate", validPluginDir, "--json", "--json");
            Check(dupPluginJson.ExitCode == CliExitCodes.UsageError, "duplicate --json on plugin validate must exit 2");
            using (JsonDocument doc = ParseSingleJson(dupPluginJson.StdOut, dupPluginJson.StdErr, "plugin dup --json"))
            {
                Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
                      doc.RootElement.GetProperty("command").GetString() == PluginValidationReport.CommandName &&
                      doc.RootElement.GetProperty("exitCode").GetInt32() == 2 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UsageError,
                    "plugin duplicate --json payload mismatch");
            }
        }

        // 2. Controlled sample: read-only check, small-page pagination, operationId filter, host parity, --opt=value, Unicode+space root
        {
            var beforeSnapshot = SnapshotDirectory(sampleRoot);
            var hostStore = new TraceFileStore(sampleRoot);

            // 2a. Continuous pagination across all 36 events with limit=5
            var allSeqs = new List<long>();
            long cursor = 0;
            int pageCount = 0;
            while (true)
            {
                pageCount++;
                var cliRes = await RunCliAsync(
                    "trace", "inspect",
                    "--root", sampleRoot,
                    "--session", SampleSessionId.ToString(),
                    "--trace", SampleRunTraceId.ToString(),
                    "--after-sequence", cursor.ToString(),
                    "--limit", "5",
                    "--json");
                Check(cliRes.ExitCode == CliExitCodes.Valid, $"sample page {pageCount} exit={cliRes.ExitCode}");

                TracePage hostPage = hostStore.Read(SampleSessionId, SampleRunTraceId, null, cursor, 5);
                using JsonDocument doc = ParseSingleJson(cliRes.StdOut, cliRes.StdErr, $"sample page {pageCount}");
                JsonElement rootEl = doc.RootElement;
                Check(rootEl.GetProperty("schemaVersion").GetInt32() == 1 &&
                      rootEl.GetProperty("command").GetString() == TraceInspectReport.CommandName &&
                      rootEl.GetProperty("ok").GetBoolean() &&
                      rootEl.GetProperty("exitCode").GetInt32() == 0 &&
                      rootEl.GetProperty("readStatus").GetString() == "Valid" &&
                      rootEl.GetProperty("integrity").GetProperty("complete").GetBoolean() &&
                      rootEl.GetProperty("integrity").GetProperty("fromDisk").GetBoolean(),
                    $"sample page {pageCount} header mismatch");

                JsonElement pageEl = rootEl.GetProperty("page");
                JsonElement eventsEl = rootEl.GetProperty("events");
                Check(eventsEl.GetArrayLength() == hostPage.Events.Count &&
                      pageEl.GetProperty("returned").GetInt32() == hostPage.Events.Count &&
                      pageEl.GetProperty("afterSequence").GetInt64() == cursor &&
                      pageEl.GetProperty("limit").GetInt32() == 5,
                    $"sample page {pageCount} count/cursor mismatch");

                for (int i = 0; i < hostPage.Events.Count; i++)
                {
                    ExecutionTraceEvent expected = hostPage.Events[i];
                    JsonElement actual = eventsEl[i];
                    long seq = actual.GetProperty("sequence").GetInt64();
                    Check(seq == expected.Sequence &&
                          actual.GetProperty("kind").GetString() == expected.Kind.ToString() &&
                          actual.GetProperty("operation").GetString() == expected.Operation &&
                          actual.GetProperty("status").GetString() == expected.Status &&
                          actual.GetProperty("error").GetString() == expected.Error &&
                          actual.GetProperty("reason").GetString() == expected.Reason &&
                          actual.GetProperty("observationState").GetString() == expected.ObservationState.ToString() &&
                          actual.GetProperty("validationState").GetString() == expected.ValidationState.ToString(),
                        $"sample page {pageCount} event #{expected.Sequence} parity mismatch");
                    allSeqs.Add(seq);
                }

                JsonElement nextEl = pageEl.GetProperty("nextSequence");
                if (hostPage.NextSequence is long expectedNext)
                {
                    Check(nextEl.GetInt64() == expectedNext && pageEl.GetProperty("hasMore").GetBoolean(),
                        $"sample page {pageCount} nextSequence mismatch");
                    cursor = expectedNext;
                }
                else
                {
                    Check(nextEl.ValueKind == JsonValueKind.Null && !pageEl.GetProperty("hasMore").GetBoolean(),
                        $"sample page {pageCount} expected null nextSequence");
                    break;
                }
                Check(pageCount <= 20, "pagination loop guard triggered");
            }

            Check(allSeqs.Count == 36 && allSeqs.SequenceEqual(Enumerable.Range(1, 36).Select(i => (long)i)),
                $"expected exact sequences 1..36 without duplicates/gaps, got count={allSeqs.Count}");

            // 2b. Filter by operationId with limit=4 pagination and host parity
            var opSeqs = new List<long>();
            long opCursor = 0;
            bool sawAuthorized = false;
            bool sawValidationFrames = false;
            bool sawWorkCompleted = false;
            bool sawCallerReturned = false;
            while (true)
            {
                var cliRes = await RunCliAsync(
                    "trace", "inspect",
                    $"--root={sampleRoot}",
                    $"--session={SampleSessionId}",
                    $"--trace={SampleRunTraceId}",
                    $"--operation-id={SampleClickOpId}",
                    $"--after-sequence={opCursor}",
                    "--limit=4",
                    "--json");
                Check(cliRes.ExitCode == 0, "op filter page failed");
                TracePage hostPage = hostStore.Read(SampleSessionId, SampleRunTraceId, SampleClickOpId, opCursor, 4);
                using JsonDocument doc = ParseSingleJson(cliRes.StdOut, cliRes.StdErr, "op filter page");
                JsonElement eventsEl = doc.RootElement.GetProperty("events");
                Check(eventsEl.GetArrayLength() == hostPage.Events.Count, "op filter event count mismatch vs host");

                for (int i = 0; i < hostPage.Events.Count; i++)
                {
                    JsonElement ev = eventsEl[i];
                    ExecutionTraceEvent hev = hostPage.Events[i];
                    Check(ev.GetProperty("sequence").GetInt64() == hev.Sequence &&
                          ev.GetProperty("operationId").GetGuid() == SampleClickOpId,
                        "op filter event sequence/operationId mismatch");
                    string kind = ev.GetProperty("kind").GetString()!;
                    if (kind == "Authorized")
                    {
                        sawAuthorized = true;
                        Check(ev.GetProperty("authorization").GetProperty("decision").GetString() == hev.Authorization!.Decision,
                            "Authorized decision mismatch");
                    }
                    else if (kind == "Validation")
                    {
                        sawValidationFrames = true;
                        Check(ev.GetProperty("observation").GetProperty("frameId").GetGuid() == hev.Observation!.FrameId &&
                              ev.GetProperty("observation").GetProperty("validationFrames").GetArrayLength() == hev.Observation!.ValidationFrames!.Count,
                            "Validation source/validation frames mismatch");
                    }
                    else if (kind == "WorkCompleted") sawWorkCompleted = true;
                    else if (kind == "CallerReturned") sawCallerReturned = true;
                    opSeqs.Add(hev.Sequence);
                }

                JsonElement nextEl = doc.RootElement.GetProperty("page").GetProperty("nextSequence");
                if (hostPage.NextSequence is long nextSeq)
                {
                    Check(nextEl.GetInt64() == nextSeq, "op filter nextSequence mismatch");
                    opCursor = nextSeq;
                }
                else
                {
                    Check(nextEl.ValueKind == JsonValueKind.Null, "op filter expected null nextSequence");
                    break;
                }
            }
            Check(opSeqs.Count == 14 && opSeqs.SequenceEqual(Enumerable.Range(15, 14).Select(i => (long)i)) &&
                  sawAuthorized && sawValidationFrames && sawWorkCompleted && sawCallerReturned,
                $"click op filter incomplete: count={opSeqs.Count}, auth={sawAuthorized}, val={sawValidationFrames}, work={sawWorkCompleted}, ret={sawCallerReturned}");

            // 2c. Non-matching operationId filter on Valid trace -> exit 0, 0 events
            Guid unmatchedOp = Guid.NewGuid();
            var noMatch = await RunCliAsync(
                "trace", "inspect",
                "--root", sampleRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--operation-id", unmatchedOp.ToString(),
                "--json");
            Check(noMatch.ExitCode == CliExitCodes.Valid, "unmatched filter must exit 0");
            using (JsonDocument doc = ParseSingleJson(noMatch.StdOut, noMatch.StdErr, "unmatched op"))
            {
                Check(doc.RootElement.GetProperty("ok").GetBoolean() &&
                      doc.RootElement.GetProperty("readStatus").GetString() == "Valid" &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 0 &&
                      doc.RootElement.GetProperty("page").GetProperty("returned").GetInt32() == 0 &&
                      doc.RootElement.GetProperty("page").GetProperty("nextSequence").ValueKind == JsonValueKind.Null,
                    "unmatched op payload mismatch");
            }

            // 2d. Control trace human-readable output
            var ctrlHuman = await RunCliAsync(
                "trace", "inspect",
                "--root", sampleRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleControlTraceId.ToString());
            Check(ctrlHuman.ExitCode == 0 && string.IsNullOrEmpty(ctrlHuman.StdErr) &&
                  ctrlHuman.StdOut.Contains("Trace Integrity: Valid (complete=true") &&
                  ctrlHuman.StdOut.Contains("Summary:"),
                "control trace human output mismatch");

            // 2e. Verify sample directory is strictly untouched (read-only guarantee)
            var afterSnapshot = SnapshotDirectory(sampleRoot);
            Check(SnapshotsEqual(beforeSnapshot, afterSnapshot),
                "trace inspect mutated or added files in sample trace root!");

            // 2f. Copy sample to Chinese + space root path (verify both --root <dir> and --root=<dir>)
            string cnRoot = Path.Combine(traceWorkRoot, "中文 轨迹 根目录", "sample 副本");
            CopyDirectory(sampleRoot, cnRoot);
            var cnRes = await RunCliAsync(
                "trace", "inspect",
                "--root", cnRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--limit", "3",
                "--json");
            Check(cnRes.ExitCode == 0, "Chinese+space root inspect failed");
            using (JsonDocument doc = ParseSingleJson(cnRes.StdOut, cnRes.StdErr, "cn root"))
                Check(doc.RootElement.GetProperty("query").GetProperty("root").GetString() == cnRoot &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 3,
                    "Chinese+space root payload mismatch");

            var cnInlineRes = await RunCliAsync(
                "trace", "inspect",
                $"--root={cnRoot}",
                $"--session={SampleSessionId}",
                $"--trace={SampleRunTraceId}",
                "--limit=3",
                "--json");
            Check(cnInlineRes.ExitCode == 0, "Chinese+space --root=<dir> inspect failed");
            using (JsonDocument doc = ParseSingleJson(cnInlineRes.StdOut, cnInlineRes.StdErr, "cn inline root"))
                Check(doc.RootElement.GetProperty("query").GetProperty("root").GetString() == cnRoot &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 3,
                    "Chinese+space --root=<dir> payload mismatch");
        }

        // 3. Integrity & error status matrix via temporary copies
        {
            string stemName = $"rugtrace-{SampleSessionId:N}-{SampleRunTraceId:N}";
            string sealName = $"rugtrace-{SampleSessionId:N}-{Guid.Empty:N}.closed";

            // 3a. Incomplete (unsealed: delete .closed) -> exit 1, verified prefix returned, pagination still works
            string unsealedRoot = Path.Combine(traceWorkRoot, "incomplete-unsealed");
            CopyDirectory(sampleRoot, unsealedRoot);
            File.Delete(Path.Combine(unsealedRoot, sealName));
            var unsealedRes = await RunCliAsync(
                "trace", "inspect",
                "--root", unsealedRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--limit", "5",
                "--json");
            Check(unsealedRes.ExitCode == CliExitCodes.PluginInvalid, "unsealed trace must exit 1");
            using (JsonDocument doc = ParseSingleJson(unsealedRes.StdOut, unsealedRes.StdErr, "unsealed"))
            {
                Check(!doc.RootElement.GetProperty("ok").GetBoolean() &&
                      doc.RootElement.GetProperty("readStatus").GetString() == "Incomplete" &&
                      !doc.RootElement.GetProperty("integrity").GetProperty("complete").GetBoolean() &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 5 &&
                      doc.RootElement.GetProperty("page").GetProperty("nextSequence").GetInt64() == 5 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceIncomplete,
                    $"unsealed trace payload mismatch: {unsealedRes.StdOut}");
            }
            var unsealedHuman = await RunCliAsync(
                "trace", "inspect",
                "--root", unsealedRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--limit", "2");
            Check(unsealedHuman.ExitCode == 1 &&
                  unsealedHuman.StdOut.Contains("Trace Integrity: Incomplete (complete=false") &&
                  unsealedHuman.StdOut.Contains("[verified prefix; trace is INCOMPLETE]") &&
                  unsealedHuman.StdOut.Contains("#1 [") &&
                  unsealedHuman.StdErr.Contains(CliErrorCodes.TraceIncomplete),
                "unsealed human output mismatch");

            // 3b. Incomplete (truncated trailing bytes without newline) -> exit 1, verified prefix returned
            string truncRoot = Path.Combine(traceWorkRoot, "incomplete-truncated");
            CopyDirectory(sampleRoot, truncRoot);
            await File.AppendAllTextAsync(Path.Combine(truncRoot, stemName + ".events"), "{\"checksum\":\"partial");
            var truncRes = await RunCliAsync(
                "trace", "inspect",
                "--root", truncRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(truncRes.ExitCode == 1, "truncated trace must exit 1");
            using (JsonDocument doc = ParseSingleJson(truncRes.StdOut, truncRes.StdErr, "truncated"))
            {
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "Incomplete" &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 36 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceIncomplete,
                    "truncated trace payload mismatch");
            }

            // 3c. Corrupt (tamper checksum in .events) -> exit 1, TRACE_CORRUPT, 0 events
            string corruptRoot = Path.Combine(traceWorkRoot, "corrupt");
            CopyDirectory(sampleRoot, corruptRoot);
            string corruptEventsPath = Path.Combine(corruptRoot, stemName + ".events");
            string eventsText = await File.ReadAllTextAsync(corruptEventsPath);
            int idx = eventsText.IndexOf("\"checksum\":\"", StringComparison.Ordinal);
            Check(idx >= 0, "checksum marker not found in sample events");
            char flipped = eventsText[idx + 12] == '0' ? '1' : '0';
            eventsText = eventsText[..(idx + 12)] + flipped + eventsText[(idx + 13)..];
            await File.WriteAllTextAsync(corruptEventsPath, eventsText, new UTF8Encoding(false));
            var corruptRes = await RunCliAsync(
                "trace", "inspect",
                "--root", corruptRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(corruptRes.ExitCode == 1, "corrupt trace must exit 1");
            using (JsonDocument doc = ParseSingleJson(corruptRes.StdOut, corruptRes.StdErr, "corrupt"))
            {
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "Corrupt" &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 0 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceCorrupt,
                    "corrupt trace payload mismatch");
            }

            // 3d. UnsupportedFormat (valid checksum, schemaVersion=2 in .summary) -> exit 1, TRACE_UNSUPPORTED_FORMAT
            string unsupRoot = Path.Combine(traceWorkRoot, "unsupported-format");
            CopyDirectory(sampleRoot, unsupRoot);
            string summaryPath = Path.Combine(unsupRoot, stemName + ".summary");
            TraceSummary origSummary = DecodeEnvelope<TraceSummary>(await File.ReadAllBytesAsync(summaryPath));
            TraceSummary v2Summary = origSummary with { SchemaVersion = 2 };
            await File.WriteAllBytesAsync(summaryPath, EncodeEnvelope(v2Summary));
            var unsupRes = await RunCliAsync(
                "trace", "inspect",
                "--root", unsupRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(unsupRes.ExitCode == 1, "unsupported format must exit 1");
            using (JsonDocument doc = ParseSingleJson(unsupRes.StdOut, unsupRes.StdErr, "unsupported"))
            {
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "UnsupportedFormat" &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 0 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceUnsupportedFormat,
                    "unsupported format payload mismatch");
            }

            // 3e. CapacityExceeded (.events > MaxFileBytes = 1 MiB) -> exit 1, TRACE_CAPACITY_EXCEEDED
            string capRoot = Path.Combine(traceWorkRoot, "capacity-exceeded");
            CopyDirectory(sampleRoot, capRoot);
            string capEventsPath = Path.Combine(capRoot, stemName + ".events");
            byte[] overLimit = new byte[new TraceLimits().MaxFileBytes + 16];
            Array.Fill(overLimit, (byte)' ');
            await File.WriteAllBytesAsync(capEventsPath, overLimit);
            var capRes = await RunCliAsync(
                "trace", "inspect",
                "--root", capRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(capRes.ExitCode == 1, "capacity exceeded must exit 1");
            using (JsonDocument doc = ParseSingleJson(capRes.StdOut, capRes.StdErr, "capacity"))
            {
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "CapacityExceeded" &&
                      doc.RootElement.GetProperty("events").GetArrayLength() == 0 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceCapacityExceeded,
                    "capacity exceeded payload mismatch");
            }

            // 3f. NotFound (unknown trace GUID, missing root directory, file as root) -> exit 3
            var nfTrace = await RunCliAsync(
                "trace", "inspect",
                "--root", sampleRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", Guid.NewGuid().ToString(),
                "--json");
            Check(nfTrace.ExitCode == CliExitCodes.EnvironmentError, "missing trace must exit 3");
            using (JsonDocument doc = ParseSingleJson(nfTrace.StdOut, nfTrace.StdErr, "not-found trace"))
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "NotFound" &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceNotFound,
                    "missing trace payload mismatch");

            var nfRoot = await RunCliAsync(
                "trace", "inspect",
                "--root", Path.Combine(traceWorkRoot, "不存在的根目录"),
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(nfRoot.ExitCode == CliExitCodes.EnvironmentError, "missing root must exit 3");
            using (JsonDocument doc = ParseSingleJson(nfRoot.StdOut, nfRoot.StdErr, "not-found root"))
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "NotFound" &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceRootNotFound,
                    "missing root payload mismatch");

            string fileAsRoot = Path.Combine(traceWorkRoot, "root-file.txt");
            await File.WriteAllTextAsync(fileAsRoot, "not-a-dir");
            var fileRootRes = await RunCliAsync(
                "trace", "inspect",
                "--root", fileAsRoot,
                "--session", SampleSessionId.ToString(),
                "--trace", SampleRunTraceId.ToString(),
                "--json");
            Check(fileRootRes.ExitCode == CliExitCodes.EnvironmentError, "file root must exit 3");
            using (JsonDocument doc = ParseSingleJson(fileRootRes.StdOut, fileRootRes.StdErr, "file root"))
                Check(doc.RootElement.GetProperty("readStatus").GetString() == "NotFound" &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TraceRootNotDirectory,
                    "file root payload mismatch");
        }

        // 4. Valid trace recording business failures, rejections, uncertain outcomes & unknown fields faithfully
        {
            string bizRoot = Path.Combine(traceWorkRoot, "valid-business-failures");
            Directory.CreateDirectory(bizRoot);
            Guid bizSession = Guid.NewGuid();
            Guid bizTrace = Guid.NewGuid();
            Guid bizUnknownCleanupTrace = Guid.NewGuid();
            Guid opDenied = Guid.NewGuid();
            Guid opFailed = Guid.NewGuid();
            Guid obsId = Guid.NewGuid();
            Guid srcFrameId = Guid.NewGuid();
            DateTimeOffset t0 = DateTimeOffset.UtcNow;

            var events = new ExecutionTraceEvent[]
            {
                new(
                    SchemaVersion: 1, HostSessionId: bizSession, TraceId: bizTrace, Sequence: 1,
                    Run: null, Origin: null, OperationId: opDenied, CorrelationId: "corr-denied", ExecutionId: null,
                    Caller: "plugin-caller", Source: AutomationSource.Lua, Operation: "ClickObserved", RequestedTarget: null,
                    Kind: TraceEventKind.Rejected, Utc: t0, MonotonicTicks: 100, MonotonicFrequency: 10_000_000, ClockDomain: "QPC",
                    Status: "Rejected", Error: "PermissionDenied", Reason: "MissingInputClick", OutcomeUncertain: null,
                    Authorization: new TraceAuthorization("Denied", ["input.click"], Revision: null, Missing: ["input.click"]),
                    Observation: null, ObservationState: TraceDataState.NotCollected, ValidationState: TraceDataState.Absent),
                new(
                    SchemaVersion: 1, HostSessionId: bizSession, TraceId: bizTrace, Sequence: 2,
                    Run: null, Origin: null, OperationId: opFailed, CorrelationId: "corr-fail", ExecutionId: Guid.NewGuid(),
                    Caller: "plugin-caller", Source: AutomationSource.Lua, Operation: "ClickObserved", RequestedTarget: null,
                    Kind: TraceEventKind.WorkStarted, Utc: t0.AddMilliseconds(5), MonotonicTicks: 150, MonotonicFrequency: 10_000_000, ClockDomain: "QPC",
                    Status: "Started", Error: null, Reason: null, OutcomeUncertain: null,
                    Authorization: null, Observation: null, ObservationState: TraceDataState.NotApplicable, ValidationState: TraceDataState.NotApplicable),
                new(
                    SchemaVersion: 1, HostSessionId: bizSession, TraceId: bizTrace, Sequence: 3,
                    Run: null, Origin: null, OperationId: opFailed, CorrelationId: "corr-fail", ExecutionId: Guid.NewGuid(),
                    Caller: "plugin-caller", Source: AutomationSource.Lua, Operation: "ClickObserved", RequestedTarget: null,
                    Kind: TraceEventKind.CallerReturned, Utc: t0.AddMilliseconds(10), MonotonicTicks: 200, MonotonicFrequency: 10_000_000, ClockDomain: "QPC",
                    Status: "Failed", Error: "SceneChanged", Reason: "ValidationFrameStale", OutcomeUncertain: true,
                    Authorization: null,
                    Observation: new TraceObservation(obsId, srcFrameId, PolicyId: "click.default", ClientPoint: null,
                        ValidationFrames: null,
                        TimeRejection: new TraceFrameTimeRejection("Validation", null, null, null, null, null, 200, 10_000_000, "QPC",
                            SignedAge100ns: null, ManagedTimeAvailable: false, MaxAgeMs: 250,
                            SourceSystemRelative100ns: null, SourceFrequency: null, SourceSignedAge100ns: null)),
                    ObservationState: TraceDataState.Present, ValidationState: TraceDataState.Absent),
                new(
                    SchemaVersion: 1, HostSessionId: bizSession, TraceId: bizTrace, Sequence: 4,
                    Run: null, Origin: null, OperationId: opFailed, CorrelationId: "corr-fail", ExecutionId: Guid.NewGuid(),
                    Caller: "plugin-caller", Source: AutomationSource.Lua, Operation: "ClickObserved", RequestedTarget: null,
                    Kind: TraceEventKind.WorkCompleted, Utc: t0.AddMilliseconds(25), MonotonicTicks: 300, MonotonicFrequency: 10_000_000, ClockDomain: "QPC",
                    Status: "Failed", Error: "PostConditionFailed", Reason: null, OutcomeUncertain: null,
                    Authorization: null, Observation: null, ObservationState: TraceDataState.NotApplicable, ValidationState: TraceDataState.NotApplicable),
                new(
                    SchemaVersion: 1, HostSessionId: bizSession, TraceId: bizTrace, Sequence: 5,
                    Run: null, Origin: null, OperationId: null, CorrelationId: null, ExecutionId: null,
                    Caller: null, Source: null, Operation: null, RequestedTarget: null,
                    Kind: TraceEventKind.CleanupFailed, Utc: t0.AddMilliseconds(40), MonotonicTicks: 400, MonotonicFrequency: 10_000_000, ClockDomain: "QPC",
                    Status: "Failed", Error: "TargetLost", Reason: "WindowClosed", OutcomeUncertain: null,
                    Authorization: null, Observation: null, ObservationState: TraceDataState.NotApplicable, ValidationState: TraceDataState.NotApplicable),
            };

            await WriteSyntheticTraceAsync(bizRoot, bizSession, bizTrace, events, runCleanupCompleted: false, cleanupSucceeded: false, writeSeal: true);
            await WriteSyntheticTraceAsync(bizRoot, bizSession, bizUnknownCleanupTrace, [events[0] with { TraceId = bizUnknownCleanupTrace, Sequence = 1 }],
                runCleanupCompleted: false, cleanupSucceeded: null, writeSeal: false);

            // Confirm host TraceFileStore.Read agrees both are Valid
            var bizStore = new TraceFileStore(bizRoot);
            TracePage hostBiz = bizStore.Read(bizSession, bizTrace);
            Check(hostBiz.Status == TraceReadStatus.Valid && hostBiz.Events.Count == 5,
                $"host rejected synthetic Valid failure trace: {hostBiz.Status} ({hostBiz.Diagnostic})");
            TracePage hostUnk = bizStore.Read(bizSession, bizUnknownCleanupTrace);
            Check(hostUnk.Status == TraceReadStatus.Valid && hostUnk.Summary?.CleanupSucceeded is null,
                $"host rejected synthetic Valid unknown-cleanup trace: {hostUnk.Status}");

            var bizJsonRes = await RunCliAsync(
                "trace", "inspect",
                "--root", bizRoot,
                "--session", bizSession.ToString(),
                "--trace", bizTrace.ToString(),
                "--json");
            Check(bizJsonRes.ExitCode == CliExitCodes.Valid, "Valid trace with business failures must still exit 0");
            using (JsonDocument doc = ParseSingleJson(bizJsonRes.StdOut, bizJsonRes.StdErr, "valid business failures"))
            {
                JsonElement rootEl = doc.RootElement;
                Check(rootEl.GetProperty("ok").GetBoolean() &&
                      rootEl.GetProperty("readStatus").GetString() == "Valid" &&
                      rootEl.GetProperty("integrity").GetProperty("complete").GetBoolean() &&
                      rootEl.GetProperty("summary").GetProperty("run").ValueKind == JsonValueKind.Null &&
                      !rootEl.GetProperty("summary").GetProperty("cleanupSucceeded").GetBoolean(),
                    "Valid failure trace header/summary mismatch");

                JsonElement evs = rootEl.GetProperty("events");
                Check(evs.GetArrayLength() == 5, "expected 5 events in business failure trace");
                // Event 1: Rejected + Denied auth with unknown revision + NotCollected/Absent
                Check(evs[0].GetProperty("kind").GetString() == "Rejected" &&
                      evs[0].GetProperty("reason").GetString() == "MissingInputClick" &&
                      evs[0].GetProperty("authorization").GetProperty("decision").GetString() == "Denied" &&
                      evs[0].GetProperty("authorization").GetProperty("revision").ValueKind == JsonValueKind.Null &&
                      evs[0].GetProperty("authorization").GetProperty("missing")[0].GetString() == "input.click" &&
                      evs[0].GetProperty("observationState").GetString() == "NotCollected" &&
                      evs[0].GetProperty("validationState").GetString() == "Absent",
                    "Event 1 Rejected/Auth/Unknown fields mismatch");
                // Event 3: CallerReturned with outcomeUncertain=true, srcFrame present, validationFrames null (unknown), timeRejection age null
                Check(evs[2].GetProperty("kind").GetString() == "CallerReturned" &&
                      evs[2].GetProperty("status").GetString() == "Failed" &&
                      evs[2].GetProperty("error").GetString() == "SceneChanged" &&
                      evs[2].GetProperty("outcomeUncertain").GetBoolean() &&
                      evs[2].GetProperty("observation").GetProperty("frameId").GetGuid() == srcFrameId &&
                      evs[2].GetProperty("observation").GetProperty("validationFrames").ValueKind == JsonValueKind.Null &&
                      evs[2].GetProperty("observation").GetProperty("timeRejection").GetProperty("signedAge100ns").ValueKind == JsonValueKind.Null,
                    "Event 3 CallerReturned/Observation/Unknown fields mismatch");
                // Event 4: WorkCompleted distinct from CallerReturned, outcomeUncertain null (unknown)
                Check(evs[3].GetProperty("kind").GetString() == "WorkCompleted" &&
                      evs[3].GetProperty("status").GetString() == "Failed" &&
                      evs[3].GetProperty("outcomeUncertain").ValueKind == JsonValueKind.Null,
                    "Event 4 WorkCompleted mismatch");
                // Event 5: CleanupFailed
                Check(evs[4].GetProperty("kind").GetString() == "CleanupFailed" &&
                      evs[4].GetProperty("reason").GetString() == "WindowClosed",
                    "Event 5 CleanupFailed mismatch");
            }

            var bizHuman = await RunCliAsync(
                "trace", "inspect",
                "--root", bizRoot,
                "--session", bizSession.ToString(),
                "--trace", bizTrace.ToString());
            Check(bizHuman.ExitCode == 0 && string.IsNullOrEmpty(bizHuman.StdErr) &&
                  bizHuman.StdOut.Contains("Trace Integrity: Valid (complete=true") &&
                  bizHuman.StdOut.Contains("Run: unknown") &&
                  bizHuman.StdOut.Contains("succeeded=false") &&
                  bizHuman.StdOut.Contains("auth=Denied(required=input.click rev=unknown missing=input.click)") &&
                  bizHuman.StdOut.Contains("obs=NotCollected val=Absent") &&
                  bizHuman.StdOut.Contains($"srcFrame={srcFrameId}") &&
                  bizHuman.StdOut.Contains("valFrames=unknown") &&
                  bizHuman.StdOut.Contains("outcomeUncertain=true") &&
                  bizHuman.StdOut.Contains("[WorkCompleted]") &&
                  bizHuman.StdOut.Contains("outcomeUncertain=unknown") &&
                  bizHuman.StdOut.Contains("[CleanupFailed]"),
                $"Valid failure trace human output mismatch:\n{bizHuman.StdOut}");

            var unkHuman = await RunCliAsync(
                "trace", "inspect",
                "--root", bizRoot,
                "--session", bizSession.ToString(),
                "--trace", bizUnknownCleanupTrace.ToString());
            Check(unkHuman.ExitCode == 0 && unkHuman.StdOut.Contains("succeeded=unknown"),
                $"unknown cleanupSucceeded should render as unknown:\n{unkHuman.StdOut}");
        }

        return checks;
    }

    private static byte[] EncodeEnvelope<T>(T value)
    {
        JsonElement payload = JsonSerializer.SerializeToElement(value, StoreJson);
        string checksum = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, StoreJson)));
        return JsonSerializer.SerializeToUtf8Bytes(new { checksum, payload }, StoreJson);
    }

    private static T DecodeEnvelope<T>(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.GetProperty("payload").Deserialize<T>(StoreJson)
            ?? throw new InvalidDataException("Null envelope payload");
    }

    private static async Task WriteSyntheticTraceAsync(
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
            RecordingClosed: true,
            Incomplete: false,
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

    private static Dictionary<string, (long Length, string Sha256)> SnapshotDirectory(string dir)
    {
        var map = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, path);
            byte[] bytes = File.ReadAllBytes(path);
            map[rel] = (bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        return map;
    }

    private static bool SnapshotsEqual(
        Dictionary<string, (long Length, string Sha256)> a,
        Dictionary<string, (long Length, string Sha256)> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var bv) || bv != v) return false;
        return true;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(source))
            CopyDirectory(sub, Path.Combine(destination, Path.GetFileName(sub)));
    }
}
