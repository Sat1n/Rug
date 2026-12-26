#nullable enable
using System.Globalization;
using System.Text;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

namespace Rug.Cli;

/// <summary>Command-line parser and dispatcher for Rug.Cli (`rug`).</summary>
public static class CliApp
{
    private const string RootHelp = """
        Usage:
          rug <command> [options]

        Commands:
          plugin validate <directory> [--json]   Validate a plugin directory without running Lua.
          trace inspect --root <dir> --session <GUID> --trace <GUID> [options]
                                                 Inspect an offline persisted execution trace.
          vision match --image <img.png> --template <tmpl.png> [options]
                                                 Match a template PNG against a screenshot PNG via OpenCV.

        Examples:
          rug plugin validate .\plugins\demo_arknights
          rug plugin validate .\plugins\demo_arknights --json
          rug trace inspect --root .\tests\samples\execution-trace --session <GUID> --trace <GUID> --json
          rug vision match --image .\scene.png --template .\target.png --roi 40,30,200,150 --threshold 0.8 --json

        Options:
          -h, --help                             Show help information.

        Exit codes:
          0  Validation passed / Valid trace / Match completed (Matched or NoMatch) / Help shown
          1  Plugin invalid / Trace incomplete, corrupt, unsupported or over limit / Bad PNG, oversized PNG or ROI out of bounds
          2  Command usage error
          3  Path, file or trace not found / Native dependency missing / Read or runtime environment failure
        """;

    private const string PluginHelp = """
        Usage:
          rug plugin <subcommand> [options]

        Subcommands:
          validate <directory> [--json]   Validate manifest, config, UI schema, entry and Lua syntax.

        Options:
          -h, --help                      Show help information.
        """;

    private const string PluginValidateHelp = """
        Usage:
          rug plugin validate <directory> [--json]

        Description:
          Reuses Rug.UI.Core's PluginUpdatePipeline (PrepareAsync + ValidateAsync) to validate
          manifest.json, optional config.json, optional ui.json, declared entry and Lua compilation
          under host file-scope and size limits. Compiles Lua only; never executes plugin code,
          lifecycle hooks, WinUI, model services or window bindings.

        Options:
          --json       Emit a single JSON object (schemaVersion=1) to stdout.
          -h, --help   Show help information.

        Exit codes:
          0  Validation passed
          1  Plugin content is invalid
          2  Command usage error
          3  Read or runtime environment failure
        """;

    private const string TraceHelp = """
        Usage:
          rug trace <subcommand> [options]

        Subcommands:
          inspect --root <dir> --session <GUID> --trace <GUID> [options]
                  Inspect an offline persisted trace (read-only) with filtering and pagination.

        Options:
          -h, --help   Show help information.
        """;

    private const string TraceInspectHelp = """
        Usage:
          rug trace inspect --root <dir> --session <GUID> --trace <GUID>
            [--operation-id <GUID>] [--after-sequence <n>] [--limit <1..256>] [--json]

        Description:
          Reuses Rug.UI.Core's TraceFileStore.Read in read-only mode (never writes, repairs or seals).
          File integrity status is reported separately from task/operation business outcomes.

        Options:
          --root <dir>            Trace root directory (required).
          --session <GUID>        Host session GUID (required).
          --trace <GUID>          Trace GUID (required).
          --operation-id <GUID>   Filter events by operation GUID (optional).
          --after-sequence <n>    Exclusive sequence cursor >= 0 (default: 0; pass previous nextSequence).
          --limit <n>             Page size 1..256 (default: 100).
          --json                  Emit a single JSON object (schemaVersion=1) to stdout.
          -h, --help              Show help information.

        Exit codes (status mapping):
          0  Valid (including 0 matched events under filter; business failures preserved faithfully)
          1  Incomplete (verified prefix returned) | Corrupt | UnsupportedFormat | CapacityExceeded
          2  Command usage error
          3  NotFound (root or trace missing) | IO / runtime failure
        """;

    private const string VisionHelp = """
        Usage:
          rug vision <subcommand> [options]

        Subcommands:
          match --image <img.png> --template <tmpl.png> [--roi <x,y,w,h>] [--threshold <0..1>] [--json]
                Run offline OpenCV template matching on two local PNG files via Rug.UI.Core.

        Options:
          -h, --help   Show help information.
        """;

