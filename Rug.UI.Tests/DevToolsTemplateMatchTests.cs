using System.Reflection;
using System.Runtime.InteropServices;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Rug.UI.Helpers;
using Rug.UI.Models;
using Rug.UI.ViewModels;

internal static class DevToolsTemplateMatchTests
{
    public static async Task RunAsync()
    {
        TestThresholdParsing();
        await TestValidationOutcomesAndLimitsAsync();
        await TestTemplatePickerFaultHandlingAndFencingAsync();
        await TestConditionInvalidationSerializationAndLateReturnsAsync();
        await TestLifecycleInvalidationAndShutdownDrainAsync();
        Console.WriteLine("DevTools template-matching, validation, picker fault handling, single-concurrency serialization, late-return fencing, and shutdown-drain tests passed.");
    }

    private static void TestThresholdParsing()
    {
        Check(DevToolsFreezeRoi.TryParseThreshold("0", out float t0, out _) && t0 == 0f, "threshold 0");
        Check(DevToolsFreezeRoi.TryParseThreshold("0.8", out float t8, out _) && Math.Abs(t8 - 0.8f) < 1e-6f, "threshold 0.8");
        Check(DevToolsFreezeRoi.TryParseThreshold(" 1.0 ", out float t1, out _) && t1 == 1f, "threshold 1.0");

        foreach (string? bad in new[] { null, "", "   ", "-0.01", "1.01", "NaN", "Infinity", "-Infinity", "abc", "0.8.1" })
        {
            Check(!DevToolsFreezeRoi.TryParseThreshold(bad, out _, out string? err) && !string.IsNullOrWhiteSpace(err),
                $"expected threshold rejection for '{bad}'");
        }
    }

    private static async Task TestValidationOutcomesAndLimitsAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b02-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var matcher = new ControlledTemplateMatchService();
            var (vm, _, _) = CreateFrozenViewModel(matcher, frameWidth: 200, frameHeight: 150);

            string validTemplate = Path.Combine(tempDir, "valid-24x18.png");
            CapturedFrame tmplFrame = CreatePatternFrame(24, 18, seed: 5);
            await FramePngEncoder.WritePngAtomicallyAsync(validTemplate, tmplFrame);

            // 1. Missing template path -> InvalidInput
            vm.MatchTemplatePath = "";
            DevToolsMatchOutcome emptyPath = await vm.RunTemplateMatchAsync();
            Check(emptyPath.Kind == DevToolsMatchOutcomeKind.InvalidInput && vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.InvalidInput,
                $"empty template path must be InvalidInput: {emptyPath}");
            Check(matcher.CallCount == 0, "native matcher must not run on empty template");

            // 2. Invalid threshold -> InvalidInput
            vm.MatchTemplatePath = validTemplate;
            vm.MatchThresholdText = "1.5";
            DevToolsMatchOutcome badThresh = await vm.RunTemplateMatchAsync();
            Check(badThresh.Kind == DevToolsMatchOutcomeKind.InvalidInput, $"threshold 1.5 must be InvalidInput: {badThresh}");
            vm.MatchThresholdText = "NaN";
            DevToolsMatchOutcome nanThresh = await vm.RunTemplateMatchAsync();
            Check(nanThresh.Kind == DevToolsMatchOutcomeKind.InvalidInput, $"NaN threshold must be InvalidInput: {nanThresh}");
            vm.MatchThresholdText = "0.8";

            // 3. ROI mode without ROI -> InvalidInput
            vm.MatchUseSelectedRoi = true;
            DevToolsMatchOutcome noRoi = await vm.RunTemplateMatchAsync();
            Check(noRoi.Kind == DevToolsMatchOutcomeKind.InvalidInput, $"ROI mode without ROI must be InvalidInput: {noRoi}");

