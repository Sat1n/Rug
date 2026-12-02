#nullable enable
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Rug.Cli;
using Rug.UI.Core.Native;

internal static class VisionMatchTests
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static async Task<int> RunAsync(string tempRoot)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) throw new InvalidOperationException("5A-03 CLI test failed: " + message);
        }

        static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(VisionMatcher? matcher, params string[] cliArgs)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int code = await CliApp.RunAsync(cliArgs, stdout, stderr, visionMatcher: matcher);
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

        string workDir = Path.Combine(tempRoot, "vision-5a03");
        Directory.CreateDirectory(workDir);

        // Generate real deterministic textured PNG fixtures
        const int SceneW = 240, SceneH = 180;
        const int TargetW = 24, TargetH = 18;
        const int TargetX = 113, TargetY = 77;

        byte[] templateBgra = CreateMarkerBgra(TargetW, TargetH);
        byte[] sceneBgra = CreateBackgroundBgra(SceneW, SceneH);
        Blit(sceneBgra, SceneW, templateBgra, TargetW, TargetH, TargetX, TargetY);

        string scenePath = Path.Combine(workDir, "scene.png");
        string templatePath = Path.Combine(workDir, "template.png");
        await File.WriteAllBytesAsync(scenePath, EncodePngBgra(sceneBgra, SceneW, SceneH));
        await File.WriteAllBytesAsync(templatePath, EncodePngBgra(templateBgra, TargetW, TargetH));

        // 1. Help & usage errors (exit 0 / exit 2)
        {
            var h0 = await RunCliAsync(null, "--help");
            Check(h0.ExitCode == 0 && h0.StdOut.Contains("rug vision match"), "root --help missing rug vision match");

            var h1 = await RunCliAsync(null, "vision", "--help");
            Check(h1.ExitCode == 0 && h1.StdOut.Contains("match --image"), "vision --help mismatch");

            var h2 = await RunCliAsync(null, "vision", "help", "match");
            Check(h2.ExitCode == 0 && h2.StdOut.Contains("TemplateMatchService"), "vision help match mismatch");

            var h3 = await RunCliAsync(null, "vision", "match", "--help");
            Check(h3.ExitCode == 0 && h3.StdOut.Contains("--roi") && h3.StdOut.Contains("--threshold") && h3.StdOut.Contains("64"),
                "vision match --help mismatch");

            string[][] badHuman =
            [
                ["vision"],
                ["vision", "unknown"],
                ["vision", "help", "unknown"],
                ["vision", "match"],
                ["vision", "match", "--image", scenePath],
                ["vision", "match", "--template", templatePath],
                ["vision", "match", "--image", "--template", templatePath],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "1,2,3"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "0,0,0,10"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "0,0,10,0"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "-1,0,10,10"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "a,b,c,d"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "-0.01"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "1.01"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "NaN"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "Infinity"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "abc"],
                ["vision", "match", "--image", scenePath, "--image", scenePath, "--template", templatePath],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--unknown"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "extra"],
            ];
            foreach (string[] bad in badHuman)
            {
                var r = await RunCliAsync(null, bad);
                Check(r.ExitCode == CliExitCodes.UsageError && r.StdErr.Contains(CliErrorCodes.UsageError),
                    $"expected usage error exit 2 for [{string.Join(' ', bad)}], got exit={r.ExitCode}");
            }

            string[][] badJson =
            [
                ["vision", "match", "--template", templatePath, "--image", "--json"],
                ["vision", "match", "--image", scenePath, "--template", "--json"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "--json"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "--json"],
                ["vision", "match", "--image=", "--template", templatePath, "--json"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--threshold", "1.5", "--json"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "0,0,-5,10", "--json"],
                ["vision", "match", "--image", scenePath, "--template", templatePath, "--json", "--json"],
            ];
            foreach (string[] bad in badJson)
            {
                var r = await RunCliAsync(null, bad);
                string label = string.Join(' ', bad);
                Check(r.ExitCode == CliExitCodes.UsageError, $"expected exit 2 for [{label}], got {r.ExitCode}");
                using JsonDocument doc = ParseSingleJson(r.StdOut, r.StdErr, label);
                Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
                      doc.RootElement.GetProperty("command").GetString() == VisionMatchReport.CommandName &&
                      !doc.RootElement.GetProperty("ok").GetBoolean() &&
                      doc.RootElement.GetProperty("exitCode").GetInt32() == 2 &&
                      doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UsageError,
                    $"vision usage --json payload mismatch for [{label}]");
            }
        }

        // 2. Real OpenCV: full-image match, non-zero offset ROI match (exact same original coords), ROI excluding target (NoMatch, exit 0)
        {
            var fullRes = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--json");
            Check(fullRes.ExitCode == 0, $"full-image real OpenCV match failed: exit={fullRes.ExitCode}, out={fullRes.StdOut}, err={fullRes.StdErr}");
            int fullX, fullY, fullW, fullH;
            using (JsonDocument doc = ParseSingleJson(fullRes.StdOut, fullRes.StdErr, "full match"))
            {
                JsonElement root = doc.RootElement;
                Check(root.GetProperty("schemaVersion").GetInt32() == 1 &&
                      root.GetProperty("command").GetString() == VisionMatchReport.CommandName &&
                      root.GetProperty("ok").GetBoolean() &&
                      root.GetProperty("exitCode").GetInt32() == 0 &&
                      root.GetProperty("result").GetString() == "Matched" &&
                      root.GetProperty("image").GetProperty("width").GetInt32() == SceneW &&
                      root.GetProperty("image").GetProperty("height").GetInt32() == SceneH &&
                      root.GetProperty("template").GetProperty("width").GetInt32() == TargetW &&
                      root.GetProperty("template").GetProperty("height").GetInt32() == TargetH &&
                      root.GetProperty("effectiveRoi").GetProperty("x").GetInt32() == 0 &&
                      root.GetProperty("effectiveRoi").GetProperty("y").GetInt32() == 0 &&
                      root.GetProperty("effectiveRoi").GetProperty("width").GetInt32() == SceneW &&
                      root.GetProperty("effectiveRoi").GetProperty("height").GetInt32() == SceneH &&
                      Math.Abs(root.GetProperty("threshold").GetDouble() - 0.8) < 1e-5 &&
                      root.GetProperty("coordinateSpace").GetString() == VisionMatchReport.PhysicalPixelSpace &&
                      root.GetProperty("matchCount").GetInt32() == 1 &&
                      !root.GetProperty("reachedResultLimit").GetBoolean() &&
                      root.GetProperty("limitWarning").ValueKind == JsonValueKind.Null,
                    $"full match summary mismatch: {fullRes.StdOut}");

                JsonElement m = root.GetProperty("matches")[0];
                fullX = m.GetProperty("x").GetInt32();
                fullY = m.GetProperty("y").GetInt32();
                fullW = m.GetProperty("width").GetInt32();
                fullH = m.GetProperty("height").GetInt32();
                double score = m.GetProperty("score").GetDouble();
                Check(fullX == TargetX && fullY == TargetY && fullW == TargetW && fullH == TargetH && score >= 0.99,
                    $"full match box mismatch: ({fullX},{fullY},{fullW},{fullH}) score={score}");
            }

            // Non-zero offset ROI containing the target: must add offset ONCE and match full-image coords identically
            var roiRes = await RunCliAsync(null, "vision", "match",
                $"--image={scenePath}", $"--template={templatePath}", "--roi=60,40,120,90", "--threshold=0.9", "--json");
            Check(roiRes.ExitCode == 0, $"ROI match failed: exit={roiRes.ExitCode}, out={roiRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(roiRes.StdOut, roiRes.StdErr, "roi match"))
            {
                JsonElement root = doc.RootElement;
                Check(root.GetProperty("result").GetString() == "Matched" &&
                      root.GetProperty("effectiveRoi").GetProperty("x").GetInt32() == 60 &&
                      root.GetProperty("effectiveRoi").GetProperty("y").GetInt32() == 40 &&
                      root.GetProperty("effectiveRoi").GetProperty("width").GetInt32() == 120 &&
                      root.GetProperty("effectiveRoi").GetProperty("height").GetInt32() == 90 &&
                      root.GetProperty("matchCount").GetInt32() == 1,
                    $"ROI match summary mismatch: {roiRes.StdOut}");
                JsonElement m = root.GetProperty("matches")[0];
                Check(m.GetProperty("x").GetInt32() == fullX &&
                      m.GetProperty("y").GetInt32() == fullY &&
                      m.GetProperty("width").GetInt32() == fullW &&
                      m.GetProperty("height").GetInt32() == fullH &&
                      m.GetProperty("score").GetDouble() >= 0.99,
                    $"ROI match coordinates drifted from full-image ({fullX},{fullY},{fullW},{fullH}): {roiRes.StdOut}");
            }

            // Non-zero offset ROI excluding target -> exit 0, result = NoMatch
            var noMatchRes = await RunCliAsync(null, "vision", "match",
                "--image", scenePath, "--template", templatePath, "--roi", "10,10,80,50", "--json");
            Check(noMatchRes.ExitCode == 0, $"ROI NoMatch must exit 0, got {noMatchRes.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(noMatchRes.StdOut, noMatchRes.StdErr, "roi no-match"))
            {
                JsonElement root = doc.RootElement;
                Check(root.GetProperty("ok").GetBoolean() &&
                      root.GetProperty("exitCode").GetInt32() == 0 &&
                      root.GetProperty("result").GetString() == "NoMatch" &&
                      root.GetProperty("matchCount").GetInt32() == 0 &&
                      root.GetProperty("matches").GetArrayLength() == 0 &&
                      root.GetProperty("effectiveRoi").GetProperty("x").GetInt32() == 10 &&
                      root.GetProperty("effectiveRoi").GetProperty("y").GetInt32() == 10,
                    $"NoMatch payload mismatch: {noMatchRes.StdOut}");
            }

            // Human-readable output checks (Matched and NoMatch)
            var humanMatch = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "60,40,120,90");
            Check(humanMatch.ExitCode == 0 && string.IsNullOrEmpty(humanMatch.StdErr) &&
                  humanMatch.StdOut.Contains("OK: Matched (1 hit)") &&
                  humanMatch.StdOut.Contains($"x={TargetX} y={TargetY} width={TargetW} height={TargetH}"),
                $"human match output mismatch:\n{humanMatch.StdOut}");

            var humanNoMatch = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "10,10,80,50");
            Check(humanNoMatch.ExitCode == 0 && string.IsNullOrEmpty(humanNoMatch.StdErr) &&
                  humanNoMatch.StdOut.Contains("OK: NoMatch (0 hits)"),
                $"human NoMatch output mismatch:\n{humanNoMatch.StdOut}");

            // Chinese + space path check with real OpenCV
            string cnDir = Path.Combine(workDir, "中文 视觉 目录");
            Directory.CreateDirectory(cnDir);
            string cnScene = Path.Combine(cnDir, "场景 截图.png");
            string cnTmpl = Path.Combine(cnDir, "目标 模板.png");
            File.Copy(scenePath, cnScene, overwrite: true);
            File.Copy(templatePath, cnTmpl, overwrite: true);
            var cnRes = await RunCliAsync(null, "vision", "match", "--image", cnScene, "--template", cnTmpl, "--json");
            Check(cnRes.ExitCode == 0, $"Chinese+space OpenCV match failed: {cnRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(cnRes.StdOut, cnRes.StdErr, "cn match"))
                Check(doc.RootElement.GetProperty("result").GetString() == "Matched" &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("x").GetInt32() == TargetX &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("y").GetInt32() == TargetY,
                    "Chinese+space match result mismatch");
        }

        // 3. Real OpenCV hitting 64-result native capacity limit (80 copies on grid)
        {
            const int GridW = 220, GridH = 180, Tile = 12;
            byte[] smallMarker = CreateMarkerBgra(Tile, Tile);
            byte[] crowded = CreateBackgroundBgra(GridW, GridH);
            for (int row = 0; row < 8; row++)
                for (int col = 0; col < 10; col++)
                    Blit(crowded, GridW, smallMarker, Tile, Tile, 10 + col * 20, 10 + row * 20);

            string crowdedPath = Path.Combine(workDir, "crowded80.png");
            string smallTmplPath = Path.Combine(workDir, "small12.png");
            await File.WriteAllBytesAsync(crowdedPath, EncodePngBgra(crowded, GridW, GridH));
            await File.WriteAllBytesAsync(smallTmplPath, EncodePngBgra(smallMarker, Tile, Tile));

            var capJsonRes = await RunCliAsync(null, "vision", "match", "--image", crowdedPath, "--template", smallTmplPath, "--threshold", "0.95", "--json");
            Check(capJsonRes.ExitCode == 0, $"64-cap match failed: {capJsonRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(capJsonRes.StdOut, capJsonRes.StdErr, "64-cap"))
            {
                JsonElement root = doc.RootElement;
                Check(root.GetProperty("ok").GetBoolean() &&
                      root.GetProperty("result").GetString() == "Matched" &&
                      root.GetProperty("matchCount").GetInt32() == VisionMatcher.ResultCapacity &&
                      root.GetProperty("matches").GetArrayLength() == VisionMatcher.ResultCapacity &&
                      root.GetProperty("reachedResultLimit").GetBoolean() &&
                      !string.IsNullOrWhiteSpace(root.GetProperty("limitWarning").GetString()) &&
                      root.GetProperty("diagnostics")[0].GetProperty("severity").GetString() == "warning" &&
                      root.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.MatchResultLimitReached,
                    $"64-cap JSON mismatch: {capJsonRes.StdOut}");
            }

            var capHuman = await RunCliAsync(null, "vision", "match", "--image", crowdedPath, "--template", smallTmplPath, "--threshold", "0.95");
            Check(capHuman.ExitCode == 0 && capHuman.StdOut.Contains("OK: Matched (64 hits)") && capHuman.StdOut.Contains("Warning:"),
                $"64-cap human output missing warning:\n{capHuman.StdOut}");
        }

        // 4. Out-of-bounds ROI, corrupt PNGs, oversized header/file, missing files, native dependency missing
        {
            // Out-of-bounds ROI -> exit 1, ROI_OUT_OF_BOUNDS
            var oobRes = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "200,150,50,50", "--json");
            Check(oobRes.ExitCode == CliExitCodes.PluginInvalid, $"OOB ROI must exit 1, got {oobRes.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(oobRes.StdOut, oobRes.StdErr, "oob roi"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.RoiOutOfBounds &&
                      doc.RootElement.GetProperty("image").GetProperty("width").GetInt32() == SceneW,
                    $"OOB ROI payload mismatch: {oobRes.StdOut}");

            // Corrupt non-PNG bytes -> IMAGE_INVALID / TEMPLATE_INVALID (exit 1)
            string badPng = Path.Combine(workDir, "corrupt.png");
            await File.WriteAllTextAsync(badPng, "not-a-png-file-at-all");

            var badImgRes = await RunCliAsync(null, "vision", "match", "--image", badPng, "--template", templatePath, "--json");
            Check(badImgRes.ExitCode == 1, "corrupt image must exit 1");
            using (JsonDocument doc = ParseSingleJson(badImgRes.StdOut, badImgRes.StdErr, "corrupt image"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageInvalid,
                    "corrupt image code mismatch");

            var badTmplRes = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", badPng, "--json");
            Check(badTmplRes.ExitCode == 1, "corrupt template must exit 1");
            using (JsonDocument doc = ParseSingleJson(badTmplRes.StdOut, badTmplRes.StdErr, "corrupt template"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TemplateInvalid,
                    "corrupt template code mismatch");

            // Valid PNG signature + valid IHDR CRC, but corrupt IDAT payload (rejected by OpenCV) -> IMAGE_INVALID / TEMPLATE_INVALID
            string badIdatPng = Path.Combine(workDir, "corrupt-idat.png");
            await File.WriteAllBytesAsync(badIdatPng, CreateCorruptIdatPng(32, 32));

            var badIdatImg = await RunCliAsync(null, "vision", "match", "--image", badIdatPng, "--template", templatePath, "--json");
            Check(badIdatImg.ExitCode == 1, $"corrupt-idat image exit={badIdatImg.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(badIdatImg.StdOut, badIdatImg.StdErr, "corrupt-idat image"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageInvalid,
                    $"corrupt-idat image code mismatch: {badIdatImg.StdOut}");

            var badIdatTmpl = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", badIdatPng, "--json");
            Check(badIdatTmpl.ExitCode == 1, $"corrupt-idat template exit={badIdatTmpl.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(badIdatTmpl.StdOut, badIdatTmpl.StdErr, "corrupt-idat template"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TemplateInvalid,
                    $"corrupt-idat template code mismatch: {badIdatTmpl.StdOut}");

            // Review P2 #2: Valid CRCs + valid zlib + exact expected decompressed length, but illegal scanline filter byte (5)
            // Must be rejected in managed code with exit 1, IMAGE_INVALID / TEMPLATE_INVALID, and zero native libpng stderr!
            byte[] valid8x8Bgra = CreateMarkerBgra(8, 8);
            string valid8x8Path = Path.Combine(workDir, "valid-filter-8x8.png");
            string badFilterPath = Path.Combine(workDir, "bad-filter-8x8.png");
            await File.WriteAllBytesAsync(valid8x8Path, EncodePngBgraWithFilter(valid8x8Bgra, 8, 8, filterByte: 0));
            await File.WriteAllBytesAsync(badFilterPath, EncodePngBgraWithFilter(valid8x8Bgra, 8, 8, filterByte: 5));

            var ctrlFilterRes = await RunCliAsync(null, "vision", "match", "--image", valid8x8Path, "--template", valid8x8Path, "--json");
            Check(ctrlFilterRes.ExitCode == 0, $"valid filter control failed: {ctrlFilterRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(ctrlFilterRes.StdOut, ctrlFilterRes.StdErr, "valid filter control"))
                Check(doc.RootElement.GetProperty("result").GetString() == "Matched", "valid filter control did not match");

            var badFilterImg = await RunCliAsync(null, "vision", "match", "--image", badFilterPath, "--template", valid8x8Path, "--json");
            Check(badFilterImg.ExitCode == 1, $"invalid-filter target exit={badFilterImg.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(badFilterImg.StdOut, badFilterImg.StdErr, "invalid-filter target"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageInvalid,
                    $"invalid-filter target code mismatch: {badFilterImg.StdOut}");

            var badFilterTmpl = await RunCliAsync(null, "vision", "match", "--image", valid8x8Path, "--template", badFilterPath, "--json");
            Check(badFilterTmpl.ExitCode == 1, $"invalid-filter template exit={badFilterTmpl.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(badFilterTmpl.StdOut, badFilterTmpl.StdErr, "invalid-filter template"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TemplateInvalid,
                    $"invalid-filter template code mismatch: {badFilterTmpl.StdOut}");

            // Review P2 (01cf8da): Native stderr boundary — unknown critical chunk (ABCD -> exit 1) & invalid sRGB (exit 0 / Matched)
            string unknownChunkPath = Path.Combine(workDir, "unknown-critical-chunk.png");
            string badSrgbPath = Path.Combine(workDir, "invalid-srgb.png");
            await File.WriteAllBytesAsync(unknownChunkPath, EncodePngBgraWithExtraChunk(valid8x8Bgra, 8, 8, "ABCD"u8, [1, 2, 3, 4]));
            await File.WriteAllBytesAsync(badSrgbPath, EncodePngBgraWithExtraChunk(valid8x8Bgra, 8, 8, "sRGB"u8, [99]));

            var unkImg = await RunCliAsync(null, "vision", "match", "--image", unknownChunkPath, "--template", valid8x8Path, "--json");
            Check(unkImg.ExitCode == 1, $"unknown critical chunk target exit={unkImg.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(unkImg.StdOut, unkImg.StdErr, "unknown-chunk target"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageInvalid,
                    $"unknown-chunk target code mismatch: {unkImg.StdOut}");

            var unkTmpl = await RunCliAsync(null, "vision", "match", "--image", valid8x8Path, "--template", unknownChunkPath, "--json");
            Check(unkTmpl.ExitCode == 1, $"unknown critical chunk template exit={unkTmpl.ExitCode}");
            using (JsonDocument doc = ParseSingleJson(unkTmpl.StdOut, unkTmpl.StdErr, "unknown-chunk template"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TemplateInvalid,
                    $"unknown-chunk template code mismatch: {unkTmpl.StdOut}");

            var srgbOk = await RunCliAsync(null, "vision", "match", "--image", badSrgbPath, "--template", badSrgbPath, "--json");
            Check(srgbOk.ExitCode == 0, $"invalid sRGB match exit={srgbOk.ExitCode}, out={srgbOk.StdOut}");
            using (JsonDocument doc = ParseSingleJson(srgbOk.StdOut, srgbOk.StdErr, "invalid-srgb"))
                Check(doc.RootElement.GetProperty("result").GetString() == "Matched" &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("x").GetInt32() == 0 &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("y").GetInt32() == 0,
                    $"invalid-srgb match payload mismatch: {srgbOk.StdOut}");

            // Review P2 (a5bdcb4): Native CRT stderr handle restoration in isolated child processes
            // Covers BOTH lazy CRT load on first match (e.g. Debug ucrtbased.dll) and preloaded CRT.
            if (OperatingSystem.IsWindows())
            {
                foreach (string mode in new[] { "lazy", "preloaded" })
                {
                    var probe = RunCrtStderrProbeParent(mode, badSrgbPath, badSrgbPath);
                    Check(probe.ExitCode == 0,
                        $"CRT stderr restore probe ({mode}) failed: exit={probe.ExitCode}, stdout={probe.StdOut}, stderr={probe.StdErr}");
                    Check(!probe.StdErr.Contains("libpng", StringComparison.OrdinalIgnoreCase),
                        $"CRT stderr restore probe ({mode}) leaked libpng text to stderr: {probe.StdErr}");
                    Check(probe.StdErr.Contains("NATIVE_MARKER_ucrtbase.dll", StringComparison.Ordinal),
                        $"CRT stderr restore probe ({mode}) missing ucrtbase.dll marker in stderr: {probe.StdErr}");
                    Check(probe.StdErr.Contains("MANAGED_MARKER", StringComparison.Ordinal),
                        $"CRT stderr restore probe ({mode}) missing managed stderr marker: {probe.StdErr}");
                    if (probe.StdOut.Contains("DEBUG_CRT_LOADED=True", StringComparison.Ordinal))
                    {
                        Check(probe.StdErr.Contains("NATIVE_MARKER_ucrtbased.dll", StringComparison.Ordinal),
                            $"CRT stderr restore probe ({mode}) missing ucrtbased.dll marker in stderr: {probe.StdErr}");
                    }
                }
            }

            // Review P2 #1: TOCTOU file replacement between pre-validation and native decode (both target and template)
            // Target swap: pre-validate 8x8 under maxDimension=8, swap file on disk to 240x180 before native decode ->
            // OpenCV must still decode the pre-validated 8x8 snapshot (Matched, image=8x8), NEVER the swapped 240x180 file!
            string swapTargetPath = Path.Combine(workDir, "toctou-target.png");
            string swapTmplPath = Path.Combine(workDir, "toctou-template.png");
            File.Copy(valid8x8Path, swapTargetPath, overwrite: true);
            File.Copy(valid8x8Path, swapTmplPath, overwrite: true);

            var limit8 = new VisionImageLimits(VisionMatcher.MaxImageFileBytes, 8, 64, 256, VisionMatcher.ResultCapacity);
            bool swappedTarget = false;
            var toctouTargetMatcher = new VisionMatcher(
                matchBytes: null,
                limits: limit8,
                beforeNativeMatch: () =>
                {
                    File.Copy(scenePath, swapTargetPath, overwrite: true);
                    swappedTarget = true;
                });
            var toctouTargetRes = await RunCliAsync(toctouTargetMatcher, "vision", "match", "--image", swapTargetPath, "--template", swapTmplPath, "--json");
            Check(swappedTarget && toctouTargetRes.ExitCode == 0,
                $"TOCTOU target snapshot failed: swapped={swappedTarget}, exit={toctouTargetRes.ExitCode}, out={toctouTargetRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(toctouTargetRes.StdOut, toctouTargetRes.StdErr, "toctou target"))
            {
                JsonElement root = doc.RootElement;
                Check(root.GetProperty("result").GetString() == "Matched" &&
                      root.GetProperty("image").GetProperty("width").GetInt32() == 8 &&
                      root.GetProperty("image").GetProperty("height").GetInt32() == 8 &&
                      root.GetProperty("matches")[0].GetProperty("x").GetInt32() == 0 &&
                      root.GetProperty("matches")[0].GetProperty("y").GetInt32() == 0,
                    $"TOCTOU target decoded swapped disk file instead of pre-validated 8x8 snapshot: {toctouTargetRes.StdOut}");
            }
            // Confirm disk file really is now 240x180 and gets rejected by maxDimension=8 on a fresh call
            var afterSwapRes = await RunCliAsync(new VisionMatcher(limits: limit8), "vision", "match", "--image", swapTargetPath, "--template", swapTmplPath, "--json");
            Check(afterSwapRes.ExitCode == 1, "post-swap 240x180 target must now fail limit=8");
            using (JsonDocument doc = ParseSingleJson(afterSwapRes.StdOut, afterSwapRes.StdErr, "post-swap target"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImagePixelsExceeded,
                    "post-swap target code mismatch");

            // Template swap: swap template file on disk to corrupt text right after pre-validation ->
            // OpenCV must still match using the pre-validated 24x18 template snapshot!
            string swapRealTmplPath = Path.Combine(workDir, "toctou-real-tmpl.png");
            File.Copy(templatePath, swapRealTmplPath, overwrite: true);
            bool swappedTmpl = false;
            var toctouTmplMatcher = new VisionMatcher(
                matchBytes: null,
                limits: VisionMatcher.DefaultLimits,
                beforeNativeMatch: () =>
                {
                    File.WriteAllText(swapRealTmplPath, "corrupted-after-prevalidation");
                    swappedTmpl = true;
                });
            var toctouTmplRes = await RunCliAsync(toctouTmplMatcher, "vision", "match", "--image", scenePath, "--template", swapRealTmplPath, "--json");
            Check(swappedTmpl && toctouTmplRes.ExitCode == 0,
                $"TOCTOU template snapshot failed: swapped={swappedTmpl}, exit={toctouTmplRes.ExitCode}, out={toctouTmplRes.StdOut}");
            using (JsonDocument doc = ParseSingleJson(toctouTmplRes.StdOut, toctouTmplRes.StdErr, "toctou template"))
                Check(doc.RootElement.GetProperty("result").GetString() == "Matched" &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("x").GetInt32() == TargetX &&
                      doc.RootElement.GetProperty("matches")[0].GetProperty("y").GetInt32() == TargetY,
                    $"TOCTOU template decoded swapped disk file: {toctouTmplRes.StdOut}");

            // Oversized IHDR (10000x10000) rejected BEFORE OpenCV -> IMAGE_PIXELS_EXCEEDED
            string bombPng = Path.Combine(workDir, "bomb-header.png");
            await File.WriteAllBytesAsync(bombPng, CreateCorruptIdatPng(10_000, 10_000));
            var bombRes = await RunCliAsync(null, "vision", "match", "--image", bombPng, "--template", templatePath, "--json");
            Check(bombRes.ExitCode == 1, "oversized pixel PNG must exit 1");
            using (JsonDocument doc = ParseSingleJson(bombRes.StdOut, bombRes.StdErr, "bomb png"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImagePixelsExceeded,
                    $"bomb png code mismatch: {bombRes.StdOut}");

            // File size limit check (with tiny custom limit)
            var tinyLimitMatcher = new VisionMatcher(limits: new VisionImageLimits(64, 8192, 16_777_216, 67_108_864, 64));
            var tooBigRes = await RunCliAsync(tinyLimitMatcher, "vision", "match", "--image", scenePath, "--template", templatePath, "--json");
            Check(tooBigRes.ExitCode == 1, "oversized file must exit 1");
            using (JsonDocument doc = ParseSingleJson(tooBigRes.StdOut, tooBigRes.StdErr, "file too large"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageFileTooLarge,
                    "file too large code mismatch");

            // Missing files & directory-as-file -> exit 3
            var missImg = await RunCliAsync(null, "vision", "match", "--image", Path.Combine(workDir, "missing.png"), "--template", templatePath, "--json");
            Check(missImg.ExitCode == 3, "missing image must exit 3");
            using (JsonDocument doc = ParseSingleJson(missImg.StdOut, missImg.StdErr, "missing image"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImageFileNotFound,
                    "missing image code mismatch");

            var missTmpl = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", Path.Combine(workDir, "missing-tmpl.png"), "--json");
            Check(missTmpl.ExitCode == 3, "missing template must exit 3");
            using (JsonDocument doc = ParseSingleJson(missTmpl.StdOut, missTmpl.StdErr, "missing template"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.TemplateFileNotFound,
                    "missing template code mismatch");

            var dirAsImg = await RunCliAsync(null, "vision", "match", "--image", workDir, "--template", templatePath, "--json");
            Check(dirAsImg.ExitCode == 3, "directory-as-image must exit 3");
            using (JsonDocument doc = ParseSingleJson(dirAsImg.StdOut, dirAsImg.StdErr, "dir as image"))
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ImagePathNotFile,
                    "dir as image code mismatch");

            // Native dependency missing mapping (DllNotFoundException, BadImageFormatException, ErrUnsupported) -> exit 3
            foreach (Exception simulated in new Exception[]
            {
                new DllNotFoundException("Unable to load DLL 'Rug.Core'"),
                new BadImageFormatException("An attempt was made to load a program with an incorrect format."),
                new RugNativeException(nameof(RugCoreNative.Rug_MatchTemplate), RugStatus.ErrUnsupported),
            })
            {
                var brokenNative = new VisionMatcher((_, _, _, _, _) => Task.FromException<Rug.UI.Core.Models.TemplateMatchFileReport>(simulated));
                var natRes = await RunCliAsync(brokenNative, "vision", "match", "--image", scenePath, "--template", templatePath, "--json");
                Check(natRes.ExitCode == CliExitCodes.EnvironmentError, $"native missing must exit 3 for {simulated.GetType().Name}");
                using JsonDocument doc = ParseSingleJson(natRes.StdOut, natRes.StdErr, simulated.GetType().Name);
                Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.NativeDependencyMissing,
                    $"native missing code mismatch for {simulated.GetType().Name}: {natRes.StdOut}");
            }

            // 5B-02 parity: real OpenCV TemplateMatchService.MatchFrameWithTemplateBytesAsync (in-memory frozen BGRA8
            // target + pre-validated template PNG bytes) must match CLI full-image and non-zero ROI hits identically
            // (exact rect, score within 1e-5) and clean up its temporary template directory.
            {
                var realSvc = new Rug.UI.Core.Services.TemplateMatchService();
                var sceneFrame = new Rug.UI.Core.Models.CapturedFrame(sceneBgra, SceneW, SceneH, SceneW * 4);
                byte[] tmplBytes = await File.ReadAllBytesAsync(templatePath);
                int beforeTmplDirs = Directory.GetDirectories(Path.GetTempPath(), "rug-vision-tmpl-*").Length;

                var cliFull = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--json");
                Check(cliFull.ExitCode == 0, $"5B-02 parity CLI full failed: exit={cliFull.ExitCode}");
                double cliFullScore;
                using (JsonDocument doc = ParseSingleJson(cliFull.StdOut, cliFull.StdErr, "5B-02 parity CLI full"))
                    cliFullScore = doc.RootElement.GetProperty("matches")[0].GetProperty("score").GetDouble();

                var fullFrameReport = await realSvc.MatchFrameWithTemplateBytesAsync(sceneFrame, tmplBytes, roi: null, threshold: 0.8f);
                Check(fullFrameReport.Matches.Count >= 1 &&
                      fullFrameReport.Matches[0].X == TargetX &&
                      fullFrameReport.Matches[0].Y == TargetY &&
                      fullFrameReport.Matches[0].Width == TargetW &&
                      fullFrameReport.Matches[0].Height == TargetH &&
                      Math.Abs(fullFrameReport.Matches[0].Score - cliFullScore) <= 1e-5,
                    $"MatchFrameWithTemplateBytesAsync full-frame parity failed: count={fullFrameReport.Matches.Count}, uiScore={fullFrameReport.Matches.FirstOrDefault()?.Score}, cliScore={cliFullScore}");

                var roiRect = new Rug.UI.Core.Models.Rect(60, 40, 120, 90);
                var cliRoi = await RunCliAsync(null, "vision", "match", "--image", scenePath, "--template", templatePath, "--roi", "60,40,120,90", "--json");
                Check(cliRoi.ExitCode == 0, $"5B-02 parity CLI ROI failed: exit={cliRoi.ExitCode}");
                double cliRoiScore;
                using (JsonDocument doc = ParseSingleJson(cliRoi.StdOut, cliRoi.StdErr, "5B-02 parity CLI ROI"))
                    cliRoiScore = doc.RootElement.GetProperty("matches")[0].GetProperty("score").GetDouble();

                var roiFrameReport = await realSvc.MatchFrameWithTemplateBytesAsync(sceneFrame, tmplBytes, roi: roiRect, threshold: 0.8f);
                Check(roiFrameReport.EffectiveRoi == roiRect &&
                      roiFrameReport.Matches.Count >= 1 &&
                      roiFrameReport.Matches[0].X == TargetX &&
                      roiFrameReport.Matches[0].Y == TargetY &&
                      roiFrameReport.Matches[0].Width == TargetW &&
                      roiFrameReport.Matches[0].Height == TargetH &&
                      Math.Abs(roiFrameReport.Matches[0].Score - cliRoiScore) <= 1e-5,
                    $"MatchFrameWithTemplateBytesAsync ROI parity failed: count={roiFrameReport.Matches.Count}, uiScore={roiFrameReport.Matches.FirstOrDefault()?.Score}, cliScore={cliRoiScore}");

                int afterTmplDirs = Directory.GetDirectories(Path.GetTempPath(), "rug-vision-tmpl-*").Length;
                Check(afterTmplDirs <= beforeTmplDirs,
                    $"MatchFrameWithTemplateBytesAsync leaked temp dirs: before={beforeTmplDirs} after={afterTmplDirs}");
            }
        }

        return checks;
    }

    private static byte[] CreateBackgroundBgra(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                px[i + 0] = (byte)(20 + (x % 40));
                px[i + 1] = (byte)(25 + ((y * 2) % 45));
                px[i + 2] = (byte)(18 + ((x + y) / 3 % 35));
                px[i + 3] = 255;
            }
        }
        return px;
    }

    private static byte[] CreateMarkerBgra(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                byte b, g, r;
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
                { b = 20; g = 230; r = 245; } // bright yellow border
                else if (Math.Abs(x * h - y * w) <= Math.Max(w, h))
                { b = 250; g = 250; r = 250; } // white diagonal
                else if (x < w / 2 && y < h / 2)
                { b = 30; g = 40; r = 230; } // red top-left
                else if (x >= w / 2 && y >= h / 2)
                { b = 235; g = 210; r = 20; } // cyan bottom-right
                else
                { b = 150; g = 40; r = 35; } // dark blue remaining
                px[i + 0] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255;
            }
        }
        return px;
    }

    private static void Blit(byte[] dst, int dstW, byte[] src, int srcW, int srcH, int ox, int oy)
    {
        for (int y = 0; y < srcH; y++)
            Buffer.BlockCopy(src, y * srcW * 4, dst, ((oy + y) * dstW + ox) * 4, srcW * 4);
    }

    private static byte[] EncodePngBgra(byte[] bgra, int width, int height) =>
        EncodePngBgraWithFilter(bgra, width, height, filterByte: 0);

    private static byte[] EncodePngBgraWithFilter(byte[] bgra, int width, int height, byte filterByte) =>
        EncodePngBgraCore(bgra, width, height, filterByte, extraChunkType: ReadOnlySpan<byte>.Empty, extraChunkData: ReadOnlySpan<byte>.Empty);

    private static byte[] EncodePngBgraWithExtraChunk(byte[] bgra, int width, int height, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> chunkData) =>
        EncodePngBgraCore(bgra, width, height, filterByte: 0, extraChunkType: chunkType, extraChunkData: chunkData);

    private static byte[] EncodePngBgraCore(byte[] bgra, int width, int height, byte filterByte, ReadOnlySpan<byte> extraChunkType, ReadOnlySpan<byte> extraChunkData)
    {
        using var raw = new MemoryStream(height * (1 + width * 3));
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(filterByte);
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                raw.WriteByte(bgra[i + 2]); // R
                raw.WriteByte(bgra[i + 1]); // G
                raw.WriteByte(bgra[i + 0]); // B
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw.GetBuffer(), 0, (int)raw.Length);

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(output, "IHDR"u8, ihdr);
        if (extraChunkType.Length == 4)
            WriteChunk(output, extraChunkType, extraChunkData);
        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static byte[] CreateCorruptIdatPng(int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, [0x01, 0x02, 0x03, 0x04, 0xFF]); // invalid zlib stream
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCrtStderrProbeParent(
        string mode, string imagePath, string templatePath)
    {
        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine Rug.Cli.Tests process path.");
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string entryDll = Path.Combine(AppContext.BaseDirectory, "Rug.Cli.Tests.dll");
            psi.ArgumentList.Add(entryDll);
        }
        psi.ArgumentList.Add("--crt-stderr-probe");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add(imagePath);
        psi.ArgumentList.Add(templatePath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CRT stderr probe child.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint ProbeAcrtIobFuncDelegate(uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProbeFputsDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string text, nint stream);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProbeFflushDelegate(nint stream);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint ProbeGetOsfHandleDelegate(int fd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(nint hObject, out uint lpdwFlags);

    public static async Task<int> RunCrtStderrProbeChildAsync(string mode, string imagePath, string templatePath)
    {
        if (mode == "preloaded")
        {
            // Force Rug.Core.dll (and ucrtbased.dll in Debug builds) to load BEFORE VisionMatcher runs.
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "Rug.Core.dll"));
            if (GetModuleHandleW("Rug.Core.dll") == 0)
            {
                Console.WriteLine("FAIL: Rug.Core.dll failed to preload");
                return 10;
            }
        }
        else if (mode == "lazy")
        {
            if (GetModuleHandleW("Rug.Core.dll") != 0 || GetModuleHandleW("ucrtbased.dll") != 0)
            {
                Console.WriteLine("FAIL: native/debug CRT was already loaded before lazy probe");
                return 11;
            }
        }
        else
        {
            Console.WriteLine("FAIL: unknown mode " + mode);
            return 12;
        }

        bool debugCrtBefore = GetModuleHandleW("ucrtbased.dll") != 0;
        var report = await new VisionMatcher().MatchAsync(imagePath, templatePath);
        if (report.ExitCode != 0 || report.Result != "Matched")
        {
            Console.WriteLine($"FAIL: match returned exit={report.ExitCode}, result={report.Result}");
            return 13;
        }

        bool debugCrtAfter = GetModuleHandleW("ucrtbased.dll") != 0;
        Console.WriteLine($"MODE={mode} DEBUG_CRT_BEFORE={debugCrtBefore} DEBUG_CRT_LOADED={debugCrtAfter}");
#if DEBUG
        if (!debugCrtAfter)
        {
            Console.WriteLine("FAIL: expected ucrtbased.dll to be loaded in Debug build");
            return 14;
        }
        if (mode == "preloaded" && !debugCrtBefore)
        {
            Console.WriteLine("FAIL: expected ucrtbased.dll to be preloaded before match in Debug preloaded mode");
            return 15;
        }
#endif

        foreach (string crtName in new[] { "ucrtbase.dll", "ucrtbased.dll" })
        {
            nint hMod = GetModuleHandleW(crtName);
            if (hMod == 0) continue;

            var getOsf = Marshal.GetDelegateForFunctionPointer<ProbeGetOsfHandleDelegate>(GetProcAddress(hMod, "_get_osfhandle"));
            var getIob = Marshal.GetDelegateForFunctionPointer<ProbeAcrtIobFuncDelegate>(GetProcAddress(hMod, "__acrt_iob_func"));
            var fputs = Marshal.GetDelegateForFunctionPointer<ProbeFputsDelegate>(GetProcAddress(hMod, "fputs"));
            var fflush = Marshal.GetDelegateForFunctionPointer<ProbeFflushDelegate>(GetProcAddress(hMod, "fflush"));

            nint fd2Handle = getOsf(2);
            if (fd2Handle == 0 || fd2Handle == new nint(-1) || !GetHandleInformation(fd2Handle, out _))
            {
                Console.WriteLine($"FAIL: invalid fd 2 handle (0x{fd2Handle:X}) in {crtName}");
                return 16;
            }

            nint stream = getIob(2);
            if (stream == 0 || fputs($"NATIVE_MARKER_{crtName}\n", stream) < 0 || fflush(stream) != 0)
            {
                Console.WriteLine($"FAIL: failed writing native stderr marker to {crtName}");
                return 17;
            }
        }

        Console.Error.WriteLine("MANAGED_MARKER");
        Console.Error.Flush();
        return 0;
    }
}
