using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Rug.UI.Core.Models;

namespace Rug.Mcp;

internal sealed record ToolArguments(int PageSize, Guid? Cursor, string? PluginId, InspectionIdentity? Identity)
{
    internal static ToolArguments Read(string tool, IDictionary<string, JsonElement>? values)
    {
        int size = 2, pageSize = 20;
        string? plugin = null;
        Guid? cursor = null, instance = null, binding = null;
        long? generation = null;
        bool suppliedBinding = false;
        if (values is not null)
            foreach (var (name, value) in values)
            {
                size += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value.GetRawText()) + 4;
                if (size > InspectionSession.MaximumMessage) throw new QueryError("InvalidArguments");
                switch (name)
                {
                    case "pageSize" when tool != InspectionTools.Get && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out int count) && count is >= 1 and <= 50:
                        pageSize = count; break;
                    case "cursor" when tool != InspectionTools.Get:
                        cursor = ReadGuid(value); break;
                    case "pluginId" when tool != InspectionTools.Plugins && value.ValueKind == JsonValueKind.String &&
                        value.GetString() is { Length: >= 1 and <= 128 } id && !string.IsNullOrWhiteSpace(id):
                        plugin = id; break;
                    case "instanceId" when tool == InspectionTools.Get:
                        instance = ReadGuid(value); break;
                    case "runGeneration" when tool == InspectionTools.Get && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt64(out long n) && n >= 1:
                        generation = n; break;
                    case "targetBindingId" when tool == InspectionTools.Get:
                        suppliedBinding = true;
                        binding = value.ValueKind == JsonValueKind.Null ? null : ReadGuid(value);
                        break;
                    default: throw new QueryError("InvalidArguments");
                }
            }
        if (tool != InspectionTools.Get) return new(pageSize, cursor, plugin, null);
        if (plugin is null || instance is null || generation is null || !suppliedBinding) throw new QueryError("InvalidArguments");
        return new(pageSize, cursor, plugin, new(plugin, instance.Value, generation.Value, binding));
    }

    private static Guid ReadGuid(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var result) && result != Guid.Empty
            ? result : throw new QueryError("InvalidArguments");
}

internal sealed class InspectionTools : McpServerTool
{
    internal const string Plugins = "rug_list_plugins", Instances = "rug_list_instances", Get = "rug_get_instance";
    private readonly InspectionSession _session;
    private readonly string _name;

    internal InspectionTools(InspectionSession session, string name, string description, object input, object output)
    {
        _session = session;
        _name = name;
        ProtocolTool = new Tool
        {
            Name = name, Description = description,
            InputSchema = JsonSerializer.SerializeToElement(input),
            OutputSchema = JsonSerializer.SerializeToElement(output),
            Annotations = new() { ReadOnlyHint = true, OpenWorldHint = false }
        };
    }
    public override Tool ProtocolTool { get; }
    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var args = ToolArguments.Read(_name, request.Params?.Arguments);
            var response = await _session.QueryAsync(_name, args, cancellationToken).ConfigureAwait(false);
            return new CallToolResult { StructuredContent = response, Content = [] };
        }
        catch (QueryError error) { return Failure(error.Message); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return Failure("SourceUnavailable"); }
    }

    internal static CallToolResult Failure(string code) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = code }]
    };

    internal static McpServerTool[] Create(InspectionSession session)
    {
        object guid = new { type = "string", format = "uuid", minLength = 36, maxLength = 36 };
        object nullableGuid = Nullable(guid);
        object generation = new { type = "integer", minimum = 1, maximum = long.MaxValue };
        object pluginId = new { type = "string", minLength = 1, maxLength = 128 };
        var id = new Dictionary<string, object>
        {
            ["pluginId"] = pluginId, ["instanceId"] = guid, ["runGeneration"] = generation, ["targetBindingId"] = nullableGuid
        };
        var recovery = new Dictionary<string, object>
        {
            ["recoveryId"] = guid, ["generation"] = generation, ["phase"] = EnumSchema<RecoveryPhase>(),
            ["status"] = EnumSchema<RecoveryStatus>(), ["error"] = EnumSchema<RecoveryError>()
        };
        var run = new Dictionary<string, object>
        {
            ["identity"] = ObjectSchema(id, required: true), ["status"] = EnumSchema<AutomationTaskStatus>(),
            ["revision"] = new { type = "integer", minimum = 0 }, ["pauseRequested"] = new { type = "boolean" },
            ["resumeRequested"] = new { type = "boolean" }, ["hasFailure"] = new { type = "boolean" },
            ["recovery"] = Nullable(ObjectSchema(recovery, required: true))
        };
        var plugin = new Dictionary<string, object>
        {
            ["pluginId"] = pluginId, ["name"] = new { type = "string", maxLength = 256 },
            ["version"] = new { type = "string", maxLength = 64 }
        };
        var paging = new Dictionary<string, object>
        {
            ["pageSize"] = new { type = "integer", minimum = 1, maximum = 50, @default = 20 }, ["cursor"] = guid
        };
        return
        [
            new InspectionTools(session, Plugins, "List visible installed plugins.", ObjectSchema(paging), Page(ObjectSchema(plugin, required: true))),
            new InspectionTools(session, Instances, "List visible run snapshots.", ObjectSchema(new(paging) { ["pluginId"] = pluginId }),
                Page(ObjectSchema(run, required: true))),
            new InspectionTools(session, Get, "Read one run with an exact identity.", ObjectSchema(id, required: true), ObjectSchema(run, required: true))
        ];

        object Page(object items) => ObjectSchema(new()
        {
            ["items"] = new { type = "array", maxItems = 50, items }, ["nextCursor"] = nullableGuid
        }, required: true);
    }
    private static object Nullable(object schema) => new { anyOf = new[] { schema, new { type = "null" } } };
    private static object ObjectSchema(Dictionary<string, object> properties, bool required = false) => new
    { type = "object", properties, additionalProperties = false, required = required ? properties.Keys.ToArray() : [] };
    private static object EnumSchema<T>() where T : struct, Enum => new { type = "string", @enum = Enum.GetNames<T>() };
}