            // 4. Template larger than selected ROI -> InvalidInput (without native call)
            Check(vm.SetSelectedRoi(new Rect(10, 10, 12, 12)), "set small ROI");
            DevToolsMatchOutcome tmplBigger = await vm.RunTemplateMatchAsync();
            Check(tmplBigger.Kind == DevToolsMatchOutcomeKind.InvalidInput && matcher.CallCount == 0,
                $"template larger than ROI must be InvalidInput: {tmplBigger}");

            // 5. Corrupt PNG file -> InvalidInput (without native call)
            vm.MatchUseSelectedRoi = false;
            string corruptPath = Path.Combine(tempDir, "corrupt.png");
            await File.WriteAllTextAsync(corruptPath, "not-a-valid-png");
            vm.MatchTemplatePath = corruptPath;
            DevToolsMatchOutcome corruptOut = await vm.RunTemplateMatchAsync();
            Check(corruptOut.Kind == DevToolsMatchOutcomeKind.InvalidInput && matcher.CallCount == 0,
                $"corrupt PNG must be InvalidInput without calling native: {corruptOut}");

            // 6. Oversized file limit -> InvalidInput (without native call)
            vm.TemplateValidationLimits = new PngValidationLimits(64, 8192, 16_777_216, 67_108_864);
            vm.MatchTemplatePath = validTemplate;
            DevToolsMatchOutcome oversizedFile = await vm.RunTemplateMatchAsync();
            Check(oversizedFile.Kind == DevToolsMatchOutcomeKind.InvalidInput && matcher.CallCount == 0,
                $"oversized template file must be InvalidInput: {oversizedFile}");
            vm.TemplateValidationLimits = PngValidationLimits.Default;

            // 7. Oversized pixel dimensions limit -> InvalidInput
            vm.TemplateValidationLimits = new PngValidationLimits(16_777_216, 16, 16_777_216, 67_108_864);
            vm.MatchTemplatePath = validTemplate; // 24x18 > maxDim 16
            DevToolsMatchOutcome oversizedPixels = await vm.RunTemplateMatchAsync();
            Check(oversizedPixels.Kind == DevToolsMatchOutcomeKind.InvalidInput && matcher.CallCount == 0,
                $"oversized template dimensions must be InvalidInput: {oversizedPixels}");
            vm.TemplateValidationLimits = PngValidationLimits.Default;

            // 8. Missing file & directory path -> InvalidInput; IO read failure (locked file) -> Failed
            vm.MatchTemplatePath = Path.Combine(tempDir, "does-not-exist.png");
            DevToolsMatchOutcome missingOut = await vm.RunTemplateMatchAsync();
            Check(missingOut.Kind == DevToolsMatchOutcomeKind.InvalidInput &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.InvalidInput &&
                  vm.MatchStatusText.StartsWith("输入无效", StringComparison.Ordinal) &&
                  matcher.CallCount == 0,
                $"missing template must be InvalidInput: {missingOut}");

            vm.MatchTemplatePath = tempDir;
            DevToolsMatchOutcome dirOut = await vm.RunTemplateMatchAsync();
            Check(dirOut.Kind == DevToolsMatchOutcomeKind.InvalidInput &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.InvalidInput &&
                  vm.MatchStatusText.StartsWith("输入无效", StringComparison.Ordinal) &&
                  matcher.CallCount == 0,
                $"directory template must be InvalidInput: {dirOut}");

            string lockedPath = Path.Combine(tempDir, "locked.png");
            File.Copy(validTemplate, lockedPath, overwrite: true);
            using (var exclusiveLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                vm.MatchTemplatePath = lockedPath;
                DevToolsMatchOutcome ioFailOut = await vm.RunTemplateMatchAsync();
                Check(ioFailOut.Kind == DevToolsMatchOutcomeKind.Failed &&
                      vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.Failed &&
                      vm.MatchStatusText.StartsWith("匹配失败", StringComparison.Ordinal) &&
                      matcher.CallCount == 0,
                    $"locked file IO failure must be Failed: {ioFailOut}");
            }

