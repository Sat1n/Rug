if (args.FirstOrDefault() == "--mcp-stdio-fixture")
    return await McpInspectionTests.RunChildAsync(args);
if (args.SequenceEqual(new[] { "--test" }))
{
    await McpInspectionTests.RunAsync();
    return 0;
}
Console.WriteLine("Use --test for offline acceptance or --mcp-stdio-fixture to start the fixed-data stdio fixture.");
return args.Length == 0 || args.SequenceEqual(new[] { "--help" }) ? 0 : 2;
