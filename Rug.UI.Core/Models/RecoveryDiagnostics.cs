#nullable enable
namespace Rug.UI.Core.Models;

/// <summary>Private diagnostic capture, never a public action reference.</summary>
public sealed record RecoveryDiagnosticEvidence(VlmImage Image, ObservationEnvelope Observation, VlmImagePolicy? ImagePolicy = null);

/// <summary>One monotonic budget shared by capture, encoding and model admission.
/// @shape Remaining: bounded duration; UTC is translated only for outbound service admission.
/// @source owner: Services/RecoveryCoordinator.cs#class:RecoveryCoordinator</summary>
public sealed class RecoveryAttemptBudget
{
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly TimeSpan _limit;
    public RecoveryAttemptBudget(TimeSpan limit, TimeProvider? clock = null)
    {
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(limit));
        _clock = clock ?? TimeProvider.System;
        if (_clock.TimestampFrequency <= 0) throw new ArgumentException("Monotonic clock required.");
        _started = _clock.GetTimestamp(); _limit = limit;
    }
    public TimeSpan Remaining
    {
        get
        {
            var elapsed = _clock.GetElapsedTime(_started);
            return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed >= _limit ? TimeSpan.Zero : _limit - elapsed;
        }
    }
    public void Check(CancellationToken token)
    { token.ThrowIfCancellationRequested(); if (Remaining <= TimeSpan.Zero) throw new OperationCanceledException("Diagnostic deadline exceeded."); }
    public DateTimeOffset ServiceDeadline => DateTimeOffset.UtcNow + Remaining;
}
