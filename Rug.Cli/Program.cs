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

return await CliApp.RunAsync(args, Console.Out, ConsoleErrorForwarder.Instance).ConfigureAwait(false);

/// <summary>Forwards writes to the current Console.Error so NativeStderrScope restoration stays seamless.</summary>
internal sealed class ConsoleErrorForwarder : TextWriter
{
    public static ConsoleErrorForwarder Instance { get; } = new();
    public override Encoding Encoding => Console.Error.Encoding;
    public override void Write(char value) => Console.Error.Write(value);
    public override void Write(string? value) => Console.Error.Write(value);
    public override void WriteLine(string? value) => Console.Error.WriteLine(value);
    public override void Flush() => Console.Error.Flush();
}
