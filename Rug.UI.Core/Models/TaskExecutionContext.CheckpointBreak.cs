#nullable enable
namespace Rug.UI.Core.Models;

public sealed partial class TaskExecutionContext
{
    private CheckpointBreakSnapshot? _checkpointBreak;
    private long _breakAfterSequence;
    private TaskCompletionSource _breakWaitEnded = Completed();

    internal CheckpointBreakOutcome ArmCheckpointBreak(RunIdentity identity, TimeSpan? timeout = null)
    {
        if (timeout is { } span && (span <= TimeSpan.Zero || span > TimeSpan.FromMinutes(10)))
            throw new ArgumentOutOfRangeException(nameof(timeout), "Checkpoint break timeout must be within (0, 10m].");
        CheckpointBreakSnapshot created;
        TaskCompletionSource ended;
        lock (_gate)
        {
            if (Identity != identity)
                return new(CheckpointBreakRequestStatus.NotFound, Reason: "Run identity mismatch.");
            if (HostAdmission?.IsClosed == true || IsTerminalLocked() || Cancellation.IsCancellationRequested ||
                AuthorizationLease?.IsRevoked == true || LastError is not null)
                return new(CheckpointBreakRequestStatus.InvalidState, Reason: "Instance is closing, revoked, or faulted.");
            if (_updateId is not null || _updateFrozen)
                return new(CheckpointBreakRequestStatus.Busy, Reason: "Runtime update is active for this instance.");
            if (_checkpointBreak is { Stage: CheckpointBreakStage.WaitingCheckpoint } waiting)
                return new(CheckpointBreakRequestStatus.AlreadyWaiting, waiting, "Already waiting for next verified checkpoint.");
            if (_checkpointBreak is { Stage: CheckpointBreakStage.Pausing or CheckpointBreakStage.PausedAtNode } pausing)
                return new(CheckpointBreakRequestStatus.Busy, pausing, "Pause at checkpoint is already active.");
            if (_status != AutomationTaskStatus.Running || _pauseRequested)
                return new(CheckpointBreakRequestStatus.InvalidState, Reason: "Instance must be Running before arming checkpoint pause.");

            Guid breakId = Guid.NewGuid();
            DateTimeOffset? deadline = timeout is { } t ? DateTimeOffset.UtcNow + t : null;
            _breakAfterSequence = _checkpointSequence;
            ended = _breakWaitEnded = Signal();
            created = _checkpointBreak = new(breakId, CheckpointBreakStage.WaitingCheckpoint, DeadlineUtc: deadline);
            _revision++;
        }
        if (timeout is { } waitTimeout) StartBreakTimeoutMonitor(created.BreakId, waitTimeout, ended);
        Notify();
        return new(CheckpointBreakRequestStatus.Accepted, created);
    }

    internal bool CancelCheckpointBreak(RunIdentity identity, Guid? breakId = null)
    {
        bool changed = false;
        lock (_gate)
        {
            if (Identity != identity) return false;
            if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint } active) return false;
            if (breakId is { } expected && active.BreakId != expected) return false;
            _checkpointBreak = null;
            _breakWaitEnded.TrySetResult();
            _revision++;
            changed = true;
        }
        if (changed) Notify();
        return changed;
    }

    internal bool TryPauseAtCommittedCheckpoint(CheckpointUpdateAttempt attempt, CheckpointRecord record)
    {
        bool hit = false;
        bool expired = false;
        lock (_gate)
        {
            if (IsTerminalLocked() || Cancellation.IsCancellationRequested ||
                AuthorizationLease?.IsRevoked == true || LastError is not null)
                return false;
            if (_status != AutomationTaskStatus.Running || _pauseRequested || _updateFrozen || _updateId is not null)
                return false;
            if (!_checkpointPending) return false;
            if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint } active) return false;
            if (attempt.BreakId != active.BreakId || attempt.Source != Identity) return false;
            if (record.SubmissionSequence <= _breakAfterSequence) return false;
            if (record.SourceInstanceId != InstanceId || record.SourceRunGeneration != RunGeneration) return false;
            if (active.DeadlineUtc is { } deadline && DateTimeOffset.UtcNow >= deadline)
            {
                _checkpointBreak = null;
                _breakWaitEnded.TrySetResult();
                _revision++;
                expired = true;
            }
            else
            {
                _checkpointBreak = active with
                {
                    Stage = CheckpointBreakStage.Pausing,
                    NodeId = record.NodeId,
                    SubmissionSequence = record.SubmissionSequence,
                    CheckpointId = record.CheckpointId,
                    DeadlineUtc = null
                };
                _breakWaitEnded.TrySetResult();
                _beforePause = _status;
                _pauseRequested = true;
                _resume = Signal();
                _pauseSignal.TrySetResult();
                _revision++;
                hit = true;
            }
        }
        if (hit || expired) Notify();
        return hit;
    }

    private Guid? ActiveCheckpointBreakIdLocked()
    {
        if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint } active) return null;
        if (active.DeadlineUtc is { } deadline && DateTimeOffset.UtcNow >= deadline) return null;
        return active.BreakId;
    }

    private bool ClearCheckpointBreakLocked(bool onlyWaiting = false)
    {
        if (_checkpointBreak is null) return false;
        if (onlyWaiting && _checkpointBreak.Stage != CheckpointBreakStage.WaitingCheckpoint) return false;
        _checkpointBreak = null;
        _breakWaitEnded.TrySetResult();
        return true;
    }

    private void StartBreakTimeoutMonitor(Guid breakId, TimeSpan timeout, TaskCompletionSource ended)
    {
        _ = Task.Run(async () =>
        {
            using var delayCts = new CancellationTokenSource();
            Task delay = Task.Delay(timeout, delayCts.Token);
            Task winner = await Task.WhenAny(delay, ended.Task, StopSignal).ConfigureAwait(false);
            if (winner == delay)
                CancelCheckpointBreak(Identity, breakId);
            else
                delayCts.Cancel();
        });
    }
}
