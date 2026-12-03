using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

/// <summary>Lifecycle status wins over a retained recovery phase in a selected-run snapshot.</summary>
internal static class LifecyclePresentation
{
    internal static string Caption(LifecycleSnapshot? snapshot) => snapshot switch
    {
        { Status: AutomationTaskStatus.Stopping } => "正在停止",
        { Status: AutomationTaskStatus.Faulted } => "运行故障",
        { Status: AutomationTaskStatus.Stopped } => "已停止",
        { Status: AutomationTaskStatus.Recovering, Recovery.Phase: RecoveryPhase.Validating } => "正在验证",
        { Status: AutomationTaskStatus.Recovering } => "恢复处理中",
        { Status: AutomationTaskStatus.AwaitingHuman } => "等待人工",
        { Status: AutomationTaskStatus.Paused, ResumeRequested: true } => "正在恢复",
        { Status: AutomationTaskStatus.Paused } => "已暂停",
        { PauseRequested: true } => "正在暂停",
        { Status: AutomationTaskStatus.Starting } => "正在启动",
        { Status: AutomationTaskStatus.Running } => "运行中",
        _ => "无运行实例"
    };

    internal static string CheckpointBreakCaption(LifecycleSnapshot? snapshot, bool supported)
    {
        if (snapshot is null) return "未设置检查点暂停";
        if (snapshot.Status is AutomationTaskStatus.Stopping or AutomationTaskStatus.Stopped or AutomationTaskStatus.Faulted)
            return "未设置检查点暂停";
        if (snapshot.Status is AutomationTaskStatus.Recovering or AutomationTaskStatus.AwaitingHuman)
            return "异常恢复中，检查点暂停不可用";
        if (snapshot.CheckpointBreak is { } cp)
        {
            return cp.Stage switch
            {
                CheckpointBreakStage.WaitingCheckpoint => cp.IsStep ? "步进中 · 等待检查点" : "等待检查点",
                CheckpointBreakStage.StepInterrupted =>
                    $"{Caption(snapshot)} · {(cp.Interruption == CheckpointStepInterruption.TimedOut ? "步进超时，" : "")}未命中目标检查点",
                CheckpointBreakStage.Pausing => cp.NodeId is not null && cp.SubmissionSequence is { } seq
                    ? $"正在暂停 · {cp.NodeId} · 提交 #{seq}"
                    : "正在暂停",
                CheckpointBreakStage.PausedAtNode => cp.NodeId is not null && cp.SubmissionSequence is { } seq
                    ? $"已暂停于节点 {cp.NodeId} · 提交 #{seq}"
                    : "已暂停于节点",
                _ => "未设置检查点暂停"
            };
        }
        if (!supported) return "当前实例不支持已验证检查点暂停";
        return snapshot.Status == AutomationTaskStatus.Running ? "可在下一个已验证检查点暂停" : "实例运行中后可设置检查点暂停";
    }
}
