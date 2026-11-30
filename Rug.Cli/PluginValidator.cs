#nullable enable
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NLua.Exceptions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Schema;
using Rug.UI.Core.Services;

namespace Rug.Cli;

/// <summary>Validates a plugin directory through the host's PluginUpdatePipeline without executing
/// any Lua code, lifecycle hooks, WinUI shell, model service or window binding.</summary>
public sealed partial class PluginValidator
{
    private readonly PluginUpdatePipeline _pipeline;

    public PluginValidator(PluginUpdatePipeline? pipeline = null) =>
        _pipeline = pipeline ?? new PluginUpdatePipeline();

    /// <summary>@shape return: structured validation report with stable exit code (0/1/3) and diagnostic metadata.
    /// @source pipeline: Rug.UI.Core/Services/PluginUpdatePipeline.cs#class:PluginUpdatePipeline</summary>
    public async Task<PluginValidationReport> ValidateAsync(string directory, CancellationToken token = default)
    {
        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failure(CliExitCodes.EnvironmentError, directory, new CliDiagnostic(
                "error", CliErrorCodes.IoReadFailed, "prepare", null, null, null,
                $"Invalid plugin directory path: {ex.Message}"));
        }

        if (File.Exists(fullPath))
        {
            return Failure(CliExitCodes.EnvironmentError, fullPath, new CliDiagnostic(
                "error", CliErrorCodes.PluginPathNotDirectory, "prepare", null, null, null,
                "Target path points to a file, not a directory."));
        }

        if (!Directory.Exists(fullPath))
        {
            return Failure(CliExitCodes.EnvironmentError, fullPath, new CliDiagnostic(
                "error", CliErrorCodes.PluginDirNotFound, "prepare", null, null, null,
                "Plugin directory does not exist."));
        }

