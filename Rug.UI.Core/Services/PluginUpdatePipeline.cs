#nullable enable
using System.Text;
using System.Text.Json;
using NLua;
using Rug.UI.Core.Models;
using Rug.UI.Core.Schema;

namespace Rug.UI.Core.Services;

/// <summary>Prepare reads each bounded file once; Validate compiles, never runs plugin code.</summary>
public sealed class PluginUpdatePipeline
{
    public const int MaxFileBytes = 1024 * 1024, MaxTotalBytes = 4 * 1024 * 1024, MaxFiles = 128, MaxDirectories = 128;
    public const string DiagnosticStageKey = "Rug.PluginValidation.Stage";
    public const string DiagnosticFileKey = "Rug.PluginValidation.File";
    public const string DiagnosticCodeKey = "Rug.PluginValidation.Code";
    public const string DiagnosticSourceTextKey = "Rug.PluginValidation.SourceText";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal Func<PluginCandidate, CancellationToken, Task>? BeforeValidation { get; set; }
    internal Func<PluginSnapshot, CancellationToken, Task>? AfterValidation { get; set; }
    private static void Tag(Exception error, string stage, string? file = null, string? code = null, string? sourceText = null)
    {
        if (!error.Data.Contains(DiagnosticStageKey)) error.Data[DiagnosticStageKey] = stage;
        if (file is not null && !error.Data.Contains(DiagnosticFileKey)) error.Data[DiagnosticFileKey] = file;
        if (code is not null && !error.Data.Contains(DiagnosticCodeKey)) error.Data[DiagnosticCodeKey] = code;
        if (sourceText is not null && !error.Data.Contains(DiagnosticSourceTextKey)) error.Data[DiagnosticSourceTextKey] = sourceText;
    }
    private static string DecodeStrictUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return StrictUtf8.GetString(bytes);
    }
    /// <summary>@shape return: <=128 detached text files, <=4MiB total, optional absence recorded.
    /// @source directory: host-verified immediate plugin installation</summary>
    public async Task<PluginCandidate> PrepareAsync(string directory, long revision, CancellationToken token = default)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            {
                var ex = new InvalidDataException("Plugin directory is a link.");
                Tag(ex, "prepare", null, "PLUGIN_DIR_SYMLINK_REJECTED");
                throw ex;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Tag(ex, "prepare");
            throw;
        }
        var files = new Dictionary<string, PluginFileSnapshot>(StringComparer.OrdinalIgnoreCase);
        int total = 0, directories = 0, entries = 0;
        async Task Read(string path, bool required, string stage)
        {
            token.ThrowIfCancellationRequested(); string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            if (files.ContainsKey(relative)) return;
            if (files.Count >= MaxFiles)
            {
                var ex = new InvalidDataException("Candidate file capacity exceeded.");
                Tag(ex, stage, relative, "FILE_COUNT_EXCEEDED");
                throw ex;
            }
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    var ex = new InvalidDataException("Candidate file is a link.");
                    Tag(ex, stage, relative, "FILE_SYMLINK_REJECTED");
                    throw ex;
                }
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
                if (stream.Length > MaxFileBytes || stream.Length > MaxTotalBytes - total)
                {
                    var ex = new InvalidDataException("Candidate size exceeded.");
                    Tag(ex, stage, relative, "FILE_SIZE_EXCEEDED");
                    throw ex;
                }
                byte[] bytes = new byte[(int)stream.Length]; await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                if (stream.ReadByte() != -1)
                {
                    var ex = new IOException("Candidate file grew during capture.");
                    Tag(ex, stage, relative, "IO_READ_FAILED");
                    throw ex;
                }
                total += bytes.Length;
                files.Add(relative, new(relative, true, DecodeStrictUtf8(bytes), CheckpointJson.Hash(bytes), bytes.Length));
            }
            catch (FileNotFoundException) when (!required) { files.Add(relative, new(relative, false, null, null, 0)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Tag(ex, stage, relative);
                throw;
            }
        }
        async Task Walk(string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            string relativeDir = path.Equals(directory, StringComparison.OrdinalIgnoreCase) ? "." : Path.GetRelativePath(directory, path).Replace('\\', '/');
            try
            {
                if (++directories > MaxDirectories || depth > 8 || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    var ex = new InvalidDataException("Candidate directory limit/link.");
                    Tag(ex, "prepare", relativeDir == "." ? null : relativeDir, "DIRECTORY_LIMIT_OR_LINK");
                    throw ex;
                }
                foreach (var file in System.IO.Directory.EnumerateFiles(path).Take(4097).Order(StringComparer.Ordinal))
                {
                    if (++entries > 4096)
                    {
                        var ex = new InvalidDataException("Candidate directory entry limit exceeded.");
                        Tag(ex, "prepare", relativeDir == "." ? null : relativeDir, "DIRECTORY_ENTRY_LIMIT_EXCEEDED");
                        throw ex;
                    }
                    if (Path.GetExtension(file).Equals(".lua", StringComparison.OrdinalIgnoreCase)) await Read(file, true, "lua").ConfigureAwait(false);
                }
                foreach (var child in System.IO.Directory.EnumerateDirectories(path).Take(MaxDirectories + 1).Order(StringComparer.Ordinal)) await Walk(child, depth + 1).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Tag(ex, "prepare", relativeDir == "." ? null : relativeDir);
                throw;
            }
        }
        await Read(Path.Combine(directory, "manifest.json"), true, "manifest").ConfigureAwait(false);
        string manifestText = files["manifest.json"].Text!;
        PluginManifest declaration;
        try
        {
            declaration = JsonSerializer.Deserialize<PluginManifest>(manifestText, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("Null manifest.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Tag(ex, "manifest", "manifest.json", sourceText: manifestText);
            throw;
        }
        string entry = declaration.Entry;
        if (string.IsNullOrWhiteSpace(entry) || Path.IsPathRooted(entry) || entry.Split('/', '\\').Any(p => p is ".." or "." or ""))
        {
            var ex = new InvalidDataException("Entry must remain inside the candidate.");
            Tag(ex, "manifest", "manifest.json", "ENTRY_PATH_INVALID");
            throw ex;
        }
        async Task ReadBinary(string fullPath, string relative, string stage)
        {
            token.ThrowIfCancellationRequested();
            if (files.ContainsKey(relative)) return;
            if (files.Count >= MaxFiles)
            {
                var ex = new InvalidDataException("Candidate file capacity exceeded.");
                Tag(ex, stage, relative, "FILE_COUNT_EXCEEDED");
                throw ex;
            }
            try
            {
                if (File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
                {
                    var ex = new InvalidDataException("Recovery template file is a link.");
                    Tag(ex, stage, relative, "RECOVERY_TEMPLATE_PATH_INVALID");
                    throw ex;
                }
                await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
                if (stream.Length <= 0 || stream.Length > MaxFileBytes || stream.Length > MaxTotalBytes - total)
                {
                    var ex = new InvalidDataException("Recovery template size is invalid or exceeds candidate limits.");
                    Tag(ex, stage, relative, "RECOVERY_TEMPLATE_INVALID");
                    throw ex;
                }
                byte[] bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                if (stream.ReadByte() != -1)
                {
                    var ex = new IOException("Recovery template file grew during capture.");
                    Tag(ex, stage, relative, "IO_READ_FAILED");
                    throw ex;
                }
                total += bytes.Length;
                files.Add(relative, new(relative, true, null, CheckpointJson.Hash(bytes), bytes.Length, bytes));
            }
            catch (FileNotFoundException)
            {
                var ex = new InvalidDataException($"Declared recovery template '{relative}' was not found.");
                Tag(ex, stage, relative, "RECOVERY_TEMPLATE_MISSING");
                throw ex;
            }
            catch (DirectoryNotFoundException)
            {
                var ex = new InvalidDataException($"Declared recovery template '{relative}' was not found.");
                Tag(ex, stage, relative, "RECOVERY_TEMPLATE_MISSING");
                throw ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Tag(ex, stage, relative);
                throw;
            }
        }
        await Walk(directory, 0).ConfigureAwait(false);
        await Read(Path.Combine(directory, entry), true, "entry").ConfigureAwait(false);
        await Read(Path.Combine(directory, "config.json"), false, "config").ConfigureAwait(false);
        await Read(Path.Combine(directory, "ui.json"), false, "ui").ConfigureAwait(false);
        string recoveryPath = Path.Combine(directory, "recovery.json");
        if (File.Exists(recoveryPath))
        {
            await Read(recoveryPath, true, "recovery").ConfigureAwait(false);
            string recText = files["recovery.json"].Text!;
            try
            {
                using var recDoc = JsonDocument.Parse(recText);
                if (recDoc.RootElement.ValueKind == JsonValueKind.Object &&
                    recDoc.RootElement.TryGetProperty("validators", out var validatorsEl) &&
                    validatorsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in validatorsEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object ||
                            !item.TryGetProperty("template", out var tplEl) ||
                            tplEl.ValueKind != JsonValueKind.String) continue;
                        string rawTpl = tplEl.GetString() ?? "";
                        string resolved;
                        try
                        {
                            resolved = TemplateResourcePath.ResolveInside(directory, rawTpl);
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            var missing = new InvalidDataException($"Declared recovery template '{rawTpl}' was not found.", ex);
                            Tag(missing, "recovery", rawTpl, "RECOVERY_TEMPLATE_MISSING");
                            throw missing;
                        }
                        catch (Exception ex)
                        {
                            var invalid = new InvalidDataException($"Recovery template path '{rawTpl}' is invalid: {ex.Message}", ex);
                            Tag(invalid, "recovery", "recovery.json", "RECOVERY_TEMPLATE_PATH_INVALID");
                            throw invalid;
                        }
                        string rel = Path.GetRelativePath(directory, resolved).Replace('\\', '/');
                        if (!rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        {
                            var invalid = new InvalidDataException($"Recovery template '{rel}' must be a .png image.");
                            Tag(invalid, "recovery", "recovery.json", "RECOVERY_TEMPLATE_PATH_INVALID");
                            throw invalid;
                        }
                        await ReadBinary(resolved, rel, "recovery").ConfigureAwait(false);
                    }
                }
            }
            catch (JsonException ex)
            {
                Tag(ex, "recovery", "recovery.json", sourceText: recText);
                throw;
            }
        }
        return new(directory, revision, files);
    }
    public async Task<PluginSnapshot> ValidateAsync(PluginCandidate candidate, CancellationToken token = default)
    {
        if (BeforeValidation is not null) await BeforeValidation(candidate, token).ConfigureAwait(false);
        PluginManifest manifest;
        try
        {
            manifest = PluginManager.ParseManifest(candidate.Directory, candidate.Files["manifest.json"].Text!,
                candidate.Files.Where(p => p.Value.Exists).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Tag(ex, "manifest", "manifest.json");
            throw;
        }
        PluginConfig config;
        try
        {
            config = PluginManager.ParseConfig(manifest.Id, candidate.Files["config.json"].Text);
            foreach (var value in config.Defaults.Values) _ = StateStore.CloneValue(value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Tag(ex, "config", "config.json");
            throw;
        }
        manifest = manifest with { Configuration = config.Defaults };
        if (candidate.Files["ui.json"].Text is { } json)
        {
            try { new SchemaParser().Parse(json); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Tag(ex, "ui", "ui.json");
                throw;
            }
        }
        await Task.Run(() =>
        {
            using var lua = new Lua(); lua.State.Encoding = Encoding.UTF8;
            foreach (var file in candidate.Files.Values
                .Where(f => f.Exists && (f.Path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) || f.Path.Equals(manifest.Entry.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                try { using var compiled = lua.LoadString(file.Text!, "@" + file.Path); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Tag(ex, "lua", file.Path);
                    throw;
                }
            }
        }, token).ConfigureAwait(false);
        PluginRecoverySpec? recovery = null;
        if (candidate.Files.TryGetValue("recovery.json", out var recFile) && recFile.Exists)
        {
            recovery = ParseAndValidateRecovery(candidate, recFile.Text!);
        }
        string Hash(bool runtime) => CheckpointJson.Hash(JsonSerializer.SerializeToUtf8Bytes(candidate.Files.Values
            .Where(f => !runtime || !f.Path.Equals("ui.json", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => new { f.Path, f.Exists, f.ContentHash })));
        var snapshot = new PluginSnapshot(candidate, manifest, Hash(false), Hash(true), recovery);
        if (AfterValidation is not null) await AfterValidation(snapshot, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); return snapshot;
    }

    private static PluginRecoverySpec ParseAndValidateRecovery(PluginCandidate candidate, string jsonText)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(jsonText); }
        catch (JsonException ex)
        {
            Tag(ex, "recovery", "recovery.json", sourceText: jsonText);
            throw;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                var ex = new InvalidDataException("recovery.json root must be a JSON object.");
                Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                throw ex;
            }
            string[] allowedRoot = ["schemaVersion", "validators"];
            var rootNames = root.EnumerateObject().Select(p => p.Name).ToArray();
            if (rootNames.Length != rootNames.Distinct(StringComparer.Ordinal).Count() ||
                rootNames.Any(n => !allowedRoot.Contains(n, StringComparer.Ordinal)))
            {
                var ex = new InvalidDataException("recovery.json contains unsupported or duplicate root properties.");
                Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                throw ex;
            }
            if (!root.TryGetProperty("schemaVersion", out var verEl) || verEl.ValueKind != JsonValueKind.Number ||
                !verEl.TryGetInt32(out int schemaVersion) || schemaVersion != 1)
            {
                var ex = new InvalidDataException("recovery.json schemaVersion must be integer 1.");
                Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                throw ex;
            }
            if (!root.TryGetProperty("validators", out var validatorsEl) || validatorsEl.ValueKind != JsonValueKind.Array)
            {
                var ex = new InvalidDataException("recovery.json validators must be a non-empty array.");
                Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                throw ex;
            }
            int count = validatorsEl.GetArrayLength();
            if (count is < 1 or > 32)
            {
                var ex = new InvalidDataException("recovery.json validators must contain between 1 and 32 entries.");
                Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                throw ex;
            }
            string[] allowedItem = ["reason", "type", "template", "threshold"];
            var seenReasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var specs = new List<PluginRecoveryValidatorSpec>(count);
            foreach (var item in validatorsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    var ex = new InvalidDataException("Each recovery validator entry must be a JSON object.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                    throw ex;
                }
                var itemNames = item.EnumerateObject().Select(p => p.Name).ToArray();
                if (itemNames.Length != itemNames.Distinct(StringComparer.Ordinal).Count() ||
                    itemNames.Any(n => !allowedItem.Contains(n, StringComparer.Ordinal)))
                {
                    var ex = new InvalidDataException("Recovery validator entry contains unsupported or duplicate properties.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                    throw ex;
                }
                if (!item.TryGetProperty("reason", out var reasonEl) || reasonEl.ValueKind != JsonValueKind.String)
                {
                    var ex = new InvalidDataException("Recovery validator reason must be a non-empty string.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                    throw ex;
                }
                string reason = reasonEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(reason) || reason.Length > 256 || !string.Equals(reason, reason.Trim(), StringComparison.Ordinal))
                {
                    var ex = new InvalidDataException("Recovery validator reason must be a trimmed non-empty string (<= 256 chars).");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                    throw ex;
                }
                if (!seenReasons.Add(reason))
                {
                    var ex = new InvalidDataException($"Duplicate recovery scenario '{reason}' in recovery.json.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCENARIO_DUPLICATE");
                    throw ex;
                }
                if (!item.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                {
                    var ex = new InvalidDataException("Recovery validator type must be a string.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_SCHEMA_INVALID");
                    throw ex;
                }
                string type = typeEl.GetString() ?? "";
                if (!string.Equals(type, "template_match", StringComparison.Ordinal))
                {
                    var ex = new InvalidDataException($"Unsupported recovery validator type '{type}'. Supported types: template_match.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_VALIDATOR_TYPE_UNSUPPORTED");
                    throw ex;
                }
                if (!item.TryGetProperty("template", out var tplEl) || tplEl.ValueKind != JsonValueKind.String)
                {
                    var ex = new InvalidDataException("Recovery validator template must be a relative .png path.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_TEMPLATE_PATH_INVALID");
                    throw ex;
                }
                string rawTpl = tplEl.GetString() ?? "";
                if (!TryNormalizeRelativeTemplatePath(rawTpl, out string normalizedTpl, out string? pathErr))
                {
                    var invalid = new InvalidDataException($"Recovery template path '{rawTpl}' is invalid: {pathErr}");
                    Tag(invalid, "recovery", "recovery.json", "RECOVERY_TEMPLATE_PATH_INVALID");
                    throw invalid;
                }
                if (!normalizedTpl.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    var ex = new InvalidDataException($"Recovery template '{normalizedTpl}' must be a .png image.");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_TEMPLATE_PATH_INVALID");
                    throw ex;
                }
                if (!item.TryGetProperty("threshold", out var thrEl) || thrEl.ValueKind != JsonValueKind.Number ||
                    !thrEl.TryGetDouble(out double thr) || !double.IsFinite(thr) || thr <= 0.0 || thr > 1.0)
                {
                    var ex = new InvalidDataException("Recovery validator threshold must be a finite number in (0, 1].");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_THRESHOLD_INVALID");
                    throw ex;
                }
                float threshold = (float)thr;
                if (!float.IsFinite(threshold) || threshold <= 0.0f || threshold > 1.0f)
                {
                    var ex = new InvalidDataException("Recovery validator threshold underflows or exceeds finite float range (0, 1].");
                    Tag(ex, "recovery", "recovery.json", "RECOVERY_THRESHOLD_INVALID");
                    throw ex;
                }
                if (!candidate.Files.TryGetValue(normalizedTpl, out var tplSnap) || !tplSnap.Exists || tplSnap.BinaryContent is not { } pngMem)
                {
                    var ex = new InvalidDataException($"Declared recovery template '{normalizedTpl}' was not captured.");
                    Tag(ex, "recovery", normalizedTpl, "RECOVERY_TEMPLATE_MISSING");
                    throw ex;
                }
                byte[] pngArray = pngMem.ToArray();
                PngSnapshotResult pngCheck = PngSnapshotValidator.ValidateBytes(pngArray, "Recovery template", PngValidationLimits.Default with { MaxFileBytes = MaxFileBytes });
                if (!pngCheck.IsValid)
                {
                    var ex = new InvalidDataException($"Recovery template '{normalizedTpl}' is invalid PNG ({pngCheck.ErrorKind}): {pngCheck.ErrorMessage}");
                    Tag(ex, "recovery", normalizedTpl, "RECOVERY_TEMPLATE_INVALID");
                    throw ex;
                }
                if (!PngSnapshotValidator.HasNonZeroColorVariance(pngArray, out string? varianceErr))
                {
                    var ex = new InvalidDataException($"Recovery template '{normalizedTpl}' is degenerate and cannot reliably validate recovery: {varianceErr}");
                    Tag(ex, "recovery", normalizedTpl, "RECOVERY_TEMPLATE_DEGENERATE");
                    throw ex;
                }
                specs.Add(new PluginRecoveryValidatorSpec(reason, type, normalizedTpl, threshold, pngMem, pngCheck.Width, pngCheck.Height));
            }
            return new PluginRecoverySpec(specs);
        }
    }

    private static bool TryNormalizeRelativeTemplatePath(string rawPath, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > 260)
        {
            error = "path must be a non-empty relative path (<= 260 chars).";
            return false;
        }
        if (Path.IsPathRooted(rawPath) || rawPath.Contains(':') || rawPath.Any(c => c < 0x20))
        {
            error = "path must remain relative inside the plugin directory.";
            return false;
        }
        string[] segments = rawPath.Split(['/', '\\']);
        if (segments.Length == 0 || segments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ')))
        {
            error = "path contains empty, traversal, or invalid trailing-dot/space segments.";
            return false;
        }
        normalized = string.Join('/', segments);
        return true;
    }
}
