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
        await Walk(directory, 0).ConfigureAwait(false);
        await Read(Path.Combine(directory, entry), true, "entry").ConfigureAwait(false);
        await Read(Path.Combine(directory, "config.json"), false, "config").ConfigureAwait(false);
        await Read(Path.Combine(directory, "ui.json"), false, "ui").ConfigureAwait(false);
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
        string Hash(bool runtime) => CheckpointJson.Hash(JsonSerializer.SerializeToUtf8Bytes(candidate.Files.Values
            .Where(f => !runtime || !f.Path.Equals("ui.json", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => new { f.Path, f.Exists, f.ContentHash })));
        var snapshot = new PluginSnapshot(candidate, manifest, Hash(false), Hash(true));
        if (AfterValidation is not null) await AfterValidation(snapshot, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); return snapshot;
    }
}
