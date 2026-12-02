using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
using Rug.UI.Helpers;
using Rug.UI.Models;
using Rug.UI.ViewModels;

internal static class DevToolsFreezeRoiTests
{
    public static async Task RunAsync()
    {
        TestGeometryAndRounding();
        await TestPngEncodingAndCroppingAsync();
        await TestFreezeSnapshotExportAndLifecycleAsync();
        await TestRebindDuringPendingPreviewStartAsync();
        await TestUnloadDuringRebindDrainAsync();
        await TestQueuedStartInvalidatedByUnloadAsync();
        Console.WriteLine("DevTools freeze-frame, ROI geometry, PNG export, startup-rebind fencing, switch-drain unload, queued-start unload, and callback fencing tests passed.");
    }

    private static void TestGeometryAndRounding()
    {
        // 1. Transform math: exact fit, pillarbox, letterbox
        Check(DevToolsFreezeRoi.TryComputePreviewTransform(800, 600, 400, 300, out double s1, out double ox1, out double oy1),
            "exact fit transform");
        Check(Math.Abs(s1 - 2.0) < 1e-9 && Math.Abs(ox1) < 1e-9 && Math.Abs(oy1) < 1e-9, "exact 2x fit");

        Check(DevToolsFreezeRoi.TryComputePreviewTransform(800, 300, 400, 300, out double s2, out double ox2, out double oy2),
            "pillarbox transform");
        Check(Math.Abs(s2 - 1.0) < 1e-9 && Math.Abs(ox2 - 200.0) < 1e-9 && Math.Abs(oy2) < 1e-9, "pillarbox offset");

        Check(DevToolsFreezeRoi.TryComputePreviewTransform(400, 600, 400, 300, out double s3, out double ox3, out double oy3),
            "letterbox transform");
        Check(Math.Abs(s3 - 1.0) < 1e-9 && Math.Abs(ox3) < 1e-9 && Math.Abs(oy3 - 150.0) < 1e-9, "letterbox offset");

        // 2. All 4 drag directions produce identical physical-pixel ROI across different preview sizes
        var expectedMarker = new Rect(120, 80, 48, 36);
        (double w, double h)[] containers = [(320, 200), (640, 480), (1111, 517), (400, 700)];
        foreach (var (cw, ch) in containers)
        {
            Check(DevToolsFreezeRoi.TryComputePreviewTransform(cw, ch, 400, 300, out double sc, out double ox, out double oy),
                $"container {cw}x{ch}");
            double x0 = ox + expectedMarker.X * sc;
            double y0 = oy + expectedMarker.Y * sc;
            double x1 = ox + (expectedMarker.X + expectedMarker.Width) * sc;
            double y1 = oy + (expectedMarker.Y + expectedMarker.Height) * sc;

            Rect? tlBr = DevToolsFreezeRoi.MapDragToFrameRect(x0, y0, x1, y1, cw, ch, 400, 300);
            Rect? brTl = DevToolsFreezeRoi.MapDragToFrameRect(x1, y1, x0, y0, cw, ch, 400, 300);
            Rect? trBl = DevToolsFreezeRoi.MapDragToFrameRect(x1, y0, x0, y1, cw, ch, 400, 300);
            Rect? blTr = DevToolsFreezeRoi.MapDragToFrameRect(x0, y1, x1, y0, cw, ch, 400, 300);

            Check(tlBr == expectedMarker, $"TL->BR mismatch on {cw}x{ch}: {tlBr}");
            Check(brTl == expectedMarker, $"BR->TL mismatch on {cw}x{ch}: {brTl}");
            Check(trBl == expectedMarker, $"TR->BL mismatch on {cw}x{ch}: {trBl}");
            Check(blTr == expectedMarker, $"BL->TR mismatch on {cw}x{ch}: {blTr}");
        }

        // 3. Out-of-bounds drag crossing pillarbox/letterbox margins clamps strictly into [0,W]x[0,H]
        Rect? clamped = DevToolsFreezeRoi.MapDragToFrameRect(-50, -30, 900, 700, 800, 300, 400, 300);
        Check(clamped == new Rect(0, 0, 400, 300), $"full-image clamp mismatch: {clamped}");

        Rect? partialMargin = DevToolsFreezeRoi.MapDragToFrameRect(100, 50, 250, 200, 800, 300, 400, 300);
        Check(partialMargin == new Rect(0, 50, 50, 150), $"left-pillarbox clamp mismatch: {partialMargin}");

        // 4. Zero-area drags (click, line, margin-only, invalid inputs) return null
        Check(DevToolsFreezeRoi.MapDragToFrameRect(300, 150, 300, 150, 800, 300, 400, 300) is null, "click must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(220, 150, 320, 150, 800, 300, 400, 300) is null, "horizontal line must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(220, 50, 220, 200, 800, 300, 400, 300) is null, "vertical line must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(10, 10, 190, 290, 800, 300, 400, 300) is null, "left pillarbox only must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(610, 10, 790, 290, 800, 300, 400, 300) is null, "right pillarbox only must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(10, 10, 390, 140, 400, 600, 400, 300) is null, "top letterbox only must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(double.NaN, 0, 100, 100, 400, 300, 400, 300) is null, "NaN must be null");
        Check(DevToolsFreezeRoi.MapDragToFrameRect(0, 0, 100, 100, 0, 300, 400, 300) is null, "zero container must be null");

        // 5. MidpointRounding.AwayFromZero verification (10.5 -> 11, 20.5 -> 21 => width = 10)
        Rect? mid = DevToolsFreezeRoi.MapDragToFrameRect(10.5, 20.5, 20.5, 35.5, 400, 300, 400, 300);
        Check(mid == new Rect(11, 21, 10, 15), $"midpoint rounding mismatch: {mid}");

        // 6. CLI formatting
        Check(DevToolsFreezeRoi.FormatRoiValue(expectedMarker) == "120,80,48,36", "ROI value format");
        Check(DevToolsFreezeRoi.FormatCliRoiArgument(expectedMarker) == "--roi 120,80,48,36", "CLI --roi format");
        Check(DevToolsFreezeRoi.FormatRoiSummary(expectedMarker) == "x=120, y=80, width=48, height=36", "ROI summary format");
        Check(DevToolsFreezeRoi.FormatRoiSummary(null).Contains("未框选"), "empty ROI summary");
    }

    private static async Task TestPngEncodingAndCroppingAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b01-png-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Non-packed stride (extra 16 bytes padding per row)
            CapturedFrame frame = CreatePatternFrame(120, 90, stridePadding: 16, seed: 7);
            var roi = new Rect(30, 20, 24, 18);

            // Verify CloneFrame detaches memory
            CapturedFrame clone = FramePngEncoder.CloneFrame(frame);
            byte originalByte = frame.Pixels[0];
            frame.Pixels[0] ^= 0xFF;
            Check(clone.Pixels[0] == originalByte, "CloneFrame must not alias source Pixels");
            frame.Pixels[0] = originalByte;

            string fullPath = Path.Combine(tempDir, "full.png");
            string cropPath = Path.Combine(tempDir, "crop.png");
            await FramePngEncoder.WritePngAtomicallyAsync(fullPath, frame);
            await FramePngEncoder.WritePngAtomicallyAsync(cropPath, frame, roi);

            // No temp files remain
            string[] files = Directory.GetFiles(tempDir);
            Check(files.Length == 2, $"expected 2 files, found {files.Length}");

            var (fw, fh, fRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(fullPath));
            Check(fw == 120 && fh == 90, $"full PNG size mismatch: {fw}x{fh}");
            AssertRgbaMatchesFrame(frame, new Rect(0, 0, 120, 90), fRgba);

            var (cw, ch, cRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(cropPath));
            Check(cw == 24 && ch == 18, $"crop PNG size mismatch: {cw}x{ch}");
            AssertRgbaMatchesFrame(frame, roi, cRgba);

            // Out-of-bounds crop rejected
            bool threw = false;
            try { _ = FramePngEncoder.Crop(frame, new Rect(110, 80, 20, 15)); }
            catch (ArgumentOutOfRangeException) { threw = true; }
            Check(threw, "out-of-bounds crop must throw ArgumentOutOfRangeException");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestFreezeSnapshotExportAndLifecycleAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b01-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new FakeCaptureService();
            var spy = new FakeWindowSpyService
            {
                CurrentWindow = new WindowInfo(0x1001, "Target-1", "target.exe", 400, 300, 1.0, 400, 300, "DISPLAY1", 0, 0, 1920, 1080)
            };
            var vm = new DevToolsViewModel(
                capture,
                spy,
                new FakeOcrService(),
                DispatchProxy.Create<IInputService, ShutdownTests.Unused>(),
                new InputArbiter(),
                DispatchProxy.Create<IInputInterventionCoordinator, ShutdownTests.Unused>())
            {
                IsOcrOverlayEnabled = false,
            };

            var frame1 = CreatePatternFrame(160, 120, stridePadding: 0, seed: 11);
            var frame2 = CreatePatternFrame(160, 120, stridePadding: 0, seed: 99);
            capture.NextFrame = frame1;

            // Bind window #1 and start preview
            await vm.BindCurrentWindowCommand.ExecuteAsync(null);
            Check(vm.BoundWindow?.Hwnd == 0x1001, "bound window #1");
            await vm.StartPreviewAsync();

            long session1 = vm.PreviewSessionGeneration;
            var ocrBoxes = new[] { new OcrTextBlock("MARKER", 0.99f, new Rect(10, 10, 40, 20)) };
            Check(vm.RecordDisplayedFrame(new PreviewFrame(frame1, ocrBoxes, session1)), "record displayed frame #1");
            Check(vm.CanFreeze, "CanFreeze should be true after frame displayed");

