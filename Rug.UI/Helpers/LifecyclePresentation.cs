using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

internal enum CheckpointNodeHighlightTone { Inactive, Highlighted }

internal sealed record CheckpointNodeHighlight(
    bool IsHighlighted,
    CheckpointNodeHighlightTone Tone,
    string BadgeText,
    string? NodeId,
    long? SubmissionSequence,
    string ItemStatus,
    string PrefixText = "",
    string NodeText = "",
    string SequenceText = "");

/// <summary>Lifecycle status wins over a retained recovery phase in a selected-run snapshot.</summary>
internal static class LifecyclePresentation
{
    internal static CheckpointNodeHighlight InactiveHighlight(string badgeText = "未高亮 · 无已暂停检查点") =>
        new(false, CheckpointNodeHighlightTone.Inactive, badgeText, null, null, "inactive", "", badgeText, "");

    internal static CheckpointNodeHighlight CheckpointNodeHighlight(LifecycleSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.Status is AutomationTaskStatus.Stopping or AutomationTaskStatus.Stopped or AutomationTaskStatus.Faulted)
            return InactiveHighlight("未高亮 · 无已暂停检查点");
        if (snapshot.Status is AutomationTaskStatus.Recovering or AutomationTaskStatus.AwaitingHuman)
            return InactiveHighlight("未高亮 · 异常恢复中");
        if (snapshot is { Status: AutomationTaskStatus.Paused, ResumeRequested: true })
            return InactiveHighlight("未高亮 · 正在恢复");
        if (snapshot.CheckpointBreak is { } cp)
        {
            return cp.Stage switch
            {
                CheckpointBreakStage.WaitingCheckpoint => InactiveHighlight(cp.IsStep ? "未高亮 · 步进中" : "未高亮 · 等待检查点"),
                CheckpointBreakStage.Pausing => InactiveHighlight("未高亮 · 正在暂停"),
                CheckpointBreakStage.StepInterrupted => InactiveHighlight(
                    cp.Interruption == CheckpointStepInterruption.TimedOut ? "未高亮 · 步进超时" : "未高亮 · 普通暂停"),
                CheckpointBreakStage.PausedAtNode when snapshot.Status == AutomationTaskStatus.Paused && !snapshot.ResumeRequested =>
                    FormatPausedAtNodeHighlight(cp.NodeId, cp.SubmissionSequence),
                _ => InactiveHighlight("未高亮 · 无已暂停检查点")
            };
        }
        return snapshot.Status == AutomationTaskStatus.Paused
            ? InactiveHighlight("未高亮 · 普通暂停")
            : InactiveHighlight("未高亮 · 无已暂停检查点");
    }

    private static CheckpointNodeHighlight FormatPausedAtNodeHighlight(string? nodeId, long? submissionSequence)
    {
        bool hasNode = !string.IsNullOrWhiteSpace(nodeId);
        bool hasSeq = submissionSequence is > 0;
        if (hasNode && hasSeq)
            return new(true, CheckpointNodeHighlightTone.Highlighted, $"已暂停 · {nodeId} · #{submissionSequence!.Value}",
                nodeId, submissionSequence.Value, "highlighted", "已暂停 ·", nodeId!, $"· #{submissionSequence.Value}");
        if (hasNode)
            return new(false, CheckpointNodeHighlightTone.Inactive, $"已暂停于节点 · {nodeId} · 提交序号未知",
                nodeId, null, "inactive", "已暂停于节点 ·", nodeId!, "· 提交序号未知");
        if (hasSeq)
            return new(false, CheckpointNodeHighlightTone.Inactive, $"已暂停 · 节点未知 · #{submissionSequence!.Value}",
                null, submissionSequence.Value, "inactive", "", "已暂停 · 节点未知", $"· #{submissionSequence.Value}");
        return InactiveHighlight("已暂停于节点 · 节点与提交序号未知");
    }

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

internal sealed class CheckpointHighlightState
{
    private RunIdentity? _selectedIdentity;
    private long _lastRevision;
    private bool _closed;

    public CheckpointNodeHighlight Current { get; private set; } = LifecyclePresentation.InactiveHighlight();

    public CheckpointNodeHighlight Select(RunIdentity? identity)
    {
        if (_closed)
        {
            _selectedIdentity = null;
            _lastRevision = 0;
            Current = LifecyclePresentation.InactiveHighlight();
            return Current;
        }
        if (_selectedIdentity != identity)
        {
            _selectedIdentity = identity;
            _lastRevision = 0;
            Current = LifecyclePresentation.InactiveHighlight();
        }
        return Current;
    }

    public bool TryApply(LifecycleSnapshot? snapshot, out CheckpointNodeHighlight highlight)
    {
        if (_closed)
        {
            _selectedIdentity = null;
            _lastRevision = 0;
            highlight = Current = LifecyclePresentation.InactiveHighlight();
            return false;
        }
        if (snapshot is null)
        {
            _selectedIdentity = null;
            _lastRevision = 0;
            highlight = Current = LifecyclePresentation.InactiveHighlight();
            return true;
        }
        if (_selectedIdentity is null || snapshot.Identity != _selectedIdentity || snapshot.Revision < _lastRevision)
        {
            highlight = Current;
            return false;
        }
        _lastRevision = snapshot.Revision;
        highlight = Current = LifecyclePresentation.CheckpointNodeHighlight(snapshot);
        return true;
    }

    public CheckpointNodeHighlight Close()
    {
        _closed = true;
        _selectedIdentity = null;
        _lastRevision = 0;
        return Current = LifecyclePresentation.InactiveHighlight();
    }
}
