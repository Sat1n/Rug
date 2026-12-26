using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

public static class TracePresentation
{
    public const string CoordinateSpaceClientPhysicalPixels = "目标窗口客户区物理像素（ClientPoint）";

    private static readonly JsonSerializerOptions RawJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Boolean(bool? value) => value is null ? "未知" : value.Value ? "true" : "false";

    public static string Integrity(TracePage page) => page.FromDisk
        ? $"{page.Status} · 完整性与任务结果分开；未封存 session 出现 Incomplete 是正常情况。" +
          (page.Status == TraceReadStatus.NotFound ? " 关联轨迹不可用。" : "")
        : "当前保留窗口 · Incomplete（不是完整历史）";

    public static string DataState(TraceDataState state) => state switch
    {
        TraceDataState.NotApplicable => "不适用（NotApplicable）",
        TraceDataState.NotCollected => "未采集（NotCollected）",
        TraceDataState.Absent => "不存在（Absent）",
        TraceDataState.Present => "已记录（Present）",
        _ => "未知"
    };

    /// <summary>
    /// Formats a selected trace event with clearly separated structured evidence fields
    /// (integrity vs business outcome, authorization, source/validation frames, coordinates
    /// and coordinate space, validation verdict / rejection reason, caller return, actual work
    /// completion, and cleanup result), followed by the preserved raw JSON for verification.
    /// Missing fields are always presented as "未采集" or "未知", never fabricated.
    /// </summary>
    public static string FormatEventDetail(
        ExecutionTraceEvent row,
        TracePage? page = null,
        IReadOnlyList<ExecutionTraceEvent>? operationEvents = null,
        int? stepIndex = null,
        bool hasMoreOperationPages = false)
    {
        var sb = new StringBuilder(1024);

        // 1. Trace integrity (strictly separate from business outcome)
        string integrityText = page is null
            ? "未知（未采集到页级完整性元数据）"
            : $"{Integrity(page)}；已持久化丢弃={page.Summary?.DroppedEvents.ToString(CultureInfo.InvariantCulture) ?? "未知"}；session丢弃={page.SessionDroppedEvents?.ToString(CultureInfo.InvariantCulture) ?? "未知"}";
        sb.AppendLine($"【轨迹完整性】{integrityText}");

        // 2. Step identity & operation replay position
        if (operationEvents is not null && stepIndex is >= 0)
        {
            string moreHint = hasMoreOperationPages ? "（还有后续分页，可点击「继续翻页」）" : "（已到当前记录末尾）";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"【操作回看】只读（仅移动视图选择） · 第 {stepIndex.Value + 1}/{operationEvents.Count} 步 · operationId={row.OperationId?.ToString() ?? "未采集"} {moreHint}"));
        }
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"【当前步骤】seq=#{row.Sequence} · kind={row.Kind} · operation={row.Operation ?? "未采集"} · operationId={row.OperationId?.ToString() ?? "未采集"} · executionId={row.ExecutionId?.ToString() ?? "未采集"} · utc={row.Utc:u}"));
        sb.AppendLine(
            $"【会话与轨迹】hostSessionId={row.HostSessionId} · traceId={row.TraceId} · caller={row.Caller ?? "未采集"} · source={row.Source?.ToString() ?? "未采集"}");

        // 3. Business outcome (strictly separate from trace integrity)
        sb.AppendLine(
            $"【业务结果】status={row.Status ?? "未知"} · error={row.Error ?? "未采集"} · reason={row.Reason ?? "未采集"} · outcomeUncertain={Boolean(row.OutcomeUncertain)}（与轨迹完整性分开；API/输入完成不等于目标收到或业务成功）");

        // 4. Authorization decision
        sb.AppendLine($"【授权决定】{FormatAuthorization(row, operationEvents)}");

        // 5. Source frame & validation frame IDs
        sb.AppendLine($"【源帧 ID】{FormatSourceFrame(row, operationEvents)}");
        sb.AppendLine($"【验证帧 ID】{FormatValidationFrames(row, operationEvents)}");

        // 6. Recorded coordinates & coordinate space
        sb.AppendLine($"【已记录坐标与坐标空间】{FormatCoordinates(row, operationEvents)}");

        // 7. Validation verdict & rejection reason
        sb.AppendLine($"【验证结论与拒绝原因】{FormatValidationAndRejection(row, operationEvents)}");

        // 8. CallerReturned
        sb.AppendLine($"【调用方返回】{FormatMilestone(row, operationEvents, TraceEventKind.CallerReturned, page, hasMoreOperationPages)}");

        // 9. WorkCompleted
        sb.AppendLine($"【实际工作结束】{FormatMilestone(row, operationEvents, TraceEventKind.WorkCompleted, page, hasMoreOperationPages)}");

        // 10. Cleanup result
        sb.AppendLine($"【清理结果】{FormatCleanup(row, page)}");

        // 11. Raw event JSON preserved verbatim for verification
        sb.AppendLine();
        sb.AppendLine("--- 原始事件详情（只读核对） ---");
        sb.Append(JsonSerializer.Serialize(row, RawJsonOptions));
        return sb.ToString();
    }

    private static string FormatAuthorization(ExecutionTraceEvent row, IReadOnlyList<ExecutionTraceEvent>? opEvents)
    {
        if (row.Authorization is { } auth)
        {
            return FormatAuthRecord(auth);
        }

        ExecutionTraceEvent? opAuth = FindLast(opEvents, e => e.Authorization is not null);
        if (opAuth?.Authorization is { } loaded)
        {
            return $"本步未采集（本操作已加载 #{opAuth.Sequence}：{FormatAuthRecord(loaded)}）";
        }

        return "未采集";
    }

    private static string FormatAuthRecord(TraceAuthorization auth)
    {
        string required = auth.Required is { Count: > 0 } ? string.Join(", ", auth.Required) : "无";
        string revision = auth.Revision?.ToString(CultureInfo.InvariantCulture) ?? "未知";
        string missing = auth.Missing is { Count: > 0 } ? string.Join(", ", auth.Missing) : "无";
        return $"decision={auth.Decision} · required=[{required}] · revision={revision} · missing=[{missing}]";
    }

    private static string FormatSourceFrame(ExecutionTraceEvent row, IReadOnlyList<ExecutionTraceEvent>? opEvents)
    {
        if (row.Observation is { } obs)
        {
            return $"frameId={obs.FrameId} · observationId={obs.ObservationId} · policy={obs.PolicyId ?? "未知"} · observationState={DataState(row.ObservationState)}";
        }

        ExecutionTraceEvent? opObs = FindLast(opEvents, e => e.Observation is not null);
        if (opObs?.Observation is { } loaded)
        {
            return $"本步未采集（observationState={DataState(row.ObservationState)}；本操作已加载 #{opObs.Sequence}：frameId={loaded.FrameId} · observationId={loaded.ObservationId}）";
        }

        return $"未采集（observationState={DataState(row.ObservationState)}）";
    }

    private static string FormatValidationFrames(ExecutionTraceEvent row, IReadOnlyList<ExecutionTraceEvent>? opEvents)
    {
        var sb = new StringBuilder();
        if (row.Observation?.ValidationFrames is { Count: > 0 } vfs)
        {
            sb.Append($"{string.Join(", ", vfs)}（共 {vfs.Count} 帧 · validationState={DataState(row.ValidationState)}；验证帧存在不等于 ROI 通过）");
        }
        else if (row.Observation?.ValidationFrames is { Count: 0 })
        {
            sb.Append($"未采集（0 帧 · validationState={DataState(row.ValidationState)}）");
        }
        else
        {
            ExecutionTraceEvent? opVal = FindLast(opEvents, e => e.Observation?.ValidationFrames is { Count: > 0 });
            if (opVal?.Observation?.ValidationFrames is { Count: > 0 } loadedVfs)
            {
                sb.Append($"本步未采集（validationState={DataState(row.ValidationState)}；本操作已加载 #{opVal.Sequence}：{string.Join(", ", loadedVfs)}）");
            }
            else
            {
                sb.Append($"未采集（validationState={DataState(row.ValidationState)}）");
            }
        }

        if (row.Observation?.Candidate is { } cand)
        {
            sb.Append($" · candidate={cand.Stage}#{cand.Number} {cand.Event} ({cand.Reason})");
        }

        if (row.Observation?.TimeRejection is { } tr)
        {
            sb.Append(string.Create(
                CultureInfo.InvariantCulture,
                $" · timeRejection(role={tr.FrameRole}, signedAge100ns={tr.SignedAge100ns?.ToString(CultureInfo.InvariantCulture) ?? "未知"}, maxAgeMs={tr.MaxAgeMs})"));
        }

        return sb.ToString();
    }

    private static string FormatCoordinates(ExecutionTraceEvent row, IReadOnlyList<ExecutionTraceEvent>? opEvents)
    {
        if (row.Observation?.ClientPoint is { } pt)
        {
            return string.Create(CultureInfo.InvariantCulture, $"({pt.X}, {pt.Y}) · 坐标空间：{CoordinateSpaceClientPhysicalPixels}");
        }

        ExecutionTraceEvent? opPt = FindLast(opEvents, e => e.Observation?.ClientPoint is not null);
        if (opPt?.Observation?.ClientPoint is { } loadedPt)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"本步未采集 · 坐标空间：未采集（本操作已加载 #{opPt.Sequence}：({loadedPt.X}, {loadedPt.Y}) · {CoordinateSpaceClientPhysicalPixels}）");
        }

        return "未采集 · 坐标空间：未采集";
    }

    private static string FormatValidationAndRejection(ExecutionTraceEvent row, IReadOnlyList<ExecutionTraceEvent>? opEvents)
    {
        string currentSummary = DescribeValidationOrRejectionStep(row);
        if (currentSummary.Length > 0)
        {
            return currentSummary;
        }

        ExecutionTraceEvent? opRej = FindLast(opEvents, e =>
            e.Kind == TraceEventKind.Rejected ||
            string.Equals(e.Status, "Rejected", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(e.Error) && !string.Equals(e.Error, "None", StringComparison.OrdinalIgnoreCase)));
        if (opRej is not null)
        {
            return $"本步无验证/拒绝结论（本操作已加载拒绝/错误 #{opRej.Sequence}：{DescribeValidationOrRejectionStep(opRej)}）";
        }

        ExecutionTraceEvent? opVal = FindLast(opEvents, e => e.Kind == TraceEventKind.Validation);
        if (opVal is not null)
        {
            return $"本步无验证/拒绝结论（本操作已加载验证 #{opVal.Sequence}：{DescribeValidationOrRejectionStep(opVal)}）";
        }

        return "未采集";
    }

    private static string DescribeValidationOrRejectionStep(ExecutionTraceEvent row)
    {
        if (row.Kind == TraceEventKind.Validation)
        {
            if (row.Reason?.EndsWith(":roi-passed", StringComparison.Ordinal) == true)
            {
                return $"通过（{row.Reason}）";
            }

            if (string.Equals(row.Reason, "SourceResolved", StringComparison.Ordinal))
            {
                return "来源已解析（SourceResolved，尚未得出 ROI 结论）";
            }

            string extra = !string.IsNullOrEmpty(row.Error) && !string.Equals(row.Error, "None", StringComparison.OrdinalIgnoreCase)
                ? $" · error={row.Error}"
                : string.Empty;
            return $"验证记录：reason={row.Reason ?? "未知"} · status={row.Status ?? "未采集"}{extra}（仅 *:roi-passed 表示局部 ROI 通过）";
        }

        if (row.Kind == TraceEventKind.Rejected ||
            string.Equals(row.Status, "Rejected", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(row.Error) && !string.Equals(row.Error, "None", StringComparison.OrdinalIgnoreCase)))
        {
            return $"已拒绝/失败 · status={row.Status ?? "未知"} · error={row.Error ?? "未采集"} · reason={row.Reason ?? "未采集"}";
        }

        if (row.Kind == TraceEventKind.CallerReturned && !string.IsNullOrEmpty(row.Reason))
        {
            return $"返回结论：status={row.Status ?? "未知"} · reason={row.Reason} · error={row.Error ?? "无"}";
        }

        return string.Empty;
    }

    private static string FormatMilestone(
        ExecutionTraceEvent row,
        IReadOnlyList<ExecutionTraceEvent>? opEvents,
        TraceEventKind milestoneKind,
        TracePage? page,
        bool hasMoreOperationPages)
    {
        if (row.Kind == milestoneKind)
        {
            return FormatMilestoneEvent(row);
        }

        ExecutionTraceEvent? match = FindLast(opEvents, e => e.Kind == milestoneKind);
        if (match is not null)
        {
            return $"本操作已加载 #{match.Sequence}：{FormatMilestoneEvent(match)}";
        }

        if (hasMoreOperationPages)
        {
            return "未采集（当前已加载页中未出现，可继续翻页查看）";
        }

        if (page is not null && page.Status != TraceReadStatus.Valid)
        {
            return $"未知（当前轨迹状态 {page.Status}，未采集到 {milestoneKind} 事件）";
        }

        return $"未采集（当前已加载事件中无 {milestoneKind}）";
    }

    private static string FormatMilestoneEvent(ExecutionTraceEvent e) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"seq=#{e.Sequence} · status={e.Status ?? "未知"} · error={e.Error ?? "未采集"} · reason={e.Reason ?? "未采集"} · outcomeUncertain={Boolean(e.OutcomeUncertain)} · utc={e.Utc:u}");

    private static string FormatCleanup(ExecutionTraceEvent row, TracePage? page)
    {
        string eventPart = row.Kind is TraceEventKind.CleanupCompleted or TraceEventKind.CleanupFailed
            ? $"本步事件 {row.Kind}（status={row.Status ?? "未知"}, error={row.Error ?? "未采集"}, reason={row.Reason ?? "未采集"}）；"
            : string.Empty;

        if (page?.Summary is { } s)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{eventPart}轨迹摘要：清理尝试完成={s.RunCleanupCompleted} · 清理成功={Boolean(s.CleanupSucceeded)} · 未结束实际工作={s.ActualWorkOutstanding}");
        }

        return string.IsNullOrEmpty(eventPart)
            ? "未知（未采集到轨迹摘要）"
            : $"{eventPart}轨迹摘要：未知";
    }

    private static ExecutionTraceEvent? FindLast(IReadOnlyList<ExecutionTraceEvent>? items, Func<ExecutionTraceEvent, bool> predicate)
    {
        if (items is null || items.Count == 0)
        {
            return null;
        }

        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (predicate(items[i]))
            {
                return items[i];
            }
        }

        return null;
    }
}