            // Freeze displayed frame
            Check(vm.FreezeDisplayedFrame(), "freeze displayed frame");
            Check(vm.IsFrozen && vm.FrozenSnapshot is not null, "frozen snapshot active");
            Check(!vm.CanFreeze && vm.CanResumePreview && !vm.CanTogglePreview, "freeze button state");

            long freezeGen1 = vm.FreezeGeneration;
            byte frozenPixel0Before = vm.FrozenSnapshot!.Frame.Pixels[0];

            // Mutate source frame1 pixels and feed frame2 while frozen -> snapshot MUST stay immutable!
            Array.Fill(frame1.Pixels, (byte)0xEE);
            capture.NextFrame = frame2;
            Check(!vm.RecordDisplayedFrame(new PreviewFrame(frame2, Array.Empty<OcrTextBlock>(), session1)),
                "incoming frame must be rejected while frozen");
            Check(vm.FrozenSnapshot.Frame.Pixels[0] == frozenPixel0Before, "frozen snapshot pixels mutated");
            Check(vm.FreezeGeneration == freezeGen1, "freeze generation changed unexpectedly");

            // Select ROI and verify CLI argument
            var roi = new Rect(40, 30, 32, 24);
            Check(vm.SetSelectedRoi(roi), "set valid ROI");
            Check(vm.SelectedRoi == roi && vm.CanExportRoi && vm.CanSaveFullFrame, "ROI state");
            Check(vm.RoiCliArgument == "--roi 40,30,32,24", $"unexpected CLI arg: {vm.RoiCliArgument}");

            // Export full frame and ROI -> verify exported pixels match immutable frame1 (NOT 0xEE / frame2)
            string fullOut = Path.Combine(tempDir, "frozen-full.png");
            string roiOut = Path.Combine(tempDir, "frozen-roi.png");
            DevToolsExportOutcome fullRes = await vm.ExportFullFrameAsync(_ => Task.FromResult<string?>(fullOut));
            Check(fullRes.Status == DevToolsExportStatus.Succeeded && fullRes.Width == 160 && fullRes.Height == 120,
                $"full export failed: {fullRes}");
            DevToolsExportOutcome roiRes = await vm.ExportSelectedRoiAsync(_ => Task.FromResult<string?>(roiOut));
            Check(roiRes.Status == DevToolsExportStatus.Succeeded && roiRes.Width == 32 && roiRes.Height == 24,
                $"ROI export failed: {roiRes}");

            CapturedFrame expectedFrame1 = CreatePatternFrame(160, 120, stridePadding: 0, seed: 11);
            var (ew, eh, fullRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(fullOut));
            Check(ew == 160 && eh == 120, "exported full PNG size");
            AssertRgbaMatchesFrame(expectedFrame1, new Rect(0, 0, 160, 120), fullRgba);

            var (rw, rh, roiRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(roiOut));
            Check(rw == 32 && rh == 24, "exported ROI PNG size");
            AssertRgbaMatchesFrame(expectedFrame1, roi, roiRgba);

            // Cancel save -> Canceled + clear status
            DevToolsExportOutcome cancelRes = await vm.ExportFullFrameAsync(_ => Task.FromResult<string?>(null));
            Check(cancelRes.Status == DevToolsExportStatus.Canceled && vm.ExportStatusText == "已取消保存。",
                $"cancel status mismatch: {cancelRes} / '{vm.ExportStatusText}'");

            // Write failure (directory path as target file) -> Failed + clear status + IsExporting reset
            DevToolsExportOutcome failRes = await vm.ExportFullFrameAsync(_ => Task.FromResult<string?>(tempDir));
            Check(failRes.Status == DevToolsExportStatus.Failed && vm.ExportStatusText.StartsWith("保存失败:", StringComparison.Ordinal),
                $"write failure mismatch: {failRes} / '{vm.ExportStatusText}'");
            Check(!vm.IsExporting, "IsExporting must reset after failure");

            // Callback fencing on ResumePreviewAsync
            var staleResumePicker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DevToolsExportOutcome> pendingResumeExport = vm.ExportSelectedRoiAsync(_ => staleResumePicker.Task);
            Check(vm.IsExporting, "export should be in flight while picker is open");

            await vm.ResumePreviewAsync();
            Check(!vm.IsFrozen && vm.FrozenSnapshot is null && vm.SelectedRoi is null && !vm.IsExporting,
                "ResumePreviewAsync must clear freeze, ROI, and active export flag");

            string staleResumeFile = Path.Combine(tempDir, "stale-after-resume.png");
            staleResumePicker.SetResult(staleResumeFile);
            DevToolsExportOutcome staleResumeRes = await pendingResumeExport;
            Check(staleResumeRes.Status == DevToolsExportStatus.Stale && !File.Exists(staleResumeFile),
                $"stale export after resume must be fenced: {staleResumeRes}");

