#nullable enable
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rug.Cli;

public static class CliExitCodes
{
    public const int Valid = 0;
    public const int PluginInvalid = 1;
    public const int UsageError = 2;
    public const int EnvironmentError = 3;
}

public static class CliErrorCodes
{
    public const string UsageError = "CLI_USAGE_ERROR";
    public const string PluginDirNotFound = "PLUGIN_DIR_NOT_FOUND";
    public const string PluginPathNotDirectory = "PLUGIN_PATH_NOT_DIRECTORY";
    public const string IoReadFailed = "IO_READ_FAILED";
    public const string RuntimeError = "RUNTIME_ERROR";

    public const string PluginDirSymlinkRejected = "PLUGIN_DIR_SYMLINK_REJECTED";
    public const string FileSymlinkRejected = "FILE_SYMLINK_REJECTED";
    public const string DirectoryLimitOrLink = "DIRECTORY_LIMIT_OR_LINK";
    public const string DirectoryEntryLimitExceeded = "DIRECTORY_ENTRY_LIMIT_EXCEEDED";
    public const string FileCountExceeded = "FILE_COUNT_EXCEEDED";
    public const string FileSizeExceeded = "FILE_SIZE_EXCEEDED";
    public const string FileEncodingInvalid = "FILE_ENCODING_INVALID";

    public const string ManifestMissing = "MANIFEST_MISSING";
    public const string ManifestJsonInvalid = "MANIFEST_JSON_INVALID";
    public const string ManifestInvalid = "MANIFEST_INVALID";
    public const string ManifestPermissionUnknown = "MANIFEST_PERMISSION_UNKNOWN";
    public const string EntryPathInvalid = "ENTRY_PATH_INVALID";
    public const string EntryMissing = "ENTRY_MISSING";
    public const string EntryInvalid = "ENTRY_INVALID";

    public const string ConfigJsonInvalid = "CONFIG_JSON_INVALID";
    public const string ConfigInvalid = "CONFIG_INVALID";

    public const string UiSchemaJsonInvalid = "UI_SCHEMA_JSON_INVALID";
    public const string UiSchemaInvalid = "UI_SCHEMA_INVALID";

    public const string RecoveryJsonInvalid = "RECOVERY_JSON_INVALID";
    public const string RecoverySchemaInvalid = "RECOVERY_SCHEMA_INVALID";
    public const string RecoveryValidatorTypeUnsupported = "RECOVERY_VALIDATOR_TYPE_UNSUPPORTED";
    public const string RecoveryScenarioDuplicate = "RECOVERY_SCENARIO_DUPLICATE";
    public const string RecoveryTemplatePathInvalid = "RECOVERY_TEMPLATE_PATH_INVALID";
    public const string RecoveryTemplateMissing = "RECOVERY_TEMPLATE_MISSING";
    public const string RecoveryTemplateInvalid = "RECOVERY_TEMPLATE_INVALID";
    public const string RecoveryTemplateDegenerate = "RECOVERY_TEMPLATE_DEGENERATE";
    public const string RecoveryThresholdInvalid = "RECOVERY_THRESHOLD_INVALID";

    public const string LuaSyntaxError = "LUA_SYNTAX_ERROR";
    public const string PluginInvalid = "PLUGIN_INVALID";

    public const string TraceRootNotFound = "TRACE_ROOT_NOT_FOUND";
    public const string TraceRootNotDirectory = "TRACE_ROOT_NOT_DIRECTORY";
    public const string TraceNotFound = "TRACE_NOT_FOUND";
    public const string TraceIncomplete = "TRACE_INCOMPLETE";
    public const string TraceCorrupt = "TRACE_CORRUPT";
    public const string TraceUnsupportedFormat = "TRACE_UNSUPPORTED_FORMAT";
    public const string TraceCapacityExceeded = "TRACE_CAPACITY_EXCEEDED";
    public const string TraceIoReadFailed = "TRACE_IO_READ_FAILED";