            // 9. NoMatch outcome (valid run, 0 hits)
            vm.MatchTemplatePath = validTemplate;
            matcher.NextHandler = (frame, bytes, roi, threshold, _) =>
            {
                Check(bytes.Length > 33, "validated PNG bytes must be passed");
                Rect eff = roi ?? new Rect(0, 0, frame.Width, frame.Height);
                return Task.FromResult(new TemplateMatchFileReport(frame.Width, frame.Height, eff, Array.Empty<TemplateMatchResult>(), false));
            };
            DevToolsMatchOutcome noMatch = await vm.RunTemplateMatchAsync();
            Check(noMatch.Kind == DevToolsMatchOutcomeKind.NoMatch &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.NoMatch &&
                  vm.MatchResults.Count == 0 &&
                  vm.MatchStatusText.Contains("未命中"),
                $"expected NoMatch: {noMatch}");

            // 10. Matched (FullFrame & non-zero ROI) + overlay event
            int overlayEvents = 0;
            IReadOnlyList<TemplateMatchResult>? lastOverlayHits = null;
            vm.MatchResultsChanged += (_, hits) => { overlayEvents++; lastOverlayHits = hits; };

            var roi = new Rect(40, 30, 100, 80);
            Check(vm.SetSelectedRoi(roi), "set search ROI");
            vm.MatchUseSelectedRoi = true;
            matcher.NextHandler = (frame, _, reqRoi, threshold, _) =>
            {
                Check(reqRoi == roi && Math.Abs(threshold - 0.8f) < 1e-6f, "pinned ROI/threshold mismatch");
                var hit = new TemplateMatchResult(72, 54, 0.9992) { Width = 24, Height = 18 };
                return Task.FromResult(new TemplateMatchFileReport(frame.Width, frame.Height, reqRoi!.Value, [hit], false));
            };
            DevToolsMatchOutcome matchedRoi = await vm.RunTemplateMatchAsync();
            Check(matchedRoi.Kind == DevToolsMatchOutcomeKind.Matched &&
                  vm.MatchResults.Count == 1 &&
                  vm.CurrentMatchHits.Count == 1 &&
                  vm.CurrentMatchHits[0].X == 72 &&
                  vm.CurrentMatchHits[0].Y == 54 &&
                  vm.CurrentMatchHits[0].Width == 24 &&
                  vm.CurrentMatchHits[0].Height == 18 &&
                  lastOverlayHits is { Count: 1 } &&
                  overlayEvents > 0 &&
                  string.IsNullOrEmpty(vm.MatchLimitWarningText),
                $"expected Matched ROI hit: {matchedRoi}");

            // 11. Result ceiling (64 hits) -> explicit limit warning
            var hits64 = Enumerable.Range(0, ITemplateMatchService.ResultCapacity)
                .Select(i => new TemplateMatchResult(i, 10, 0.95) { Width = 24, Height = 18 })
                .ToArray();
            matcher.NextHandler = (frame, _, reqRoi, _, _) =>
                Task.FromResult(new TemplateMatchFileReport(frame.Width, frame.Height, reqRoi ?? new Rect(0, 0, frame.Width, frame.Height), hits64, true));
            DevToolsMatchOutcome capOut = await vm.RunTemplateMatchAsync();
            Check(capOut.Kind == DevToolsMatchOutcomeKind.Matched &&
                  capOut.ReachedResultLimit &&
                  vm.MatchResults.Count == 64 &&
                  vm.MatchLimitWarningText.Contains("64") &&
                  vm.MatchStatusText.Contains("上限"),
                $"expected 64-result cap warning: status='{vm.MatchStatusText}' warn='{vm.MatchLimitWarningText}'");

            // 12. Native failure (DllNotFoundException) -> Failed & IsMatching resets
            matcher.NextHandler = (_, _, _, _, _) => Task.FromException<TemplateMatchFileReport>(new DllNotFoundException("Rug.Core.dll missing"));
            DevToolsMatchOutcome failOut = await vm.RunTemplateMatchAsync();
            Check(failOut.Kind == DevToolsMatchOutcomeKind.Failed &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.Failed &&
                  !vm.IsMatching &&
                  vm.MatchStatusText.Contains("匹配失败"),
                $"expected native failure: {failOut}");

