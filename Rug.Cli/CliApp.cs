#nullable enable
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

        Examples:
          rug plugin validate .\plugins\demo_arknights
          rug plugin validate .\plugins\demo_arknights --json

        Options:
          -h, --help                             Show help information.

        Exit codes:
          0  Validation passed (or help shown)
          1  Plugin content is invalid
          2  Command usage error
          3  Read or runtime environment failure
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

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr,
        PluginUpdatePipeline? pipeline = null, CancellationToken token = default)
    {
        bool jsonRequested = HasJsonFlag(args);

        if (args.Length == 0)
            return EmitUsageError(stdout, stderr, jsonRequested, "Missing command. Run 'rug --help' for usage.");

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
                return EmitUsageError(stdout, stderr, jsonRequested, $"Unknown help topic '{string.Join(' ', args.Skip(1))}'.");
            }
            stdout.WriteLine(RootHelp);
            return CliExitCodes.Valid;
        }

        if (!args[0].Equals("plugin", StringComparison.OrdinalIgnoreCase))
            return EmitUsageError(stdout, stderr, jsonRequested, $"Unknown command '{args[0]}'. Run 'rug --help' for usage.");

        if (args.Length == 1)
            return EmitUsageError(stdout, stderr, jsonRequested, "Missing subcommand for 'plugin'. Run 'rug plugin --help' for usage.");

        if (IsHelpToken(args[1]) || args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[1].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length == 3 &&
                args[2].Equals("validate", StringComparison.OrdinalIgnoreCase))
            {
                stdout.WriteLine(PluginValidateHelp);
                return CliExitCodes.Valid;
            }
            if (args.Length > 2 && args[1].Equals("help", StringComparison.OrdinalIgnoreCase))
                return EmitUsageError(stdout, stderr, jsonRequested, $"Unknown plugin subcommand '{args[2]}'.");
            stdout.WriteLine(PluginHelp);
            return CliExitCodes.Valid;
        }

        if (!args[1].Equals("validate", StringComparison.OrdinalIgnoreCase))
            return EmitUsageError(stdout, stderr, jsonRequested, $"Unknown plugin subcommand '{args[1]}'. Run 'rug plugin --help' for usage.");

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
                json = true;
                continue;
            }
            if (!endOfOptions && arg.StartsWith('-'))
                return EmitUsageError(stdout, stderr, json || jsonRequested, $"Unknown option '{arg}'. Run 'rug plugin validate --help' for usage.");

            if (directory is not null)
                return EmitUsageError(stdout, stderr, json || jsonRequested, $"Unexpected extra argument '{arg}'. Expected a single <directory>.");

            if (string.IsNullOrWhiteSpace(arg))
                return EmitUsageError(stdout, stderr, json || jsonRequested, "Plugin directory argument cannot be empty.");

            directory = arg;
        }

        if (directory is null)
            return EmitUsageError(stdout, stderr, json || jsonRequested, "Missing required <directory> argument. Usage: rug plugin validate <directory> [--json]");

        var validator = new PluginValidator(pipeline);
        PluginValidationReport report = await validator.ValidateAsync(directory, token).ConfigureAwait(false);
        WriteReport(report, json, stdout, stderr);
        return report.ExitCode;
    }

    private static void WriteReport(PluginValidationReport report, bool json, TextWriter stdout, TextWriter stderr)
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

    private static int EmitUsageError(TextWriter stdout, TextWriter stderr, bool json, string message)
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