            // Stale frame from old session1 must be rejected after resume
            Check(!vm.RecordDisplayedFrame(new PreviewFrame(frame2, Array.Empty<OcrTextBlock>(), session1)),
                "stale session1 frame must be rejected after resume");

            // Freeze again, then test callback fencing on Rebind
            long session2 = vm.PreviewSessionGeneration;
            Check(vm.RecordDisplayedFrame(new PreviewFrame(frame2, Array.Empty<OcrTextBlock>(), session2)), "record frame2");
            Check(vm.FreezeDisplayedFrame() && vm.SetSelectedRoi(new Rect(10, 10, 20, 20)), "re-freeze before rebind");

            var staleRebindPicker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DevToolsExportOutcome> pendingRebindExport = vm.ExportFullFrameAsync(_ => staleRebindPicker.Task);

            spy.CurrentWindow = new WindowInfo(0x2002, "Target-2", "target2.exe", 500, 400, 1.0, 500, 400, "DISPLAY1", 0, 0, 1920, 1080);
            await vm.BindCurrentWindowCommand.ExecuteAsync(null);
            Check(vm.BoundWindow?.Hwnd == 0x2002 && !vm.IsFrozen && vm.FrozenSnapshot is null && vm.SelectedRoi is null,
                "rebind must clear freeze and ROI");
            Check(!vm.RecordDisplayedFrame(new PreviewFrame(frame2, Array.Empty<OcrTextBlock>(), session2)),
                "stale session2 frame must be rejected after rebind");

            string staleRebindFile = Path.Combine(tempDir, "stale-after-rebind.png");
            staleRebindPicker.SetResult(staleRebindFile);
            DevToolsExportOutcome staleRebindRes = await pendingRebindExport;
            Check(staleRebindRes.Status == DevToolsExportStatus.Stale && !File.Exists(staleRebindFile),
                $"stale export after rebind must be fenced: {staleRebindRes}");

            // Freeze again, then test callback fencing on OnPageUnloadedAsync (leave page)
            long session3 = vm.PreviewSessionGeneration;
            Check(vm.RecordDisplayedFrame(new PreviewFrame(frame2, Array.Empty<OcrTextBlock>(), session3)), "record frame before unload");
            Check(vm.FreezeDisplayedFrame() && vm.SetSelectedRoi(new Rect(5, 5, 16, 16)), "freeze before unload");

            var staleUnloadPicker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DevToolsExportOutcome> pendingUnloadExport = vm.ExportSelectedRoiAsync(_ => staleUnloadPicker.Task);

            await vm.OnPageUnloadedAsync();
            Check(!vm.IsFrozen && vm.FrozenSnapshot is null && vm.SelectedRoi is null && !vm.IsPreviewRunning,
                "OnPageUnloadedAsync must clear freeze, ROI, and stop preview");

            string staleUnloadFile = Path.Combine(tempDir, "stale-after-unload.png");
            staleUnloadPicker.SetResult(staleUnloadFile);
            DevToolsExportOutcome staleUnloadRes = await pendingUnloadExport;
            Check(staleUnloadRes.Status == DevToolsExportStatus.Stale && !File.Exists(staleUnloadFile),
                $"stale export after leave page must be fenced: {staleUnloadRes}");

            // Shutdown drains cleanly with zero errors
            IReadOnlyList<string> shutdownErrors = await vm.ShutdownAsync();
            Check(shutdownErrors.Count == 0 && vm.IsClosing && !vm.IsFrozen &&
                  vm.FrozenSnapshot is null && vm.SelectedRoi is null && !vm.CanFreeze,
                $"shutdown errors or lingering state: [{string.Join(", ", shutdownErrors)}]");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestRebindDuringPendingPreviewStartAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rug-5b01-rebind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const nint hwndA = 0x1001;
            const nint hwndB = 0x1002;
            const byte blueA = 0xA1;
            const byte blueB = 0xB2;

            var capture = new BarrierTargetCaptureService(hwndA, blueA, hwndB, blueB);
            var spy = new FakeWindowSpyService
            {
                CurrentWindow = new WindowInfo(hwndA, "Window-A", "appA.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080)
            };
            var vm = new DevToolsViewModel(
                capture,
                spy,
                new FakeOcrService(),
                DispatchProxy.Create<IInputService, ShutdownTests.Unused>(),
                new InputArbiter(),
                DispatchProxy.Create<IInputInterventionCoordinator, ShutdownTests.Unused>())
            {
                IsOcrOverlayEnabled = false,
            };

            var bFirstDisplayed = new TaskCompletionSource<PreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            int staleAFramesPublished = 0;
            vm.FrameReady += (_, pf) =>
            {
                if (pf.TargetHwnd == hwndA || (pf.Frame.Pixels.Length >= 4 && pf.Frame.Pixels[0] == blueA))
                {
                    Interlocked.Increment(ref staleAFramesPublished);
                }

                if (vm.RecordDisplayedFrame(pf) && pf.TargetHwnd == hwndB)
                {
                    bFirstDisplayed.TrySetResult(pf);
                }
            };

            // 1. Bind A and start preview; StartAsync(A) suspends on barrier.
            await vm.BindCurrentWindowCommand.ExecuteAsync(null);
            Check(vm.BoundWindow?.Hwnd == hwndA, "bound window A");
            Task startATask = vm.StartPreviewAsync();
            await capture.AStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!startATask.IsCompleted && !vm.IsPreviewRunning, "start A should still be pending");