            Check((await vm.ShutdownAsync()).Count == 0, "validation test shutdown");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestTemplatePickerFaultHandlingAndFencingAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b02-picker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var matcher = new ControlledTemplateMatchService();
            var (vm, _, _) = CreateFrozenViewModel(matcher, frameWidth: 200, frameHeight: 150);

            string tmplA = Path.Combine(tempDir, "a.png");
            string tmplB = Path.Combine(tempDir, "b.png");
            await FramePngEncoder.WritePngAtomicallyAsync(tmplA, CreatePatternFrame(20, 16, seed: 11));
            await FramePngEncoder.WritePngAtomicallyAsync(tmplB, CreatePatternFrame(20, 16, seed: 12));

            // Produce an initial hit so we verify failure clears stale hits without wiping MatchTemplatePath.
            vm.MatchTemplatePath = tmplA;
            matcher.NextHandler = (frame, _, _, _, _) =>
                Task.FromResult(new TemplateMatchFileReport(
                    frame.Width, frame.Height, new Rect(0, 0, frame.Width, frame.Height),
                    [new TemplateMatchResult(10, 12, 0.99) { Width = 20, Height = 16 }], false));
            DevToolsMatchOutcome initialHit = await vm.RunTemplateMatchAsync();
            Check(initialHit.Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1, "initial hit before picker fault");

            // 1. Controlled COMException (0x80004005, elevated Windows.Storage.Pickers failure) must never escape.
            bool ok1 = await vm.BrowseTemplateAsync(() =>
                Task.FromException<string?>(new COMException("Unspecified error (elevated picker unavailable)", unchecked((int)0x80004005))));
            Check(!ok1 &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.Failed &&
                  vm.MatchStatusText.Contains("选择模板失败", StringComparison.Ordinal) &&
                  vm.MatchResults.Count == 0 &&
                  vm.MatchTemplatePath == tmplA,
                $"async picker COMException must be caught cleanly: status='{vm.MatchStatusText}', path='{vm.MatchTemplatePath}'");

            // 2. Synchronous exception thrown before Task creation must also be caught cleanly.
            bool ok2 = await vm.BrowseTemplateAsync(() =>
                throw new COMException("Sync COM failure", unchecked((int)0x80004005)));
            Check(!ok2 &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.Failed &&
                  vm.MatchStatusText.Contains("选择模板失败", StringComparison.Ordinal),
                $"sync picker COMException must be caught cleanly: status='{vm.MatchStatusText}'");

            // 3. Manual path matching still works immediately after a picker failure.
            DevToolsMatchOutcome manualAfterFault = await vm.RunTemplateMatchAsync();
            Check(manualAfterFault.Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1,
                $"manual match after picker fault must succeed: {manualAfterFault}");

            // 4. Picker cancel (null) preserves existing path and match results.
            bool okCancel = await vm.BrowseTemplateAsync(() => Task.FromResult<string?>(null));
            Check(!okCancel && vm.MatchTemplatePath == tmplA && vm.MatchResults.Count == 1,
                "picker cancel must preserve existing template path and hits");

            // 5. Valid selection updates path and invalidates prior hits.
            bool okPicked = await vm.BrowseTemplateAsync(() => Task.FromResult<string?>(tmplB));
            Check(okPicked && vm.MatchTemplatePath == tmplB && vm.MatchResults.Count == 0,
                "valid picker selection must update path and clear prior hits");

            // 6. Stale picker failure or completion after ClearFreezeState/unfreeze must be ignored.
            var pendingFail = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> staleFailTask = vm.BrowseTemplateAsync(() => pendingFail.Task);
            vm.ClearFreezeState();
            pendingFail.SetException(new COMException("Late elevated failure", unchecked((int)0x80004005)));
            bool okStaleFail = await staleFailTask;
            Check(!okStaleFail &&
                  vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.None &&
                  string.IsNullOrEmpty(vm.MatchStatusText),
                $"stale picker failure must not overwrite cleared state: kind={vm.MatchOutcomeKind}, status='{vm.MatchStatusText}'");

