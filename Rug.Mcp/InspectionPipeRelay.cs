using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Rug.Mcp;

public sealed class InspectionPipeCapacityException() : IOException("Host active connection capacity reached.");

/// <summary>One-shot stdio process transport. This type creates no MCP session or query source.</summary>
[SupportedOSPlatform("windows")]
public static class InspectionPipeRelay
{
    public static async Task RunAsync(string descriptorPath, Stream stdin, Stream stdout, CancellationToken stopping = default)
    {
        PipeConnectionDescriptor descriptor;
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            setup.CancelAfter(PipeConnectionDescriptor.HandshakeTimeout);
            descriptor = await PipeConnectionDescriptor.ReadFileAsync(descriptorPath, setup.Token).ConfigureAwait(false);
        }
        using var pipe = new NamedPipeClientStream(".", descriptor.PipeName, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            handshake.CancelAfter(PipeConnectionDescriptor.HandshakeTimeout);
            await pipe.ConnectAsync(handshake.Token).ConfigureAwait(false);
            await pipe.WriteAsync(descriptor.Handshake(), handshake.Token).ConfigureAwait(false);
            var reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, handshake.Token).ConfigureAwait(false);
            stopping.ThrowIfCancellationRequested();
            handshake.Token.ThrowIfCancellationRequested();
            if (reply[0] == 2) throw new InspectionPipeCapacityException();
            if (reply[0] != 1) throw new InvalidDataException("Connection rejected.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var up = ForwardAsync(stdin, pipe, toPipe: true, stop.Token);
        var down = ForwardAsync(pipe, stdout, toPipe: false, stop.Token);
        try
        {
            var completed = await Task.WhenAny(up, down).ConfigureAwait(false);
            if (up.IsFaulted) await up.ConfigureAwait(false);
            if (down.IsFaulted) await down.ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await DrainAsync(up, down, pipe, stop.Token).ConfigureAwait(false);
        }
    }

    private static async Task DrainAsync(Task up, Task down, NamedPipeClientStream pipe, CancellationToken token)
    {
        // Closing the owned pipe interrupts pending OS transport calls. Await both directions.
        pipe.Dispose();
        try { await Task.WhenAll(up, down).ConfigureAwait(false); }
        catch when (new[] { up, down }.All(t => !t.IsFaulted || t.Exception!.InnerExceptions.All(
            e => e is IOException or ObjectDisposedException)) && token.IsCancellationRequested) { }
    }

    private static async Task ForwardAsync(Stream input, Stream output, bool toPipe, CancellationToken token)
    {
        var buffer = new byte[PipeConnectionDescriptor.BufferSize];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = toPipe
                ? await WaitForStandardHandleAsync(input.ReadAsync(buffer, token).AsTask(), token).ConfigureAwait(false)
                : await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return;
            token.ThrowIfCancellationRequested();
            var write = output.WriteAsync(buffer.AsMemory(0, count), token);
            if (toPipe) await write.ConfigureAwait(false);
            else
            {
                await WaitForStandardHandleAsync(write.AsTask(), token).ConfigureAwait(false);
                await WaitForStandardHandleAsync(output.FlushAsync(token), token).ConfigureAwait(false);
            }
        }
    }

    // Windows inherited standard handles can be synchronous. On shutdown their sole pending
    // operation owns only its buffer, never the named pipe. The one-shot process reclaims the handle.
    private static async Task<T> WaitForStandardHandleAsync<T>(Task<T> task, CancellationToken token)
    {
        await WaitForStandardHandleAsync((Task)task, token).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    private static async Task WaitForStandardHandleAsync(Task task, CancellationToken token)
    {
        try { await task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}
