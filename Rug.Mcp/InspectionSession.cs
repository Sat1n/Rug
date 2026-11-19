using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rug.UI.Core.Models;

namespace Rug.Mcp;

internal sealed class QueryError(string code) : Exception(code);

/// <summary>One immutable host grant and bounded cursor store per connection.</summary>
public sealed class InspectionSession(IRugInspectionSource source, InspectionAccess access, TimeProvider? clock = null)
    : IAsyncDisposable
{
    internal const int MaximumMessage = 64 * 1024;
    internal const int MaximumResult = 256 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5), CursorLifetime = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<Guid, Cursor> _cursors = [];
    private int _active;
    private bool _closed;
    private Task? _close;
    private sealed record Cursor(string Tool, string? Filter, object[] Rows, int Offset, long Created);
    private sealed record Page(object[] Items, Guid? NextCursor);
    internal int Active { get { lock (_gate) return _active; } }
    internal bool IsClosed { get { lock (_gate) return _closed; } }

    internal async Task<JsonElement> QueryAsync(string tool, ToolArguments args, CancellationToken caller)
    {
        CancellationTokenSource deadline;
        long started;
        lock (_gate)
        {
            if (_closed) throw new QueryError("ScopeClosed");
            caller.ThrowIfCancellationRequested();
            if (_active == 8) throw new QueryError("Busy");
            deadline = CancellationTokenSource.CreateLinkedTokenSource(caller, _shutdown.Token);
            started = Stopwatch.GetTimestamp();
            deadline.CancelAfter(Timeout);
            _active++;
        }
        var token = deadline.Token;
        void Check()
        {
            if (_closed) throw new QueryError("ScopeClosed");
            caller.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) >= Timeout) throw new QueryError("DeadlineExceeded");
            token.ThrowIfCancellationRequested();
        }
        var actual = Task.Run(async () =>
        {
            try
            {
                lock (_gate) Check();
                if (args.Cursor is { } cursor)
                    return Encode(PageForCursor(tool, args.PluginId, args.PageSize, cursor, Check));
                var snapshot = await source.CaptureAsync(access, token).ConfigureAwait(false);
                var runs = Bounded(snapshot.Runs.Where(r => access.AllowsRun(r.Installation, r.Run.Identity) &&
                    SamePlugin(r.Installation, r.Run.Identity.PluginId)));
                if (args.Identity is { } identity)
                {
                    var run = runs.Where(e => e.Run.Identity == identity).Take(2).ToArray();
                    if (run.Length != 1) throw new QueryError("NotFound");
                    Validate(run[0].Run);
                    return Encode(run[0].Run);
                }
                var visible = runs.Select(e => e.Installation).ToHashSet();
                object[] rows = tool == InspectionTools.Plugins
                    ? Bounded(snapshot.Plugins.Where(p => (access.Installations.Contains(p.Installation) || visible.Contains(p.Installation)) &&
                        SamePlugin(p.Installation, p.Plugin.PluginId)))
                        .OrderBy(p => p.Plugin.PluginId, StringComparer.Ordinal).ThenBy(p => p.Installation.Directory, StringComparer.Ordinal)
                        .Select(p => Validate(p.Plugin)).ToArray()
                    : runs.Where(r => args.PluginId is null || r.Run.Identity.PluginId == args.PluginId)
                        .OrderBy(r => r.Run.Identity.PluginId, StringComparer.Ordinal).ThenBy(r => r.Run.Identity.InstanceId)
                        .ThenBy(r => r.Run.Identity.RunGeneration).Select(r => Validate(r.Run)).ToArray();
                lock (_gate)
                {
                    Check();
                    return EncodePage(new(tool, args.PluginId, rows, 0, _clock.GetTimestamp()), args.PageSize);
                }
            }
            finally
            {
                deadline.Dispose();
                lock (_gate) if (--_active == 0 && _closed) _drained.TrySetResult();
            }
        });
        _ = actual.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            // The independent timer also bounds logical waiting if an actual source cancellation callback blocks.
            var remaining = Timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) throw new QueryError("DeadlineExceeded");
            var result = await actual.WaitAsync(remaining, token).ConfigureAwait(false);
            lock (_gate) Check(); // Recheck the original caller token and scope at publication.
            return result;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            lock (_gate) throw new QueryError(_closed ? "ScopeClosed" : "DeadlineExceeded");
        }
        catch (TimeoutException) when (!actual.IsFaulted || Stopwatch.GetElapsedTime(started) >= Timeout)
        {
            lock (_gate) Check();
            throw new QueryError("DeadlineExceeded");
        }
        catch (InspectionCapacityException) { throw new QueryError("CapacityExceeded"); }
    }

    private JsonElement PageForCursor(string tool, string? filter, int pageSize, Guid key, Action check)
    {
        lock (_gate)
        {
            check();
            RemoveExpired();
            if (!_cursors.TryGetValue(key, out var cursor) || cursor.Tool != tool || cursor.Filter != filter)
                throw new QueryError("CursorInvalid");
            _cursors.Remove(key);
            return EncodePage(cursor, pageSize);
        }
    }

    private JsonElement EncodePage(Cursor cursor, int pageSize)
    {
        var page = cursor.Rows.Skip(cursor.Offset).Take(pageSize).ToArray();
        Guid? next = null;
        if (cursor.Offset + page.Length < cursor.Rows.Length)
        {
            RemoveExpired();
            if (_cursors.Count == 8) throw new QueryError("CapacityExceeded");
            next = Guid.NewGuid();
        }
        var result = Encode(new Page(page, next));
        if (next is { } key) _cursors.Add(key, cursor with { Offset = cursor.Offset + page.Length });
        return result;
    }

    private void RemoveExpired()
    {
        foreach (var key in _cursors.Where(p => _clock.GetElapsedTime(p.Value.Created) >= CursorLifetime).Select(p => p.Key).ToArray())
            _cursors.Remove(key);
    }

    private static JsonElement Encode(object result)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(result, Json);
        if (bytes.Length > MaximumResult) throw new QueryError("CapacityExceeded");
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    private static T[] Bounded<T>(IEnumerable<T> visible)
    {
        var rows = visible.Take(IRugInspectionSource.MaxVisible + 1).ToArray();
        if (rows.Length > IRugInspectionSource.MaxVisible) throw new QueryError("CapacityExceeded");
        return rows;
    }

    private static bool SamePlugin(PluginInstallation installation, string pluginId) =>
        string.Equals(installation.PluginId, pluginId, StringComparison.OrdinalIgnoreCase);

    private static InspectionPlugin Validate(InspectionPlugin plugin)
    {
        if (plugin.PluginId.Length is < 1 or > 128 || plugin.Name.Length > 256 || plugin.Version.Length > 64)
            throw new QueryError("SourceUnavailable");
        return plugin;
    }
    private static InspectionRun Validate(InspectionRun run)
    {
        if (run.Identity.PluginId.Length is < 1 or > 128 || run.Identity.InstanceId == Guid.Empty ||
            run.Identity.RunGeneration < 1 || run.Identity.TargetBindingId == Guid.Empty || run.Revision < 0 ||
            !Enum.IsDefined(run.Status) || run.Recovery is { } recovery &&
            (recovery.RecoveryId == Guid.Empty || recovery.Generation < 1 || !Enum.IsDefined(recovery.Phase) ||
                !Enum.IsDefined(recovery.Status) || !Enum.IsDefined(recovery.Error)))
            throw new QueryError("SourceUnavailable");
        return run;
    }

    /// <summary>Revokes the whole connection scope permanently. Work already running retains its slot until it exits.</summary>
    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_close is not null) return _close;
            _closed = true;
            _cursors.Clear();
            if (_active == 0) _drained.TrySetResult();
            return _close = CloseCoreAsync();
        }
    }

    private async Task CloseCoreAsync()
    {
        try { await _shutdown.CancelAsync().ConfigureAwait(false); }
        finally
        {
            await _drained.Task.ConfigureAwait(false);
            _shutdown.Dispose();
        }
    }
    public ValueTask DisposeAsync() => new(CloseAsync());
}
