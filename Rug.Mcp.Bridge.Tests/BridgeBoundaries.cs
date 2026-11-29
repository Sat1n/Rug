using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Rug.Mcp;
using Rug.UI.Core.Models;

internal static partial class BridgeTests
{
    private sealed class Source : IRugInspectionSource
    {
        internal Func<CancellationToken, Task>? Before;
        internal int Calls;
        public async ValueTask<InspectionSnapshot> CaptureAsync(InspectionAccess access, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Before is { } before) await before(cancellationToken);
            return new([], []);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref Now, duration.Ticks);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task AuthorizationBoundariesAsync(string root)
    {
        using var limit = new CancellationTokenSource(Limit);
        var token = limit.Token;
        var source = new Source();
        var clock = new Clock();
        await using var host = new InspectionPipeHost(source, clock);
        string path = Path.Combine(root, "grant.json");
        var id = await host.AuthorizeAsync(new(), path);
        var descriptor = await PipeConnectionDescriptor.ReadFileAsync(path, token);
        using var user = WindowsIdentity.GetCurrent();
        var security = new FileInfo(path).GetAccessControl();
        Check(security.AreAccessRulesProtected && security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().All(rule => rule.IdentityReference.Equals(user.User)), "Descriptor ACL exceeded the owner.");
        Check(descriptor.HostInstanceId == host.HostInstanceId && descriptor.ConnectionId == id, "Published descriptor identity differs.");
        try
        {
            await host.AuthorizeAsync(new(), path);
            throw new InvalidOperationException("An existing descriptor was replaced.");
        }
        catch (IOException) { }
        Check(await PipeConnectionDescriptor.ReadFileAsync(path, token) == descriptor, "Existing descriptor changed.");
        try { usingOccupied(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        void usingOccupied()
        {
            using var occupied = PipeConnectionDescriptor.CreatePipe(descriptor.PipeName);
            throw new InvalidOperationException("Occupied pipe was replaced.");
        }

        string altered = Path.Combine(root, "altered.json");
        foreach (var wrong in new[] { descriptor with { Credential = new('0', 64) },
            descriptor with { HostInstanceId = Guid.NewGuid() }, descriptor with { ConnectionId = Guid.NewGuid() } })
        {
            await File.WriteAllBytesAsync(altered, JsonSerializer.SerializeToUtf8Bytes(wrong, PipeConnectionDescriptor.Json), token);
            await RelayRejectedAsync(altered, token);
        }
        await File.WriteAllTextAsync(altered, new string('x', 16385), token);
        await RelayRejectedAsync(altered, token);

        using (var raw = OpenRaw(descriptor))
        {
            await raw.ConnectAsync(token);
            await raw.WriteAsync(descriptor.Handshake().AsMemory(0, 1), token);
            Check(await raw.ReadAsync(new byte[1], token) == 0, "An incomplete handshake survived its five-second deadline.");
        }
        using (var raw = OpenRaw(descriptor))
        {
            await raw.ConnectAsync(token);
            clock.Advance(TimeSpan.FromSeconds(60));
            await raw.WriteAsync(descriptor.Handshake(), token);
            Check(await raw.ReadAsync(new byte[1], token) == 0, "Expired grant was accepted.");
        }
        await host.RevokeAsync(id).WaitAsync(token);
        Check(!File.Exists(path), "Expired descriptor remained.");

        for (int i = 0; i < 8; i++) await host.AuthorizeAsync(new(), Path.Combine(root, $"pending-{i}.json"));
        try
        {
            await host.AuthorizeAsync(new(), Path.Combine(root, "overflow.json"));
            throw new InvalidOperationException("Pending authorization capacity was exceeded.");
        }
        catch (InvalidOperationException e) when (e.Message == "PendingCapacity") { }
        var pending = await PipeConnectionDescriptor.ReadFileAsync(Path.Combine(root, "pending-0.json"), token);
        using (var blocked = OpenRaw(pending))
        {
            await blocked.ConnectAsync(token);
            await blocked.WriteAsync(pending.Handshake().AsMemory(0, 1), token);
            var revoke = host.RevokeAsync(pending.ConnectionId);
            await revoke.WaitAsync(token);
            Check(await blocked.ReadAsync(new byte[1], token) == 0, "Revoked handshake survived.");
        }
        var closing = host.CloseAsync();
        Check(ReferenceEquals(closing, host.CloseAsync()), "Host close did not share the result.");
        await closing.WaitAsync(token);
        Check(source.Calls == 0 && !Directory.EnumerateFiles(root, "pending-*.json").Any(), "Pending grants left work or descriptors.");
        Console.WriteLine("4B-02A real pipe: protected file, first-instance collision, wrong credential/identity, expiry, pending capacity and handshake revocation PASS");
    }

    private static async Task<FileStream> CopyDescriptorAsync(string source, string destination, CancellationToken token)
    {
        var descriptor = await PipeConnectionDescriptor.ReadFileAsync(source, token);
        var file = PipeConnectionDescriptor.CreateProtectedFile(destination);
        try
        {
            await file.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(descriptor, PipeConnectionDescriptor.Json), token);
            await file.FlushAsync(token);
            return file;
        }
        catch { await file.DisposeAsync(); throw; }
    }

    private static NamedPipeClientStream OpenRaw(PipeConnectionDescriptor descriptor) =>
        new(".", descriptor.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

    private static async Task DrainBoundariesAsync(string root)
    {
        using var limit = new CancellationTokenSource(Limit);
        await DrainQueryAsync(root, revoke: true, limit.Token);
        await DrainQueryAsync(root, revoke: false, limit.Token);
        await OutputBoundaryAsync(closeTransport: false, limit.Token);
        await OutputBoundaryAsync(closeTransport: true, limit.Token);
        Console.WriteLine("4B-02A real pipe with controlled source: protocol cancellation, revoke, host close and actual-query drain PASS");
        Console.WriteLine("4B-02A controlled output stream: completed output retained, queued response discarded and in-flight write drained PASS");
    }

    private static async Task DrainQueryAsync(string root, bool revoke, CancellationToken token)
    {
        var entered = Signal();
        var cancelled = Signal();
        var release = Signal();
        var source = new Source();
        source.Before = async ct =>
        {
            if (Volatile.Read(ref source.Calls) != 1) return;
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };
        await using var host = new InspectionPipeHost(source);
        string path = Path.Combine(root, revoke ? "drain-revoke.json" : "drain-close.json");
        var grant = await host.AuthorizeAsync(new(), path);
        await using var relay = StartRelay(path);
        await using var client = await ConnectAsync(relay, token);
        try
        {
            using var caller = new CancellationTokenSource();
            var pending = CallAsync(client, "rug_list_instances", null, caller.Token).AsTask();
            await entered.Task.WaitAsync(token);
            if (revoke)
            {
                caller.Cancel();
                try { await pending.WaitAsync(token); throw new InvalidOperationException("Request cancellation returned data."); }
                catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
                Check((await ListAsync(client, token)).Length == 0 && source.Calls == 2, "Cancel closed the shared connection.");
            }
            Task Close() => revoke ? host.RevokeAsync(grant) : host.CloseAsync();
            var closing = Close();
            await cancelled.Task.WaitAsync(token);
            Check(ReferenceEquals(closing, Close()) && !closing.IsCompleted, "Closure forgot actual query.");
            release.TrySetResult();
            await closing.WaitAsync(token);
            try
            {
                var result = await pending.WaitAsync(token);
                Check(result.IsError == true && result.StructuredContent is null, "Late result was disclosed.");
            }
            catch (Exception e) when (e is IOException or ModelContextProtocol.McpException or OperationCanceledException)
            { token.ThrowIfCancellationRequested(); }
            await relay.ExpectExitAsync(0, token);
        }
        finally { release.TrySetResult(); }
    }

    private sealed class IdleInput : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class HeldOutput : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = Signal(), Release = Signal();
        internal int Calls;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Calls) == 3)
            {
                Entered.TrySetResult();
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static async Task OutputBoundaryAsync(bool closeTransport, CancellationToken token)
    {
        await using var scope = new InspectionSession(new Source(), new());
        using var stop = new CancellationTokenSource();
        var output = new HeldOutput();
        await using var transport = new BoundedStdio(new IdleInput(), output, scope, stop.Token);
        JsonRpcResponse Reply(int id) => new() { Id = new RequestId(id), Result = new JsonObject { ["item"] = id } };
        await transport.SendMessageAsync(Reply(1), token);
        var writing = transport.SendMessageAsync(Reply(2), token);
        try
        {
            await output.Entered.Task.WaitAsync(token);
            var queued = transport.SendMessageAsync(Reply(3), token);
            await scope.CloseAsync();
            // A closed scope alone is checked at send admission even before cancellation propagates.
            if (closeTransport) stop.Cancel();
            Check(!writing.IsCompleted, "Cancellation ended an actual blocked write prematurely.");
            output.Release.TrySetResult();
            if (closeTransport)
            {
                try { await writing.WaitAsync(token); throw new InvalidOperationException("Blocked output survived transport cancellation."); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            else await writing.WaitAsync(token);
            try { await queued.WaitAsync(token); throw new InvalidOperationException("Queued output survived revocation."); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            Check(output.Calls == (closeTransport ? 3 : 4) &&
                System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n').Length == (closeTransport ? 2 : 3),
                "Output closure confused an admitted in-flight write with a queued result.");
        }
        finally { output.Release.TrySetResult(); }
    }
}
