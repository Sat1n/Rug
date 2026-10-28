#nullable enable
using Rug.UI.Core.Models;
namespace Rug.UI.Core.Abstractions;

/// <summary>Receives only detached data. No scheduler, Lua, window or Native input services.</summary>
public interface IVlmProvider
{
    string Id { get; }
    IReadOnlyList<VlmModel> Models { get; }
    Task<VlmProviderResult> CompleteAsync(VlmRequest request, CancellationToken cancellationToken);
}
public interface IVlmRequestService : IAsyncDisposable
{
    Task<VlmResult> ExecuteAsync(VlmSubmission submission, CancellationToken cancellationToken = default);
    VlmServiceHealth Health { get; }
    IReadOnlyList<VlmCallRecord> GetCalls();
    Task<VlmServiceHealth> CloseAsync();
    Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
/// <summary>Optional bounded, asynchronous best-effort consumer. Never receives prompt/image/credentials.</summary>
public interface IVlmDiagnostics { void Record(VlmCallRecord record); }
