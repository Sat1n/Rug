#nullable enable
using Rug.UI.Core.Models;
namespace Rug.UI.Core.Abstractions;

public interface IVlmModelDiscovery : IAsyncDisposable
{
    Task<VlmDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default, DateTimeOffset? deadline = null);
    Task<VlmRuntimeResult> ReadRuntimeAsync(string modelId, CancellationToken cancellationToken = default, DateTimeOffset? deadline = null);
    VlmServiceHealth Health { get; }
    Task<VlmServiceHealth> CloseAsync();
    Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