            Check((await vm.ShutdownAsync()).Count == 0, "picker test shutdown");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestConditionInvalidationSerializationAndLateReturnsAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b02-conc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var matcher = new ControlledTemplateMatchService();
            var (vm, _, _) = CreateFrozenViewModel(matcher, frameWidth: 240, frameHeight: 180);

            string tmpl1 = Path.Combine(tempDir, "tmpl1.png");
            string tmpl2 = Path.Combine(tempDir, "tmpl2.png");
            await FramePngEncoder.WritePngAtomicallyAsync(tmpl1, CreatePatternFrame(24, 18, seed: 1));
            await FramePngEncoder.WritePngAtomicallyAsync(tmpl2, CreatePatternFrame(24, 18, seed: 2));

            // 1. Modifying template / threshold / scope / ROI immediately clears old results
            vm.MatchTemplatePath = tmpl1;
            matcher.NextHandler = (f, _, roi, _, _) =>
                Task.FromResult(new TemplateMatchFileReport(f.Width, f.Height, roi ?? new Rect(0, 0, f.Width, f.Height),
                    [new TemplateMatchResult(50, 40, 0.99) { Width = 24, Height = 18 }], false));
            Check((await vm.RunTemplateMatchAsync()).Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1, "initial match");

            vm.MatchThresholdText = "0.85";
            Check(vm.MatchResults.Count == 0 && vm.CurrentMatchHits.Count == 0 && vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.None,
                "changing threshold must clear old match results");

            Check((await vm.RunTemplateMatchAsync()).Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1, "match before template change");
            vm.MatchTemplatePath = tmpl2;
            Check(vm.MatchResults.Count == 0 && vm.CurrentMatchHits.Count == 0, "changing template must clear old match results");

            Check((await vm.RunTemplateMatchAsync()).Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1, "match before scope change");
            Check(vm.SetSelectedRoi(new Rect(20, 20, 120, 90)), "select ROI");
            vm.MatchUseSelectedRoi = true;
            Check(vm.MatchResults.Count == 0 && vm.CurrentMatchHits.Count == 0, "changing search scope must clear old match results");

            Check((await vm.RunTemplateMatchAsync()).Kind == DevToolsMatchOutcomeKind.Matched && vm.MatchResults.Count == 1, "match in ROI mode");
            Check(vm.SetSelectedRoi(new Rect(30, 25, 110, 85)), "change ROI in ROI mode");
            Check(vm.MatchResults.Count == 0 && vm.CurrentMatchHits.Count == 0, "changing ROI in ROI mode must clear old match results");

            // 2. Pending match + modify condition + start new match ->
            //    strictly 1 native match at a time, late Match #1 discarded, Match #2 succeeds!
            vm.MatchUseSelectedRoi = false;
            var m1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var m1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var m2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int callIndex = 0;

            matcher.NextHandler = async (f, _, roi, threshold, _) =>
            {
                int myCall = Interlocked.Increment(ref callIndex);
                if (myCall == 1)
                {
                    m1Entered.TrySetResult();
                    // Simulate slow native OpenCV work that ignores cancellation until completion.
                    await m1Release.Task;
                    return new TemplateMatchFileReport(f.Width, f.Height, new Rect(0, 0, f.Width, f.Height),
                        [new TemplateMatchResult(10, 10, 0.82) { Width = 24, Height = 18 }], false);
                }

                m2Entered.TrySetResult();
                return new TemplateMatchFileReport(f.Width, f.Height, new Rect(0, 0, f.Width, f.Height),
                    [new TemplateMatchResult(120, 80, 0.995) { Width = 24, Height = 18 }], false);
            };