        PluginCandidate? candidate = null;
        try
        {
            candidate = await _pipeline.PrepareAsync(fullPath, 0, token).ConfigureAwait(false);
            PluginSnapshot snapshot = await _pipeline.ValidateAsync(candidate, token).ConfigureAwait(false);
            PluginManifest manifest = snapshot.Manifest;
            string normalizedEntry = manifest.Entry.Replace('\\', '/');
            int captured = candidate.Files.Values.Count(f => f.Exists);
            int luaCompiled = candidate.Files.Values.Count(f => f.Exists &&
                (f.Path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ||
                 f.Path.Equals(normalizedEntry, StringComparison.OrdinalIgnoreCase)));
            bool hasConfig = candidate.Files.TryGetValue("config.json", out PluginFileSnapshot? cfg) && cfg.Exists;
            bool hasUi = candidate.Files.TryGetValue("ui.json", out PluginFileSnapshot? ui) && ui.Exists;

            var summary = new PluginSummary(
                manifest.Id,
                manifest.Name,
                manifest.Version,
                normalizedEntry,
                manifest.TargetProcess,
                manifest.Permissions,
                snapshot.ContentVersion,
                snapshot.RuntimeVersion,
                new PluginFilesSummary(captured, luaCompiled, hasConfig, hasUi));

            return new PluginValidationReport(
                PluginValidationReport.CurrentSchemaVersion,
                PluginValidationReport.CommandName,
                Ok: true,
                ExitCode: CliExitCodes.Valid,
                TargetDirectory: fullPath,
                Plugin: summary,
                Diagnostics: []);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MapException(fullPath, candidate, ex);
        }
    }

    private static PluginValidationReport MapException(string fullPath, PluginCandidate? candidate, Exception ex)
    {
        string stage = ex.Data[PluginUpdatePipeline.DiagnosticStageKey] as string ?? "runtime";
        string? file = ex.Data[PluginUpdatePipeline.DiagnosticFileKey] as string;
        string? taggedCode = ex.Data[PluginUpdatePipeline.DiagnosticCodeKey] as string;

        if (taggedCode is not null)
        {
            int exitCode = taggedCode == CliErrorCodes.IoReadFailed
                ? CliExitCodes.EnvironmentError
                : CliExitCodes.PluginInvalid;
            return Failure(exitCode, fullPath, new CliDiagnostic("error", taggedCode, stage, file, null, null, ex.Message));
        }

        switch (ex)
        {
            case FileNotFoundException or DirectoryNotFoundException:
                if (stage == "manifest")
                {
                    return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                        "error", CliErrorCodes.ManifestMissing, "manifest", file ?? "manifest.json", null, null,
                        "Required file 'manifest.json' was not found."));
                }
                if (stage == "entry")
                {
                    string entryFile = file ?? "main.lua";
                    return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                        "error", CliErrorCodes.EntryMissing, "entry", entryFile, null, null,
                        $"Declared entry script '{entryFile}' was not found."));
                }
                return Failure(CliExitCodes.EnvironmentError, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.IoReadFailed, stage, file, null, null, ex.Message));

            case DecoderFallbackException:
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.FileEncodingInvalid, stage, file, null, null,
                    "File is not valid UTF-8 text."));

            case JsonException jsonEx:
            {
                string jsonFile = file ?? stage switch
                {
                    "config" => "config.json",
                    "ui" => "ui.json",
                    _ => "manifest.json"
                };
                string code = stage switch
                {
                    "config" => CliErrorCodes.ConfigJsonInvalid,
                    "ui" => CliErrorCodes.UiSchemaJsonInvalid,
                    _ => CliErrorCodes.ManifestJsonInvalid
                };
                string? sourceText = TryGetSourceText(fullPath, candidate, jsonFile);
                var (line, column) = ResolveJsonLocation(sourceText, jsonEx);
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", code, stage, jsonFile, line, column, CleanJsonMessage(jsonEx.Message)));
            }

            case SchemaValidationException schemaEx:
            {
                string uiFile = file ?? "ui.json";
                if (schemaEx.InnerException is JsonException innerJson)
                {
                    string? sourceText = TryGetSourceText(fullPath, candidate, uiFile);
                    var (line, column) = ResolveJsonLocation(sourceText, innerJson);
                    return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                        "error", CliErrorCodes.UiSchemaJsonInvalid, "ui", uiFile, line, column,
                        CleanJsonMessage(innerJson.Message)));
                }
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.UiSchemaInvalid, "ui", uiFile, null, null, schemaEx.Message));
            }

            case LuaScriptException luaEx:
            {
                string? luaFile = file;
                var (line, detail) = ParseLuaSyntaxError(luaEx.Message);
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.LuaSyntaxError, "lua", luaFile, line, null, detail));
            }

            case InvalidDataException:
            {
                string code = stage switch
                {
                    "manifest" when ex.Message.Contains("Unknown permission", StringComparison.OrdinalIgnoreCase) => CliErrorCodes.ManifestPermissionUnknown,
                    "manifest" when ex.Message.Contains("Entry is absent", StringComparison.OrdinalIgnoreCase) => CliErrorCodes.EntryMissing,
                    "manifest" when ex.Message.Contains("Entry must", StringComparison.OrdinalIgnoreCase) => CliErrorCodes.EntryPathInvalid,
                    "manifest" => CliErrorCodes.ManifestInvalid,
                    "config" => CliErrorCodes.ConfigInvalid,
                    "ui" => CliErrorCodes.UiSchemaInvalid,
                    _ => CliErrorCodes.PluginInvalid
                };
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", code, stage, file, null, null, ex.Message));
            }

            case ArgumentException when stage is "ui" or "config" or "manifest":
            {
                string code = stage switch
                {
                    "ui" => CliErrorCodes.UiSchemaInvalid,
                    "config" => CliErrorCodes.ConfigInvalid,
                    _ => CliErrorCodes.ManifestInvalid
                };
                return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                    "error", code, stage, file, null, null, ex.Message));
            }

            case UnauthorizedAccessException or IOException:
            {
                if (stage == "entry" && file is not null && Directory.Exists(Path.Combine(fullPath, file)))
                {
                    return Failure(CliExitCodes.PluginInvalid, fullPath, new CliDiagnostic(
                        "error", CliErrorCodes.EntryInvalid, "entry", file, null, null,
                        $"Declared entry path '{file}' points to a directory, not a file."));
                }
                return Failure(CliExitCodes.EnvironmentError, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.IoReadFailed, stage, file, null, null, ex.Message));
            }

            default:
                return Failure(CliExitCodes.EnvironmentError, fullPath, new CliDiagnostic(
                    "error", CliErrorCodes.RuntimeError, stage, file, null, null,
                    $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static PluginValidationReport Failure(int exitCode, string? targetDirectory, CliDiagnostic diagnostic) =>
        new(
            PluginValidationReport.CurrentSchemaVersion,
            PluginValidationReport.CommandName,
            Ok: false,
            ExitCode: exitCode,
            TargetDirectory: targetDirectory,
            Plugin: null,
            Diagnostics: [diagnostic]);

    private static string? TryGetSourceText(string fullPath, PluginCandidate? candidate, string relativeFile)
    {
        if (candidate is not null && candidate.Files.TryGetValue(relativeFile, out PluginFileSnapshot? snap) && snap.Exists)
            return snap.Text;

        try
        {
            string diskPath = Path.Combine(fullPath, relativeFile.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(diskPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > PluginUpdatePipeline.MaxFileBytes)
                return null;
            using var reader = new StreamReader(diskPath, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    internal static (int? Line, int? Column) ResolveJsonLocation(string? text, JsonException ex)
    {
        if (ex.LineNumber is not long zeroBasedLine || zeroBasedLine < 0 || zeroBasedLine > int.MaxValue - 1)
            return (null, null);

        int line = (int)zeroBasedLine + 1;
        if (ex.BytePositionInLine is not long zeroBasedByte || zeroBasedByte < 0 || zeroBasedByte > int.MaxValue - 1)
            return (line, null);

        if (text is null)
            return (line, (int)zeroBasedByte + 1);

        int currentLine = 0;
        int lineStart = 0;
        for (int i = 0; i < text.Length && currentLine < zeroBasedLine; i++)
        {
            if (text[i] == '\n')
            {
                currentLine++;
                lineStart = i + 1;
            }
        }
        if (currentLine != zeroBasedLine)
            return (line, (int)zeroBasedByte + 1);

        int lineEnd = text.IndexOf('\n', lineStart);
        if (lineEnd < 0) lineEnd = text.Length;
        if (lineEnd > lineStart && text[lineEnd - 1] == '\r') lineEnd--;

        int bytes = 0;
        int column = 1;
        for (int i = lineStart; i < lineEnd && bytes < zeroBasedByte; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < lineEnd && char.IsLowSurrogate(text[i + 1]))
            {
                bytes += Encoding.UTF8.GetByteCount(text.AsSpan(i, 2));
                i++;
            }
            else
            {
                bytes += Encoding.UTF8.GetByteCount(text.AsSpan(i, 1));
            }
            column++;
        }
        return (line, column);
    }

    private static string CleanJsonMessage(string message)
    {
        int marker = message.IndexOf(" Path:", StringComparison.Ordinal);
        if (marker < 0) marker = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
        return marker > 0 ? message[..marker].TrimEnd() : message.Trim();
    }

    internal static (int? Line, string Message) ParseLuaSyntaxError(string message)
    {
        Match match = LuaLineRegex().Match(message);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int line) && line > 0)
        {
            string detail = match.Groups[2].Value.Trim();
            return (line, string.IsNullOrEmpty(detail) ? message : detail);
        }
        return (null, message);
    }

    [GeneratedRegex(@"^[^:]*:(\d+):\s*(.*)$", RegexOptions.Singleline)]
    private static partial Regex LuaLineRegex();
}
