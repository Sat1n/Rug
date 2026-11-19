using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Rug.Mcp;
using Rug.UI.Core.Models;

internal static class McpInspectionTests
{
    private static readonly PluginInstallation Visible = new("fixture", Path.Combine(AppContext.BaseDirectory, "first"));
    private static readonly PluginInstallation Hidden = new("fixture", Path.Combine(AppContext.BaseDirectory, "second"));
    private static readonly InspectionIdentity First = new("fixture", Guid.Parse("c803146d-54e0-43c7-8ad2-6d873089d801"), 1, null);
    private static readonly InspectionIdentity Second = new("fixture", Guid.Parse("c803146d-54e0-43c7-8ad2-6d873089d802"), 2, Guid.NewGuid());
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly ToolArguments Page = new(20, null, null, null);
    private static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Source : IRugInspectionSource
    {
        public InspectionSnapshot Current = new([new(Visible, new("fixture", "Fixture", "1.0.0")),
            new(Hidden, new("fixture", "Private name", "2.0.0"))], [Entry(Visible, First), Entry(Hidden, Second)]);
        public Func<CancellationToken, Task>? Before;
        public int Reads;
        public async ValueTask<InspectionSnapshot> CaptureAsync(InspectionAccess access, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            if (Before is { } before) await before(token);
            return Current;
        }
    }
    private static InspectionRunEntry Entry(PluginInstallation installation, InspectionIdentity run) =>
        new(installation, new(run, AutomationTaskStatus.Running, 1, false, false, false, null));

    private sealed class TestClock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private static async Task Error(Task task, string code)
    {
        try { await task; throw new InvalidOperationException("Expected " + code); }
        catch (QueryError error) when (error.Message == code) { }
    }

