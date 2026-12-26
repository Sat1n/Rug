#nullable enable
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Writes a captured BGRA frame as PNG alongside its incident metadata.</summary>
public sealed class AnomalyLogger : IAnomalyLogger
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly ILogger<AnomalyLogger> _logger;
    private readonly string _directory;
    public string DirectoryPath=>Path.GetFullPath(_directory);

    public AnomalyLogger(ILogger<AnomalyLogger> logger, string? directory = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _directory = directory ?? Path.Combine(Environment.CurrentDirectory, "logs", "anomalies");
    }

    public async Task<string> LogAnomalyAsync(TaskExecutionContext context, string reason, string detail)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentNullException.ThrowIfNull(detail);

        // Boundary snapshot precedes capture/encoding/IO. It is not an exact fault timestamp.
        // The identity becomes visible on the context only after both files are committed.
        Guid incidentId=Guid.NewGuid();
        IncidentTraceLink link=context.Trace is {} trace?trace.Owner.IncidentBoundary(trace,ExecutionTraceScope.Current.Value):new("Unavailable");
        var recovery=context.Snapshot.Recovery;

        CapturedFrame frame = await context.Capture.GrabFrameAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("No capture frame is available for the anomaly record.");
        byte[] png = await Task.Run(() => EncodePng(frame)).ConfigureAwait(false);

        DateTime timestamp = DateTime.UtcNow;
        string safePluginId = string.Concat(context.PluginId.Select(c =>
            char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        string name = $"{timestamp:yyyyMMdd_HHmmss_fffffff}_{safePluginId}_{context.InstanceId:N}_{Guid.NewGuid():N}";
        string screenshotName = name + ".png";
        string pngPath = Path.Combine(_directory, screenshotName);
        string jsonPath = Path.Combine(_directory, name + ".json");
        var record = new AnomalyLogModel
        {
            SchemaVersion=1,IncidentId=incidentId,TraceLink=link,ScreenshotCaptureKind="independent-anomaly-capture",
            Timestamp = timestamp,
            PluginId = context.PluginId,
            InstanceId = context.InstanceId,
            Reason = reason,
            ScriptContext = detail,
            ScreenshotPath = screenshotName,
            RecoveryId = recovery?.RecoveryId,
            RecoveryGeneration = recovery?.Generation,
            RunGeneration = context.RunGeneration, TargetBindingId = context.TargetBindingId,
            AgentResolution = null
        };

        Directory.CreateDirectory(_directory);
        try
        {
            await File.WriteAllBytesAsync(pngPath, png).ConfigureAwait(false);
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(record, JsonOptions)).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(pngPath);
            File.Delete(jsonPath);
            throw;
        }
        context.CommitIncidentArchive(incidentId);
        _logger.LogWarning("[Anomaly Detected] Plugin {PluginId}, instance {InstanceId}: {Reason}. Record: {Path}",
            context.PluginId, context.InstanceId, reason, jsonPath);
        return jsonPath;
    }

    public async Task UpdateRecoveryAsync(string recordPath, RecoveryVerificationSummary summary)
    {
        string full = Path.GetFullPath(recordPath);
        string root = Path.GetFullPath(_directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Record is outside anomaly directory.");
        if(!full.Equals(new IncidentStore(_directory).Resolve(Path.GetFileName(full)),StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Record is not in the archive root.");
        byte[] bytes=await Task.Run(()=>IncidentStore.ReadBounded(full)).ConfigureAwait(false);
        using var document=JsonDocument.Parse(bytes);
        var version=IncidentStore.Version(document.RootElement);
        if(version==IncidentReadStatus.UnsupportedFormat)throw new NotSupportedException("Unsupported incident format.");
        if(version==IncidentReadStatus.Corrupt)throw new InvalidDataException("Invalid incident format.");
        var node=System.Text.Json.Nodes.JsonNode.Parse(bytes)??throw new InvalidDataException("Missing anomaly metadata.");
        if(node["recoveryId"]?.GetValue<Guid>()!=summary.RecoveryId)throw new InvalidDataException("Recovery record mismatch.");
        node["verification"]=JsonSerializer.SerializeToNode(summary,JsonOptions);
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary,node.ToJsonString(JsonOptions)).ConfigureAwait(false);
            File.Move(temporary, full, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static byte[] EncodePng(CapturedFrame frame, VlmImagePolicy? policy = null, Action? check = null)
        => FramePngEncoder.EncodePng(frame, policy, check);
}
