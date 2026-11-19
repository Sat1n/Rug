using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Rug.Mcp;

public static class InspectionStdio
{
    public const string ProtocolVersion = "2025-11-25";

    /// <summary>Runs one explicitly supplied host scope on owned stdio streams.</summary>
    public static async Task RunAsync(InspectionSession session, Stream stdin, Stream stdout, CancellationToken stopping = default)
    {
        using var cancellation = stopping.Register(() => { _ = session.CloseAsync(); });
        var transport = new BoundedStdio(stdin, stdout, session);
        await using var server = McpServer.Create(transport, new()
        {
            ServerInfo = new() { Name = "Rug read-only inspection", Version = "1.0.0" },
            ProtocolVersion = ProtocolVersion,
            ToolCollection = [.. InspectionTools.Create(session)],
            Filters = new() { Message = new() { IncomingFilters = [transport.TrackCompletion] } }
        });
        try
        {
            await server.RunAsync(stopping).ConfigureAwait(false);
            if (transport.ReadFailure is { } error) throw error;
        }
        finally { await session.CloseAsync().ConfigureAwait(false); }
    }
}

/// <summary>NDJSON byte framing only. The SDK owns JSON-RPC types, dispatch and MCP negotiation.</summary>
internal sealed class BoundedStdio : ITransport
{
    private const int MaxPending = 32;
    private static readonly JsonSerializerOptions WireJson = new(McpJsonUtilities.DefaultOptions)
    { AllowDuplicateProperties = false };
    private readonly Stream _input, _output;
    private readonly InspectionSession _session;
    private readonly Channel<JsonRpcMessage> _incoming = Channel.CreateBounded<JsonRpcMessage>(new BoundedChannelOptions(MaxPending)
    { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _write = new(1);
    private readonly Dictionary<RequestId, string> _pending = [];
    private readonly Task _reading;
    private int _disposed;
    private int _otherMessages;
    public Exception? ReadFailure { get; private set; }
    public string? SessionId => null;
    public ChannelReader<JsonRpcMessage> MessageReader => _incoming.Reader;

    internal BoundedStdio(Stream input, Stream output, InspectionSession session)
    {
        _input = input; _output = output; _session = session;
        _reading = Task.Run(ReadAsync);
    }

    private async Task ReadAsync()
    {
        var chunk = new byte[4096];
        var line = new byte[InspectionSession.MaximumMessage];
        int used = 0;
        try
        {
            int count;
            while ((count = await _input.ReadAsync(chunk, _stop.Token).ConfigureAwait(false)) != 0)
            {
                for (int i = 0; i < count; i++)
                {
                    byte b = chunk[i];
                    if (b == (byte)'\n')
                    {
                        if (used > 0) Accept(line.AsSpan(0, used));
                        used = 0;
                    }
                    else
                    {
                        if (used == line.Length) throw new InvalidDataException("MCP message exceeds 64 KiB.");
                        line[used++] = b;
                    }
                }
            }
            if (used != 0) throw new InvalidDataException("Incomplete MCP message at EOF.");
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
        catch (JsonException) { ReadFailure = new InvalidDataException("Invalid MCP JSON message."); }
        catch (Exception error) { ReadFailure = error; }
        finally
        {
            _ = _session.CloseAsync(); // Stop admits before exposing EOF or disconnect to the SDK.
            _incoming.Writer.TryComplete(ReadFailure);
        }
    }

    private void Accept(ReadOnlySpan<byte> utf8)
    {
        var message = JsonSerializer.Deserialize<JsonRpcMessage>(utf8, WireJson) ??
            throw new InvalidDataException("Invalid MCP message.");
        lock (_pending)
        {
            if (_pending.Count + _otherMessages == MaxPending) throw new InvalidDataException("MCP outstanding message limit.");
            if (message is JsonRpcRequest request)
            {
                if (!_pending.TryAdd(request.Id, request.Method)) throw new InvalidDataException("MCP request ID collision.");
            }
            else _otherMessages++;
        }
        if (!_incoming.Writer.TryWrite(message)) throw new InvalidDataException("MCP ingress capacity exceeded.");
    }

    internal McpMessageHandler TrackCompletion(McpMessageHandler next)
        => async (context, token) =>
        {
            try { await next(context, token).ConfigureAwait(false); }
            finally
            {
                lock (_pending)
                {
                    // The SDK intentionally sends no reply for a cancelled request.
                    if (context.JsonRpcMessage is not JsonRpcRequest request) _otherMessages--;
                    else if (token.IsCancellationRequested) _pending.Remove(request.Id);
                }
            }
        };

    public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _write.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (message is JsonRpcResponse response && _session.IsClosed && IsToolResponse(response.Id))
                response.Result = JsonSerializer.SerializeToNode(InspectionTools.Failure("ScopeClosed"), WireJson);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, WireJson);
            await _output.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
            await _output.WriteAsync("\n"u8.ToArray(), linked.Token).ConfigureAwait(false);
            await _output.FlushAsync(linked.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            _ = _session.CloseAsync();
            _stop.Cancel();
            _input.Dispose();
            throw;
        }
        finally
        {
            if (message is JsonRpcMessageWithId response && message is JsonRpcResponse or JsonRpcError)
                lock (_pending) _pending.Remove(response.Id);
            _write.Release();
        }
    }

    private bool IsToolResponse(RequestId id)
    { lock (_pending) return _pending.GetValueOrDefault(id) == "tools/call"; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var closing = _session.CloseAsync();
        await _stop.CancelAsync().ConfigureAwait(false);
        _input.Dispose();
        _output.Dispose();
        await _reading.ConfigureAwait(false);
        await closing.ConfigureAwait(false);
    }
}
