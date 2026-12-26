using System.Collections.Concurrent;
using System.Text.Json;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class CheckpointTests
{
    private const string BreakLoopScript = """
        function on_init()
          local init = (rug.get_state('init_count') or 0) + 1
          rug.set_state('init_count', init)
          rug.set_state('before_count', 0)
          rug.set_state('after_count', 0)
          rug.set_state('commit_deliveries', 0)
        end
        function on_tick()
          local target = rug.get_state('target_cycle') or 0
          local done = rug.get_state('before_count') or 0
          if done >= target then
            rug.sleep(5)
            return
          end
          local seq = done + 1
          local local_token = 'tok-' .. seq
          local cfg_before = rug.get_config('speed')
          rug.set_state('before_count', seq)
          local saved = rug.checkpoint.commit('ready', '{"step":' .. seq .. '}', '["panel-ready"]')
          rug.set_state('commit_deliveries', (rug.get_state('commit_deliveries') or 0) + 1)
          rug.set_state('last_status', saved.status)
          rug.set_state('last_error', saved.error)
          rug.set_state('last_local_token', local_token)
          rug.set_state('last_local_seq', seq)
          rug.set_state('last_cfg_match', cfg_before == rug.get_config('speed') and cfg_before == 2)
          rug.set_state('after_count', (rug.get_state('after_count') or 0) + 1)
        end
        function on_stop() rug.set_state('stopped_hook', 1) end
        """;

    private sealed class SequenceValidator : ICheckpointValidator
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _entered = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _release = new();
        private readonly HashSet<int> _holdSteps = [];
        private readonly HashSet<int> _rejectSteps = [];
        private int _calls;

        public void HoldStep(int step) => _holdSteps.Add(step);
        public void RejectStep(int step) => _rejectSteps.Add(step);
        public Task EnteredStep(int step) => _entered.GetOrAdd(step, _ => Signal()).Task;
        public void ReleaseStep(int step) => _release.GetOrAdd(step, _ => Signal()).TrySetResult();
        public int Calls => Volatile.Read(ref _calls);

        public async Task<bool> ValidateAsync(CheckpointObservation observation, CheckpointSubmission submission, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            int step = submission.State.GetProperty("step").GetInt32();
            _entered.GetOrAdd(step, _ => Signal()).TrySetResult();
            if (_holdSteps.Contains(step))
                await _release.GetOrAdd(step, _ => Signal()).Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var frame = await observation.CaptureFreshAsync().ConfigureAwait(false);
            return !_rejectSteps.Contains(step) && frame.Pixels[1] == 200;
        }
    }

    public static async Task RunCheckpointBreakAsync()
    {
        await BreakHappyPathAndLocalPreservationAsync();
        await BreakIgnoresHistoricalAndInFlightAsync();
        await BreakIgnoresValidationFailureAsync();
        await BreakCancelBeforeAndAfterHitAsync();
        await BreakTimeoutBeforeAndAfterHitAsync();
        await BreakDualInstanceIsolationAsync();
        await BreakStopAndRevocationPriorityAsync();
        await BreakRepeatedResumeIdempotentAsync();
        await BreakOrdinaryPauseContentionAsync();
        await BreakRuntimeUpdateContentionAsync();
        await BreakMultiInstanceUpdateRollbackAndLockOrderAsync();
        await BreakUnsupportedInstanceRejectedAsync();
        await RunCheckpointStepAsync();
        Console.WriteLine("Checkpoint break PASS: one-shot host arm, pause-before-Lua-return, locals/config/on_init preserved, history/in-flight/reject/cancel/timeout/dual-instance/stop/revoke/resume/pause/update/rollback races");
    }

    public static async Task RunCheckpointStepAsync()
    {
        await StepRejectsRuntimeUpdateAsync();
        var validator = new SequenceValidator();
        validator.RejectStep(2);
        await using (var fixture = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            fixture.Register = false;
            fixture.OnReady = run => fixture.NodeRegistration = fixture.Registry.Register(
                new(run.CheckpointMetadata!.Installation, run.CheckpointMetadata.PluginVersion,
                    run.CheckpointMetadata.Code.ContentHash, "ready", 1, Array.AsReadOnly(new[] { "panel-ready" })), validator);
            var run = await fixture.StartAsync();
            var first = await PauseForStepAsync(fixture, run);
            fixture.Bus.SetState(run.InstanceScope, "target_cycle", 4);
            var entered = Signal();
            var release = Signal();
            var validate = run.ValidateResume!;
            int calls = 0;
            run.ValidateResume = () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                }
                validate();
            };
            var delayedResume = Task.Run(() => fixture.Scheduler.ResumeCheckpoint(run.Identity, first.BreakId));
            try
            {
                await Bound(entered.Task);
                Check(fixture.Scheduler.StepToNextCheckpoint(run.Identity, first.BreakId, TimeSpan.FromSeconds(5)), "step #1 rejected");
                await Until(() => run.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.PausedAtNode, IsStep: true });
                var second = run.Snapshot.CheckpointBreak!;
                Check(second is { NodeId: "ready", SubmissionSequence: 3 } && second.BreakId != first.BreakId &&
                    validator.Calls == 3 && fixture.StoreState.GetState(run.InstanceScope, "after_count", 0) == 2,
                    "failed validation hit the step, or the same-node commit was skipped");
                release.TrySetResult();
                Check(!await delayedResume.WaitAsync(TimeSpan.FromSeconds(3)), "late Resume released the newer pause");
                Check(!fixture.Scheduler.StepToNextCheckpoint(run.Identity, first.BreakId, TimeSpan.FromSeconds(5)),
                    "old BreakId started another step");
                var choices = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                    fixture.Scheduler.StepToNextCheckpoint(run.Identity, second.BreakId, TimeSpan.FromSeconds(5)))));
                Check(choices.Count(accepted => accepted) == 1, "double step did not accept exactly one choice");
                Check(!fixture.Scheduler.ResumeCheckpoint(run.Identity, second.BreakId), "duplicate Resume won an accepted step");
                await Until(() => run.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.PausedAtNode, SubmissionSequence: 4 });
                Check(fixture.StoreState.GetState(run.InstanceScope, "after_count", 0) == 3 &&
                    fixture.StoreState.GetState(run.InstanceScope, "init_count", 0) == 1 &&
                    fixture.StoreState.GetState(run.InstanceScope, "last_cfg_match", false), "step lost Lua state or ran beyond #3");
                Check(fixture.Scheduler.ResumeCheckpoint(run.Identity, run.Snapshot.CheckpointBreak!.BreakId), "explicit Resume failed");
                await Until(() => fixture.StoreState.GetState(run.InstanceScope, "after_count", 0) == 4);
            }
            finally { release.TrySetResult(); }
        }

        foreach (string interruption in new[] { "timeout", "pause", "stop", "revoke" })
        {
            await using var fixture = await Fixture.CreateAsync(script: BreakLoopScript);
            var run = await fixture.StartAsync();
            var peer = await fixture.StartAsync();
            var first = await PauseForStepAsync(fixture, run);
            var peerBreak = await PauseForStepAsync(fixture, peer);
            Check(!fixture.Scheduler.StepToNextCheckpoint(peer.Identity, first.BreakId, TimeSpan.FromSeconds(2)),
                "step crossed instance boundary");
            var period = TimeSpan.FromMilliseconds(interruption == "timeout" ? 150 : 3000);
            Check(fixture.Scheduler.StepToNextCheckpoint(run.Identity, first.BreakId, period), "interrupted step was not accepted");
            await Until(() => run.Snapshot is { Status: AutomationTaskStatus.Running, CheckpointBreak: { Stage: CheckpointBreakStage.WaitingCheckpoint, IsStep: true } });
            if (interruption == "pause") Check(fixture.Scheduler.PauseTask(run.InstanceId), "manual Pause failed");
            if (interruption == "stop") await Bound(fixture.Scheduler.StopTaskAsync(run.InstanceId));
            if (interruption == "revoke") fixture.Authorization.Revoke(run.CheckpointMetadata!.Installation, [Permission.Checkpoint]);
            if (interruption is "stop" or "revoke")
            {
                await Bound(run.Completion);
                Check(run.Snapshot.CheckpointBreak is null && run.TaskStatus == AutomationTaskStatus.Stopped,
                    "stop or revocation left a pending step");
            }
            else
            {
                var expected = interruption == "timeout" ? CheckpointStepInterruption.TimedOut : CheckpointStepInterruption.Paused;
                await Until(() => run.Snapshot is { Status: AutomationTaskStatus.Paused,
                    CheckpointBreak: { Stage: CheckpointBreakStage.StepInterrupted } missed } && missed.Interruption == expected);
                Check(!fixture.Scheduler.ResumeCheckpoint(run.Identity, first.BreakId), "old pause survived a missed step");
            }
            if (interruption != "revoke")
                Check(peer.Snapshot.CheckpointBreak == peerBreak, "step changed the peer pause");
        }
        Console.WriteLine("Checkpoint step PASS: same node #1 → #3 → #4 (#2 rejected), stale/duplicate decisions, timeout, Pause, Stop, revoke and isolation");
    }

    private static async Task StepRejectsRuntimeUpdateAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        await f.Scheduler.GetPluginSnapshotsAsync();
        var run = await f.StartAsync();
        var first = await PauseForStepAsync(f, run);
        await PendingBreakCandidateAsync(f, "--candidate-during-step");
        Check(f.Scheduler.StepToNextCheckpoint(run.Identity, first.BreakId, TimeSpan.FromSeconds(15)), "step before update rejected");
        await Until(() => run.Snapshot is
            { Status: AutomationTaskStatus.Running, CheckpointBreak: { Stage: CheckpointBreakStage.WaitingCheckpoint, IsStep: true } } &&
            f.StoreState.GetState(run.InstanceScope, "after_count", 0) == 1);
        var step = run.Snapshot.CheckpointBreak!;
        Check(step.DeadlineUtc is not null, "step had no deadline");

        var prepare = await UpdateControlAsync(f, AutomationOperation.PrepareRuntimeUpdate);
        Check(prepare is { Status: OperationStatus.Rejected, Error: OperationError.UpdateUnavailable },
            $"prepare during step returned {prepare.Status}/{prepare.Error}");
        Check(f.Scheduler.RuntimeUpdates.ActivePlanCount == 0 && run.Snapshot.CheckpointBreak == step,
            "rejected prepare opened a plan or changed the step identity/deadline");

        f.Bus.SetState(run.InstanceScope, "target_cycle", 2);
        await Until(() => run.Snapshot is
            { Status: AutomationTaskStatus.Paused, CheckpointBreak: { Stage: CheckpointBreakStage.PausedAtNode, SubmissionSequence: 2 } });
        Check(run.Snapshot.CheckpointBreak!.BreakId == step.BreakId &&
            f.StoreState.GetState(run.InstanceScope, "after_count", 0) == 1 &&
            f.StoreState.GetState(run.InstanceScope, "commit_deliveries", 0) == 1,
            "checkpoint #2 did not stop the original step before returning to Lua");
        Check(f.Scheduler.ResumeCheckpoint(run.Identity, step.BreakId), "resume after step #2 rejected");
        await Until(() => f.StoreState.GetState(run.InstanceScope, "after_count", 0) == 2);
        Console.WriteLine("Step/update contention PASS: Rejected/UpdateUnavailable, no active plan, same BreakId and deadline, #2 paused before Lua result");
    }

    private static async Task<CheckpointBreakSnapshot> PauseForStepAsync(Fixture fixture, TaskExecutionContext run)
    {
        await Until(() => run.TaskStatus == AutomationTaskStatus.Running);
        Check(fixture.Scheduler.ArmPauseAtNextCheckpoint(run.Identity).Status == CheckpointBreakRequestStatus.Accepted, "initial arm failed");
        fixture.Bus.SetState(run.InstanceScope, "target_cycle", 1);
        await Until(() => run.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.PausedAtNode, SubmissionSequence: 1 });
        return run.Snapshot.CheckpointBreak!;
    }

    private static async Task BreakHappyPathAndLocalPreservationAsync()
    {
        var stages = new ConcurrentQueue<CheckpointBreakStage>();
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var c = await f.StartAsync();
        c.LifecycleChanged += (_, args) =>
        {
            if (args.Snapshot.CheckpointBreak is { } b) stages.Enqueue(b.Stage);
        };
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
        Check(f.Scheduler.SupportsCheckpointPause(c.Identity), "running checkpoint instance not marked supported");

        var armed = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15));
        Check(armed.Status == CheckpointBreakRequestStatus.Accepted && armed.Break?.Stage == CheckpointBreakStage.WaitingCheckpoint,
            "arm failed: " + armed.Status);
        var duplicate = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15));
        Check(duplicate.Status == CheckpointBreakRequestStatus.AlreadyWaiting && duplicate.Break?.BreakId == armed.Break!.BreakId,
            "duplicate arm did not return AlreadyWaiting");

        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        var paused = c.Snapshot;
        Check(paused.CheckpointBreak!.NodeId == "ready" && paused.CheckpointBreak.SubmissionSequence == 1,
            "paused node/sequence mismatch: " + paused.CheckpointBreak);
        Check(f.StoreState.GetState(c.InstanceScope, "before_count", 0) == 1 &&
              f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 0 &&
              f.StoreState.GetState(c.InstanceScope, "commit_deliveries", 0) == 0,
            "Lua advanced past checkpoint while paused");
        await Task.Delay(120);
        Check(f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 0 &&
              c.Snapshot.CheckpointBreak?.Stage == CheckpointBreakStage.PausedAtNode,
            "paused coroutine resumed prematurely");
        Check(stages.Contains(CheckpointBreakStage.WaitingCheckpoint) &&
              stages.Contains(CheckpointBreakStage.Pausing) &&
              stages.Contains(CheckpointBreakStage.PausedAtNode),
            "missing WaitingCheckpoint -> Pausing -> PausedAtNode lifecycle transitions");

        Check(f.Scheduler.ResumeTask(c.InstanceId), "existing ResumeTask failed from PausedAtNode");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running && c.Snapshot.CheckpointBreak is null);
        Check(f.StoreState.GetState(c.InstanceScope, "init_count", 0) == 1, "on_init ran more than once");
        Check(f.StoreState.GetState(c.InstanceScope, "commit_deliveries", 0) == 1, "checkpoint result delivered more than once");
        Check(f.StoreState.GetState<string>(c.InstanceScope, "last_status", "") == "committed", "Lua did not receive committed result");
        Check(f.StoreState.GetState<string>(c.InstanceScope, "last_local_token", "") == "tok-1" &&
              f.StoreState.GetState(c.InstanceScope, "last_local_seq", 0) == 1,
            "Lua local variables were not preserved across checkpoint pause/resume");
        Check(f.StoreState.GetState(c.InstanceScope, "last_cfg_match", false), "config snapshot changed across pause/resume");
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break happy path PASS: Waiting->Pausing->PausedAtNode(ready#1)->Resume, locals/config/on_init=1/delivery=1");
    }

    private static async Task BreakIgnoresHistoricalAndInFlightAsync()
    {
        var validator = new SequenceValidator();
        validator.HoldStep(2);
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        f.Register = false;
        f.OnReady = c => f.NodeRegistration = f.Registry.Register(
            new(c.CheckpointMetadata!.Installation, c.CheckpointMetadata.PluginVersion, c.CheckpointMetadata.Code.ContentHash,
                "ready", 1, Array.AsReadOnly(new[] { "panel-ready" })), validator);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);

        // Historical record #1 committed before arming.
        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);

        // In-flight submission #2 started before arming and held in validator.
        f.Bus.SetState(c.InstanceScope, "target_cycle", 2);
        await Bound(validator.EnteredStep(2));

        // Arm while #2 is in-flight; neither #1 (history) nor #2 (in-flight) may trigger pause.
        var armed = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15));
        Check(armed.Status == CheckpointBreakRequestStatus.Accepted, "arm while in-flight rejected: " + armed.Status);

        validator.ReleaseStep(2);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2);
        Check(c.TaskStatus == AutomationTaskStatus.Running &&
              c.Snapshot.CheckpointBreak?.Stage == CheckpointBreakStage.WaitingCheckpoint,
            "historical or pre-arm in-flight checkpoint triggered pause");

        // Submission #3 starts strictly after arming and must hit pause.
        f.Bus.SetState(c.InstanceScope, "target_cycle", 3);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        Check(c.Snapshot.CheckpointBreak!.SubmissionSequence == 3 &&
              f.StoreState.GetState(c.InstanceScope, "before_count", 0) == 3 &&
              f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2,
            "post-arm checkpoint #3 did not pause at exact boundary");

        Check(f.Scheduler.ResumeTask(c.InstanceId), "resume failed after #3");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 3);
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break attribution PASS: history #1 and in-flight #2 ignored; post-arm #3 paused");
    }

    private static async Task BreakIgnoresValidationFailureAsync()
    {
        var validator = new SequenceValidator();
        validator.RejectStep(1);
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        f.Register = false;
        f.OnReady = c => f.NodeRegistration = f.Registry.Register(
            new(c.CheckpointMetadata!.Installation, c.CheckpointMetadata.PluginVersion, c.CheckpointMetadata.Code.ContentHash,
                "ready", 1, Array.AsReadOnly(new[] { "panel-ready" })), validator);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);

        Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15)).Status == CheckpointBreakRequestStatus.Accepted, "arm failed");
        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        Check(f.StoreState.GetState<string>(c.InstanceScope, "last_status", "") == "rejected" &&
              c.TaskStatus == AutomationTaskStatus.Running &&
              c.Snapshot.CheckpointBreak?.Stage == CheckpointBreakStage.WaitingCheckpoint,
            "validation failure triggered pause or cleared wait");

        f.Bus.SetState(c.InstanceScope, "target_cycle", 2);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        Check(c.Snapshot.CheckpointBreak!.SubmissionSequence == 2 &&
              f.StoreState.GetState(c.InstanceScope, "before_count", 0) == 2 &&
              f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1,
            "subsequent valid checkpoint #2 did not pause");
        Check(f.Scheduler.ResumeTask(c.InstanceId), "resume failed");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2);
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break validation-failure PASS: rejected #1 kept waiting; valid #2 paused");
    }

    private static async Task BreakCancelBeforeAndAfterHitAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);

        var armed1 = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15));
        Check(armed1.Status == CheckpointBreakRequestStatus.Accepted, "arm1 failed");
        Check(f.Scheduler.CancelPauseAtNextCheckpoint(c.Identity, armed1.Break!.BreakId), "cancel while waiting failed");
        Check(c.Snapshot.CheckpointBreak is null && c.TaskStatus == AutomationTaskStatus.Running, "cancel did not clear waiting state");

        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        Check(c.TaskStatus == AutomationTaskStatus.Running, "cancelled wait still paused run");

        var armed2 = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromSeconds(15));
        Check(armed2.Status == CheckpointBreakRequestStatus.Accepted, "arm2 failed");
        f.Bus.SetState(c.InstanceScope, "target_cycle", 2);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });

        Check(!f.Scheduler.CancelPauseAtNextCheckpoint(c.Identity, armed2.Break!.BreakId),
            "cancel succeeded after pause was already confirmed");
        await Task.Delay(100);
        Check(c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode } &&
              f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1,
            "cancel released confirmed pause without explicit Resume");
        Check(f.Scheduler.ResumeTask(c.InstanceId), "explicit resume failed");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2);
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break cancel PASS: waiting cancel clears without pausing; confirmed pause still requires Resume");
    }

    private static async Task BreakTimeoutBeforeAndAfterHitAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);

        var armed1 = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromMilliseconds(120));
        Check(armed1.Status == CheckpointBreakRequestStatus.Accepted, "short timeout arm failed");
        await Until(() => c.Snapshot.CheckpointBreak is null);
        Check(c.TaskStatus == AutomationTaskStatus.Running, "timeout stopped or paused run");

        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        Check(c.TaskStatus == AutomationTaskStatus.Running, "timed-out wait still paused run");

        var armed2 = f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity, TimeSpan.FromMilliseconds(250));
        Check(armed2.Status == CheckpointBreakRequestStatus.Accepted, "arm2 failed");
        f.Bus.SetState(c.InstanceScope, "target_cycle", 2);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        await Task.Delay(350);
        Check(c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode } &&
              f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1,
            "wait timeout released an already-confirmed pause");
        Check(f.Scheduler.ResumeTask(c.InstanceId), "explicit resume failed");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2);
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break timeout PASS: unhit timeout clears wait; confirmed pause survives past deadline");
    }

    private static async Task BreakDualInstanceIsolationAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var a = await f.StartAsync();
        var b = await f.StartAsync();
        await Until(() => a.TaskStatus == AutomationTaskStatus.Running && b.TaskStatus == AutomationTaskStatus.Running);

        var wrongGen = new RunIdentity(a.PluginId, a.InstanceId, a.RunGeneration + 99, a.TargetBindingId, a.TargetHwnd);
        Check(!f.Scheduler.SupportsCheckpointPause(wrongGen) &&
              f.Scheduler.ArmPauseAtNextCheckpoint(wrongGen).Status == CheckpointBreakRequestStatus.NotFound,
            "wrong RunGeneration was accepted");

        Check(f.Scheduler.ArmPauseAtNextCheckpoint(a.Identity, TimeSpan.FromSeconds(15)).Status == CheckpointBreakRequestStatus.Accepted, "arm A failed");
        f.Bus.SetState(a.InstanceScope, "target_cycle", 1);
        f.Bus.SetState(b.InstanceScope, "target_cycle", 2);

        await Until(() => a.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        await Until(() => f.StoreState.GetState(b.InstanceScope, "after_count", 0) == 2);
        Check(b.TaskStatus == AutomationTaskStatus.Running && b.Snapshot.CheckpointBreak is null,
            "arming instance A affected instance B");
        Check(!f.Scheduler.CancelPauseAtNextCheckpoint(b.Identity), "cancel on B affected A");
        Check(f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 0, "instance A did not stay paused");

        Check(f.Scheduler.ResumeTask(a.InstanceId), "resume A failed");
        await Until(() => f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 1);
        await Bound(f.Scheduler.StopTaskAsync(a.InstanceId));
        await Bound(f.Scheduler.StopTaskAsync(b.InstanceId));
        Console.WriteLine("Checkpoint break dual-instance PASS: exact RunIdentity bound; A paused while B advanced freely");
    }

    private static async Task BreakStopAndRevocationPriorityAsync()
    {
        // Stop while waiting + Stop while PausedAtNode
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            var c1 = await f.StartAsync();
            await Until(() => c1.TaskStatus == AutomationTaskStatus.Running);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c1.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm c1 failed");
            await Bound(f.Scheduler.StopTaskAsync(c1.InstanceId));
            Check(c1.TaskStatus == AutomationTaskStatus.Stopped && c1.Snapshot.CheckpointBreak is null, "Stop did not clear waiting break");

            var c2 = await f.StartAsync();
            await Until(() => c2.TaskStatus == AutomationTaskStatus.Running);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c2.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm c2 failed");
            f.Bus.SetState(c2.InstanceScope, "target_cycle", 1);
            await Until(() => c2.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
            await Bound(f.Scheduler.StopTaskAsync(c2.InstanceId));
            Check(c2.TaskStatus == AutomationTaskStatus.Stopped && c2.Snapshot.CheckpointBreak is null &&
                  f.StoreState.GetState(c2.InstanceScope, "after_count", 0) == 0,
                "Stop from PausedAtNode leaked post-checkpoint execution");
        }

        // Revocation while waiting + Revocation while PausedAtNode + CloseHostAdmission
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm revoke-wait failed");
            f.Authorization.Revoke(c.CheckpointMetadata!.Installation, [Permission.Checkpoint]);
            await Bound(c.Completion);
            Check(c.TaskStatus == AutomationTaskStatus.Stopped && c.Snapshot.CheckpointBreak is null, "revocation while waiting failed");
        }
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm revoke-paused failed");
            f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
            await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
            f.Authorization.Revoke(c.CheckpointMetadata!.Installation, [Permission.Checkpoint]);
            await Bound(c.Completion);
            Check(c.TaskStatus == AutomationTaskStatus.Stopped && c.Snapshot.CheckpointBreak is null &&
                  f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 0 && !f.Scheduler.ResumeTask(c.InstanceId),
                "revocation while PausedAtNode failed");
        }
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            var c = await f.StartAsync();
            await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
            f.Scheduler.CloseHostAdmission();
            Check(!f.Scheduler.SupportsCheckpointPause(c.Identity) &&
                  f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Unavailable,
                "CloseHostAdmission did not close checkpoint-break admission");
        }
        Console.WriteLine("Checkpoint break priority PASS: Stop, permission revocation, and CloseHostAdmission always win");
    }

    private static async Task BreakRepeatedResumeIdempotentAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
        Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm failed");
        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });

        var calls = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => f.Scheduler.ResumeTask(c.InstanceId))));
        Check(calls.Any(x => x), "none of repeated resumes succeeded");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        await Task.Delay(80);
        Check(f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1 &&
              f.StoreState.GetState(c.InstanceScope, "commit_deliveries", 0) == 1 &&
              f.StoreState.GetState(c.InstanceScope, "init_count", 0) == 1,
            "repeated Resume delivered checkpoint result more than once");
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break repeated-resume PASS: idempotent Resume delivers checkpoint once");
    }

    private static async Task BreakOrdinaryPauseContentionAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);

        // Ordinary Pause while WaitingCheckpoint clears debug wait and pauses normally without PausedAtNode.
        Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm failed");
        Check(f.Scheduler.PauseTask(c.InstanceId), "ordinary pause failed");
        await Until(() => c.TaskStatus == AutomationTaskStatus.Paused);
        Check(c.Snapshot.CheckpointBreak is null, "ordinary pause fabricated or kept CheckpointBreak");
        Check(f.Scheduler.ResumeTask(c.InstanceId), "resume after ordinary pause failed");
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
        f.Bus.SetState(c.InstanceScope, "target_cycle", 1);
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 1);
        Check(c.TaskStatus == AutomationTaskStatus.Running, "cleared wait paused later checkpoint");

        // Duplicate ordinary Pause while already PausedAtNode preserves node/sequence metadata.
        Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm2 failed");
        f.Bus.SetState(c.InstanceScope, "target_cycle", 2);
        await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
        Check(f.Scheduler.PauseTask(c.InstanceId), "duplicate Pause while PausedAtNode returned false");
        Check(c.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.PausedAtNode, NodeId: "ready", SubmissionSequence: 2 },
            "duplicate ordinary Pause overwrote PausedAtNode metadata");
        Check(f.Scheduler.ResumeTask(c.InstanceId), "resume2 failed");
        await Until(() => f.StoreState.GetState(c.InstanceScope, "after_count", 0) == 2);
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break ordinary-pause contention PASS: Pause clears unhit wait; duplicate Pause preserves PausedAtNode");
    }

    private static async Task BreakRuntimeUpdateContentionAsync()
    {
        // A: Runtime update active -> ArmPauseAtNextCheckpoint returns Busy without affecting update freeze.
        await using (var f = await Fixture.CreateAsync(script: FreezeScript, input: true))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var c = await f.StartAsync();
            await Until(() => f.StoreState.GetState(c.InstanceScope, "history", false));
            await PendingFreezeAsync(f, "--candidate-a");
            var plan = await PrepareFreezeAsync(f);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Busy,
                "checkpoint break armed while runtime update was waiting");
            f.Bus.SetState(c.InstanceScope, "go", true);
            await Until(() => FreezeView(f, c).Stage == RuntimeUpdateStage.Frozen);
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Busy,
                "checkpoint break armed while runtime update was frozen");
            Check((await UpdateControlAsync(f, AutomationOperation.CancelRuntimeUpdate, plan.UpdateId)).Status == OperationStatus.Success, "cancel update failed");
            await Until(() => f.StoreState.GetState(c.InstanceScope, "after", 0) == 1);
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        }

        // B: WaitingCheckpoint -> PrepareRuntimeUpdate clears unhit debug wait and preserves runtime update freeze semantics.
        await using (var f = await Fixture.CreateAsync(script: FreezeScript, input: true))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var c = await f.StartAsync();
            await Until(() => f.StoreState.GetState(c.InstanceScope, "history", false));
            await PendingFreezeAsync(f, "--candidate-b");
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm before update failed");
            var plan = await PrepareFreezeAsync(f);
            Check(c.Snapshot.CheckpointBreak is null, "PrepareRuntimeUpdate did not clear unhit checkpoint wait");
            f.Bus.SetState(c.InstanceScope, "go", true);
            await Until(() => FreezeView(f, c).Stage == RuntimeUpdateStage.Frozen);
            Check(c.TaskStatus == AutomationTaskStatus.Running && c.Snapshot.CheckpointBreak is null,
                "runtime update freeze was confused with debug pause");
            Check((await UpdateControlAsync(f, AutomationOperation.CancelRuntimeUpdate, plan.UpdateId)).Status == OperationStatus.Success, "cancel update B failed");
            await Until(() => f.StoreState.GetState(c.InstanceScope, "after", 0) == 1);
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        }

        // C: PausedAtNode -> PrepareRuntimeUpdate cannot steal confirmed debug pause.
        await using (var f = await Fixture.CreateAsync(script: FreezeScript, input: true))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var c = await f.StartAsync();
            await Until(() => f.StoreState.GetState(c.InstanceScope, "history", false));
            await PendingFreezeAsync(f, "--candidate-c");
            Check(f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Accepted, "arm C failed");
            f.Bus.SetState(c.InstanceScope, "go", true);
            await Until(() => c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
            var updateResult = await UpdateControlAsync(f, AutomationOperation.PrepareRuntimeUpdate);
            Check(updateResult.Status != OperationStatus.Success, "PrepareRuntimeUpdate stole a PausedAtNode instance");
            Check(c.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode },
                "failed PrepareRuntimeUpdate disturbed confirmed PausedAtNode");
            Check(f.Scheduler.ResumeTask(c.InstanceId), "resume C failed");
            await Until(() => f.StoreState.GetState(c.InstanceScope, "after", 0) == 1);
            await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        }
        Console.WriteLine("Checkpoint break runtime-update contention PASS: update blocks break, update supersedes unhit wait, confirmed PausedAtNode preserved");
    }

    private static async Task PendingBreakCandidateAsync(Fixture f, string suffix)
    {
        string dir = Path.Combine(f.Root, "plugins", "probe");
        await File.WriteAllTextAsync(Path.Combine(dir, "main.lua"), BreakLoopScript + "\n" + suffix);
        var pipeline = new PluginUpdatePipeline();
        var candidate = await pipeline.ValidateAsync(await pipeline.PrepareAsync(dir, DateTime.UtcNow.Ticks));
        await using var lease = await f.Scheduler.AcquirePluginReloadAsync("probe");
        Check(await f.Scheduler.ClassifyPluginUpdateAsync(candidate) == PluginUpdateStatus.RuntimePending, "break runtime candidate not pending");
    }

    private static async Task BreakMultiInstanceUpdateRollbackAndLockOrderAsync()
    {
        // 1) Multi-instance update admission failure (B paused) must preserve A's WaitingCheckpoint and pause A at next valid commit with after_count=0.
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var a = await f.StartAsync();
            var b = await f.StartAsync();
            await Until(() => a.TaskStatus == AutomationTaskStatus.Running && b.TaskStatus == AutomationTaskStatus.Running);
            await PendingBreakCandidateAsync(f, "--multi-rollback");

            var armed = f.Scheduler.ArmPauseAtNextCheckpoint(a.Identity, TimeSpan.FromSeconds(15));
            Check(armed.Status == CheckpointBreakRequestStatus.Accepted && armed.Break is { Stage: CheckpointBreakStage.WaitingCheckpoint },
                "arm A failed");
            Guid breakIdA = armed.Break!.BreakId;

            Check(f.Scheduler.PauseTask(b.InstanceId), "pause B failed");
            await Until(() => b.TaskStatus == AutomationTaskStatus.Paused);

            int notificationsDuringRejectedPrepare = 0;
            void OnAChanged(object? sender, LifecycleChangedEventArgs args) => Interlocked.Increment(ref notificationsDuringRejectedPrepare);
            a.LifecycleChanged += OnAChanged;
            try
            {
                var prepareResult = await UpdateControlAsync(f, AutomationOperation.PrepareRuntimeUpdate);
                Check(prepareResult.Status == OperationStatus.Rejected && prepareResult.Error == OperationError.UpdateUnavailable,
                    "expected Rejected/UpdateUnavailable when peer B is paused, got " + prepareResult.Status + "/" + prepareResult.Error);
            }
            finally { a.LifecycleChanged -= OnAChanged; }

            Check(f.Scheduler.RuntimeUpdates.ActivePlanCount == 0, "failed prepare left active update plan");
            Check(Volatile.Read(ref notificationsDuringRejectedPrepare) == 0, "failed prepare fired spurious LifecycleChanged on A");
            Check(a.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.WaitingCheckpoint } kept && kept.BreakId == breakIdA,
                "failed multi-instance update prepare lost A's WaitingCheckpoint");

            // Release A's next valid checkpoint: A must still pause with after_count == 0.
            f.Bus.SetState(a.InstanceScope, "target_cycle", 1);
            await Until(() => a.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
            Check(a.Snapshot.CheckpointBreak is { NodeId: "ready", SubmissionSequence: 1 } &&
                  f.StoreState.GetState(a.InstanceScope, "before_count", 0) == 1 &&
                  f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 0,
                "A did not pause at next valid checkpoint with after_count=0 after failed update prepare");
            await Task.Delay(100);
            Check(f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 0, "A resumed prematurely");

            Check(f.Scheduler.ResumeTask(a.InstanceId), "resume A failed");
            await Until(() => f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 1);
            Check(f.StoreState.GetState(a.InstanceScope, "init_count", 0) == 1 &&
                  f.StoreState.GetState(a.InstanceScope, "commit_deliveries", 0) == 1,
                "A post-resume counts mismatched");
            await Bound(f.Scheduler.StopTaskAsync(a.InstanceId));
            await Bound(f.Scheduler.StopTaskAsync(b.InstanceId));
        }

        // 2) Successful multi-instance prepare clears A's waiting break ONLY after whole-plan admission and notifies OUTSIDE RuntimeUpdateCoordinator._gate.
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var a = await f.StartAsync();
            var b = await f.StartAsync();
            await Until(() => a.TaskStatus == AutomationTaskStatus.Running && b.TaskStatus == AutomationTaskStatus.Running);
            await PendingBreakCandidateAsync(f, "--multi-commit-lock");

            var armed = f.Scheduler.ArmPauseAtNextCheckpoint(a.Identity, TimeSpan.FromSeconds(15));
            Check(armed.Status == CheckpointBreakRequestStatus.Accepted, "arm A for lock test failed");

            var observerEntered = Signal();
            var releaseObserver = Signal();
            void BlockingObserver(object? sender, LifecycleChangedEventArgs args)
            {
                if (args.Snapshot.CheckpointBreak is null)
                {
                    observerEntered.TrySetResult();
                    releaseObserver.Task.GetAwaiter().GetResult();
                }
            }
            a.LifecycleChanged += BlockingObserver;
            try
            {
                var prepareTask = Task.Run(() => PrepareFreezeAsync(f));
                await Bound(observerEntered.Task);

                // If NotifyLifecycle had run under RuntimeUpdateCoordinator._gate or while holding the plugin reload lease,
                // querying coordinator state or acquiring the same plugin's startup/reload lease would deadlock until releaseObserver.
                int activePlans = await Task.Run(() => f.Scheduler.RuntimeUpdates.ActivePlanCount).WaitAsync(TimeSpan.FromSeconds(3));
                var view = await Task.Run(() => FreezeView(f, a)).WaitAsync(TimeSpan.FromSeconds(3));
                Check(activePlans == 1 && view.Stage == RuntimeUpdateStage.WaitingCheckpoint && view.Instances.Count == 2,
                    $"update plan not fully admitted outside coordinator lock: plans={activePlans}, stage={view.Stage}, count={view.Instances.Count}");
                await using (var peerLease = await f.Scheduler.AcquirePluginReloadAsync("probe").WaitAsync(TimeSpan.FromSeconds(3)))
                {
                    Check(!prepareTask.IsCompleted, "observer should still be held while same-plugin reload lease is acquired");
                }

                releaseObserver.TrySetResult();
                var plan = await prepareTask.WaitAsync(TimeSpan.FromSeconds(5));
                Check(a.Snapshot.CheckpointBreak is null && b.Snapshot.CheckpointBreak is null,
                    "committed multi-instance plan did not clear waiting checkpoint break");

                f.Bus.SetState(a.InstanceScope, "target_cycle", 1);
                f.Bus.SetState(b.InstanceScope, "target_cycle", 1);
                await Until(() => FreezeView(f, a).Stage == RuntimeUpdateStage.Frozen);
                Check((await UpdateControlAsync(f, AutomationOperation.CancelRuntimeUpdate, plan.UpdateId)).Status == OperationStatus.Success, "cancel lock-test plan failed");
                await Until(() => f.StoreState.GetState(a.InstanceScope, "after_count", 0) == 1 &&
                                  f.StoreState.GetState(b.InstanceScope, "after_count", 0) == 1);
            }
            finally
            {
                releaseObserver.TrySetResult();
                a.LifecycleChanged -= BlockingObserver;
            }
            await Bound(f.Scheduler.StopTaskAsync(a.InstanceId));
            await Bound(f.Scheduler.StopTaskAsync(b.InstanceId));
        }

        // 3) Early-end failure (source run stops after first ArmUpdate before peer finishes reservation) must publish Failed
        //    only AFTER releasing the per-plugin startup/reload lease, and must retain the surviving peer's WaitingCheckpoint.
        await using (var f = await Fixture.CreateAsync(script: BreakLoopScript))
        {
            await f.Scheduler.GetPluginSnapshotsAsync();
            var a = await f.StartAsync();
            var b = await f.StartAsync();
            await Until(() => a.TaskStatus == AutomationTaskStatus.Running && b.TaskStatus == AutomationTaskStatus.Running);
            await PendingBreakCandidateAsync(f, "--multi-early-end");

            var armedA = f.Scheduler.ArmPauseAtNextCheckpoint(a.Identity, TimeSpan.FromSeconds(15));
            var armedB = f.Scheduler.ArmPauseAtNextCheckpoint(b.Identity, TimeSpan.FromSeconds(15));
            Check(armedA.Status == CheckpointBreakRequestStatus.Accepted && armedB.Status == CheckpointBreakRequestStatus.Accepted,
                "arm A/B for early-end test failed");

            TaskExecutionContext? stoppedRun = null;
            var failedObserverEntered = Signal();
            var releaseFailedObserver = Signal();
            RuntimeUpdateSnapshot? observedFailure = null;
            void BlockingFailedObserver(object? sender, RuntimeUpdateChangedEventArgs args)
            {
                if (args.Snapshot.Stage == RuntimeUpdateStage.Failed && args.Snapshot.Error == OperationError.InvalidLifecycleState)
                {
                    observedFailure = args.Snapshot;
                    failedObserverEntered.TrySetResult();
                    releaseFailedObserver.Task.GetAwaiter().GetResult();
                }
            }

            f.Scheduler.RuntimeUpdates.Changed += BlockingFailedObserver;
            f.Scheduler.RuntimeUpdates.OnPrepareRunArmed = run =>
            {
                if (Interlocked.CompareExchange(ref stoppedRun, run, null) is null)
                    f.Scheduler.StopTaskAsync(run.InstanceId).GetAwaiter().GetResult();
            };
            try
            {
                var prepareTask = Task.Run(() => PrepareFreezeAsync(f));
                await Bound(failedObserverEntered.Task);

                Check(observedFailure is { Stage: RuntimeUpdateStage.Failed, Error: OperationError.InvalidLifecycleState },
                    "early-end observer did not receive Failed/InvalidLifecycleState");
                int activePlans = await Task.Run(() => f.Scheduler.RuntimeUpdates.ActivePlanCount).WaitAsync(TimeSpan.FromSeconds(3));
                Check(activePlans == 0, "early-end failure left active update plan: " + activePlans);
                await using (var peerLease = await f.Scheduler.AcquirePluginReloadAsync("probe").WaitAsync(TimeSpan.FromSeconds(3)))
                {
                    Check(!prepareTask.IsCompleted, "early-end failure observer should still be held while same-plugin reload lease is acquired");
                }

                releaseFailedObserver.TrySetResult();
                var prepared = await prepareTask.WaitAsync(TimeSpan.FromSeconds(5));
                Check(prepared is { Stage: RuntimeUpdateStage.Failed, Error: OperationError.InvalidLifecycleState },
                    "early-end prepare did not return Failed/InvalidLifecycleState: " + prepared.Stage + "/" + prepared.Error);

                var survivor = ReferenceEquals(stoppedRun, a) ? b : a;
                Guid expectedBreakId = ReferenceEquals(survivor, a) ? armedA.Break!.BreakId : armedB.Break!.BreakId;
                Check(stoppedRun!.TaskStatus == AutomationTaskStatus.Stopped, "stopped run did not reach Stopped");
                Check(survivor.Snapshot.CheckpointBreak is { Stage: CheckpointBreakStage.WaitingCheckpoint } kept && kept.BreakId == expectedBreakId,
                    "early-end update failure lost surviving peer's WaitingCheckpoint");

                f.Bus.SetState(survivor.InstanceScope, "target_cycle", 1);
                await Until(() => survivor.Snapshot is { Status: AutomationTaskStatus.Paused, CheckpointBreak.Stage: CheckpointBreakStage.PausedAtNode });
                Check(survivor.Snapshot.CheckpointBreak is { NodeId: "ready", SubmissionSequence: 1 } &&
                      f.StoreState.GetState(survivor.InstanceScope, "before_count", 0) == 1 &&
                      f.StoreState.GetState(survivor.InstanceScope, "after_count", 0) == 0,
                    "surviving peer did not pause with after_count=0 after early-end update failure");
                Check(f.Scheduler.ResumeTask(survivor.InstanceId), "resume survivor failed");
                await Until(() => f.StoreState.GetState(survivor.InstanceScope, "after_count", 0) == 1);
                await Bound(f.Scheduler.StopTaskAsync(survivor.InstanceId));
            }
            finally
            {
                releaseFailedObserver.TrySetResult();
                f.Scheduler.RuntimeUpdates.OnPrepareRunArmed = null;
                f.Scheduler.RuntimeUpdates.Changed -= BlockingFailedObserver;
            }
        }

        Console.WriteLine("Checkpoint break multi-instance rollback & lock-order PASS: failed/early-end prepare retains peer wait (after_count=0 on hit); notifications run outside coordinator lock and plugin reload lease");
    }

    private static async Task BreakUnsupportedInstanceRejectedAsync()
    {
        await using var f = await Fixture.CreateAsync(script: BreakLoopScript);
        f.Register = false;
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.Running);
        Check(!f.Scheduler.SupportsCheckpointPause(c.Identity) &&
              f.Scheduler.ArmPauseAtNextCheckpoint(c.Identity).Status == CheckpointBreakRequestStatus.Unavailable,
            "instance without registered verified checkpoint nodes was accepted");
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        Console.WriteLine("Checkpoint break unsupported-instance PASS: unregistered plugin rejected as Unavailable");
    }
}
