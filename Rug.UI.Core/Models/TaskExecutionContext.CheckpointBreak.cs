#nullable enable
using System.Diagnostics;

namespace Rug.UI.Core.Models;

public sealed partial class TaskExecutionContext
{
    private CheckpointBreakSnapshot? _checkpointBreak;
    private long _breakAfterSequence;
    private TaskCompletionSource _breakWaitEnded = Completed();
    private long _breakStarted;
    private TimeSpan? _breakTimeout;
    private TimeSpan? _requestedStepTimeout;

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
            if (_checkpointBreak is { Stage: CheckpointBreakStage.WaitingCheckpoint, IsStep: false } waiting)
                return new(CheckpointBreakRequestStatus.AlreadyWaiting, waiting, "Already waiting for next verified checkpoint.");
            if (_checkpointBreak is { } pausing)
                return new(CheckpointBreakRequestStatus.Busy, pausing, "Pause at checkpoint is already active.");
            if (_status != AutomationTaskStatus.Running || _pauseRequested)
                return new(CheckpointBreakRequestStatus.InvalidState, Reason: "Instance must be Running before arming checkpoint pause.");

            (created, ended) = StartCheckpointWaitLocked(timeout, isStep: false);
            _revision++;
        }
        if (timeout is { } waitTimeout) StartBreakTimeoutMonitor(created.BreakId, waitTimeout, ended);
        Notify();
        return new(CheckpointBreakRequestStatus.Accepted, created);
    }

    private (CheckpointBreakSnapshot Break, TaskCompletionSource Ended) StartCheckpointWaitLocked(TimeSpan? timeout, bool isStep)
    {
        _breakStarted = Stopwatch.GetTimestamp();
        _breakTimeout = timeout;
        _breakAfterSequence = _checkpointSequence;
        _breakWaitEnded = Signal();
        _checkpointBreak = new(Guid.NewGuid(), CheckpointBreakStage.WaitingCheckpoint,
            DeadlineUtc: timeout is { } duration ? DateTimeOffset.UtcNow + duration : null, IsStep: isStep);
        return (_checkpointBreak, _breakWaitEnded);
    }

    private bool BreakExpiredLocked() =>
        _breakTimeout is { } timeout && Stopwatch.GetElapsedTime(_breakStarted) >= timeout;

    internal bool CancelCheckpointBreak(RunIdentity identity, Guid? breakId = null)
    {
        bool changed = false;
        lock (_gate)
        {
            if (Identity != identity) return false;
            if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint, IsStep: false } active) return false;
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
            if (BreakExpiredLocked())
            {
                ExpireCheckpointWaitLocked(active);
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
                RequestPauseLocked();
                hit = true;
            }
        }
        if (hit || expired) Notify();
        return hit;
    }

    private Guid? ActiveCheckpointBreakIdLocked()
    {
        if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint } active) return null;
        if (BreakExpiredLocked()) return null;
        return active.BreakId;
    }

    private void InterruptStepLocked(CheckpointBreakSnapshot step, CheckpointStepInterruption reason)
    {
        _checkpointBreak = step with
        {
            Stage = CheckpointBreakStage.StepInterrupted, DeadlineUtc = null, Interruption = reason
        };
        _breakWaitEnded.TrySetResult();
    }

    private void ExpireCheckpointWaitLocked(CheckpointBreakSnapshot active)
    {
        if (active.IsStep)
        {
            InterruptStepLocked(active, CheckpointStepInterruption.TimedOut);
            RequestPauseLocked();
        }
        else
        {
            ClearCheckpointBreakLocked();
            _revision++;
        }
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
        _ = MonitorAsync();
        async Task MonitorAsync()
        {
            using var delayCts = new CancellationTokenSource();
            Task delay = Task.Delay(timeout, delayCts.Token);
            Task winner = await Task.WhenAny(delay, ended.Task, StopSignal).ConfigureAwait(false);
            if (winner != delay)
            {
                delayCts.Cancel();
                return;
            }
            lock (_gate)
            {
                if (_checkpointBreak is not { Stage: CheckpointBreakStage.WaitingCheckpoint } active ||
                    active.BreakId != breakId || _pauseRequested ||
                    HostAdmission?.IsClosed == true || IsTerminalLocked() || LifetimeToken.IsCancellationRequested ||
                    AuthorizationLease?.IsRevoked == true || LastError is not null ||
                    _status != AutomationTaskStatus.Running) return;
                ExpireCheckpointWaitLocked(active);
            }
            Notify();
        }
    }
}