            Task<DevToolsMatchOutcome> match1Task = vm.RunTemplateMatchAsync();
            await m1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(vm.IsMatching, "Match #1 should be active");

            // Modify threshold while Match #1 is pending -> invalidates Match #1 and unlocks new request.
            vm.MatchThresholdText = "0.9";
            Check(!vm.IsMatching && vm.MatchResults.Count == 0, "modifying condition during pending match must clear state");

            // Launch Match #2 while Match #1 is still inside native work.
            Task<DevToolsMatchOutcome> match2Task = vm.RunTemplateMatchAsync();
            await Task.Delay(80);
            Check(!m2Entered.Task.IsCompleted && matcher.MaxConcurrent == 1,
                $"Match #2 entered native work concurrently with Match #1! maxConcurrent={matcher.MaxConcurrent}");

            // Release Match #1 -> its stale hit (10,10) must be discarded; Match #2 runs next and publishes (120,80).
            m1Release.SetResult();
            DevToolsMatchOutcome res1 = await match1Task.WaitAsync(TimeSpan.FromSeconds(3));
            DevToolsMatchOutcome res2 = await match2Task.WaitAsync(TimeSpan.FromSeconds(3));

            Check(res1.Kind == DevToolsMatchOutcomeKind.Stale, $"late Match #1 must return Stale, got {res1}");
            Check(res2.Kind == DevToolsMatchOutcomeKind.Matched, $"Match #2 must succeed, got {res2}");
            Check(matcher.MaxConcurrent == 1, $"native concurrency exceeded 1: {matcher.MaxConcurrent}");
            Check(vm.CurrentMatchHits.Count == 1 && vm.CurrentMatchHits[0].X == 120 && vm.CurrentMatchHits[0].Y == 80,
                "Match #1 stale hit leaked or Match #2 hit missing");
            Check(!vm.IsMatching, "IsMatching should reset after Match #2 finishes");

            Check((await vm.ShutdownAsync()).Count == 0, "concurrency test shutdown");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestLifecycleInvalidationAndShutdownDrainAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b02-life-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var matcher = new ControlledTemplateMatchService();
            var (vm, capture, spy) = CreateFrozenViewModel(matcher, frameWidth: 200, frameHeight: 150);

            string tmplPath = Path.Combine(tempDir, "tmpl.png");
            await FramePngEncoder.WritePngAtomicallyAsync(tmplPath, CreatePatternFrame(24, 18, seed: 3));
            vm.MatchTemplatePath = tmplPath;

            // Helper to start a blocked match and verify late return is discarded after a lifecycle transition.
            async Task VerifyLateMatchDiscardedAfterAsync(string label, Func<Task> lifecycleAction, bool refreezeAfter)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                matcher.NextHandler = async (f, _, roi, _, _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                    return new TemplateMatchFileReport(f.Width, f.Height, roi ?? new Rect(0, 0, f.Width, f.Height),
                        [new TemplateMatchResult(15, 25, 0.98) { Width = 24, Height = 18 }], false);
                };

                Task<DevToolsMatchOutcome> pending = vm.RunTemplateMatchAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await lifecycleAction();
                release.SetResult();
                DevToolsMatchOutcome outcome = await pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(outcome.Kind == DevToolsMatchOutcomeKind.Stale, $"{label}: late match must return Stale, got {outcome}");
                Check(vm.CurrentMatchHits.Count == 0 && vm.MatchResults.Count == 0 && vm.MatchOutcomeKind == DevToolsMatchOutcomeKind.None,
                    $"{label}: stale match repopulated UI results");

