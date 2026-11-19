using System.Diagnostics;
using System.Runtime.Versioning;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Rug.Mcp;
using Rug.UI.Core.Models;

if (!OperatingSystem.IsWindows()) return 2;
if (args is ["--winui-describe", var description]) return await BridgeTests.PrintDescriptorIdentityAsync(description);
if (args is ["--winui-client", var relay, var descriptor]) return await BridgeTests.RunWinUiClientAsync(relay, descriptor);
if (args is ["--winui-expiry", var exe, var original, var copy]) return await BridgeTests.RunWinUiExpiryAsync(exe, original, copy);
if (args is ["--fixture-host", var root]) return await BridgeTests.RunHostAsync(root);
if (args is ["--test"])
{
    await BridgeTests.RunAsync();
    return 0;
}
Console.WriteLine("Run --test for the offline named-pipe bridge matrix.");
return args.Length == 0 || args is ["--help"] ? 0 : 2;

[SupportedOSPlatform("windows")]
internal static partial class BridgeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(25);

    internal static async Task<int> RunHostAsync(string root)
    {
        var fixture = await RecoveryTests.OpenInspectionFixtureAsync();
        await using var owner = fixture.Owner;
        await using var host = new InspectionPipeHost(fixture.Source);
        var runs = new Dictionary<Guid, InspectionIdentity>();
        Console.WriteLine("ready");
        while (await Console.In.ReadLineAsync() is { } line)
        {
            switch (line.Split(' '))
            {
                case ["start"]:
                    var run = await fixture.Start();
                    runs.Add(run.InstanceId, run);
                    Console.WriteLine(run.InstanceId);
                    break;
                case ["stop", var stopped]:
                    await fixture.Stop(Guid.Parse(stopped));
                    Console.WriteLine("stopped");
                    break;
                case ["grant", var leaf, var scope]:
                    var access = scope switch
                    {
                        "install" => new InspectionAccess([fixture.Installation]),
                        "empty" => new InspectionAccess(),
                        _ => new InspectionAccess(runs: [new(fixture.Installation, runs[Guid.Parse(scope)])])
                    };
                    var id = await host.AuthorizeAsync(access, Path.Combine(root, leaf));
                    Console.WriteLine(id);
                    break;
                case ["revoke", var revoked]:
                    await host.RevokeAsync(Guid.Parse(revoked));
                    Console.WriteLine("revoked");
                    break;
                case ["close"]:
                    await host.CloseAsync();
                    Console.WriteLine("drained");
                    return 0;
                default: return 2;
            }
        }
        await host.CloseAsync();
        return 0;
    }

    internal static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("rug-mcp-bridge-").FullName;
        try
        {
            await AcrossProcessesAsync(root);
            await AuthorizationBoundariesAsync(root);
            await DrainBoundariesAsync(root);
            await WinUiManagerAsync(root);
            Console.WriteLine("4B-02A bridge acceptance PASS");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task AcrossProcessesAsync(string root)
    {
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var aRoot = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var bRoot = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        await using var a = StartHost(aRoot);
        await using var b = StartHost(bRoot);
        Check(await a.ReadAsync(token) == "ready" && await b.ReadAsync(token) == "ready", "Host setup failed.");
        await a.CommandAsync("grant install.json install", token);
        var desc = Path.Combine(aRoot, "install.json");
        var replay = Path.Combine(aRoot, "replay.json");
        await using var replayFile = await CopyDescriptorAsync(desc, replay, token);
        await using var install = StartRelay(desc);
        await using var clientA = await ConnectAsync(install, token);
        Check((await clientA.ListToolsAsync(cancellationToken: token)).Count == 3, "Bridge tool surface changed.");
        Check((await ListAsync(clientA, token)).Length == 0, "Queries created a run.");
        var a1 = Guid.Parse(await a.CommandAsync("start", token));
        var a2 = Guid.Parse(await a.CommandAsync("start", token));
        var b1 = Guid.Parse(await b.CommandAsync("start", token));
        await b.CommandAsync("grant install.json install", token);
        var bDesc = Path.Combine(bRoot, "install.json");
        var old = Path.Combine(bRoot, "old.json");
        await using var oldFile = await CopyDescriptorAsync(bDesc, old, token);
        await using var other = StartRelay(bDesc);
        await using var clientB = await ConnectAsync(other, token);
        Check((await ListAsync(clientA, token)).ToHashSet().SetEquals([a1, a2]) &&
            (await ListAsync(clientB, token)).SequenceEqual([b1]), "Same-ID hosts were mixed.");

        var point = await CallAsync(clientA, "rug_list_instances", new() { ["pageSize"] = 1 }, token);
        var cursor = point.StructuredContent!.Value.GetProperty("nextCursor").GetGuid();
        Check((await CallAsync(clientB, "rug_list_instances", new() { ["cursor"] = cursor }, token)).IsError == true,
            "Cursor crossed host.");
        var singleGrant = await a.CommandAsync($"grant exact.json {a1}", token);
        await using var exact = StartRelay(Path.Combine(aRoot, "exact.json"));
        await using var clientExact = await ConnectAsync(exact, token);
        Check((await ListAsync(clientExact, token)).SequenceEqual([a1]), "An exact grant exposed a sibling.");
        Check((await CallAsync(clientExact, "rug_list_instances", new() { ["cursor"] = cursor }, token)).IsError == true,
            "Cursor crossed connection.");
        var page = await CallAsync(clientExact, "rug_list_instances", null, token);
        var correctGeneration = page.StructuredContent!.Value.GetProperty("items")[0].GetProperty("identity").GetProperty("runGeneration").GetInt64();
        var identity = new Dictionary<string, object?>
        { ["pluginId"] = "recovery", ["instanceId"] = a1, ["runGeneration"] = correctGeneration, ["targetBindingId"] = null };
        var pointResult = await CallAsync(clientExact, "rug_get_instance", identity, token);
        var run = pointResult.StructuredContent!.Value;
        Check(run.GetProperty("status").GetString() == "AwaitingHuman" &&
            run.GetProperty("recovery").GetProperty("recoveryId").GetGuid() != Guid.Empty &&
            run.GetProperty("identity").GetProperty("targetBindingId").ValueKind == System.Text.Json.JsonValueKind.Null,
            "Actual windowless lifecycle was not projected.");
        identity["runGeneration"] = correctGeneration + 1;
        Check((await CallAsync(clientExact, "rug_get_instance", identity, token)).IsError == true, "Old generation accepted.");
        identity["runGeneration"] = correctGeneration;
        identity["targetBindingId"] = Guid.NewGuid();
        Check((await CallAsync(clientExact, "rug_get_instance", identity, token)).IsError == true, "Wrong binding accepted.");

        await a.CommandAsync("grant empty.json empty", token);
        await using var empty = StartRelay(Path.Combine(aRoot, "empty.json"));
        await using var clientEmpty = await ConnectAsync(empty, token);
        Check((await ListAsync(clientEmpty, token)).Length == 0 &&
            (await CallAsync(clientEmpty, "rug_list_plugins", null, token)).StructuredContent!.Value.GetProperty("items").GetArrayLength() == 0,
            "An empty grant acquired data.");
        await a.CommandAsync("grant fourth.json install", token);
        await using var fourth = StartRelay(Path.Combine(aRoot, "fourth.json"));
        await using var clientFourth = await ConnectAsync(fourth, token);
        await a.CommandAsync("grant full.json install", token);
        await RelayRejectedAsync(Path.Combine(aRoot, "full.json"), token, "active connection capacity");
        await RelayRejectedAsync(replay, token);
        Check(await a.CommandAsync($"stop {a1}", token) == "stopped" &&
            (await ListAsync(clientExact, token)).Length == 0 &&
            (await ListAsync(clientA, token)).SequenceEqual([a2]), "Stop was hidden or query revived the run.");
        Check((await CallAsync(clientA, "rug_list_instances", new() { ["cursor"] = cursor }, token))
            .StructuredContent!.Value.GetProperty("items").GetArrayLength() == 1, "Stored page was lost after source removal.");

        Check(await a.CommandAsync($"revoke {singleGrant}", token) == "revoked", "Revoke did not drain.");
        await exact.ExpectExitAsync(0, token); // Stdin stays open. Pipe EOF terminates the relay.
        fourth.EndInput();
        await fourth.ExpectExitAsync(0, token);
        // A malformed protocol stream can terminate this grant, but must not affect other sessions.
        await a.CommandAsync("grant broken.json install", token);
        var broken = await PipeConnectionDescriptor.ReadFileAsync(Path.Combine(aRoot, "broken.json"), token);
        using (var peer = OpenRaw(broken))
        {
            await peer.ConnectAsync(token);
            await peer.WriteAsync(broken.Handshake(), token);
            var ack = new byte[1];
            await peer.ReadExactlyAsync(ack, token);
            Check(ack[0] == 1, "Malformed-protocol fixture was not admitted.");
            await peer.WriteAsync("invalid MCP\n"u8.ToArray(), token);
            Check(await peer.ReadAsync(ack, token) == 0, "Malformed stream did not close its session.");
        }
        Check((await ListAsync(clientA, token)).SequenceEqual([a2]), "Another connection's EOF or rejection closed the shared host.");
        Check(await b.CommandAsync("close", token) == "drained", "Host B drain failed.");
        await other.ExpectExitAsync(0, token);
        await b.ExpectExitAsync(0, token);
        await using var replacement = StartHost(bRoot);
        Check(await replacement.ReadAsync(token) == "ready", "Replacement host failed.");
        await RelayRejectedAsync(old, token);
        Check(await replacement.CommandAsync("close", token) == "drained", "Replacement close failed.");
        await replacement.ExpectExitAsync(0, token);
        Check(await a.CommandAsync("close", token) == "drained", "Host A drain failed.");
        await install.ExpectExitAsync(0, token);
        await empty.ExpectExitAsync(0, token);
        await a.ExpectExitAsync(0, token);
        Check(!File.Exists(desc) && !File.Exists(bDesc), "Owned descriptor remained after close.");
        Console.WriteLine("4B-02A official Client -> relay -> independent actual Lua hosts: isolated scope, lifecycle, cursors, active capacity, revoke, EOF and natural exit PASS");
    }

    private static Task<McpClient> ConnectAsync(Child relay, CancellationToken token) =>
        McpClient.CreateAsync(new StreamClientTransport(relay.Process.StandardInput.BaseStream, relay.Process.StandardOutput.BaseStream),
            new McpClientOptions { ProtocolVersion = InspectionStdio.ProtocolVersion }, cancellationToken: token);

    private static async Task<Guid[]> ListAsync(McpClient client, CancellationToken token)
    {
        var result = await CallAsync(client, "rug_list_instances", null, token);
        Check(result.IsError != true, "List failed.");
        return result.StructuredContent!.Value.GetProperty("items").EnumerateArray()
            .Select(e => e.GetProperty("identity").GetProperty("instanceId").GetGuid()).ToArray();
    }

    private static ValueTask<CallToolResult> CallAsync(McpClient client, string tool, Dictionary<string, object?>? args, CancellationToken token)
        => client.CallToolAsync(tool, args, cancellationToken: token);

    private static async Task RelayRejectedAsync(string descriptor, CancellationToken token, string? diagnosis = null)
    {
        await using var failed = StartRelay(descriptor);
        var output = failed.Process.StandardOutput.ReadToEndAsync(token);
        await failed.ExpectExitAsync(1, token);
        Check(await output == "", "Rejected relay wrote to protocol stdout.");
        if (diagnosis is not null)
            Check((await failed.Diagnostics).Contains(diagnosis, StringComparison.Ordinal), "Rejection lacked the expected diagnosis.");
    }

    private static Child StartHost(string root)
    {
        var args = new List<string>();
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            args.Add(typeof(BridgeTests).Assembly.Location);
        args.AddRange(["--fixture-host", root]);
        return new(Environment.ProcessPath!, [.. args]);
    }

    private static Child StartRelay(string descriptor)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent!.Name;
        var platform = output.Parent.Parent!.Name;
        var repo = output;
        while (!File.Exists(Path.Combine(repo.FullName, "Rug.slnx")))
            repo = repo.Parent ?? throw new DirectoryNotFoundException("Repository not found.");
        return new("dotnet", Path.Combine(repo.FullName, "Rug.Mcp.Relay", "bin", platform, configuration, "net10.0", "Rug.Mcp.Relay.dll"), descriptor);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Child : IAsyncDisposable
    {
        internal Process Process { get; }
        private readonly Task<string> _stderr;
        internal Task<string> Diagnostics => _stderr;

        internal Child(string executable, params string[] args)
        {
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            Process = Process.Start(info)!;
            _stderr = Process.StandardError.ReadToEndAsync();
        }

        internal async Task<string> ReadAsync(CancellationToken token) =>
            await Process.StandardOutput.ReadLineAsync(token) ?? throw new InvalidOperationException("Host disconnected: " + await _stderr);

        internal async Task<string> CommandAsync(string command, CancellationToken token)
        {
            await Process.StandardInput.WriteLineAsync(command.AsMemory(), token);
            return await ReadAsync(token);
        }

        internal void EndInput() => Process.StandardInput.Close();

        internal async Task ExpectExitAsync(int expected, CancellationToken token)
        {
            await Process.WaitForExitAsync(token);
            Check(Process.ExitCode == expected, $"Exit expected {expected}, observed {Process.ExitCode}: {await _stderr}");
        }

        public async ValueTask DisposeAsync()
        {
            if (!Process.HasExited)
            {
                Process.Kill();
                await Process.WaitForExitAsync();
            }
            Process.Dispose();
        }
    }
}