    internal static async Task<int> RunChildAsync(string[] args)
    {
        if (args.SequenceEqual(new[] { "--mcp-stdio-fixture", "--help" }))
        {
            Console.Error.WriteLine("Explicit stdio fixture. Supplies only fixed test data in the child process.");
            return 0;
        }
        if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--block") return 2;
        var source = new Source();
        if (args.Length == 2)
            source.Before = async token =>
            {
                Console.Error.WriteLine("fixture admitted");
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { Console.Error.WriteLine("fixture left"); }
            };
        await using var session = new InspectionSession(source, new([Visible]));
        try
        {
            await InspectionStdio.RunAsync(session, Console.OpenStandardInput(), Console.OpenStandardOutput());
            Console.Error.WriteLine($"fixture drained={session.Active} reads={source.Reads}");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : "MCP fixture transport failed: " + e.GetType().Name);
            return 1;
        }
    }

    internal static async Task RunAsync()
    {
        await ScopesAndPagingAsync();
        await CapacityAndCloseAsync();
        await RevokeDuringQueryAsync();
        await ChildRoundTripAsync();
        await ChildCancellationAsync();
        await WireLimitsAsync();
        Console.WriteLine("4B-01 official SDK client and independent stdio child PASS");
    }

    private static async Task ScopesAndPagingAsync()
    {
        var source = new Source();
        await using var empty = new InspectionSession(source, new());
        await using var exact = new InspectionSession(source, new(runs: [new(Visible, First)]));
        Check((await empty.QueryAsync(InspectionTools.Plugins, Page, default)).GetProperty("items").GetArrayLength() == 0,
            "Empty connection acquired visibility.");
        Check((await exact.QueryAsync(InspectionTools.Instances, Page, default)).GetProperty("items").GetArrayLength() == 1,
            "Run grant leaked to another run.");
        foreach (var wrong in new[] { Second, First with { RunGeneration = 2 }, First with { TargetBindingId = Guid.NewGuid() } })
            await Error(exact.QueryAsync(InspectionTools.Get, Page with { Identity = wrong }, default), "NotFound");
        var plugins = await exact.QueryAsync(InspectionTools.Plugins, Page, default);
        Check(plugins.GetProperty("items").GetArrayLength() == 1 && !plugins.GetRawText().Contains("Private name"), "Same-ID installation leaked.");

        var clock = new TestClock();
        var original = Enumerable.Range(0, 51).Select(_ => Entry(Visible, First with { InstanceId = Guid.NewGuid() })).ToImmutableArray();
        source.Current = source.Current with { Runs = original };
        await using var session = new InspectionSession(source, new([Visible]), clock);
        var page = await session.QueryAsync(InspectionTools.Instances, Page, default);
        Check(page.GetProperty("items").GetArrayLength() == 20, "Default page size changed.");
        var cursor = page.GetProperty("nextCursor").GetGuid();
        await Error(exact.QueryAsync(InspectionTools.Instances, Page with { Cursor = cursor }, default), "CursorInvalid");
        await Error(session.QueryAsync(InspectionTools.Instances, Page with { Cursor = cursor, PluginId = "other" }, default), "CursorInvalid");
        source.Current = source.Current with { Runs = [Entry(Visible, First)] };
        var remaining = await session.QueryAsync(InspectionTools.Instances, new(50, cursor, null, null), default);
        var merged = page.GetProperty("items").EnumerateArray().Concat(remaining.GetProperty("items").EnumerateArray())
            .Select(x => x.GetProperty("identity").GetProperty("instanceId").GetGuid());
        Check(merged.SequenceEqual(original.Select(x => x.Run.Identity.InstanceId).Order()) &&
            remaining.GetProperty("nextCursor").ValueKind == JsonValueKind.Null, "Pagination mixed snapshots or changed sort order.");
        await Error(session.QueryAsync(InspectionTools.Instances, Page with { Cursor = cursor }, default), "CursorInvalid");
        source.Current = source.Current with { Runs = original };
        page = await session.QueryAsync(InspectionTools.Instances, new(50, null, null, null), default);
        Check(page.GetProperty("items").GetArrayLength() == 50, "Maximum page size not enforced.");
        clock.Ticks += TimeSpan.FromMinutes(1).Ticks;
        await Error(session.QueryAsync(InspectionTools.Instances, Page with { Cursor = page.GetProperty("nextCursor").GetGuid() }, default),
            "CursorInvalid");
        Console.WriteLine("4B-01 host grants, same-ID isolation, exact identity, expiry and stable detached pages PASS");
    }

    private static async Task CapacityAndCloseAsync()
    {
        var release = Signal();
        var entered = Signal();
        var source = new Source();
        source.Before = _ =>
        {
            if (Volatile.Read(ref source.Reads) == 8) entered.TrySetResult();
            return release.Task; // Deliberately ignores caller/deadline/close cancellation.
        };
        await using var session = new InspectionSession(source, new([Visible]));
        using var caller = new CancellationTokenSource();
        var first = session.QueryAsync(InspectionTools.Instances, Page, caller.Token);
        var remaining = Enumerable.Range(0, 7).Select(_ => session.QueryAsync(InspectionTools.Instances, Page, default)).ToArray();
        try
        {
            await entered.Task.WaitAsync(Limit);
            await Error(session.QueryAsync(InspectionTools.Instances, Page, default), "Busy");
            caller.Cancel();
            try { await first; throw new Exception("Cancelled caller received data."); }
            catch (OperationCanceledException) { }
            Check(session.Active == 8, "Caller cancellation released actual work early.");
            await Error(remaining[0].WaitAsync(Limit), "DeadlineExceeded");
            Check(session.Active == 8, "Deadline released actual work early.");
            var closing = session.CloseAsync();
            Check(ReferenceEquals(closing, session.CloseAsync()) && !closing.IsCompleted, "Close did not share actual drain.");
            await Error(session.QueryAsync(InspectionTools.Instances, Page, default), "ScopeClosed");
            release.TrySetResult();
            foreach (var task in remaining.Skip(1))
            {
                try { await task; throw new Exception("Revoked request received data."); }
                catch (QueryError e) when (e.Message is "ScopeClosed" or "DeadlineExceeded") { }
            }
            await closing.WaitAsync(Limit);
            Check(session.Active == 0 && source.Reads == 8, "Query work did not drain.");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("4B-01 concurrency 8, Busy, five-second deadline, cancellation, revocation and shared drain PASS");
    }

    private static Process StartChild(bool block = false)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(McpInspectionTests).Assembly.Location);
        start.ArgumentList.Add("--mcp-stdio-fixture");
        if (block) start.ArgumentList.Add("--block");
        return Process.Start(start)!;
    }

    private static async Task RevokeDuringQueryAsync()
    {
        var entered = Signal();
        var release = Signal();
        var source = new Source { Before = _ => { entered.TrySetResult(); return release.Task; } };
        await using var session = new InspectionSession(source, new([Visible]));
        var query = session.QueryAsync(InspectionTools.Instances, Page, default);
        try
        {
            await entered.Task.WaitAsync(Limit);
            var closed = session.CloseAsync();
            await Error(query.WaitAsync(Limit), "ScopeClosed");
            Check(!closed.IsCompleted && session.Active == 1, "Revocation released actual work early.");
            release.TrySetResult();
            await closed.WaitAsync(Limit);
            Check(session.Active == 0, "Late source work did not drain.");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("4B-01 revocation during a blocked query drops its late result and drains PASS");
    }

    private static Task<McpClient> Connect(Process child, CancellationToken token) =>
        McpClient.CreateAsync(new StreamClientTransport(child.StandardInput.BaseStream, child.StandardOutput.BaseStream),
            new McpClientOptions { ProtocolVersion = InspectionStdio.ProtocolVersion }, cancellationToken: token);

    private static async Task ChildRoundTripAsync()
    {
        using var stop = new CancellationTokenSource(Limit);
        using var child = StartChild();
        try
        {
            var stderr = child.StandardError.ReadToEndAsync(stop.Token);
            var client = await Connect(child, stop.Token);
            await using (client)
            {
                var tools = await client.ListToolsAsync(cancellationToken: stop.Token);
                Check(tools.Select(t => t.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] {
                    InspectionTools.Get, InspectionTools.Instances, InspectionTools.Plugins }), "Unexpected tool discovery.");
                Check(tools.All(t => t.ProtocolTool.Annotations is { ReadOnlyHint: true, OpenWorldHint: false } &&
                    t.ProtocolTool.InputSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
                    t.ProtocolTool.OutputSchema is not null), "Tool contract missing.");
                var args = new Dictionary<string, object?>
                { ["pluginId"] = First.PluginId, ["instanceId"] = First.InstanceId, ["runGeneration"] = 1, ["targetBindingId"] = null };
                var actual = await client.CallToolAsync(InspectionTools.Get, args, cancellationToken: stop.Token);
                Check(actual.IsError != true && actual.StructuredContent is { } data &&
                    data.GetProperty("identity").GetProperty("targetBindingId").ValueKind == JsonValueKind.Null &&
                    data.GetProperty("identity").GetProperty("instanceId").GetGuid() == First.InstanceId &&
                    data.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
                        tools.Single(t => t.Name == InspectionTools.Get).ProtocolTool.OutputSchema!.Value
                            .GetProperty("required").EnumerateArray().Select(p => p.GetString()).Order()), "Result diverged from schema.");
                async Task Reject(string tool, Dictionary<string, object?> parameters)
                {
                    var result = await client.CallToolAsync(tool, parameters, cancellationToken: stop.Token);
                    Check(result.IsError == true && result.StructuredContent is null, "Tool accepted invalid or forbidden request.");
                }
                args.Remove("targetBindingId");
                await Reject(InspectionTools.Get, args);
                args["targetBindingId"] = "bogus";
                await Reject(InspectionTools.Get, args);
                await Reject(InspectionTools.Instances, new() { ["principal"] = "admin" });
                await Reject(InspectionTools.Instances, new() { ["pageSize"] = 51 });
                await Reject(InspectionTools.Instances, new() { ["pluginId"] = new string('z', 129) });
                foreach (var control in new[] { "rug_start", "rug_stop", "rug_click", "rug_grant" })
                {
                    try { await Reject(control, new()); }
                    catch (McpProtocolException) { }
                }
                try
                {
                    await client.SendRequestAsync(new JsonRpcRequest { Method = "rug/unknown" }, stop.Token);
                    throw new InvalidOperationException("Unknown RPC method did not produce a protocol error.");
                }
                catch (McpProtocolException) { }
            }
            child.StandardInput.Close(); // The harness owns the process pipe and its EOF.
            await child.WaitForExitAsync(stop.Token);
            Check(child.ExitCode == 0 && (await stderr).Contains("fixture drained=0 reads=1"), "EOF leaked work or invalid calls reached the source.");
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }

    private static async Task ChildCancellationAsync()
    {
        using var limit = new CancellationTokenSource(Limit);
        using var child = StartChild(block: true);
        try
        {
            await using var client = await Connect(child, limit.Token);
            using var caller = new CancellationTokenSource();
            var pending = client.CallToolAsync(InspectionTools.Instances, cancellationToken: caller.Token).AsTask();
            Check(await child.StandardError.ReadLineAsync(limit.Token) == "fixture admitted", "No real request admitted.");
            caller.Cancel();
            try { await pending.WaitAsync(limit.Token); throw new Exception("SDK cancellation did not return."); }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
            Check(await child.StandardError.ReadLineAsync(limit.Token) == "fixture left", "SDK cancellation did not reach actual source.");
            var next = client.CallToolAsync(InspectionTools.Instances, cancellationToken: limit.Token).AsTask();
            Check(await child.StandardError.ReadLineAsync(limit.Token) == "fixture admitted", "Single cancellation closed the shared source.");
            child.StandardInput.Close();
            string tail = await child.StandardError.ReadToEndAsync(limit.Token);
            await child.WaitForExitAsync(limit.Token);
            try
            {
                var result = await next.WaitAsync(limit.Token);
                Check(result.IsError == true && result.StructuredContent is null, "Disconnected request succeeded.");
            }
            catch (Exception e) when (e is McpException or IOException or OperationCanceledException) { }
            Check(child.ExitCode == 0 && tail.Contains("fixture left") && tail.Contains("fixture drained=0 reads=2"),
                "EOF did not cancel and drain the in-progress SDK request.");
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }

    private static async Task WireLimitsAsync()
    {
        using var limit = new CancellationTokenSource(Limit);
        using var child = StartChild();
        try
        {
            string init = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"fixture","version":"1"}}}""";
            await child.StandardInput.WriteLineAsync(init.AsMemory(), limit.Token);
            var line = await child.StandardOutput.ReadLineAsync(limit.Token);
            using var response = JsonDocument.Parse(line!);
            Check(response.RootElement.GetProperty("jsonrpc").GetString() == "2.0" &&
                response.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString() == InspectionStdio.ProtocolVersion,
                "Unexpected stdout or protocol negotiation.");
            await child.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(new string('x', 64 * 1024 + 1)), limit.Token);
            await child.StandardInput.BaseStream.FlushAsync(limit.Token);
            child.StandardInput.Close();
            var stdout = await child.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = await child.StandardError.ReadToEndAsync(limit.Token);
            await child.WaitForExitAsync(limit.Token);
            Check(child.ExitCode == 1 && stdout.Length == 0 && stderr.Contains("64 KiB"), "Oversized wire input did not fail closed.");
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }
}
