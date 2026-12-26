#nullable enable
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Rug.Cli;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

if (args.Length == 4 && args[0] == "--crt-stderr-probe")
{
    return await VisionMatchTests.RunCrtStderrProbeChildAsync(args[1], args[2], args[3]);
}

string repoRoot = FindRepoRoot();
string tempRoot = Path.Combine(AppContext.BaseDirectory, "cli-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

int checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException("CLI test failed: " + message);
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

static void CopyDirectory(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (string file in Directory.GetFiles(source))
        File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
    foreach (string sub in Directory.GetDirectories(source))
        CopyDirectory(sub, Path.Combine(destination, Path.GetFileName(sub)));
}

static async Task<bool> HostAcceptsAsync(string pluginsRoot, string pluginId)
{
    await using var scheduler = new Rug.UI.Core.Services.TaskScheduler(
        new PluginManager(NullLogger<PluginManager>.Instance),
        pluginsRoot,
        () => throw new InvalidOperationException("No Lua runtime expected during catalog load."),
        () => throw new InvalidOperationException("No command bus expected."),
        (_, _) => throw new InvalidOperationException("No capture expected."),
        NullLogger<Rug.UI.Core.Services.TaskScheduler>.Instance,
        new NoAnomaly());
    var snapshots = await scheduler.GetPluginSnapshotsAsync();
    return snapshots.Any(s => string.Equals(s.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
}

try
{
    // 1. Help and usage errors (exit 0 and exit 2)
    {
        var r1 = await RunCliAsync("--help");
        Check(r1.ExitCode == 0 && r1.StdOut.Contains("rug plugin validate"), "--help failed");

        var r2 = await RunCliAsync("plugin", "--help");
        Check(r2.ExitCode == 0 && r2.StdOut.Contains("validate <directory>"), "plugin --help failed");

        var r3 = await RunCliAsync("plugin", "validate", "--help");
        Check(r3.ExitCode == 0 && r3.StdOut.Contains("PluginUpdatePipeline"), "plugin validate --help failed");

        foreach (string[] badArgs in new[]
        {
            Array.Empty<string>(),
            new[] { "unknown" },
            new[] { "plugin" },
            new[] { "plugin", "unknown" },
            new[] { "plugin", "validate" },
            new[] { "plugin", "validate", "a", "b" },
            new[] { "plugin", "validate", "a", "--bad-flag" }
        })
        {
            var res = await RunCliAsync(badArgs);
            Check(res.ExitCode == CliExitCodes.UsageError && res.StdErr.Contains(CliErrorCodes.UsageError),
                $"expected usage error for [{string.Join(' ', badArgs)}]");
        }

        var badJson = await RunCliAsync("plugin", "validate", "--json");
        Check(badJson.ExitCode == CliExitCodes.UsageError, "missing dir with --json must exit 2");
        using JsonDocument doc = ParseSingleJson(badJson.StdOut, badJson.StdErr, "usage --json");
        Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
              !doc.RootElement.GetProperty("ok").GetBoolean() &&
              doc.RootElement.GetProperty("exitCode").GetInt32() == 2 &&
              doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UsageError,
            "usage --json payload mismatch");
    }

    // 2. Environment errors: non-existent directory and file-instead-of-directory (exit 3)
    {
        string missingDir = Path.Combine(tempRoot, "does-not-exist-目录");
        var missing = await RunCliAsync("plugin", "validate", missingDir, "--json");
        Check(missing.ExitCode == CliExitCodes.EnvironmentError, "missing directory must exit 3");
        using (JsonDocument doc = ParseSingleJson(missing.StdOut, missing.StdErr, "missing dir"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.PluginDirNotFound &&
                  d.GetProperty("file").ValueKind == JsonValueKind.Null,
                "missing dir diagnostic mismatch");
        }

        string filePath = Path.Combine(tempRoot, "not-a-dir.txt");
        await File.WriteAllTextAsync(filePath, "hello");
        var notDir = await RunCliAsync("plugin", "validate", filePath, "--json");
        Check(notDir.ExitCode == CliExitCodes.EnvironmentError, "file path must exit 3");
        using (JsonDocument doc = ParseSingleJson(notDir.StdOut, notDir.StdErr, "file path"))
        {
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.PluginPathNotDirectory,
                "file path diagnostic mismatch");
        }
    }

    // 3. Real repo controlled plugins pass (including spaces + Chinese directory copy)
    foreach (string pluginName in new[] { "recovery_probe", "demo_arknights", "update_probe", "checkpoint_probe" })
    {
        string src = Path.Combine(repoRoot, "plugins", pluginName);
        var res = await RunCliAsync("plugin", "validate", src, "--json");
        Check(res.ExitCode == CliExitCodes.Valid, $"repo plugin {pluginName} failed validation: {res.StdOut}");
        using JsonDocument doc = ParseSingleJson(res.StdOut, res.StdErr, pluginName);
        Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
              doc.RootElement.GetProperty("ok").GetBoolean() &&
              doc.RootElement.GetProperty("plugin").GetProperty("id").GetString() == pluginName,
            $"repo plugin {pluginName} summary mismatch");
    }

    // 4. Temp copy of controlled plugin with spaces & Chinese characters:
    //    pass -> Lua syntax error -> fix & pass -> config JSON error -> config semantic error -> fix & pass
    {
        string cnDir = Path.Combine(tempRoot, "中文 目录 5A01", "recovery probe 副本");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), cnDir);

        var okHuman = await RunCliAsync("plugin", "validate", cnDir);
        Check(okHuman.ExitCode == 0 && okHuman.StdOut.Contains("OK: plugin 'recovery_probe'") && string.IsNullOrEmpty(okHuman.StdErr),
            "Chinese+space human pass output mismatch");

        var okJson = await RunCliAsync("plugin", "validate", cnDir, "--json");
        Check(okJson.ExitCode == 0, "Chinese+space json pass failed");
        using (JsonDocument doc = ParseSingleJson(okJson.StdOut, okJson.StdErr, "cn pass"))
            Check(doc.RootElement.GetProperty("targetDirectory").GetString() == cnDir, "Chinese+space targetDirectory mismatch");

        // Lua syntax error on line 4
        string luaPath = Path.Combine(cnDir, "main.lua");
        string originalLua = await File.ReadAllTextAsync(luaPath);
        await File.WriteAllTextAsync(luaPath, "local a = 1\nlocal b = 2\nfunction broken(\n  return a + b\nend\n");
        var luaFail = await RunCliAsync("plugin", "validate", cnDir, "--json");
        Check(luaFail.ExitCode == CliExitCodes.PluginInvalid, "Lua syntax error must exit 1");
        using (JsonDocument doc = ParseSingleJson(luaFail.StdOut, luaFail.StdErr, "lua syntax"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.LuaSyntaxError &&
                  d.GetProperty("file").GetString() == "main.lua" &&
                  d.GetProperty("line").GetInt32() >= 3,
                $"Lua syntax diagnostic mismatch: {luaFail.StdOut}");
        }
        await File.WriteAllTextAsync(luaPath, originalLua);
        Check((await RunCliAsync("plugin", "validate", cnDir)).ExitCode == 0, "Lua fix did not recover");

        // Config JSON syntax error with Chinese chars before broken token to test UTF-8 column resolution
        string configPath = Path.Combine(cnDir, "config.json");
        await File.WriteAllTextAsync(configPath, "{\n  \"fields\": [\n    { \"key\": \"中文\", \"type\": \"TextBox\", \"default\": }\n  ]\n}\n");
        var cfgJsonFail = await RunCliAsync("plugin", "validate", cnDir, "--json");
        Check(cfgJsonFail.ExitCode == CliExitCodes.PluginInvalid, "config JSON syntax error must exit 1");
        using (JsonDocument doc = ParseSingleJson(cfgJsonFail.StdOut, cfgJsonFail.StdErr, "config json"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.ConfigJsonInvalid &&
                  d.GetProperty("file").GetString() == "config.json" &&
                  d.GetProperty("line").GetInt32() == 3 &&
                  d.GetProperty("column").GetInt32() > 1,
                $"config JSON diagnostic mismatch: {cfgJsonFail.StdOut}");
        }

        // Config semantic error (slider default out of range)
        await File.WriteAllTextAsync(configPath, """{"fields":[{"key":"delay","type":"Slider","min":1,"max":10,"default":99}]}""");
        var cfgSemFail = await RunCliAsync("plugin", "validate", cnDir, "--json");
        Check(cfgSemFail.ExitCode == CliExitCodes.PluginInvalid, "config semantic error must exit 1");
        using (JsonDocument doc = ParseSingleJson(cfgSemFail.StdOut, cfgSemFail.StdErr, "config semantic"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.ConfigInvalid &&
                  d.GetProperty("file").GetString() == "config.json",
                $"config semantic diagnostic mismatch: {cfgSemFail.StdOut}");
        }

        // Valid config restores pass
        await File.WriteAllTextAsync(configPath, """{"fields":[{"key":"delay","type":"Slider","min":1,"max":10,"default":5}]}""");
        var cfgFixed = await RunCliAsync("plugin", "validate", cnDir, "--json");
        Check(cfgFixed.ExitCode == 0, "config fix did not recover");
        using (JsonDocument doc = ParseSingleJson(cfgFixed.StdOut, cfgFixed.StdErr, "config fixed"))
            Check(doc.RootElement.GetProperty("plugin").GetProperty("files").GetProperty("hasConfig").GetBoolean(),
                "hasConfig should be true after adding valid config.json");
    }

    // 5. Invalid Manifest, Invalid UI Schema, Missing Entry, Limits
    {
        // Missing manifest.json
        string emptyDir = Path.Combine(tempRoot, "missing-manifest");
        Directory.CreateDirectory(emptyDir);
        var noManifest = await RunCliAsync("plugin", "validate", emptyDir, "--json");
        Check(noManifest.ExitCode == 1, "missing manifest must exit 1");
        using (JsonDocument doc = ParseSingleJson(noManifest.StdOut, noManifest.StdErr, "missing manifest"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ManifestMissing &&
                  doc.RootElement.GetProperty("diagnostics")[0].GetProperty("file").GetString() == "manifest.json",
                "missing manifest diagnostic mismatch");

        // Malformed manifest.json
        string badManifestJson = Path.Combine(tempRoot, "bad-manifest-json");
        Directory.CreateDirectory(badManifestJson);
        await File.WriteAllTextAsync(Path.Combine(badManifestJson, "manifest.json"), "{\n  \"id\": \"bad\",\n  \"name\": \n}");
        var mfJsonRes = await RunCliAsync("plugin", "validate", badManifestJson, "--json");
        Check(mfJsonRes.ExitCode == 1, "malformed manifest JSON must exit 1");
        using (JsonDocument doc = ParseSingleJson(mfJsonRes.StdOut, mfJsonRes.StdErr, "bad manifest json"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.ManifestJsonInvalid &&
                  d.GetProperty("file").GetString() == "manifest.json" &&
                  d.GetProperty("line").GetInt32() == 4 &&
                  d.GetProperty("column").GetInt32() >= 1,
                $"malformed manifest JSON mismatch: {mfJsonRes.StdOut}");
        }

        // Unknown permission in manifest
        string badPerm = Path.Combine(tempRoot, "bad-perm");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), badPerm);
        await File.WriteAllTextAsync(Path.Combine(badPerm, "manifest.json"),
            """{"id":"bad_perm","name":"Bad","version":"1.0","entry":"main.lua","targetProcess":"t","permissions":["unknown.perm"]}""");
        var permRes = await RunCliAsync("plugin", "validate", badPerm, "--json");
        Check(permRes.ExitCode == 1, "unknown permission must exit 1");
        using (JsonDocument doc = ParseSingleJson(permRes.StdOut, permRes.StdErr, "bad perm"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.ManifestPermissionUnknown,
                "unknown permission code mismatch");

        // Escaping entry path in manifest
        string escapeEntry = Path.Combine(tempRoot, "escape-entry");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), escapeEntry);
        await File.WriteAllTextAsync(Path.Combine(escapeEntry, "manifest.json"),
            """{"id":"esc","name":"Esc","version":"1.0","entry":"../outside.lua","targetProcess":"t","permissions":[]}""");
        var escRes = await RunCliAsync("plugin", "validate", escapeEntry, "--json");
        Check(escRes.ExitCode == 1, "escaping entry must exit 1");
        using (JsonDocument doc = ParseSingleJson(escRes.StdOut, escRes.StdErr, "escape entry"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.EntryPathInvalid,
                "escaping entry code mismatch");

        // Missing entry (top-level & nested)
        string missingEntry = Path.Combine(tempRoot, "missing-entry");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), missingEntry);
        File.Delete(Path.Combine(missingEntry, "main.lua"));
        var meRes = await RunCliAsync("plugin", "validate", missingEntry, "--json");
        Check(meRes.ExitCode == 1, "missing top-level entry must exit 1");
        using (JsonDocument doc = ParseSingleJson(meRes.StdOut, meRes.StdErr, "missing entry"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.EntryMissing &&
                  doc.RootElement.GetProperty("diagnostics")[0].GetProperty("file").GetString() == "main.lua",
                "missing top-level entry diagnostic mismatch");

        await File.WriteAllTextAsync(Path.Combine(missingEntry, "manifest.json"),
            """{"id":"missing_nested","name":"Missing","version":"1.0","entry":"sub/missing.lua","targetProcess":"t","permissions":[]}""");
        var meNested = await RunCliAsync("plugin", "validate", missingEntry, "--json");
        Check(meNested.ExitCode == 1, "missing nested entry must exit 1");
        using (JsonDocument doc = ParseSingleJson(meNested.StdOut, meNested.StdErr, "missing nested entry"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.EntryMissing &&
                  doc.RootElement.GetProperty("diagnostics")[0].GetProperty("file").GetString() == "sub/missing.lua",
                $"missing nested entry diagnostic mismatch: {meNested.StdOut}");

        // Invalid UI Schema JSON & semantic
        string badUi = Path.Combine(tempRoot, "bad-ui");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), badUi);
        await File.WriteAllTextAsync(Path.Combine(badUi, "ui.json"), "{\n  \"type\": \"Page\",\n  \"id\": \n}");
        var uiJsonRes = await RunCliAsync("plugin", "validate", badUi, "--json");
        Check(uiJsonRes.ExitCode == 1, "invalid UI JSON must exit 1");
        using (JsonDocument doc = ParseSingleJson(uiJsonRes.StdOut, uiJsonRes.StdErr, "bad ui json"))
        {
            var d = doc.RootElement.GetProperty("diagnostics")[0];
            Check(d.GetProperty("code").GetString() == CliErrorCodes.UiSchemaJsonInvalid &&
                  d.GetProperty("file").GetString() == "ui.json" &&
                  d.GetProperty("line").GetInt32() == 4 &&
                  d.GetProperty("column").GetInt32() >= 1,
                $"bad UI JSON mismatch: {uiJsonRes.StdOut}");
        }

        await File.WriteAllTextAsync(Path.Combine(badUi, "ui.json"), """{"type":"UnsupportedWidget","id":"root"}""");
        var uiSemRes = await RunCliAsync("plugin", "validate", badUi, "--json");
        Check(uiSemRes.ExitCode == 1, "invalid UI schema must exit 1");
        using (JsonDocument doc = ParseSingleJson(uiSemRes.StdOut, uiSemRes.StdErr, "bad ui schema"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UiSchemaInvalid &&
                  doc.RootElement.GetProperty("diagnostics")[0].GetProperty("file").GetString() == "ui.json",
                "bad UI schema diagnostic mismatch");

        await File.WriteAllTextAsync(Path.Combine(badUi, "ui.json"), "   ");
        var uiEmptyRes = await RunCliAsync("plugin", "validate", badUi, "--json");
        Check(uiEmptyRes.ExitCode == 1, "whitespace UI schema must exit 1");
        using (JsonDocument doc = ParseSingleJson(uiEmptyRes.StdOut, uiEmptyRes.StdErr, "whitespace ui"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.UiSchemaInvalid,
                "whitespace UI schema code mismatch");

        // Size limit check (> 1 MiB)
        string hugeDir = Path.Combine(tempRoot, "huge-file");
        CopyDirectory(Path.Combine(repoRoot, "plugins", "recovery_probe"), hugeDir);
        await File.WriteAllBytesAsync(Path.Combine(hugeDir, "huge.lua"), new byte[PluginUpdatePipeline.MaxFileBytes + 1]);
        var hugeRes = await RunCliAsync("plugin", "validate", hugeDir, "--json");
        Check(hugeRes.ExitCode == 1, "oversized file must exit 1");
        using (JsonDocument doc = ParseSingleJson(hugeRes.StdOut, hugeRes.StdErr, "huge file"))
            Check(doc.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString() == CliErrorCodes.FileSizeExceeded &&
                  doc.RootElement.GetProperty("diagnostics")[0].GetProperty("file").GetString() == "huge.lua",
                "oversized file diagnostic mismatch");
    }

    // 6. Compile-only verification + CLI vs Host parity check
    {
        string parityRoot = Path.Combine(tempRoot, "host-parity");
        string pluginDir = Path.Combine(parityRoot, "compile_only_probe");
        Directory.CreateDirectory(pluginDir);
        string sentinel = Path.Combine(tempRoot, "lua-must-not-run.sentinel");
        string escapedSentinel = sentinel.Replace("\\", "\\\\");

        string validManifest = """{"id":"compile_only_probe","name":"Compile Only","version":"1.0","entry":"main.lua","targetProcess":"none","permissions":[]}""";
        string validUi = """{"type":"Page","id":"root","title":"Compile Only"}""";
        string runtimeBoomLua = $"""
            local f = io.open("{escapedSentinel}", "w")
            if f then f:write("executed") f:close() end
            error("boom: runtime code must never run during validation")
            function on_init() error("on_init must not run") end
            """;

        await File.WriteAllTextAsync(Path.Combine(pluginDir, "manifest.json"), validManifest);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "ui.json"), validUi);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "main.lua"), runtimeBoomLua);

        var compileOnlyCli = await RunCliAsync("plugin", "validate", pluginDir, "--json");
        Check(compileOnlyCli.ExitCode == 0 && !File.Exists(sentinel),
            "compile-only Lua that throws at runtime must pass validation without executing");
        Check(await HostAcceptsAsync(parityRoot, "compile_only_probe") && !File.Exists(sentinel),
            "host must also accept compile-only Lua without executing");

        var mutations = new (string Name, string File, string? Content, bool ExpectedValid)[]
        {
            ("valid", "main.lua", runtimeBoomLua, true),
            ("lua-syntax", "main.lua", "function broken(", false),
            ("config-invalid", "config.json", """{"fields":[{"key":"bad","type":"Slider","min":10,"max":1,"default":5}]}""", false),
            ("ui-invalid", "ui.json", """{"type":"Page","id":"dup","children":[{"type":"ButtonCard","id":"dup","command":"x"}]}""", false),
            ("manifest-invalid", "manifest.json", """{"id":"compile_only_probe","name":"","version":"1.0","entry":"main.lua","targetProcess":"none","permissions":[]}""", false),
            ("entry-missing", "main.lua", null, false),
        };

        foreach (var (name, relFile, content, expectedValid) in mutations)
        {
            // Reset to clean state
            await File.WriteAllTextAsync(Path.Combine(pluginDir, "manifest.json"), validManifest);
            await File.WriteAllTextAsync(Path.Combine(pluginDir, "ui.json"), validUi);
            await File.WriteAllTextAsync(Path.Combine(pluginDir, "main.lua"), runtimeBoomLua);
            string cfg = Path.Combine(pluginDir, "config.json");
            if (File.Exists(cfg)) File.Delete(cfg);

            string target = Path.Combine(pluginDir, relFile);
            if (content is null) File.Delete(target);
            else await File.WriteAllTextAsync(target, content);

            bool cliValid = (await RunCliAsync("plugin", "validate", pluginDir, "--json")).ExitCode == 0;
            bool hostValid = await HostAcceptsAsync(parityRoot, "compile_only_probe");
            Check(cliValid == expectedValid && hostValid == expectedValid,
                $"CLI/Host mismatch on '{name}': expected={expectedValid}, cli={cliValid}, host={hostValid}");
        }
    }

    // 7. Strict UTF-8 BOM & encoding regression (P2: valid BOM/no-BOM pass; invalid bytes with/without BOM and UTF-16 BOM rejected by both CLI and host)
    {
        string bomRoot = Path.Combine(tempRoot, "encoding-bom");
        string bomDir = Path.Combine(bomRoot, "bom_probe");
        Directory.CreateDirectory(bomDir);
        string validManifest = """{"id":"bom_probe","name":"BOM Probe","version":"1.0","entry":"main.lua","targetProcess":"none","permissions":[]}""";
        byte[] utf8Bom = [0xEF, 0xBB, 0xBF];
        byte[] validLuaBytes = Encoding.UTF8.GetBytes("-- 中文注释\nfunction on_tick() end\n");
        byte[] invalidTail = [.. Encoding.UTF8.GetBytes("local x = 1\n-- "), 0xFF, 0x80, (byte)'\n'];

        var encodingCases = new (string Name, byte[] ManifestBytes, byte[] LuaBytes, bool ExpectedValid)[]
        {
            ("valid-no-bom", Encoding.UTF8.GetBytes(validManifest), validLuaBytes, true),
            ("valid-utf8-bom", [.. utf8Bom, .. Encoding.UTF8.GetBytes(validManifest)], [.. utf8Bom, .. validLuaBytes], true),
            ("invalid-no-bom", Encoding.UTF8.GetBytes(validManifest), invalidTail, false),
            ("invalid-with-bom", Encoding.UTF8.GetBytes(validManifest), [.. utf8Bom, .. invalidTail], false),
            ("utf16le-bom", Encoding.UTF8.GetBytes(validManifest), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("function on_tick() end\n")], false),
        };

        foreach (var (name, mfBytes, luaBytes, expectedValid) in encodingCases)
        {
            await File.WriteAllBytesAsync(Path.Combine(bomDir, "manifest.json"), mfBytes);
            await File.WriteAllBytesAsync(Path.Combine(bomDir, "main.lua"), luaBytes);

            var cliRes = await RunCliAsync("plugin", "validate", bomDir, "--json");
            bool hostValid = await HostAcceptsAsync(bomRoot, "bom_probe");
            if (expectedValid)
            {
                Check(cliRes.ExitCode == CliExitCodes.Valid && hostValid,
                    $"encoding case '{name}' should pass in both CLI and host: {cliRes.StdOut}");
            }
            else
            {
                Check(cliRes.ExitCode == CliExitCodes.PluginInvalid && !hostValid,
                    $"encoding case '{name}' must fail in both CLI and host (exit={cliRes.ExitCode}, host={hostValid})");
                using JsonDocument doc = ParseSingleJson(cliRes.StdOut, cliRes.StdErr, name);
                var d = doc.RootElement.GetProperty("diagnostics")[0];
                Check(d.GetProperty("code").GetString() == CliErrorCodes.FileEncodingInvalid &&
                      d.GetProperty("file").GetString() == "main.lua",
                    $"encoding case '{name}' diagnostic mismatch: {cliRes.StdOut}");
            }
        }
    }

    // 8. Original-snapshot JSON location regression (P3: never re-read disk; null column when snapshot text unavailable)
    {
        string snapDir = Path.Combine(tempRoot, "snapshot-location");
        Directory.CreateDirectory(snapDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        string brokenManifest = "{\n  \"id\": \"中文插件\", \"bad\": }\n";
        await File.WriteAllTextAsync(manifestPath, brokenManifest);

        Exception? capturedEx = null;
        try
        {
            await new PluginUpdatePipeline().PrepareAsync(snapDir, 0);
        }
        catch (JsonException ex)
        {
            capturedEx = ex;
        }
        Check(capturedEx is JsonException, "expected JsonException from PrepareAsync on broken manifest");
        Check(capturedEx!.Data[PluginUpdatePipeline.DiagnosticSourceTextKey] is string tagged && tagged == brokenManifest,
            "PrepareAsync did not tag captured manifest snapshot text");

        // Overwrite manifest.json on disk with a 2-line ASCII file so a disk re-read would
        // map byte offset 31 to column 32 instead of the captured Chinese snapshot's column 24.
        await File.WriteAllTextAsync(manifestPath, "{\n  \"id\": \"12345678901234567890123456789012345\"\n}");
        int expectedCol = brokenManifest.Split('\n')[1].IndexOf('}') + 1; // 24 (UTF-8 byte offset is 31)
        PluginValidationReport snapReport = PluginValidator.MapException(snapDir, null, capturedEx);
        Check(snapReport.ExitCode == CliExitCodes.PluginInvalid &&
              snapReport.Diagnostics.Count == 1 &&
              snapReport.Diagnostics[0].Code == CliErrorCodes.ManifestJsonInvalid &&
              snapReport.Diagnostics[0].File == "manifest.json" &&
              snapReport.Diagnostics[0].Line == 2 &&
              snapReport.Diagnostics[0].Column == expectedCol,
            $"manifest snapshot location drifted after disk mutation: expected col={expectedCol}, got line={snapReport.Diagnostics[0].Line}, col={snapReport.Diagnostics[0].Column}");

        // Without snapshot text, column must stay null rather than guessing raw byte offset.
        capturedEx.Data.Remove(PluginUpdatePipeline.DiagnosticSourceTextKey);
        PluginValidationReport noSnapReport = PluginValidator.MapException(snapDir, null, capturedEx);
        Check(noSnapReport.Diagnostics[0].Line == 2 && noSnapReport.Diagnostics[0].Column is null,
            $"missing snapshot text should leave column null, got {noSnapReport.Diagnostics[0].Column}");

        // Mismatched shorter text must also leave column null.
        var (mismatchLine, mismatchCol) = PluginValidator.ResolveJsonLocation("{\n  \"a\":\n}", (JsonException)capturedEx);
        Check(mismatchLine == 2 && mismatchCol is null,
            $"mismatched snapshot text should leave column null, got {mismatchCol}");
    }

    // 5D-03: Declarative recovery.json CLI validation (positive + negative diagnostics).
    {
        string calcRecSrc = Path.Combine(repoRoot, "samples", "calculator-recovery", "plugin");
        var (validExit, validOut, _) = await RunCliAsync(["plugin", "validate", calcRecSrc, "--json"]);
        Check(validExit == CliExitCodes.Valid, $"calculator-recovery validate expected exit 0, got {validExit}: {validOut}");
        using (var doc = JsonDocument.Parse(validOut))
        {
            Check(doc.RootElement.GetProperty("ok").GetBoolean() &&
                  doc.RootElement.GetProperty("plugin").GetProperty("id").GetString() == "calculator_recovery" &&
                  doc.RootElement.GetProperty("plugin").GetProperty("files").GetProperty("captured").GetInt32() == 5,
                $"calculator-recovery validate JSON unexpected: {validOut}");
        }

        async Task CheckRecoveryInvalidAsync(string name, string recJson, string expectedCode, bool corruptPng = false, bool expectLine = false)
        {
            string dir = Path.Combine(tempRoot, "rec-cli-" + name);
            Directory.CreateDirectory(dir);
            foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "display_0.png" })
                File.Copy(Path.Combine(calcRecSrc, f), Path.Combine(dir, f), true);
            await File.WriteAllTextAsync(Path.Combine(dir, "recovery.json"), recJson);
            if (corruptPng) await File.WriteAllBytesAsync(Path.Combine(dir, "display_0.png"), [0x89, 0x50, 0x4E, 0x47, 0x00]);
            var (code, stdout, _) = await RunCliAsync(["plugin", "validate", dir, "--json"]);
            Check(code == CliExitCodes.PluginInvalid, $"CLI recovery case '{name}' expected exit 1, got {code}: {stdout}");
            using var d = JsonDocument.Parse(stdout);
            var diag = d.RootElement.GetProperty("diagnostics")[0];
            Check(!d.RootElement.GetProperty("ok").GetBoolean() &&
                  diag.GetProperty("code").GetString() == expectedCode &&
                  diag.GetProperty("stage").GetString() == "recovery",
                $"CLI recovery case '{name}' expected {expectedCode}/recovery, got: {stdout}");
            if (expectLine)
                Check(diag.GetProperty("line").GetInt32() >= 1, $"CLI recovery case '{name}' expected line number: {stdout}");
        }

        await CheckRecoveryInvalidAsync("bad-json", "{\n  \"schemaVersion\": ,\n}", CliErrorCodes.RecoveryJsonInvalid, expectLine: true);
        await CheckRecoveryInvalidAsync("bad-type", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"script","template":"display_0.png","threshold":0.9}]}""", CliErrorCodes.RecoveryValidatorTypeUnsupported);
        await CheckRecoveryInvalidAsync("dup", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9},{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9}]}""", CliErrorCodes.RecoveryScenarioDuplicate);
        await CheckRecoveryInvalidAsync("escape", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"../display_0.png","threshold":0.9}]}""", CliErrorCodes.RecoveryTemplatePathInvalid);
        await CheckRecoveryInvalidAsync("missing", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"missing.png","threshold":0.9}]}""", CliErrorCodes.RecoveryTemplateMissing);
        await CheckRecoveryInvalidAsync("corrupt", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0.9}]}""", CliErrorCodes.RecoveryTemplateInvalid, corruptPng: true);
        await CheckRecoveryInvalidAsync("threshold", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":0}]}""", CliErrorCodes.RecoveryThresholdInvalid);
        await CheckRecoveryInvalidAsync("threshold-underflow", """{"schemaVersion":1,"validators":[{"reason":"r1","type":"template_match","template":"display_0.png","threshold":1e-60}]}""", CliErrorCodes.RecoveryThresholdInvalid);

        // Degenerate templates (black, white, solid color, alpha-only-varying RGBA) rejected via CLI with RECOVERY_TEMPLATE_DEGENERATE (exit 1)
        static byte[] MakeSolidPngCli(int w, int h, byte r, byte g, byte b, bool rgba = false, bool varyAlpha = false)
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

        foreach (var (name, bytes) in new[]
        {
            ("black", MakeSolidPngCli(16, 16, 0, 0, 0)),
            ("white", MakeSolidPngCli(16, 16, 255, 255, 255)),
            ("solid", MakeSolidPngCli(16, 16, 10, 200, 30)),
            ("alpha-only", MakeSolidPngCli(16, 16, 80, 80, 80, rgba: true, varyAlpha: true))
        })
        {
            string dir = Path.Combine(tempRoot, "rec-cli-degen-" + name);
            Directory.CreateDirectory(dir);
            foreach (string f in new[] { "manifest.json", "main.lua", "ui.json", "recovery.json" })
                File.Copy(Path.Combine(calcRecSrc, f), Path.Combine(dir, f), true);
            await File.WriteAllBytesAsync(Path.Combine(dir, "display_0.png"), bytes);
            var (code, stdout, _) = await RunCliAsync(["plugin", "validate", dir, "--json"]);
            Check(code == CliExitCodes.PluginInvalid, $"CLI degenerate '{name}' expected exit 1, got {code}: {stdout}");
            using var d = JsonDocument.Parse(stdout);
            var diag = d.RootElement.GetProperty("diagnostics")[0];
            Check(!d.RootElement.GetProperty("ok").GetBoolean() &&
                  diag.GetProperty("code").GetString() == CliErrorCodes.RecoveryTemplateDegenerate &&
                  diag.GetProperty("stage").GetString() == "recovery",
                $"CLI degenerate '{name}' expected RECOVERY_TEMPLATE_DEGENERATE/recovery, got: {stdout}");
        }

        // Real OpenCV parity check: valid calculator display_0.png matches real Calculator 0 frame and rejects 70 frame
        string calc0Frame = Path.Combine(repoRoot, "artifacts", "5d03-evidence", "live", "run-live-20261215-120549-3f922a", "frames", "01-normal-before-0.png");
        string calc70Frame = Path.Combine(repoRoot, "artifacts", "5d03-evidence", "live", "run-live-20261215-120549-3f922a", "frames", "03-recovery-before-70.png");
        string calcTpl0 = Path.Combine(calcRecSrc, "display_0.png");
        if (File.Exists(calc0Frame) && File.Exists(calc70Frame))
        {
            var (m0Exit, m0Out, _) = await RunCliAsync(["vision", "match", "--image", calc0Frame, "--template", calcTpl0, "--threshold", "0.90", "--json"]);
            Check(m0Exit == 0, $"Real OpenCV calculator display_0 positive match failed: {m0Out}");
            using (var d0 = JsonDocument.Parse(m0Out))
                Check(d0.RootElement.GetProperty("matchCount").GetInt32() >= 1, $"Expected >=1 match on 0 frame: {m0Out}");

            var (m70Exit, m70Out, _) = await RunCliAsync(["vision", "match", "--image", calc70Frame, "--template", calcTpl0, "--threshold", "0.90", "--json"]);
            Check(m70Exit == 0, $"Real OpenCV calculator display_0 negative match command failed: {m70Out}");
            using (var d70 = JsonDocument.Parse(m70Out))
                Check(d70.RootElement.GetProperty("matchCount").GetInt32() == 0, $"Expected 0 matches on 70 frame: {m70Out}");
        }
    }

    Console.WriteLine($"5A-01 Rug.Cli.Tests PASS ({checks} checks): help/usage, env errors, Chinese+space paths, controlled plugin fix loop, manifest/config/ui/entry/limits, BOM encoding, snapshot-only JSON columns, compile-only Lua and CLI/Host parity.");

    int traceChecks = await TraceInspectTests.RunAsync(repoRoot, tempRoot);
    Console.WriteLine($"5A-02 Rug.Cli.Tests PASS ({traceChecks} checks): trace help/usage, controlled sample pagination & operationId filter parity, read-only guarantee, Incomplete/Corrupt/UnsupportedFormat/CapacityExceeded/NotFound matrix, and Valid trace business-failure/unknown preservation.");
    int visionChecks = await VisionMatchTests.RunAsync(tempRoot);
    Console.WriteLine($"5A-03 Rug.Cli.Tests PASS ({visionChecks} checks): vision help/usage, real OpenCV full-image & ROI parity, NoMatch, 64-result cap warning, Chinese+space paths, OOB ROI, corrupt PNGs, oversized header/file, missing files, and native dependency diagnostics.");
    Console.WriteLine($"ALL Rug.Cli.Tests PASS ({checks + traceChecks + visionChecks} total checks).");
}
finally
{
    if (Directory.Exists(tempRoot))
        Directory.Delete(tempRoot, recursive: true);
}
return 0;

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "Rug.slnx")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate Rug.slnx above " + AppContext.BaseDirectory);
}

internal sealed class NoAnomaly : IAnomalyLogger
{
    public Task<string> LogAnomalyAsync(TaskExecutionContext context, string reason, string detail) =>
        throw new NotSupportedException();
}
