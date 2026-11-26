#nullable enable
namespace Rug.UI.Core.Models;

public enum NotificationKind { AnomalyAwaitingHuman, Faulted }

public enum NotificationPublishOutcome { Disabled, Enqueued, Duplicate, QueueFull, Closing, Skipped, Invalid }

/// <summary>Detached result of one non-blocking publish/skip attempt.</summary>
public sealed record NotificationPublishResult(NotificationPublishOutcome Outcome, string? Reason = null);

/// <summary>Immutable host-generated summary. It never carries frames, paths, Lua state, raw exceptions or model text.</summary>
public sealed record NotificationEvent(
    int Version,
    NotificationKind Kind,
    string Channel,
    Guid? IncidentId,
    string PluginId,
    Guid InstanceId,
    long RunGeneration,
    Guid? TargetBindingId,
    string ReasonCode,
    string Summary,
    DateTimeOffset OccurredAt)
{
    public const int CurrentVersion = 1;
}

/// <summary>Diagnostics for the bounded in-process queue; no event payload or credential is exposed.</summary>
public sealed record NotificationQueueSnapshot(
    bool Enabled,
    bool Closed,
    int Capacity,
    TimeSpan DedupeWindow,
    long Enqueued,
    long Delivered,
    long Duplicate,
    long QueueFull,
    long Failed,
    long Skipped,
    long Disabled,
    long Invalid,
    long ClosingCancelled,
    long ClosingRejected,
    long ShutdownTimedOut,
    string? LastSkipReason,
    string? LastFailureType);

public sealed record NotificationOptions(int Capacity, TimeSpan DedupeWindow, TimeSpan ShutdownTimeout, int DedupeCapacity = 1024)
{
    public static NotificationOptions Default { get; } = new(64, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(2));
}

public static class NotificationChannels
{
    public const string Host = "host";
}

public static class NotificationReasonCodes
{
    public const string AwaitingHuman = "recovery.awaiting_human";
    public const string Faulted = "run.faulted";
}

public static class NotificationSummaries
{
    public const string AwaitingHuman = "Recovery is awaiting human verification.";
    public const string Faulted = "Run faulted without an archived incident.";
    public const int MaximumLength = 512;
}
