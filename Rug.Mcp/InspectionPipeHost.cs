using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Rug.UI.Core.Models;

namespace Rug.Mcp;

public enum InspectionConnectionState { Creating, Waiting, Connected, Revoking, Expired, Ended, Failed }
public enum InspectionConnectionIssue { None, ActiveCapacity, Transport, Setup }
public sealed record InspectionConnectionSnapshot(Guid Id, InspectionConnectionState State, InspectionConnectionIssue Issue);

/// <summary>Owns one local endpoint per grant and shares only the host's inspection source.</summary>
[SupportedOSPlatform("windows")]
public sealed class InspectionPipeHost(IRugInspectionSource source, TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private const int MaxPending = 8, MaxActive = 4;
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<Guid, Grant> _grants = [];
    private readonly Queue<InspectionConnectionSnapshot> _ended = [];
    private Task? _close;

    public Guid HostInstanceId { get; } = Guid.NewGuid();

    private sealed class Grant
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<Guid> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Work = Task.CompletedTask;
        public Task Cancellation = Task.CompletedTask;
        public bool Revoked;
        public InspectionSession? Session;
        public InspectionConnectionState State;
        public InspectionConnectionIssue Issue;
    }

    /// <summary>Creates a protected, delete-on-close descriptor at a new file in a host-selected directory.</summary>
    public Task<Guid> AuthorizeAsync(InspectionAccess access, string descriptorPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        lock (_gate)
        {
            if (_close is not null) throw new InvalidOperationException("HostClosed");
            cancellationToken.ThrowIfCancellationRequested();
            if (_grants.Values.Count(g => g.Session is null) >= MaxPending)
                throw new InvalidOperationException("PendingCapacity");
            var id = Guid.NewGuid();
            var grant = new Grant();
            _grants.Add(id, grant);
            grant.Work = Task.Run(() => RunGrantAsync(id, grant, access, descriptorPath));
            // Observe isolated transport failures even when grant cleanup preceded host shutdown.
            _ = grant.Work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return AwaitReadyAsync(id, grant, cancellationToken);
        }
    }

    private async Task<Guid> AwaitReadyAsync(Guid id, Grant grant, CancellationToken token)
    {
        try
        {
            await grant.Ready.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return id;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await RevokeAsync(id).ConfigureAwait(false);
            throw;
        }
    }

    public IReadOnlyList<InspectionConnectionSnapshot> Snapshot()
    {
        lock (_gate) return Array.AsReadOnly(_grants.Select(p => new InspectionConnectionSnapshot(
            p.Key, p.Value.State, p.Value.Issue)).Concat(_ended).ToArray());
    }

    public Task RevokeAsync(Guid connectionId)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(connectionId, out var grant)) return Task.CompletedTask;
            Stop(grant);
            return grant.Work;
        }
    }

    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_close is not null) return _close;
            foreach (var grant in _grants.Values) Stop(grant);
            return _close = Task.WhenAll(_grants.Values.Select(g => g.Work));
        }
    }

    // Called under the host gate. Scope admission closes synchronously. Callbacks run asynchronously.
    private static void Stop(Grant grant)
    {
        if (grant.Revoked) return;
        grant.Revoked = true;
        grant.State = InspectionConnectionState.Revoking;
        if (grant.Session is { } session) _ = session.CloseAsync();
        grant.Cancellation = grant.Stop.CancelAsync();
    }

    private async Task RunGrantAsync(Guid id, Grant grant, InspectionAccess access, string path)
    {
        var token = grant.Stop.Token;
        long? issuedAt = null;
        bool failed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var descriptor = new PipeConnectionDescriptor(PipeConnectionDescriptor.CurrentVersion, HostInstanceId,
                Guid.NewGuid(), id, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            await using var pipe = PipeConnectionDescriptor.CreatePipe(descriptor.PipeName);
            var file = PipeConnectionDescriptor.CreateProtectedFile(path);
            try
            {
                // Begin credential lifetime as soon as the descriptor can become readable.
                var issued = _clock.GetTimestamp();
                issuedAt = issued;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(descriptor, PipeConnectionDescriptor.Json);
                await file.WriteAsync(bytes, token).ConfigureAwait(false);
                await file.FlushAsync(token).ConfigureAwait(false);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    grant.State = InspectionConnectionState.Waiting;
                    grant.Ready.TrySetResult(id);
                }

                using var expiry = new CancellationTokenSource(GrantLifetime, _clock);
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(expiry.Token, token);
                byte[] expected = descriptor.Handshake(), received = new byte[expected.Length];
                while (_clock.GetElapsedTime(issued) < GrantLifetime)
                {
                    await pipe.WaitForConnectionAsync(pending.Token).ConfigureAwait(false);
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(pending.Token);
                    var started = _clock.GetTimestamp();
                    handshake.CancelAfter(PipeConnectionDescriptor.HandshakeTimeout);
                    bool valid;
                    try
                    {
                        await pipe.ReadExactlyAsync(received, handshake.Token).ConfigureAwait(false);
                        valid = CryptographicOperations.FixedTimeEquals(expected, received) &&
                            PipeConnectionDescriptor.IsSameUserAndOwner(pipe);
                    }
                    catch (IOException) { valid = false; }
                    catch (UnauthorizedAccessException) { valid = false; }
                    catch (OperationCanceledException) when (!pending.IsCancellationRequested) { valid = false; }

                    bool activeCapacity = false;
                    lock (_gate)
                    {
                        if (valid && !grant.Revoked && _close is null && !handshake.IsCancellationRequested &&
                            _clock.GetElapsedTime(started) < PipeConnectionDescriptor.HandshakeTimeout &&
                            _clock.GetElapsedTime(issued) < GrantLifetime)
                        {
                            activeCapacity = _grants.Values.Count(g => g.Session is not null) >= MaxActive;
                            if (activeCapacity) grant.Issue = InspectionConnectionIssue.ActiveCapacity;
                            else
                            {
                                grant.Session = new InspectionSession(source, access);
                                grant.State = InspectionConnectionState.Connected;
                                grant.Issue = InspectionConnectionIssue.None;
                            }
                        }
                    }
                    if (grant.Session is not null)
                    {
                        // The successful decision consumed the grant. This pipe will never be re-armed.
                        await pipe.WriteAsync(new byte[] { 1 }, handshake.Token).ConfigureAwait(false);
                        break;
                    }
                    if (activeCapacity)
                    {
                        try
                        {
                            await pipe.WriteAsync(new byte[] { 2 }, handshake.Token).ConfigureAwait(false);
                            // Disconnect would discard unread bytes. Let the rejected peer close first.
                            await pipe.ReadAsync(received.AsMemory(0, 1), handshake.Token).ConfigureAwait(false);
                        }
                        catch (IOException) { }
                        catch (OperationCanceledException) when (!pending.IsCancellationRequested) { }
                    }
                    pipe.Disconnect();
                }
            }
            finally { await file.DisposeAsync().ConfigureAwait(false); }

            if (grant.Session is { } session)
                await InspectionStdio.RunAsync(session, pipe, pipe, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            grant.Ready.TrySetCanceled(token);
        }
        catch (Exception e)
        {
            failed = true;
            // A rejected connection or bad framing should only end its own session.
            if (!grant.Ready.TrySetException(e) && e is not (IOException or InvalidDataException)) throw;
        }
        finally
        {
            try { if (grant.Session is { } session) await session.CloseAsync().ConfigureAwait(false); }
            finally
            {
                Task cancellation;
                InspectionConnectionSnapshot end;
                lock (_gate)
                {
                    var expired = !grant.Revoked && grant.Session is null && issuedAt is { } time &&
                        _clock.GetElapsedTime(time) >= GrantLifetime;
                    end = new(id, failed ? InspectionConnectionState.Failed :
                        expired ? InspectionConnectionState.Expired : InspectionConnectionState.Ended,
                        failed ? grant.Ready.Task.IsCompletedSuccessfully ? InspectionConnectionIssue.Transport :
                        InspectionConnectionIssue.Setup : grant.Issue);
                    Stop(grant);
                    cancellation = grant.Cancellation;
                }
                try { await cancellation.ConfigureAwait(false); }
                finally
                {
                    grant.Stop.Dispose();
                    lock (_gate)
                    {
                        _grants.Remove(id);
                        if (_ended.Count == 16) _ended.Dequeue();
                        _ended.Enqueue(end);
                    }
                }
            }
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}