            // 2. While A's StartAsync is pending, rebind to B (must return immediately without deadlock).
            spy.CurrentWindow = new WindowInfo(hwndB, "Window-B", "appB.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080);
            await vm.BindCurrentWindowCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
            Check(!startATask.IsCompleted && vm.BoundWindow?.Hwnd == hwndB,
                "rebind B must complete while A start is pending and update BoundWindow");

            // Direct stale frame tagged with A cannot enter display, freeze, or export even at current generation.
            CapturedFrame syntheticA = CreateSolidFrame(32, 24, blue: blueA, green: 0x20, red: 0x30);
            Check(!vm.RecordDisplayedFrame(new PreviewFrame(syntheticA, Array.Empty<OcrTextBlock>(), vm.PreviewSessionGeneration, hwndA)),
                "stale frame with TargetHwnd A must be rejected while bound to B");
            Check(!vm.FreezeDisplayedFrame(), "freeze must fail when only stale A was attempted");

            // 3. Release A's StartAsync: A must be stopped without publishing/displaying any A frame,
            //    and capture must switch to B so B's first frame arrives, freezes, and exports cleanly.
            capture.ReleaseAStart.SetResult();
            await startATask.WaitAsync(TimeSpan.FromSeconds(3));
            PreviewFrame bFrame = await bFirstDisplayed.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Check(Volatile.Read(ref staleAFramesPublished) == 0,
                $"stale A frames leaked into FrameReady: {staleAFramesPublished}");
            Check(capture.ActiveHwnd == hwndB && capture.Stops >= 1,
                $"capture did not stop A and switch to B: active=0x{capture.ActiveHwnd:X} stops={capture.Stops}");
            Check(bFrame.TargetHwnd == hwndB && bFrame.Frame.Pixels[0] == blueB,
                "displayed first frame did not belong to window B");
            Check(vm.CanFreeze && vm.FreezeDisplayedFrame(), "B frame must be freezable");
            Check(vm.FrozenSnapshot is not null && vm.FrozenSnapshot.Frame.Pixels[0] == blueB,
                "frozen snapshot did not contain B pixels");

            var roi = new Rect(4, 4, 16, 12);
            Check(vm.SetSelectedRoi(roi), "select ROI on B snapshot");
            string fullOut = Path.Combine(tempDir, "rebind-b-full.png");
            string roiOut = Path.Combine(tempDir, "rebind-b-roi.png");
            DevToolsExportOutcome fullRes = await vm.ExportFullFrameAsync(_ => Task.FromResult<string?>(fullOut));
            DevToolsExportOutcome roiRes = await vm.ExportSelectedRoiAsync(_ => Task.FromResult<string?>(roiOut));
            Check(fullRes.Status == DevToolsExportStatus.Succeeded && roiRes.Status == DevToolsExportStatus.Succeeded,
                $"B export failed: full={fullRes} roi={roiRes}");

            var (_, _, fullRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(fullOut));
            var (_, _, roiRgba) = DecodeRgbaPng(await File.ReadAllBytesAsync(roiOut));
            // RGBA index 2 is Blue channel
            Check(fullRgba[2] == blueB && roiRgba[2] == blueB,
                $"exported PNGs did not contain window B blue channel (0x{blueB:X2}): full=0x{fullRgba[2]:X2} roi=0x{roiRgba[2]:X2}");

            // 4. Also verify leaving page while StartAsync is pending stops capture and emits zero frames.
            await vm.StopPreviewAsync();
            capture.ResetAStartBarrier();
            spy.CurrentWindow = new WindowInfo(hwndA, "Window-A", "appA.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080);
            await vm.BindCurrentWindowCommand.ExecuteAsync(null);
            Task startAgain = vm.StartPreviewAsync();
            await capture.AStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task unloadTask = vm.OnPageUnloadedAsync();
            capture.ReleaseAStart.SetResult();
            await Task.WhenAll(startAgain, unloadTask).WaitAsync(TimeSpan.FromSeconds(3));
            Check(!vm.IsPreviewRunning && !capture.IsCapturing && Volatile.Read(ref staleAFramesPublished) == 0,
                "pending start after leave-page must stop capture without publishing stale frames");

            IReadOnlyList<string> errors = await vm.ShutdownAsync();
            Check(errors.Count == 0, $"shutdown errors: [{string.Join(", ", errors)}]");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestUnloadDuringRebindDrainAsync()
    {
        const nint hwndA = 0x1001;
        const nint hwndB = 0x1002;
        const byte blueA = 0xA1;
        const byte blueB = 0xB2;

        var capture = new GrabBarrierCaptureService(hwndA, blueA, hwndB, blueB);
        var spy = new FakeWindowSpyService
        {
            CurrentWindow = new WindowInfo(hwndA, "Window-A", "appA.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080)
        };
        var vm = new DevToolsViewModel(
            capture,
            spy,
            new FakeOcrService(),
            DispatchProxy.Create<IInputService, ShutdownTests.Unused>(),
            new InputArbiter(),
            DispatchProxy.Create<IInputInterventionCoordinator, ShutdownTests.Unused>())
        {
            IsOcrOverlayEnabled = false,
        };

        int publishedFrames = 0;
        vm.FrameReady += (_, _) => Interlocked.Increment(ref publishedFrames);

        // 1. Bind A and start preview; wait until A is blocked inside GrabFrameAsync.
        await vm.BindCurrentWindowCommand.ExecuteAsync(null);
        await vm.StartPreviewAsync();
        await capture.AGrabEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(vm.IsPreviewRunning && capture.IsCapturing && capture.Starts == 1 && capture.Stops == 0,
            "A should be actively grabbing");

        // 2. Rebind to B while A is mid-grab -> RestartCaptureAsync cancels A's CTS and waits on _previewTask.
        spy.CurrentWindow = new WindowInfo(hwndB, "Window-B", "appB.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080);
        Task rebindTask = vm.BindCurrentWindowCommand.ExecuteAsync(null);
        await capture.AGrabCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!rebindTask.IsCompleted && !vm.IsPreviewRunning,
            "rebind should be draining A's in-flight GrabFrameAsync with IsPreviewRunning=false");

        // 3. Leave page while rebind is still waiting for A's in-flight grab to return.
        Task unloadTask = vm.OnPageUnloadedAsync();
        Check(!unloadTask.IsCompleted, "unload should wait for preview drain gate");

        // 4. Release A's in-flight grab -> A must be stopped, B must NOT be started, no frame published.
        capture.ReleaseAGrab.SetResult();
        await Task.WhenAll(rebindTask, unloadTask).WaitAsync(TimeSpan.FromSeconds(3));

        Check(!vm.IsPreviewRunning, "preview must remain stopped after unload");
        Check(!capture.IsCapturing && capture.ActiveHwnd == 0,
            $"A capture leaked after unload during switch drain: active=0x{capture.ActiveHwnd:X} isCapturing={capture.IsCapturing}");
        Check(capture.Stops == 1, $"expected StopAsync once for A, got {capture.Stops}");
        Check(capture.Starts == 1 && !capture.StartedHwnds.Contains(hwndB),
            $"B must not have been started after unload: starts={capture.Starts}");
        Check(Volatile.Read(ref publishedFrames) == 0 && !vm.HasDisplayedFrame && !vm.CanFreeze,
            $"stale A frame leaked during switch-drain unload: published={publishedFrames}");

        IReadOnlyList<string> errors = await vm.ShutdownAsync();
        Check(errors.Count == 0, $"shutdown errors: [{string.Join(", ", errors)}]");
    }

    private static async Task TestQueuedStartInvalidatedByUnloadAsync()
    {
        const nint hwndA = 0x1001;
        const nint hwndB = 0x1002;
        const byte blueA = 0xA1;
        const byte blueB = 0xB2;

        var capture = new GrabBarrierCaptureService(hwndA, blueA, hwndB, blueB);
        var spy = new FakeWindowSpyService
        {
            CurrentWindow = new WindowInfo(hwndA, "Window-A", "appA.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080)
        };
        var vm = new DevToolsViewModel(
            capture,
            spy,
            new FakeOcrService(),
            DispatchProxy.Create<IInputService, ShutdownTests.Unused>(),
            new InputArbiter(),
            DispatchProxy.Create<IInputInterventionCoordinator, ShutdownTests.Unused>())
        {
            IsOcrOverlayEnabled = false,
        };

        var bFrameDisplayedAfterReenter = new TaskCompletionSource<PreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        int publishedBeforeReenter = 0;
        bool reentered = false;
        vm.FrameReady += (_, pf) =>
        {
            if (!Volatile.Read(ref reentered))
            {
                Interlocked.Increment(ref publishedBeforeReenter);
                return;
            }
            if (vm.RecordDisplayedFrame(pf) && pf.TargetHwnd == hwndB)
            {
                bFrameDisplayedAfterReenter.TrySetResult(pf);
            }
        };

        // 1. Bind A and start preview; wait until A is blocked mid-grab.
        await vm.BindCurrentWindowCommand.ExecuteAsync(null);
        await vm.StartPreviewAsync();
        await capture.AGrabEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(vm.IsPreviewRunning && capture.Starts == 1 && capture.Stops == 0, "A should be grabbing");

        // 2. Rebind to B -> RestartCaptureAsync sets IsPreviewRunning=false and waits for A's in-flight grab.
        spy.CurrentWindow = new WindowInfo(hwndB, "Window-B", "appB.exe", 160, 120, 1.0, 160, 120, "DISPLAY1", 0, 0, 1920, 1080);
        Task rebindTask = vm.BindCurrentWindowCommand.ExecuteAsync(null);
        await capture.AGrabCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!rebindTask.IsCompleted && !vm.IsPreviewRunning, "rebind should be draining A");

        // 3. Click "开启实时预览" (TogglePreviewCommand) while rebind is draining -> queues StartPreviewAsync.
        Task queuedStartTask = vm.TogglePreviewCommand.ExecuteAsync(null);
        Check(!queuedStartTask.IsCompleted, "queued start should wait on preview gate");

        // 4. Leave page before A finishes draining -> must invalidate the queued start request!
        Task unloadTask = vm.OnPageUnloadedAsync();
        Check(!unloadTask.IsCompleted, "unload should wait on preview gate");

        // 5. Release A's in-flight grab -> A stops once, B starts zero times, zero frames published.
        capture.ReleaseAGrab.SetResult();
        await Task.WhenAll(rebindTask, queuedStartTask, unloadTask).WaitAsync(TimeSpan.FromSeconds(3));

        Check(!vm.IsPreviewRunning && !capture.IsCapturing && capture.ActiveHwnd == 0,
            $"unexpected active preview/capture after queued-start unload: running={vm.IsPreviewRunning} capturing={capture.IsCapturing} active=0x{capture.ActiveHwnd:X}");
        Check(capture.Stops == 1, $"expected A stopped once, got {capture.Stops}");
        Check(capture.Starts == 1 && !capture.StartedHwnds.Contains(hwndB),
            $"B must start zero times after queued-start unload: starts={capture.Starts}");
        Check(Volatile.Read(ref publishedBeforeReenter) == 0,
            $"stale frame published before re-enter: {publishedBeforeReenter}");

        // 6. Re-enter DevTools page and explicitly start preview -> B starts cleanly and renders/freezes.
        Volatile.Write(ref reentered, true);
        await vm.TogglePreviewCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
        PreviewFrame bFrame = await bFrameDisplayedAfterReenter.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(vm.IsPreviewRunning && capture.IsCapturing && capture.ActiveHwnd == hwndB && capture.Starts == 2,
            $"re-enter start preview did not activate B: running={vm.IsPreviewRunning} active=0x{capture.ActiveHwnd:X} starts={capture.Starts}");
        Check(bFrame.Frame.Pixels[0] == blueB && vm.CanFreeze && vm.FreezeDisplayedFrame(),
            "re-enter B first frame was not displayable/freezable");

        IReadOnlyList<string> errors = await vm.ShutdownAsync();
        Check(errors.Count == 0, $"shutdown errors: [{string.Join(", ", errors)}]");
    }

    private static CapturedFrame CreateSolidFrame(int width, int height, byte blue, byte green, byte red)
    {
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = blue;
            pixels[i + 1] = green;
            pixels[i + 2] = red;
            pixels[i + 3] = 255;
        }
        return new CapturedFrame(pixels, width, height, stride);
    }

    private static CapturedFrame CreatePatternFrame(int width, int height, int stridePadding, int seed)
    {
        int stride = width * 4 + stridePadding;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 4;
                pixels[p + 0] = (byte)((x * 3 + seed) & 0xFF);          // B
                pixels[p + 1] = (byte)((y * 5 + seed * 2) & 0xFF);      // G
                pixels[p + 2] = (byte)(((x ^ y) + seed * 7) & 0xFF);    // R
                pixels[p + 3] = 255;                                    // A
            }
        }
        return new CapturedFrame(pixels, width, height, stride);
    }

