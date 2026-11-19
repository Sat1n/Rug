using Rug.Mcp;

if (args.Length == 0 || args is ["--help"])
{
    Console.Error.WriteLine("Usage: Rug.Mcp.Relay <host-connection-descriptor.json>");
    return 0;
}
if (args.Length != 1 || !OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("A Windows host connection descriptor is required.");
    return 2;
}
try
{
    await InspectionPipeRelay.RunAsync(args[0], Console.OpenStandardInput(), Console.OpenStandardOutput());
    return 0;
}
catch (InspectionPipeCapacityException)
{
    Console.Error.WriteLine("Rug MCP host active connection capacity reached.");
    return 1;
}
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException
    or ArgumentException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("Rug MCP relay could not connect or transport the session.");
    return 1;
}