                if (refreezeAfter)
                {
                    CapturedFrame nextFrame = CreatePatternFrame(200, 150, seed: 21);
                    capture.NextFrame = nextFrame;
                    if (!vm.IsPreviewRunning)
                    {
                        await vm.StartPreviewAsync();
                    }
                    Check(vm.RecordDisplayedFrame(new PreviewFrame(nextFrame, Array.Empty<OcrTextBlock>(), vm.PreviewSessionGeneration, vm.BoundWindow!.Hwnd)),
                        $"{label}: record frame before refreeze");
                    Check(vm.FreezeDisplayedFrame(), $"{label}: refreeze");
                }
            }

            // 1. Resume preview invalidates pending match
            await VerifyLateMatchDiscardedAfterAsync("resume", () => vm.ResumePreviewAsync(), refreezeAfter: true);

            // 2. Rebind window invalidates pending match
            await VerifyLateMatchDiscardedAfterAsync("rebind", async () =>
            {
                spy.CurrentWindow = new WindowInfo(0x2002, "Window-2", "w2.exe", 200, 150, 1.0, 200, 150, "DISPLAY1", 0, 0, 1920, 1080);
                await vm.BindCurrentWindowCommand.ExecuteAsync(null);
            }, refreezeAfter: true);

            // 3. Leave page invalidates pending match
            await VerifyLateMatchDiscardedAfterAsync("leave-page", () => vm.OnPageUnloadedAsync(), refreezeAfter: true);

            // 4. Host close (ShutdownAsync) invalidates pending match AND waits for actual native work to drain!
            var shutdownEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shutdownRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool cleanedTemp = false;
            matcher.NextHandler = async (f, _, roi, _, _) =>
            {
                shutdownEntered.TrySetResult();
                try
                {
                    await shutdownRelease.Task;
                    return new TemplateMatchFileReport(f.Width, f.Height, roi ?? new Rect(0, 0, f.Width, f.Height),
                        [new TemplateMatchResult(5, 5, 0.99) { Width = 24, Height = 18 }], false);
                }
                finally
                {
                    cleanedTemp = true;
                }
            };

            Task<DevToolsMatchOutcome> closingMatch = vm.RunTemplateMatchAsync();
            await shutdownEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task<IReadOnlyList<string>> shutdownTask = vm.ShutdownAsync();
            await Task.Delay(60);
            Check(!shutdownTask.IsCompleted && !cleanedTemp,
                "ShutdownAsync completed before active native template match finished and cleaned resources");

            shutdownRelease.SetResult();
            IReadOnlyList<string> shutdownErrors = await shutdownTask.WaitAsync(TimeSpan.FromSeconds(3));
            DevToolsMatchOutcome closingOutcome = await closingMatch.WaitAsync(TimeSpan.FromSeconds(3));
            Check(shutdownErrors.Count == 0 && cleanedTemp && closingOutcome.Kind == DevToolsMatchOutcomeKind.Stale,
                $"shutdown drain failed: errors={shutdownErrors.Count} cleaned={cleanedTemp} outcome={closingOutcome}");
            Check(vm.CurrentMatchHits.Count == 0 && vm.MatchResults.Count == 0,
                "shutdown leaked stale match results");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static (DevToolsViewModel Vm, SimpleCapture Capture, SimpleSpy Spy) CreateFrozenViewModel(
        ITemplateMatchService matcher, int frameWidth, int frameHeight)
    {
        var capture = new SimpleCapture();
        var spy = new SimpleSpy
        {
            CurrentWindow = new WindowInfo(0x1001, "Window-1", "w1.exe", frameWidth, frameHeight, 1.0, frameWidth, frameHeight, "DISPLAY1", 0, 0, 1920, 1080)
        };
        var vm = new DevToolsViewModel(
            capture,
            spy,
            new SimpleOcr(),
            DispatchProxy.Create<IInputService, ShutdownTests.Unused>(),
            new InputArbiter(),
            DispatchProxy.Create<IInputInterventionCoordinator, ShutdownTests.Unused>(),
            matcher)
        {
            IsOcrOverlayEnabled = false,
            BoundWindow = spy.CurrentWindow,
        };
        CapturedFrame frame = CreatePatternFrame(frameWidth, frameHeight, seed: 11);
        capture.NextFrame = frame;
        Check(vm.RecordDisplayedFrame(new PreviewFrame(frame, Array.Empty<OcrTextBlock>(), vm.PreviewSessionGeneration, spy.CurrentWindow.Hwnd)),
            "record initial displayed frame");
        Check(vm.FreezeDisplayedFrame(), "freeze initial frame");
        return (vm, capture, spy);
    }

    private static CapturedFrame CreatePatternFrame(int width, int height, int seed)
    {
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 4;
                pixels[p + 0] = (byte)((x * 3 + seed) & 0xFF);
                pixels[p + 1] = (byte)((y * 5 + seed * 2) & 0xFF);
                pixels[p + 2] = (byte)(((x ^ y) + seed * 7) & 0xFF);
                pixels[p + 3] = 255;
            }
        }
        return new CapturedFrame(pixels, width, height, stride);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("DevToolsTemplateMatchTests failed: " + message);
    }

    private sealed class ControlledTemplateMatchService : ITemplateMatchService
    {
        private int _callCount;
        private int _currentConcurrent;
        private int _maxConcurrent;

        public int CallCount => Volatile.Read(ref _callCount);
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public Func<CapturedFrame, ReadOnlyMemory<byte>, Rect?, float, CancellationToken, Task<TemplateMatchFileReport>>? NextHandler { get; set; }

        public Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(
            string targetImagePath, string templateImagePath, float threshold = 0.8f, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(
            CapturedFrame frame, string templateImagePath, float threshold = 0.8f, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<TemplateMatchFileReport> MatchFrameWithTemplateBytesAsync(
            CapturedFrame frame, ReadOnlyMemory<byte> templateImagePng, Rect? roi = null, float threshold = 0.8f,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            int cur = Interlocked.Increment(ref _currentConcurrent);
            UpdateMax(ref _maxConcurrent, cur);
            try
            {
                if (NextHandler is null)
                {
                    Rect eff = roi ?? new Rect(0, 0, frame.Width, frame.Height);
                    return new TemplateMatchFileReport(frame.Width, frame.Height, eff, Array.Empty<TemplateMatchResult>(), false);
                }
                return await NextHandler(frame, templateImagePng, roi, threshold, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _currentConcurrent);
            }
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            int snapshot;
            while (candidate > (snapshot = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, candidate, snapshot) == snapshot)
                    return;
            }
        }
    }

    private sealed class SimpleCapture : ICaptureService
    {
        public bool IsCapturing { get; private set; }
        public CapturedFrame? NextFrame { get; set; }
        public Task StartAsync(nint hwnd, CancellationToken ct = default) { IsCapturing = true; return Task.CompletedTask; }
        public Task<CapturedFrame?> GrabFrameAsync(CancellationToken ct = default) => Task.FromResult(NextFrame);
        public Task StopAsync() { IsCapturing = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SimpleSpy : IWindowSpyService
    {
        public WindowInfo? CurrentWindow { get; set; }
        public WindowInfo? ResolveAtCurrentCursor() => CurrentWindow;
        public bool BringToFront(nint hwnd) => true;
        public bool TryGetClientSize(nint hwnd, out int width, out int height)
        {
            width = CurrentWindow?.ClientWidth ?? 200;
            height = CurrentWindow?.ClientHeight ?? 150;
            return true;
        }
        public PointInt CurrentCursorScreen() => new PointInt(10, 10);
        public PointInt? ClientPointUnderCursor(nint hwnd) => new PointInt(10, 10);
    }

    private sealed class SimpleOcr : IOcrService
    {
        public IReadOnlyList<string> ListPaddleModelIds() => Array.Empty<string>();
        public Task<IReadOnlyList<OcrTextBlock>> RecognizeAsync(
            string path, OcrEngineType engineType, string? modelId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OcrTextBlock>>(Array.Empty<OcrTextBlock>());
        public Task<IReadOnlyList<OcrTextBlock>> RecognizeFrameAsync(
            CapturedFrame frame, OcrEngineType engineType = OcrEngineType.WinRt, string? modelId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OcrTextBlock>>(Array.Empty<OcrTextBlock>());
    }
}
