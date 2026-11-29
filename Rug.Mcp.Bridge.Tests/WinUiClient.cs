using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Rug.Mcp;

internal static partial class BridgeTests
{
    internal static async Task<int> PrintDescriptorIdentityAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var descriptor = await PipeConnectionDescriptor.ReadFileAsync(path, deadline.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { hostInstanceId = descriptor.HostInstanceId, connectionId = descriptor.ConnectionId }));
        return 0;
    }

    internal static async Task<int> RunWinUiClientAsync(string executable, string descriptor)
    {
        await using var relay = new Child(executable, descriptor);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        await using var client = await ConnectAsync(relay, token);
        var tools = await client.ListToolsAsync(cancellationToken: token);
        Console.WriteLine(JsonSerializer.Serialize(tools.Select(tool => tool.Name).Order().ToArray()));
        var relayExit = relay.Process.WaitForExitAsync(token);
        while (true)
        {
            var input = Task.Run(Console.ReadLine, token);
            if (await Task.WhenAny(input, relayExit) == relayExit)
            {
                await relayExit;
                Console.WriteLine($"relay-exit:{relay.Process.ExitCode}");
                return relay.Process.ExitCode;
            }
            if (await input is not { } command)
            {
                relay.EndInput();
                await relayExit;
                return relay.Process.ExitCode;
            }
            var fields = command.Split(' ');
            CallToolResult? result;
            switch (fields)
            {
                case ["instances"]: result = await CallAsync(client, "rug_list_instances", null, token); break;
                case ["plugins"]: result = await CallAsync(client, "rug_list_plugins", null, token); break;
                case ["get", var id, var generation]:
                    result = await CallAsync(client, "rug_get_instance", new()
                    {
                        ["pluginId"] = "mcp_ui_probe", ["instanceId"] = Guid.Parse(id), ["runGeneration"] = long.Parse(generation),
                        ["targetBindingId"] = null
                    }, token);
                    break;
                case ["deny", var tool]:
                    try
                    {
                        result = await CallAsync(client, tool, null, token);
                        Console.WriteLine(result.IsError == true ? "rejected" : "unexpected");
                    }
                    catch (McpProtocolException) { Console.WriteLine("rejected"); }
                    continue;
                default: return 2;
            }
            Console.WriteLine(result.IsError == true ? JsonSerializer.Serialize(new
            {
                error = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text
            }) : result.StructuredContent!.Value.GetRawText());
        }
    }

    internal static async Task<int> RunWinUiExpiryAsync(string executable, string original, string copy)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var file = await CopyDescriptorAsync(original, copy, token);
        Console.WriteLine("copied");
        if (await Task.Run(Console.ReadLine, token).WaitAsync(token) != "late") return 2;
        await using var relay = new Child(executable, copy);
        var output = relay.Process.StandardOutput.ReadToEndAsync(token);
        await relay.ExpectExitAsync(1, token);
        Check(await output == "", "Expired descriptor emitted MCP data.");
        Console.WriteLine("relay-exit:1");
        return 0;
    }
}
