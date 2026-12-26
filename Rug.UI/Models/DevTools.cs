using Rug.UI.Core.Models;

namespace Rug.UI.Models;

/// <summary>Severity of a dev-sandbox log line; drives its console color.</summary>
public enum LogLevel
{
    Info,
    Success,
    Warn,
    Error,
}

/// <summary>
/// One line in the simulated console log. A mutable class (not an init-only record)
/// because the WinUI XAML compiler emits settable-property type info for any type
/// reached through an <c>{x:Bind}</c> collection, which init-only accessors reject.
/// </summary>
public sealed class LogEntry
{
    public LogEntry()
    {
    }

    public LogEntry(DateTime time, LogLevel level, string tag, string message)
    {
        Time = time;
        Level = level;
        Tag = tag;
        Message = message;
    }

    public DateTime Time { get; set; }
    public LogLevel Level { get; set; }
    public string Tag { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    /// <summary>Formatted as "[HH:mm:ss.fff] [LEVEL] [Tag] message".</summary>
    public string Line =>
        $"[{Time:HH:mm:ss.fff}] [{Level.ToString().ToUpperInvariant()}] [{Tag}] {Message}";
}

/// <summary>A captured frame plus any OCR boxes to overlay, pushed to the view.</summary>
public sealed record PreviewFrame(
    CapturedFrame Frame,
    IReadOnlyList<OcrTextBlock> Boxes,
    long SessionGeneration = 0,
    nint TargetHwnd = 0);

/// <summary>
/// Immutable snapshot captured when freezing the currently displayed DevTools preview frame.
/// Selection math, UI display, full-frame PNG export, and ROI crop export all bind to this exact copy.
/// </summary>
public sealed record FrozenFrameSnapshot(
    long Generation,
    CapturedFrame Frame,
    IReadOnlyList<OcrTextBlock> Boxes);

/// <summary>Result category for a DevTools on-demand PNG export action.</summary>
public enum DevToolsExportStatus
{
    Succeeded,
    Canceled,
    Failed,
    Stale,
    Unavailable,
}

/// <summary>Structured outcome of a full-frame or ROI PNG export attempt.</summary>
public sealed record DevToolsExportOutcome(
    DevToolsExportStatus Status,
    string Message,
    string? FilePath = null,
    int Width = 0,
    int Height = 0);

/// <summary>Result category for a DevTools frozen-frame template match run.</summary>
public enum DevToolsMatchOutcomeKind
{
    None,
    Matched,
    NoMatch,
    InvalidInput,
    Failed,
    Stale,
}

/// <summary>
/// One formatted template-match hit for XAML <c>{x:Bind}</c> collection display.
/// Mutable class with parameterless constructor (same WinUI XAML compiler requirement as <see cref="LogEntry"/>).
/// </summary>
public sealed class DevToolsMatchHitItem
{
    public DevToolsMatchHitItem()
    {
    }

    public DevToolsMatchHitItem(int index, int x, int y, int width, int height, double score)
    {
        Index = index;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        Score = score;
    }

    public int Index { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Score { get; set; }

    public string Summary => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"#{Index} x={X}, y={Y}, width={Width}, height={Height}, score={Score:F4}");
}

/// <summary>Structured outcome of a DevTools frozen-frame template match execution.</summary>
public sealed record DevToolsMatchOutcome(
    DevToolsMatchOutcomeKind Kind,
    string Message,
    Rect? EffectiveRoi = null,
    IReadOnlyList<TemplateMatchResult>? Matches = null,
    bool ReachedResultLimit = false);