    private static (int Width, int Height, byte[] Rgba) DecodeRgbaPng(byte[] png)
    {
        byte[] sig = [137, 80, 78, 71, 13, 10, 26, 10];
        Check(png.Length > 33 && png.AsSpan(0, 8).SequenceEqual(sig), "invalid PNG signature");
        int pos = 8;
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            ReadOnlySpan<byte> data = png.AsSpan(pos + 8, len);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data[0..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..8]);
                Check(data[8] == 8 && data[9] == 6, "expected 8-bit RGBA PNG");
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            else if (type == "IEND")
            {
                break;
            }
            pos += 12 + len;
        }

        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        byte[] scanlines = raw.ToArray();
        int rowBytes = width * 4;
        Check(scanlines.Length == (rowBytes + 1) * height, "unexpected PNG raw scanline length");

        byte[] rgba = new byte[rowBytes * height];
        for (int y = 0; y < height; y++)
        {
            Check(scanlines[y * (rowBytes + 1)] == 0, "expected PNG filter 0");
            Buffer.BlockCopy(scanlines, y * (rowBytes + 1) + 1, rgba, y * rowBytes, rowBytes);
        }
        return (width, height, rgba);
    }

    private static void AssertRgbaMatchesFrame(CapturedFrame frame, Rect region, byte[] rgba)
    {
        Check(rgba.Length == region.Width * region.Height * 4, "decoded RGBA byte count");
        for (int y = 0; y < region.Height; y++)
        {
            int srcRow = (region.Y + y) * frame.Stride;
            int dstRow = y * region.Width * 4;
            for (int x = 0; x < region.Width; x++)
            {
                int sp = srcRow + (region.X + x) * 4;
                int dp = dstRow + x * 4;
                if (rgba[dp + 0] != frame.Pixels[sp + 2] ||
                    rgba[dp + 1] != frame.Pixels[sp + 1] ||
                    rgba[dp + 2] != frame.Pixels[sp + 0] ||
                    rgba[dp + 3] != frame.Pixels[sp + 3])
                {
                    throw new Exception($"Pixel mismatch at ({x},{y}) in region {region}.");
                }
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("DevToolsFreezeRoiTests failed: " + message);
    }

    private sealed class GrabBarrierCaptureService(nint hwndA, byte blueA, nint hwndB, byte blueB) : ICaptureService
    {
        public TaskCompletionSource AGrabEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AGrabCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseAGrab { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<nint> StartedHwnds { get; } = [];
        public bool IsCapturing { get; private set; }
        public nint ActiveHwnd { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }

        public Task StartAsync(nint hwnd, CancellationToken ct = default)
        {
            Starts++;
            StartedHwnds.Add(hwnd);
            ActiveHwnd = hwnd;
            IsCapturing = true;
            return Task.CompletedTask;
        }

        public async Task<CapturedFrame?> GrabFrameAsync(CancellationToken ct = default)
        {
            if (!IsCapturing) return null;
            if (ActiveHwnd == hwndA)
            {
                using var reg = ct.Register(() => AGrabCanceled.TrySetResult());
                AGrabEntered.TrySetResult();
                // Simulate a native WGC grab that ignores cancellation until the frame call returns.
                await ReleaseAGrab.Task;
                return CreateSolidFrame(32, 24, blueA, 0x20, 0x30);
            }
            if (ActiveHwnd == hwndB)
            {
                return CreateSolidFrame(32, 24, blueB, 0x40, 0x50);
            }
            return null;
        }

        public Task StopAsync()
        {
            Stops++;
            IsCapturing = false;
            ActiveHwnd = 0;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BarrierTargetCaptureService(nint hwndA, byte blueA, nint hwndB, byte blueB) : ICaptureService
    {
        public TaskCompletionSource AStartEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseAStart { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsCapturing { get; private set; }
        public nint ActiveHwnd { get; private set; }
        public int Stops { get; private set; }

        public void ResetAStartBarrier()
        {
            AStartEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseAStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task StartAsync(nint hwnd, CancellationToken ct = default)
        {
            ActiveHwnd = hwnd;
            IsCapturing = true;
            if (hwnd == hwndA)
            {
                AStartEntered.TrySetResult();
                await ReleaseAStart.Task;
            }
        }

        public Task<CapturedFrame?> GrabFrameAsync(CancellationToken ct = default)
        {
            if (!IsCapturing) return Task.FromResult<CapturedFrame?>(null);
            if (ActiveHwnd == hwndA)
                return Task.FromResult<CapturedFrame?>(CreateSolidFrame(32, 24, blueA, 0x20, 0x30));
            if (ActiveHwnd == hwndB)
                return Task.FromResult<CapturedFrame?>(CreateSolidFrame(32, 24, blueB, 0x40, 0x50));
            return Task.FromResult<CapturedFrame?>(null);
        }

        public Task StopAsync()
        {
            Stops++;
            IsCapturing = false;
            ActiveHwnd = 0;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCaptureService : ICaptureService
    {
        public bool IsCapturing { get; private set; }
        public CapturedFrame? NextFrame { get; set; }
        public Task StartAsync(nint hwnd, CancellationToken ct = default) { IsCapturing = true; return Task.CompletedTask; }
        public Task<CapturedFrame?> GrabFrameAsync(CancellationToken ct = default) => Task.FromResult(NextFrame);
        public Task StopAsync() { IsCapturing = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeWindowSpyService : IWindowSpyService
    {
        public WindowInfo? CurrentWindow { get; set; }
        public WindowInfo? ResolveAtCurrentCursor() => CurrentWindow;
        public bool BringToFront(nint hwnd) => true;
        public bool TryGetClientSize(nint hwnd, out int width, out int height)
        {
            width = CurrentWindow?.ClientWidth ?? 400;
            height = CurrentWindow?.ClientHeight ?? 300;
            return true;
        }
        public PointInt CurrentCursorScreen() => new PointInt(10, 10);
        public PointInt? ClientPointUnderCursor(nint hwnd) => new PointInt(10, 10);
    }

    private sealed class FakeOcrService : IOcrService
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
