using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
using Rug.UI.Helpers;

internal static class CheckpointNodeHighlightTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("CheckpointNodeHighlightTests: " + message);
    }

    public static void Run()
    {
        var runA = new RunIdentity("checkpoint_break_probe", Guid.NewGuid(), 1, Guid.NewGuid(), 100);
        var runAStaleGen = new RunIdentity(runA.PluginId, runA.InstanceId, 2, runA.TargetBindingId, runA.TargetHwnd);
        var runABadBinding = new RunIdentity(runA.PluginId, runA.InstanceId, 1, Guid.NewGuid(), runA.TargetHwnd);
        var runABadHwnd = new RunIdentity(runA.PluginId, runA.InstanceId, 1, runA.TargetBindingId, 200);
        var runB = new RunIdentity("checkpoint_break_probe", Guid.NewGuid(), 2, Guid.NewGuid(), 300);

        // 1) Waiting, drain (Pausing), and ResumeRequested stages must NOT highlight.
        Check(LifecyclePresentation.CheckpointNodeHighlight(null) is
        {
            IsHighlighted: false, Tone: CheckpointNodeHighlightTone.Inactive, BadgeText: "未高亮 · 无已暂停检查点", ItemStatus: "inactive"
        }, "null snapshot must be inactive");

        foreach (var status in new[] { AutomationTaskStatus.Starting, AutomationTaskStatus.Running })
        {
            var idle = LifecyclePresentation.CheckpointNodeHighlight(new(runA, status, false, false, 1, false));
            Check(idle is { IsHighlighted: false, BadgeText: "未高亮 · 无已暂停检查点", ItemStatus: "inactive" },
                $"expected inactive for {status}");
        }

        Guid breakId1 = Guid.NewGuid();
        var waiting = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Running, false, false, 2, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.WaitingCheckpoint, IsStep: false)));
        Check(waiting is { IsHighlighted: false, BadgeText: "未高亮 · 等待检查点", ItemStatus: "inactive" },
            "waiting checkpoint must not highlight");

        var stepping = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Running, false, false, 3, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.WaitingCheckpoint, IsStep: true)));
        Check(stepping is { IsHighlighted: false, BadgeText: "未高亮 · 步进中", ItemStatus: "inactive" },
            "stepping checkpoint wait must not highlight");

        // Pausing during drain carries NodeId/SubmissionSequence but must NOT highlight yet.
        var draining = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Running, true, false, 4, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.Pausing, "panel-ready", 1)));
        Check(draining is { IsHighlighted: false, BadgeText: "未高亮 · 正在暂停", ItemStatus: "inactive", NodeId: null, SubmissionSequence: null },
            "pausing/draining stage leaked node highlight");

        // Confirmed PausedAtNode highlights with node name and submission sequence.
        var paused1 = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 5, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, "panel-ready", 1)));
        Check(paused1 is
        {
            IsHighlighted: true,
            Tone: CheckpointNodeHighlightTone.Highlighted,
            BadgeText: "已暂停 · panel-ready · #1",
            NodeId: "panel-ready",
            SubmissionSequence: 1,
            ItemStatus: "highlighted"
        }, "confirmed PausedAtNode #1 highlight mismatch");

        // ResumeRequested clears highlight while resuming.
        var resuming = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, true, 6, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, "panel-ready", 1)));
        Check(resuming is { IsHighlighted: false, BadgeText: "未高亮 · 正在恢复", ItemStatus: "inactive" },
            "resuming must clear highlight");

        // 2) Missing NodeId or SubmissionSequence shows actual known state without highlighting.
        var missingSeq = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 7, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, "panel-ready", null)));
        Check(missingSeq is { IsHighlighted: false, BadgeText: "已暂停于节点 · panel-ready · 提交序号未知", ItemStatus: "inactive" },
            "missing sequence fallback mismatch");

        var missingNode = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 8, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, null, 2)));
        Check(missingNode is { IsHighlighted: false, BadgeText: "已暂停 · 节点未知 · #2", ItemStatus: "inactive" },
            "missing node fallback mismatch");

        var missingBoth = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 9, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, null, 0)));
        Check(missingBoth is { IsHighlighted: false, BadgeText: "已暂停于节点 · 节点与提交序号未知", ItemStatus: "inactive" },
            "missing both fallback mismatch");

        // 2b) Long legal node IDs (60-char and max 64-char) preserve separate Prefix/Node/Sequence display segments and full UIA BadgeText.
        foreach (string longNode in new[]
        {
            "checkpoint_node_segment_0123456789_abcdefghijklmnopqrstuvwxy",
            "node_01234567890123456789012345678901234567890123456789012345678"
        })
        {
            Check(longNode.Length is 60 or 64 && CheckpointJson.ValidId(longNode), "long node id must satisfy CheckpointJson.ValidId: " + longNode.Length);
            var longHl = LifecyclePresentation.CheckpointNodeHighlight(
                new(runA, AutomationTaskStatus.Paused, true, false, 15, false,
                    CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, longNode, 2)));
            Check(longHl.IsHighlighted &&
                  longHl.PrefixText == "已暂停 ·" &&
                  longHl.NodeText == longNode &&
                  longHl.SequenceText == "· #2" &&
                  longHl.BadgeText == $"已暂停 · {longNode} · #2" &&
                  longHl.ItemStatus == "highlighted",
                $"long node highlight segment mismatch for length {longNode.Length}");
        }
        Check(missingSeq.PrefixText == "已暂停于节点 ·" && missingSeq.NodeText == "panel-ready" && missingSeq.SequenceText == "· 提交序号未知",
            "missing sequence segment split mismatch");
        Check(missingNode.PrefixText == "" && missingNode.NodeText == "已暂停 · 节点未知" && missingNode.SequenceText == "· #2",
            "missing node segment split mismatch");
        Check(waiting.PrefixText == "" && waiting.NodeText == waiting.BadgeText && waiting.SequenceText == "",
            "inactive highlight must not leave prefix/sequence segments");

        // 3) Timeout, ordinary pause, recovery, and terminal statuses clear highlight cleanly.
        var timedOut = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 10, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.StepInterrupted, IsStep: true, Interruption: CheckpointStepInterruption.TimedOut)));
        Check(timedOut is { IsHighlighted: false, BadgeText: "未高亮 · 步进超时", ItemStatus: "inactive" },
            "step timeout caption mismatch");

        var interruptedPause = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 11, false,
                CheckpointBreak: new(breakId1, CheckpointBreakStage.StepInterrupted, IsStep: true, Interruption: CheckpointStepInterruption.Paused)));
        Check(interruptedPause is { IsHighlighted: false, BadgeText: "未高亮 · 普通暂停", ItemStatus: "inactive" },
            "interrupted ordinary pause caption mismatch");

        var ordinaryPause = LifecyclePresentation.CheckpointNodeHighlight(
            new(runA, AutomationTaskStatus.Paused, true, false, 12, false));
        Check(ordinaryPause is { IsHighlighted: false, BadgeText: "未高亮 · 普通暂停", ItemStatus: "inactive" },
            "ordinary pause caption mismatch");

        foreach (var terminal in new[]
        {
            AutomationTaskStatus.Stopping,
            AutomationTaskStatus.Stopped,
            AutomationTaskStatus.Faulted
        })
        {
            var term = LifecyclePresentation.CheckpointNodeHighlight(
                new(runA, terminal, false, false, 13, terminal == AutomationTaskStatus.Faulted,
                    CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, "panel-ready", 1)));
            Check(term is { IsHighlighted: false, BadgeText: "未高亮 · 无已暂停检查点", ItemStatus: "inactive" },
                $"terminal {terminal} did not clear highlight");
        }
        foreach (var recovery in new[] { AutomationTaskStatus.Recovering, AutomationTaskStatus.AwaitingHuman })
        {
            var rec = LifecyclePresentation.CheckpointNodeHighlight(
                new(runA, recovery, false, false, 14, false,
                    CheckpointBreak: new(breakId1, CheckpointBreakStage.PausedAtNode, "panel-ready", 1)));
            Check(rec is { IsHighlighted: false, BadgeText: "未高亮 · 异常恢复中", ItemStatus: "inactive" },
                $"recovery {recovery} did not clear highlight");
        }

        // 4) State fencing: same-node #1 -> #2 -> #3 progression, timeout -> ordinary pause, instance switch, late callbacks.
        var state = new CheckpointHighlightState();
        state.Select(runA);

        long rev = 1;
        Guid b1 = Guid.NewGuid(), b2 = Guid.NewGuid(), b3 = Guid.NewGuid();
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, false, false, ++rev, false,
            CheckpointBreak: new(b1, CheckpointBreakStage.WaitingCheckpoint)), out var s1) && !s1.IsHighlighted, "arm waiting");
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, true, false, ++rev, false,
            CheckpointBreak: new(b1, CheckpointBreakStage.Pausing, "panel-ready", 1)), out var d1) && !d1.IsHighlighted, "drain #1 must stay inactive");
        Check(state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, ++rev, false,
            CheckpointBreak: new(b1, CheckpointBreakStage.PausedAtNode, "panel-ready", 1)), out var h1) &&
            h1 is { IsHighlighted: true, BadgeText: "已暂停 · panel-ready · #1" }, "hit #1");

        // Step 1 -> #2
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, false, false, ++rev, false,
            CheckpointBreak: new(b2, CheckpointBreakStage.WaitingCheckpoint, IsStep: true)), out var w2) &&
            !w2.IsHighlighted && w2.BadgeText == "未高亮 · 步进中", "step to #2 cleared highlight");
        Check(state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, ++rev, false,
            CheckpointBreak: new(b2, CheckpointBreakStage.PausedAtNode, "panel-ready", 2, IsStep: true)), out var h2) &&
            h2 is { IsHighlighted: true, BadgeText: "已暂停 · panel-ready · #2" }, "hit #2 updated sequence");

        // Step 2 -> #3
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, false, false, ++rev, false,
            CheckpointBreak: new(b3, CheckpointBreakStage.WaitingCheckpoint, IsStep: true)), out var w3) &&
            !w3.IsHighlighted, "step to #3 cleared highlight");
        Check(state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, ++rev, false,
            CheckpointBreak: new(b3, CheckpointBreakStage.PausedAtNode, "panel-ready", 3, IsStep: true)), out var h3) &&
            h3 is { IsHighlighted: true, BadgeText: "已暂停 · panel-ready · #3" }, "hit #3 updated sequence");

        // Late lower-revision notification for #2 cannot overwrite #3!
        long staleRev = rev - 2;
        Check(!state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, staleRev, false,
            CheckpointBreak: new(b2, CheckpointBreakStage.PausedAtNode, "panel-ready", 2)), out _),
            "late lower-revision notification should be rejected");
        Check(state.Current.BadgeText == "已暂停 · panel-ready · #3", "stale revision altered #3 highlight");

        // Explicit resume clears highlight; subsequent late paused notification at lower revision stays rejected.
        long resumedRev = ++rev;
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, false, false, resumedRev, false), out var resumed) &&
            !resumed.IsHighlighted && resumed.BadgeText == "未高亮 · 无已暂停检查点", "resume cleared highlight");
        Check(!state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, resumedRev - 1, false,
            CheckpointBreak: new(b3, CheckpointBreakStage.PausedAtNode, "panel-ready", 3)), out _),
            "late pre-resume notification wrote back highlight");
        Check(!state.Current.IsHighlighted, "resumed highlight became active again");

        // Step timeout transitions to unhighlighted timeout badge.
        Guid b4 = Guid.NewGuid();
        Check(state.TryApply(new(runA, AutomationTaskStatus.Running, false, false, ++rev, false,
            CheckpointBreak: new(b4, CheckpointBreakStage.WaitingCheckpoint, IsStep: true)), out _), "step waiting");
        Check(state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, ++rev, false,
            CheckpointBreak: new(b4, CheckpointBreakStage.StepInterrupted, IsStep: true, Interruption: CheckpointStepInterruption.TimedOut)), out var timeoutState) &&
            timeoutState is { IsHighlighted: false, BadgeText: "未高亮 · 步进超时" }, "timeout transition mismatch");

        // Re-pause at #4 on A, then switch to B: highlight must clear immediately and reject A + wrong gen/binding/hwnd.
        Guid b5 = Guid.NewGuid();
        Check(state.TryApply(new(runA, AutomationTaskStatus.Paused, true, false, ++rev, false,
            CheckpointBreak: new(b5, CheckpointBreakStage.PausedAtNode, "panel-ready", 4)), out var h4) && h4.IsHighlighted,
            "pause #4 on A");
        var switched = state.Select(runB);
        Check(!switched.IsHighlighted && switched.BadgeText == "未高亮 · 无已暂停检查点", "switching to B did not clear A highlight");

        foreach (var foreign in new[] { runA, runAStaleGen, runABadBinding, runABadHwnd })
        {
            Check(!state.TryApply(new(foreign, AutomationTaskStatus.Paused, true, false, 999, false,
                CheckpointBreak: new(Guid.NewGuid(), CheckpointBreakStage.PausedAtNode, "panel-ready", 9)), out _),
                "foreign/stale RunIdentity wrote highlight into B");
        }
        Check(!state.Current.IsHighlighted, "foreign notification mutated B highlight");

        // Null snapshot (stopped / removed) clears B; Close rejects any further updates.
        Check(state.TryApply(new(runB, AutomationTaskStatus.Paused, true, false, 1, false,
            CheckpointBreak: new(Guid.NewGuid(), CheckpointBreakStage.PausedAtNode, "panel-ready", 5)), out var bHighlight) &&
            bHighlight is { IsHighlighted: true, BadgeText: "已暂停 · panel-ready · #5" }, "B pause #5");
        Check(state.TryApply(null, out var clearedByNull) && !clearedByNull.IsHighlighted, "null snapshot should clear highlight");

        state.Select(runB);
        state.TryApply(new(runB, AutomationTaskStatus.Paused, true, false, 2, false,
            CheckpointBreak: new(Guid.NewGuid(), CheckpointBreakStage.PausedAtNode, "panel-ready", 6)), out _);
        var closed = state.Close();
        Check(!closed.IsHighlighted, "Close did not clear highlight");
        Check(!state.TryApply(new(runB, AutomationTaskStatus.Paused, true, false, 3, false,
            CheckpointBreak: new(Guid.NewGuid(), CheckpointBreakStage.PausedAtNode, "panel-ready", 7)), out _),
            "closed state accepted notification");

        Console.WriteLine("UI checkpoint-node-highlight passed: inactive/pausing/paused #1->#2->#3, missing-fields, timeout, instance switch, full RunIdentity & revision fencing");
    }
}
