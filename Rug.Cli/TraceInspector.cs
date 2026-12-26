#nullable enable
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

namespace Rug.Cli;

/// <summary>Read-only offline execution trace inspector backed directly by TraceFileStore.Read.
/// Never writes, repairs, locks or seals any trace artifact.</summary>
public sealed class TraceInspector
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 256;

    internal const string IntegritySeparationNote =
        "File integrity is separate from task/operation business outcome; a Valid trace may still record rejections, failures, uncertain outcomes, or unknown fields.";

    private readonly TraceLimits? _limits;

    public TraceInspector(TraceLimits? limits = null) => _limits = limits;

    /// <summary>@shape return: structured trace inspection report separating file integrity from business events.
    /// @source reader: Rug.UI.Core/Services/TraceFileStore.cs#class:TraceFileStore</summary>
    public TraceInspectReport Inspect(
        string root,
        Guid sessionId,
        Guid traceId,
        Guid? operationId = null,
        long afterSequence = 0,
        int limit = DefaultLimit)
    {
        string fullRoot;
        try
        {
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var invalidQuery = new TraceInspectQuery(root, sessionId, traceId, operationId, afterSequence, limit);
            return ErrorReport(invalidQuery, null, CliExitCodes.EnvironmentError, CliErrorCodes.TraceIoReadFailed,
                "read", $"Invalid trace root path: {ex.Message}");
        }

        var query = new TraceInspectQuery(fullRoot, sessionId, traceId, operationId, afterSequence, limit);

        if (File.Exists(fullRoot))
        {
            return ErrorReport(query, nameof(TraceReadStatus.NotFound), CliExitCodes.EnvironmentError,
                CliErrorCodes.TraceRootNotDirectory, "read", "Trace root path points to a file, not a directory.");
        }

        if (!Directory.Exists(fullRoot))
        {
            return ErrorReport(query, nameof(TraceReadStatus.NotFound), CliExitCodes.EnvironmentError,
                CliErrorCodes.TraceRootNotFound, "read", "Trace root directory does not exist.");
        }

        try
        {
            var store = new TraceFileStore(fullRoot, _limits);
            TracePage page = store.Read(sessionId, traceId, operationId, afterSequence, limit);
            return MapPage(query, page);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return ErrorReport(query, null, CliExitCodes.EnvironmentError, CliErrorCodes.TraceIoReadFailed,
                "read", ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorReport(query, null, CliExitCodes.EnvironmentError, CliErrorCodes.RuntimeError,
                "runtime", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static TraceInspectReport MapPage(TraceInspectQuery query, TracePage page)
    {
        string statusText = page.Status.ToString();
        bool complete = page.Status == TraceReadStatus.Valid;
        int exitCode = MapExitCode(page.Status);
        var integrity = new TraceIntegrityInfo(
            statusText,
            complete,
            page.FromDisk,
            page.SessionDroppedEvents,
            page.Diagnostic,
            IntegritySeparationNote);
        var pageInfo = new TracePageInfo(
            page.Events.Count,
            query.AfterSequence,
            query.Limit,
            page.NextSequence,
            page.NextSequence.HasValue);

        IReadOnlyList<CliDiagnostic> diagnostics = page.Status switch
        {
            TraceReadStatus.Valid => [],
            TraceReadStatus.Incomplete => [new CliDiagnostic("error", CliErrorCodes.TraceIncomplete, "integrity", null, null, null,
                page.Diagnostic ?? "Trace is incomplete (unsealed, truncated, summary lag, or dropped events).")],
            TraceReadStatus.Corrupt => [new CliDiagnostic("error", CliErrorCodes.TraceCorrupt, "integrity", null, null, null,
                page.Diagnostic ?? "Trace checksum, JSON structure, identity, or ordering is corrupt.")],
            TraceReadStatus.UnsupportedFormat => [new CliDiagnostic("error", CliErrorCodes.TraceUnsupportedFormat, "integrity", null, null, null,
                page.Diagnostic ?? "Trace uses an unsupported schema version.")],
            TraceReadStatus.CapacityExceeded => [new CliDiagnostic("error", CliErrorCodes.TraceCapacityExceeded, "integrity", null, null, null,
                page.Diagnostic ?? "Trace file or query exceeds host capacity limits.")],
            TraceReadStatus.NotFound => [new CliDiagnostic("error", CliErrorCodes.TraceNotFound, "read", null, null, null,
                page.Diagnostic ?? "Trace .events file was not found for the specified session and trace ID.")],
            _ => [new CliDiagnostic("error", CliErrorCodes.RuntimeError, "runtime", null, null, null,
                $"Unexpected trace read status '{page.Status}'.")]
        };

        return new TraceInspectReport(
            TraceInspectReport.CurrentSchemaVersion,
            TraceInspectReport.CommandName,
            Ok: exitCode == CliExitCodes.Valid,
            ExitCode: exitCode,
            Query: query,
            ReadStatus: statusText,
            Integrity: integrity,
            Summary: page.Summary,
            Page: pageInfo,
            Events: page.Events,
            Diagnostics: diagnostics);
    }

    public static int MapExitCode(TraceReadStatus status) => status switch
    {
        TraceReadStatus.Valid => CliExitCodes.Valid,
        TraceReadStatus.Incomplete => CliExitCodes.PluginInvalid,
        TraceReadStatus.Corrupt => CliExitCodes.PluginInvalid,
        TraceReadStatus.UnsupportedFormat => CliExitCodes.PluginInvalid,
        TraceReadStatus.CapacityExceeded => CliExitCodes.PluginInvalid,
        TraceReadStatus.NotFound => CliExitCodes.EnvironmentError,
        _ => CliExitCodes.EnvironmentError
    };

    private static TraceInspectReport ErrorReport(
        TraceInspectQuery query,
        string? readStatus,
        int exitCode,
        string code,
        string stage,
        string message) =>
        new(
            TraceInspectReport.CurrentSchemaVersion,
            TraceInspectReport.CommandName,
            Ok: false,
            ExitCode: exitCode,
            Query: query,
            ReadStatus: readStatus,
            Integrity: new TraceIntegrityInfo(readStatus, false, true, null, message, IntegritySeparationNote),
            Summary: null,
            Page: new TracePageInfo(0, query.AfterSequence, query.Limit, null, false),
            Events: [],
            Diagnostics: [new CliDiagnostic("error", code, stage, null, null, null, message)]);
}
