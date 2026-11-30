#nullable enable
using System.Text;
using Rug.Cli;

try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (IOException)
{
    // Ignore when no console handle is attached.
}

return await CliApp.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
