using System.Text;
using Rug.UI.Core.Models;

namespace Rug.Agent;

/// <summary>One host fixture, one ID, one wire call, <=2min. This is NOT a Verified capability.</summary>
internal sealed class VlmProbePermit
{
    private readonly VlmSubmission _fixture;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _expires;
    private Guid _boundId;
    private int _used;
    internal VlmProbePermit(VlmSubmission fixture, VlmLimits limits, TimeProvider? clock = null)
    {
        if (fixture.Source is not null || Encoding.UTF8.GetByteCount(fixture.Text) > 8192 ||
            fixture.Image is { } image && (image.ByteCount > 1024 * 1024 || image.Width > 1024 || image.Height > 1024) ||
            limits.MaxOutputTokens is < 1 or > 256 || limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Probe must be a bounded detached test fixture.");
        _fixture = fixture; _clock = clock ?? TimeProvider.System; _expires = _clock.GetUtcNow() + limits.Timeout;
    }
    internal bool TryBind(VlmSubmission fixture, Guid id)
    {
        lock (this)
        {
            if (_boundId != Guid.Empty || fixture != _fixture || _clock.GetUtcNow() >= _expires) return false;
            _boundId = id; return true;
        }
    }
    internal bool TryUse(VlmRequest request)
    {
        lock (this)
            return request.RequestId == _boundId && _boundId != Guid.Empty && request.ProviderId == _fixture.ProviderId &&
                request.ModelId == _fixture.ModelId && request.Text == _fixture.Text && request.Image == _fixture.Image &&
                request.Source is null && request.Format == _fixture.Format && request.MaxOutputTokens <= 256 &&
                _clock.GetUtcNow() < _expires && Interlocked.Exchange(ref _used, 1) == 0;
    }
}