    public const string ImageFileNotFound = "IMAGE_FILE_NOT_FOUND";
    public const string TemplateFileNotFound = "TEMPLATE_FILE_NOT_FOUND";
    public const string ImagePathNotFile = "IMAGE_PATH_NOT_FILE";
    public const string TemplatePathNotFile = "TEMPLATE_PATH_NOT_FILE";
    public const string ImageInvalid = "IMAGE_INVALID";
    public const string TemplateInvalid = "TEMPLATE_INVALID";
    public const string ImageFileTooLarge = "IMAGE_FILE_TOO_LARGE";
    public const string TemplateFileTooLarge = "TEMPLATE_FILE_TOO_LARGE";
    public const string ImagePixelsExceeded = "IMAGE_PIXELS_EXCEEDED";
    public const string TemplatePixelsExceeded = "TEMPLATE_PIXELS_EXCEEDED";
    public const string RoiOutOfBounds = "ROI_OUT_OF_BOUNDS";
    public const string NativeDependencyMissing = "NATIVE_DEPENDENCY_MISSING";
    public const string NativeMatchFailed = "NATIVE_MATCH_FAILED";
    public const string VisionIoReadFailed = "VISION_IO_READ_FAILED";
    public const string MatchResultLimitReached = "MATCH_RESULT_LIMIT_REACHED";
}

public sealed record CliDiagnostic(
    string Severity,
    string Code,
    string Stage,
    string? File,
    int? Line,
    int? Column,
    string Message);

public sealed record PluginFilesSummary(
    int Captured,
    int LuaCompiled,
    bool HasConfig,
    bool HasUi);

public sealed record PluginSummary(
    string Id,
    string Name,
    string Version,
    string Entry,
    string TargetProcess,
    IReadOnlyList<string> Permissions,
    string ContentVersion,
    string RuntimeVersion,
    PluginFilesSummary Files);

public sealed record PluginValidationReport(
    int SchemaVersion,
    string Command,
    bool Ok,
    int ExitCode,
    string? TargetDirectory,
    PluginSummary? Plugin,
    IReadOnlyList<CliDiagnostic> Diagnostics)
{
    public const int CurrentSchemaVersion = 1;
    public const string CommandName = "plugin.validate";
}

public sealed record TraceInspectQuery(
    string? Root,
    Guid? SessionId,
    Guid? TraceId,
    Guid? OperationId,
    long AfterSequence,
    int Limit);

public sealed record TraceIntegrityInfo(
    string? Status,
    bool Complete,
    bool FromDisk,
    long? SessionDroppedEvents,
    string? Diagnostic,
    string Note);

public sealed record TracePageInfo(
    int Returned,
    long AfterSequence,
    int Limit,
    long? NextSequence,
    bool HasMore);

public sealed record TraceInspectReport(
    int SchemaVersion,
    string Command,
    bool Ok,
    int ExitCode,
    TraceInspectQuery Query,
    string? ReadStatus,
    TraceIntegrityInfo Integrity,
    Rug.UI.Core.Models.TraceSummary? Summary,
    TracePageInfo Page,
    IReadOnlyList<Rug.UI.Core.Models.ExecutionTraceEvent> Events,
    IReadOnlyList<CliDiagnostic> Diagnostics)
{
    public const int CurrentSchemaVersion = 1;
    public const string CommandName = "trace.inspect";
}

public sealed record VisionRectDto(
    int X,
    int Y,
    int Width,
    int Height);

public sealed record VisionImageDimensions(
    int Width,
    int Height);

public sealed record VisionMatchQuery(
    string? Image,
    string? Template,
    VisionRectDto? Roi,
    float Threshold);

public sealed record VisionImageLimits(
    long MaxFileBytes,
    int MaxDimension,
    long MaxDecodedPixels,
    long MaxDecodedFrameBytes,
    int ResultCapacity);

public sealed record VisionMatchBox(
    int X,
    int Y,
    int Width,
    int Height,
    double Score);

public sealed record VisionMatchReport(
    int SchemaVersion,
    string Command,
    bool Ok,
    int ExitCode,
    string Result,
    VisionMatchQuery Query,
    VisionImageDimensions? Image,
    VisionImageDimensions? Template,
    VisionRectDto? EffectiveRoi,
    float Threshold,
    string CoordinateSpace,
    int MatchCount,
    int ResultCapacity,
    bool ReachedResultLimit,
    string? LimitWarning,
    VisionImageLimits Limits,
    IReadOnlyList<VisionMatchBox> Matches,
    IReadOnlyList<CliDiagnostic> Diagnostics)
{
    public const int CurrentSchemaVersion = 1;
    public const string CommandName = "vision.match";
    public const string PhysicalPixelSpace = "image-physical-pixels";
}

internal static class CliJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize<T>(T report) =>
        JsonSerializer.Serialize(report, Options);
}