    private const string VisionMatchHelp = """
        Usage:
          rug vision match --image <screenshot.png> --template <template.png>
            [--roi <x,y,width,height>] [--threshold <0..1>] [--json]

        Description:
          Reuses Rug.UI.Core.Services.TemplateMatchService (backed by Rug.Core.dll / OpenCV).
          ROI uses original-image physical pixels and must fit completely inside the image.
          All match boxes (x, y, width, height) are reported in original-image physical pixels.
          Input limits: 16 MiB/PNG, max 8192 px per side, max 16,777,216 decoded pixels (64 MiB BGRA8).
          Native match result capacity is 64; reaching 64 emits a truncation warning.

        Options:
          --image <path>          Target screenshot PNG path (required).
          --template <path>       Template PNG path (required).
          --roi <x,y,w,h>         Optional physical-pixel ROI (x>=0, y>=0, w>0, h>0, inside image).
          --threshold <0..1>      Match threshold in [0, 1] (default: 0.8).
          --json                  Emit a single JSON object (schemaVersion=1) to stdout.
          -h, --help              Show help information.

        Exit codes:
          0  Match completed (result=Matched or result=NoMatch)
          1  Corrupt/non-PNG image, file/pixel limit exceeded, or ROI out of image bounds
          2  Command usage error (missing/duplicate/unknown flag, malformed ROI, invalid threshold)
          3  File not found, path is a directory, native dependency missing, or IO/runtime failure
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr,
        PluginUpdatePipeline? pipeline = null, TraceLimits? traceLimits = null, VisionMatcher? visionMatcher = null,
        CancellationToken token = default)
    {
        bool jsonRequested = HasJsonFlag(args);

        if (args.Length == 0)
            return EmitPluginUsageError(stdout, stderr, jsonRequested, "Missing command. Run 'rug --help' for usage.");

        if (IsHelpToken(args[0]) || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[0].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length > 1)
            {
                if (args[1].Equals("plugin", StringComparison.OrdinalIgnoreCase))
                {
                    if (args.Length == 2) { stdout.WriteLine(PluginHelp); return CliExitCodes.Valid; }
                    if (args.Length == 3 && args[2].Equals("validate", StringComparison.OrdinalIgnoreCase))
                    { stdout.WriteLine(PluginValidateHelp); return CliExitCodes.Valid; }
                }
                if (args[1].Equals("trace", StringComparison.OrdinalIgnoreCase))
                {
                    if (args.Length == 2) { stdout.WriteLine(TraceHelp); return CliExitCodes.Valid; }
                    if (args.Length == 3 && args[2].Equals("inspect", StringComparison.OrdinalIgnoreCase))
                    { stdout.WriteLine(TraceInspectHelp); return CliExitCodes.Valid; }
                }
                if (args[1].Equals("vision", StringComparison.OrdinalIgnoreCase))
                {
                    if (args.Length == 2) { stdout.WriteLine(VisionHelp); return CliExitCodes.Valid; }
                    if (args.Length == 3 && args[2].Equals("match", StringComparison.OrdinalIgnoreCase))
                    { stdout.WriteLine(VisionMatchHelp); return CliExitCodes.Valid; }
                }
                return EmitPluginUsageError(stdout, stderr, jsonRequested, $"Unknown help topic '{string.Join(' ', args.Skip(1))}'.");
            }
            stdout.WriteLine(RootHelp);
            return CliExitCodes.Valid;
        }

        if (args[0].Equals("plugin", StringComparison.OrdinalIgnoreCase))
            return await RunPluginAsync(args, stdout, stderr, jsonRequested, pipeline, token).ConfigureAwait(false);

        if (args[0].Equals("trace", StringComparison.OrdinalIgnoreCase))
            return RunTrace(args, stdout, stderr, jsonRequested, traceLimits);

        if (args[0].Equals("vision", StringComparison.OrdinalIgnoreCase))
            return await RunVisionAsync(args, stdout, stderr, jsonRequested, visionMatcher, token).ConfigureAwait(false);

        return EmitPluginUsageError(stdout, stderr, jsonRequested, $"Unknown command '{args[0]}'. Run 'rug --help' for usage.");
    }

    private static async Task<int> RunPluginAsync(string[] args, TextWriter stdout, TextWriter stderr,
        bool jsonRequested, PluginUpdatePipeline? pipeline, CancellationToken token)
    {
        if (args.Length == 1)
            return EmitPluginUsageError(stdout, stderr, jsonRequested, "Missing subcommand for 'plugin'. Run 'rug plugin --help' for usage.");

        if (IsHelpToken(args[1]) || args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[1].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length == 3 &&
                args[2].Equals("validate", StringComparison.OrdinalIgnoreCase))
            {
                stdout.WriteLine(PluginValidateHelp);
                return CliExitCodes.Valid;
            }
            if (args.Length > 2 && args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
                return EmitPluginUsageError(stdout, stderr, jsonRequested, $"Unknown plugin subcommand '{args[2]}'.");
            stdout.WriteLine(PluginHelp);
            return CliExitCodes.Valid;
        }

        if (!args[1].Equals("validate", StringComparison.OrdinalIgnoreCase))
            return EmitPluginUsageError(stdout, stderr, jsonRequested, $"Unknown plugin subcommand '{args[1]}'. Run 'rug plugin --help' for usage.");

        bool json = false;
        bool endOfOptions = false;
        string? directory = null;

        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }
            if (!endOfOptions && IsHelpToken(arg))
            {
                stdout.WriteLine(PluginValidateHelp);
                return CliExitCodes.Valid;
            }
            if (!endOfOptions && arg == "--json")
            {
                if (json)
                    return EmitPluginUsageError(stdout, stderr, json: true, "Option '--json' cannot be specified more than once.");
                json = true;
                continue;
            }
            if (!endOfOptions && arg.StartsWith('-'))
                return EmitPluginUsageError(stdout, stderr, json || jsonRequested, $"Unknown option '{arg}'. Run 'rug plugin validate --help' for usage.");

            if (directory is not null)
                return EmitPluginUsageError(stdout, stderr, json || jsonRequested, $"Unexpected extra argument '{arg}'. Expected a single <directory>.");

            if (string.IsNullOrWhiteSpace(arg))
                return EmitPluginUsageError(stdout, stderr, json || jsonRequested, "Plugin directory argument cannot be empty.");

            directory = arg;
        }

        if (directory is null)
            return EmitPluginUsageError(stdout, stderr, json || jsonRequested, "Missing required <directory> argument. Usage: rug plugin validate <directory> [--json]");

        var validator = new PluginValidator(pipeline);
        PluginValidationReport report = await validator.ValidateAsync(directory, token).ConfigureAwait(false);
        WritePluginReport(report, json, stdout, stderr);
        return report.ExitCode;
    }

    private static int RunTrace(string[] args, TextWriter stdout, TextWriter stderr, bool jsonRequested, TraceLimits? traceLimits)
    {
        if (args.Length == 1)
            return EmitTraceUsageError(stdout, stderr, jsonRequested, "Missing subcommand for 'trace'. Run 'rug trace --help' for usage.");

        if (IsHelpToken(args[1]) || args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[1].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length == 3 &&
                args[2].Equals("inspect", StringComparison.OrdinalIgnoreCase))
            {
                stdout.WriteLine(TraceInspectHelp);
                return CliExitCodes.Valid;
            }
            if (args.Length > 2 && args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
                return EmitTraceUsageError(stdout, stderr, jsonRequested, $"Unknown trace subcommand '{args[2]}'.");
            stdout.WriteLine(TraceHelp);
            return CliExitCodes.Valid;
        }

        if (!args[1].Equals("inspect", StringComparison.OrdinalIgnoreCase))
            return EmitTraceUsageError(stdout, stderr, jsonRequested, $"Unknown trace subcommand '{args[1]}'. Run 'rug trace --help' for usage.");

        string? root = null;
        string? sessionRaw = null;
        string? traceRaw = null;
        string? operationRaw = null;
        long? afterSequence = null;
        int? limit = null;
        bool json = false;

        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            if (IsHelpToken(arg))
            {
                stdout.WriteLine(TraceInspectHelp);
                return CliExitCodes.Valid;
            }
            if (arg == "--json")
            {
                if (json)
                    return EmitTraceUsageError(stdout, stderr, json: true, "Option '--json' cannot be specified more than once.");
                json = true;
                continue;
            }

            string option = arg;
            string? inlineValue = null;
            int eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 2)
            {
                option = arg[..eq];
                inlineValue = arg[(eq + 1)..];
            }

            string? TakeValue(string optName)
            {
                if (inlineValue is not null) return inlineValue;
                if (i + 1 >= args.Length) return null;
                string next = args[i + 1];
                if (IsOptionToken(next)) return null;
                i++;
                return next;
            }

            switch (option)
            {
                case "--root":
                    if (root is not null) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--root' cannot be specified more than once.");
                    root = TakeValue("--root");
                    if (string.IsNullOrWhiteSpace(root)) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--root' requires a non-empty directory path.");
                    break;
                case "--session":
                    if (sessionRaw is not null) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--session' cannot be specified more than once.");
                    sessionRaw = TakeValue("--session");
                    if (string.IsNullOrWhiteSpace(sessionRaw)) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--session' requires a GUID value.");
                    break;
                case "--trace":
                    if (traceRaw is not null) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--trace' cannot be specified more than once.");
                    traceRaw = TakeValue("--trace");
                    if (string.IsNullOrWhiteSpace(traceRaw)) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--trace' requires a GUID value.");
                    break;
                case "--operation-id":
                    if (operationRaw is not null) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--operation-id' cannot be specified more than once.");
                    operationRaw = TakeValue("--operation-id");
                    if (string.IsNullOrWhiteSpace(operationRaw)) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--operation-id' requires a GUID value.");
                    break;
                case "--after-sequence":
                {
                    if (afterSequence.HasValue) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--after-sequence' cannot be specified more than once.");
                    string? raw = TakeValue("--after-sequence");
                    if (raw is null || !long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) || parsed < 0)
                        return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--after-sequence' requires a non-negative integer.");
                    afterSequence = parsed;
                    break;
                }
                case "--limit":
                {
                    if (limit.HasValue) return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Option '--limit' cannot be specified more than once.");
                    string? raw = TakeValue("--limit");
                    if (raw is null || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                        parsed < 1 || parsed > TraceInspector.MaxLimit)
                        return EmitTraceUsageError(stdout, stderr, json || jsonRequested, $"Option '--limit' requires an integer between 1 and {TraceInspector.MaxLimit}.");
                    limit = parsed;
                    break;
                }
                default:
                    string kind = arg.StartsWith('-') ? "option" : "argument";
                    return EmitTraceUsageError(stdout, stderr, json || jsonRequested, $"Unknown {kind} '{arg}'. Run 'rug trace inspect --help' for usage.");
            }
        }

        if (root is null)
            return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Missing required option '--root <directory>'.");
        if (sessionRaw is null)
            return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Missing required option '--session <GUID>'.");
        if (traceRaw is null)
            return EmitTraceUsageError(stdout, stderr, json || jsonRequested, "Missing required option '--trace <GUID>'.");

        if (!Guid.TryParse(sessionRaw, out Guid sessionId))
            return EmitTraceUsageError(stdout, stderr, json || jsonRequested, $"Invalid GUID for '--session': '{sessionRaw}'.");
        if (!Guid.TryParse(traceRaw, out Guid traceId))
            return EmitTraceUsageError(stdout, stderr, json || jsonRequested, $"Invalid GUID for '--trace': '{traceRaw}'.");

        Guid? operationId = null;
        if (operationRaw is not null)
        {
            if (!Guid.TryParse(operationRaw, out Guid parsedOp))
                return EmitTraceUsageError(stdout, stderr, json || jsonRequested, $"Invalid GUID for '--operation-id': '{operationRaw}'.");
            operationId = parsedOp;
        }

        var inspector = new TraceInspector(traceLimits);
        TraceInspectReport report = inspector.Inspect(
            root,
            sessionId,
            traceId,
            operationId,
            afterSequence ?? 0,
            limit ?? TraceInspector.DefaultLimit);
        WriteTraceReport(report, json, stdout, stderr);
        return report.ExitCode;
    }

    private static async Task<int> RunVisionAsync(string[] args, TextWriter stdout, TextWriter stderr,
        bool jsonRequested, VisionMatcher? visionMatcher, CancellationToken token)
    {
        if (args.Length == 1)
            return EmitVisionUsageError(stdout, stderr, jsonRequested, "Missing subcommand for 'vision'. Run 'rug vision --help' for usage.");

        if (IsHelpToken(args[1]) || args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[1].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length == 3 &&
                args[2].Equals("match", StringComparison.OrdinalIgnoreCase))
            {
                stdout.WriteLine(VisionMatchHelp);
                return CliExitCodes.Valid;
            }
            if (args.Length > 2 && args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
                return EmitVisionUsageError(stdout, stderr, jsonRequested, $"Unknown vision subcommand '{args[2]}'.");
            stdout.WriteLine(VisionHelp);
            return CliExitCodes.Valid;
        }

        if (!args[1].Equals("match", StringComparison.OrdinalIgnoreCase))
            return EmitVisionUsageError(stdout, stderr, jsonRequested, $"Unknown vision subcommand '{args[1]}'. Run 'rug vision --help' for usage.");

        string? imagePath = null;
        string? templatePath = null;
        string? roiRaw = null;
        float? threshold = null;
        bool json = false;

        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            if (IsHelpToken(arg))
            {
                stdout.WriteLine(VisionMatchHelp);
                return CliExitCodes.Valid;
            }
            if (arg == "--json")
            {
                if (json)
                    return EmitVisionUsageError(stdout, stderr, json: true, "Option '--json' cannot be specified more than once.");
                json = true;
                continue;
            }

            string option = arg;
            string? inlineValue = null;
            int eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 2)
            {
                option = arg[..eq];
                inlineValue = arg[(eq + 1)..];
            }

            string? TakeValue()
            {
                if (inlineValue is not null) return inlineValue;
                if (i + 1 >= args.Length) return null;
                string next = args[i + 1];
                if (IsOptionToken(next)) return null;
                i++;
                return next;
            }

            switch (option)
            {
                case "--image":
                    if (imagePath is not null) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--image' cannot be specified more than once.");
                    imagePath = TakeValue();
                    if (string.IsNullOrWhiteSpace(imagePath)) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--image' requires a non-empty PNG file path.");
                    break;
                case "--template":
                    if (templatePath is not null) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--template' cannot be specified more than once.");
                    templatePath = TakeValue();
                    if (string.IsNullOrWhiteSpace(templatePath)) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--template' requires a non-empty PNG file path.");
                    break;
                case "--roi":
                    if (roiRaw is not null) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--roi' cannot be specified more than once.");
                    roiRaw = TakeValue();
                    if (string.IsNullOrWhiteSpace(roiRaw)) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--roi' requires '<x,y,width,height>' in physical pixels.");
                    break;
                case "--threshold":
                {
                    if (threshold.HasValue) return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--threshold' cannot be specified more than once.");
                    string? raw = TakeValue();
                    if (string.IsNullOrWhiteSpace(raw) || raw != raw.Trim() ||
                        !float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ||
                        !float.IsFinite(parsed) || parsed < 0f || parsed > 1f)
                        return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Option '--threshold' requires a finite number between 0 and 1.");
                    threshold = parsed;
                    break;
                }
                default:
                    string kind = arg.StartsWith('-') ? "option" : "argument";
                    return EmitVisionUsageError(stdout, stderr, json || jsonRequested, $"Unknown {kind} '{arg}'. Run 'rug vision match --help' for usage.");
            }
        }

        if (imagePath is null)
            return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Missing required option '--image <screenshot.png>'.");
        if (templatePath is null)
            return EmitVisionUsageError(stdout, stderr, json || jsonRequested, "Missing required option '--template <template.png>'.");

        Rect? roi = null;
        if (roiRaw is not null)
        {
            if (!TryParseRoi(roiRaw, out Rect parsedRoi, out string? roiError))
                return EmitVisionUsageError(stdout, stderr, json || jsonRequested, roiError!);
            roi = parsedRoi;
        }

        VisionMatcher matcher = visionMatcher ?? new VisionMatcher();
        VisionMatchReport report = await matcher.MatchAsync(
            imagePath,
            templatePath,
            roi,
            threshold ?? VisionMatcher.DefaultThreshold,
            token).ConfigureAwait(false);
        WriteVisionReport(report, json, stdout, stderr);
        return report.ExitCode;
    }

    private static bool TryParseRoi(string raw, out Rect roi, out string? error)
    {
        roi = default;
        error = null;
        string[] parts = raw.Split(',');
        if (parts.Length != 4)
        {
            error = $"Invalid '--roi' value '{raw}'. Expected 'x,y,width,height' (4 integers).";
            return false;
        }
        Span<int> vals = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            string part = parts[i];
            if (part.Length == 0 || part != part.Trim() ||
                !int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out vals[i]))
            {
                error = $"Invalid '--roi' value '{raw}'. Expected 4 base-10 integers 'x,y,width,height'.";
                return false;
            }
        }
        if (vals[0] < 0 || vals[1] < 0 || vals[2] <= 0 || vals[3] <= 0)
        {
            error = $"Invalid '--roi' value '{raw}'. Requires x >= 0, y >= 0, width > 0, height > 0.";
            return false;
        }
        roi = new Rect(vals[0], vals[1], vals[2], vals[3]);
        return true;
    }

    private static void WritePluginReport(PluginValidationReport report, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Serialize(report));
            return;
        }

        if (report.Ok && report.Plugin is { } plugin)
        {
            string permissions = plugin.Permissions.Count == 0 ? "(none)" : string.Join(", ", plugin.Permissions);
            stdout.WriteLine($"OK: plugin '{plugin.Id}' ({plugin.Version}) validated");
            stdout.WriteLine($"  Directory: {report.TargetDirectory}");
            stdout.WriteLine($"  Entry: {plugin.Entry}");
            stdout.WriteLine($"  Permissions: {permissions}");
            stdout.WriteLine($"  Files: {plugin.Files.Captured} captured ({plugin.Files.LuaCompiled} Lua compiled, config: {(plugin.Files.HasConfig ? "present" : "absent")}, ui: {(plugin.Files.HasUi ? "present" : "absent")})");
            stdout.WriteLine($"  Versions: content={ShortHash(plugin.ContentVersion)} runtime={ShortHash(plugin.RuntimeVersion)}");
            return;
        }

        foreach (CliDiagnostic diagnostic in report.Diagnostics)
        {
            string location = FormatLocation(diagnostic.File, diagnostic.Line, diagnostic.Column);
            stderr.WriteLine(location.Length > 0
                ? $"FAIL [{diagnostic.Code}] {location}: {diagnostic.Message}"
                : $"FAIL [{diagnostic.Code}]: {diagnostic.Message}");
        }
        if (report.TargetDirectory is not null)
            stderr.WriteLine($"  Directory: {report.TargetDirectory}");
    }

    private static void WriteTraceReport(TraceInspectReport report, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Serialize(report));
            return;
        }

        bool showDataOnStdout = report.ReadStatus is nameof(TraceReadStatus.Valid) or nameof(TraceReadStatus.Incomplete);
        TextWriter target = showDataOnStdout ? stdout : stderr;

        string statusLabel = report.ReadStatus ?? "Error";
        target.WriteLine($"Trace Integrity: {statusLabel} (complete={(report.Integrity.Complete ? "true" : "false")}, fromDisk={(report.Integrity.FromDisk ? "true" : "false")})");
        target.WriteLine($"  Note: {report.Integrity.Note}");
        if (!string.IsNullOrWhiteSpace(report.Integrity.Diagnostic))
            target.WriteLine($"  Integrity Diagnostic: {report.Integrity.Diagnostic}");
        target.WriteLine($"  Root: {report.Query.Root ?? "unknown"}");
        target.WriteLine($"  Session: {report.Query.SessionId?.ToString() ?? "unknown"}");
        target.WriteLine($"  Trace: {report.Query.TraceId?.ToString() ?? "unknown"}");
        target.WriteLine($"  Filter: operationId={(report.Query.OperationId?.ToString() ?? "(all)")} afterSequence={report.Query.AfterSequence} limit={report.Query.Limit}");

        if (report.Summary is { } summary)
        {
            string runText = summary.Run is { } run
                ? $"{run.PluginId} / {run.InstanceId} g{run.RunGeneration} (binding: {(run.TargetBindingId?.ToString() ?? "unknown")})"
                : "unknown";
            string sessionDropped = report.Integrity.SessionDroppedEvents?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            string cleanupSucceeded = summary.CleanupSucceeded is null ? "unknown" : (summary.CleanupSucceeded.Value ? "true" : "false");
            target.WriteLine("Summary:");
            target.WriteLine($"  Run: {runText}");
            target.WriteLine($"  Events: persisted={summary.PersistedEvents} (seq {summary.FirstPersisted}..{summary.LastPersisted}), recorded={summary.RecordedEvents}, dropped={summary.DroppedEvents}, sessionDropped={sessionDropped}");
            target.WriteLine($"  Cleanup: completed={(summary.RunCleanupCompleted ? "true" : "false")}, succeeded={cleanupSucceeded}, actualWorkOutstanding={summary.ActualWorkOutstanding}, recordingClosed={(summary.RecordingClosed ? "true" : "false")}, summaryIncomplete={(summary.Incomplete ? "true" : "false")}");
        }
        else
        {
            target.WriteLine("Summary: unknown");
        }

        if (showDataOnStdout)
        {
            string nextText = report.Page.NextSequence?.ToString(CultureInfo.InvariantCulture) ?? "(none)";
            string prefixNote = report.ReadStatus == nameof(TraceReadStatus.Incomplete) ? " [verified prefix; trace is INCOMPLETE]" : "";
            stdout.WriteLine($"Page: {report.Page.Returned} event(s), nextSequence={nextText}{prefixNote}");
            if (report.Events.Count == 0)
            {
                stdout.WriteLine("  (no matching events)");
            }
            else
            {
                foreach (ExecutionTraceEvent e in report.Events)
                    stdout.WriteLine("  " + FormatTraceEvent(e));
            }
        }

        foreach (CliDiagnostic diagnostic in report.Diagnostics)
            stderr.WriteLine($"FAIL [{diagnostic.Code}]: {diagnostic.Message}");
    }

    private static string FormatTraceEvent(ExecutionTraceEvent e)
    {
        var sb = new StringBuilder();
        sb.Append('#').Append(e.Sequence).Append(" [").Append(e.Kind).Append(']');
        if (!string.IsNullOrEmpty(e.Operation)) sb.Append(" op=").Append(e.Operation);
        if (e.OperationId is { } opId) sb.Append(" opId=").Append(opId);
        if (!string.IsNullOrEmpty(e.Status)) sb.Append(" status=").Append(e.Status);
        if (!string.IsNullOrEmpty(e.Error)) sb.Append(" error=").Append(e.Error);
        if (!string.IsNullOrEmpty(e.Reason)) sb.Append(" reason=\"").Append(e.Reason).Append('"');
        if (e.OutcomeUncertain is { } uncertain) sb.Append(" outcomeUncertain=").Append(uncertain ? "true" : "false");
        else if (e.Kind is TraceEventKind.CallerReturned or TraceEventKind.WorkCompleted or TraceEventKind.InputSideEffect)
            sb.Append(" outcomeUncertain=unknown");

        if (e.Authorization is { } auth)
        {
            string req = auth.Required.Count == 0 ? "none" : string.Join(',', auth.Required);
            string rev = auth.Revision?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            string missing = auth.Missing is null ? "unknown" : (auth.Missing.Count == 0 ? "none" : string.Join(',', auth.Missing));
            sb.Append($" auth={auth.Decision}(required={req} rev={rev} missing={missing})");
        }

        if (e.Observation is { } obs)
        {
            sb.Append(" srcFrame=").Append(obs.FrameId);
            if (obs.ValidationFrames is { } frames)
                sb.Append(" valFrames=").Append(frames.Count).Append(frames.Count > 0 ? $"({string.Join(',', frames)})" : "");
            else
                sb.Append(" valFrames=unknown");
            if (obs.TimeRejection is { } tr)
                sb.Append($" timeReject={tr.FrameRole}(age100ns={(tr.SignedAge100ns?.ToString(CultureInfo.InvariantCulture) ?? "unknown")},maxMs={tr.MaxAgeMs})");
        }
        else if (e.ObservationState != TraceDataState.NotApplicable || e.ValidationState != TraceDataState.NotApplicable)
        {
            sb.Append(" obs=").Append(e.ObservationState).Append(" val=").Append(e.ValidationState);
        }

        if (e.Recovery is { } rec)
        {
            sb.Append(" recovery=").Append(rec.Phase);
            if (rec.IncidentId is { } inc) sb.Append("(incident=").Append(inc).Append(')');
            if (!string.IsNullOrEmpty(rec.ModelDecision)) sb.Append(" decision=").Append(rec.ModelDecision);
        }

        return sb.ToString();
    }

    private static int EmitPluginUsageError(TextWriter stdout, TextWriter stderr, bool json, string message)
    {
        var report = new PluginValidationReport(
            PluginValidationReport.CurrentSchemaVersion,
            PluginValidationReport.CommandName,
            Ok: false,
            ExitCode: CliExitCodes.UsageError,
            TargetDirectory: null,
            Plugin: null,
            Diagnostics: [new CliDiagnostic("error", CliErrorCodes.UsageError, "cli", null, null, null, message)]);

        if (json)
            stdout.WriteLine(CliJson.Serialize(report));
        else
            stderr.WriteLine($"FAIL [{CliErrorCodes.UsageError}]: {message}");

        return CliExitCodes.UsageError;
    }

    private static int EmitTraceUsageError(TextWriter stdout, TextWriter stderr, bool json, string message)
    {
        var report = new TraceInspectReport(
            TraceInspectReport.CurrentSchemaVersion,
            TraceInspectReport.CommandName,
            Ok: false,
            ExitCode: CliExitCodes.UsageError,
            Query: new TraceInspectQuery(null, null, null, null, 0, TraceInspector.DefaultLimit),
            ReadStatus: null,
            Integrity: new TraceIntegrityInfo(null, false, false, null, message, TraceInspector.IntegritySeparationNote),
            Summary: null,
            Page: new TracePageInfo(0, 0, TraceInspector.DefaultLimit, null, false),
            Events: [],
            Diagnostics: [new CliDiagnostic("error", CliErrorCodes.UsageError, "cli", null, null, null, message)]);

        if (json)
            stdout.WriteLine(CliJson.Serialize(report));
        else
            stderr.WriteLine($"FAIL [{CliErrorCodes.UsageError}]: {message}");

        return CliExitCodes.UsageError;
    }

    private static void WriteVisionReport(VisionMatchReport report, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Serialize(report));
            return;
        }

        if (report.Ok)
        {
            string hitSummary = report.MatchCount == 1 ? "1 hit" : $"{report.MatchCount} hits";
            stdout.WriteLine($"OK: {report.Result} ({hitSummary})");
            if (report.Image is { } img)
                stdout.WriteLine($"  Image: {img.Width}x{img.Height} ({report.Query.Image})");
            if (report.Template is { } tmpl)
                stdout.WriteLine($"  Template: {tmpl.Width}x{tmpl.Height} ({report.Query.Template})");
            if (report.EffectiveRoi is { } eff)
                stdout.WriteLine($"  ROI ({report.CoordinateSpace}): x={eff.X}, y={eff.Y}, width={eff.Width}, height={eff.Height}");
            stdout.WriteLine($"  Threshold: {report.Threshold.ToString("0.####", CultureInfo.InvariantCulture)} (capacity={report.ResultCapacity})");
            if (report.ReachedResultLimit && !string.IsNullOrEmpty(report.LimitWarning))
                stdout.WriteLine($"  Warning: {report.LimitWarning}");
            for (int i = 0; i < report.Matches.Count; i++)
            {
                VisionMatchBox m = report.Matches[i];
                stdout.WriteLine($"  #{i + 1}: x={m.X} y={m.Y} width={m.Width} height={m.Height} score={m.Score.ToString("0.######", CultureInfo.InvariantCulture)}");
            }
            return;
        }

        foreach (CliDiagnostic diagnostic in report.Diagnostics)
        {
            stderr.WriteLine(string.IsNullOrEmpty(diagnostic.File)
                ? $"FAIL [{diagnostic.Code}]: {diagnostic.Message}"
                : $"FAIL [{diagnostic.Code}] {diagnostic.File}: {diagnostic.Message}");
        }
    }

    private static int EmitVisionUsageError(TextWriter stdout, TextWriter stderr, bool json, string message)
    {
        var report = new VisionMatchReport(
            VisionMatchReport.CurrentSchemaVersion,
            VisionMatchReport.CommandName,
            Ok: false,
            ExitCode: CliExitCodes.UsageError,
            Result: "Error",
            Query: new VisionMatchQuery(null, null, null, VisionMatcher.DefaultThreshold),
            Image: null,
            Template: null,
            EffectiveRoi: null,
            Threshold: VisionMatcher.DefaultThreshold,
            CoordinateSpace: VisionMatchReport.PhysicalPixelSpace,
            MatchCount: 0,
            ResultCapacity: VisionMatcher.ResultCapacity,
            ReachedResultLimit: false,
            LimitWarning: null,
            Limits: VisionMatcher.DefaultLimits,
            Matches: [],
            Diagnostics: [new CliDiagnostic("error", CliErrorCodes.UsageError, "cli", null, null, null, message)]);

        if (json)
            stdout.WriteLine(CliJson.Serialize(report));
        else
            stderr.WriteLine($"FAIL [{CliErrorCodes.UsageError}]: {message}");

        return CliExitCodes.UsageError;
    }

    private static bool HasJsonFlag(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg == "--") break;
            if (arg == "--json") return true;
        }
        return false;
    }

    private static bool IsHelpToken(string arg) =>
        arg is "-h" or "--help";

    private static bool IsOptionToken(string arg) =>
        IsHelpToken(arg) || arg.StartsWith("--", StringComparison.Ordinal);

    private static string FormatLocation(string? file, int? line, int? column)
    {
        if (string.IsNullOrEmpty(file)) return "";
        if (line is int l && column is int c) return $"{file}:{l}:{c}";
        if (line is int onlyLine) return $"{file}:{onlyLine}";
        return file;
    }

    private static string ShortHash(string hash) =>
        hash.Length <= 12 ? hash : hash[..12];
}
