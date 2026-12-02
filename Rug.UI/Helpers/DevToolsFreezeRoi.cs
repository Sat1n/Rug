#nullable enable
using System.Globalization;
using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

/// <summary>
/// Pure-managed coordinate mapping and CLI formatting for DevTools frozen-frame ROI selection.
///
/// Mapping contract:
/// 1. The frozen frame of size (frameWidth, frameHeight) in physical pixels is uniformly scaled
///    into a preview container of size (containerWidth, containerHeight) in DIPs with centered
///    letterbox/pillarbox margins:
///      scale = min(containerWidth / frameWidth, containerHeight / frameHeight)
///      offsetX = (containerWidth - frameWidth * scale) / 2
///      offsetY = (containerHeight - frameHeight * scale) / 2
/// 2. Drag endpoints (start, end) in container DIPs are mapped to continuous frame coordinates
///    and clamped into [0, frameWidth] x [0, frameHeight]:
///      fx = clamp((x - offsetX) / scale, 0, frameWidth)
///      fy = clamp((y - offsetY) / scale, 0, frameHeight)
/// 3. Endpoints are normalized with min/max (so all four drag directions produce identical results),
///    then each edge is rounded to the nearest integer boundary with MidpointRounding.AwayFromZero
///    and clamped to [0, frameWidth] / [0, frameHeight].
/// 4. Width = right - left, Height = bottom - top. If width &lt;= 0 or height &lt;= 0 (single click,
///    zero-thickness line drag, or drag entirely inside letterbox/pillarbox margins), null is returned.
/// </summary>
public static class DevToolsFreezeRoi
{
    public static bool TryComputePreviewTransform(
        double containerWidth,
        double containerHeight,
        int frameWidth,
        int frameHeight,
        out double scale,
        out double offsetX,
        out double offsetY)
    {
        if (!double.IsFinite(containerWidth) || !double.IsFinite(containerHeight) ||
            containerWidth <= 0 || containerHeight <= 0 ||
            frameWidth <= 0 || frameHeight <= 0)
        {
            scale = 0;
            offsetX = 0;
            offsetY = 0;
            return false;
        }

        scale = Math.Min(containerWidth / frameWidth, containerHeight / frameHeight);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 0;
            offsetX = 0;
            offsetY = 0;
            return false;
        }

        double displayWidth = frameWidth * scale;
        double displayHeight = frameHeight * scale;
        offsetX = (containerWidth - displayWidth) / 2.0;
        offsetY = (containerHeight - displayHeight) / 2.0;
        return true;
    }

    public static Rect? MapDragToFrameRect(
        double startX,
        double startY,
        double endX,
        double endY,
        double containerWidth,
        double containerHeight,
        int frameWidth,
        int frameHeight)
    {
        if (!double.IsFinite(startX) || !double.IsFinite(startY) ||
            !double.IsFinite(endX) || !double.IsFinite(endY))
        {
            return null;
        }

        if (!TryComputePreviewTransform(
                containerWidth, containerHeight, frameWidth, frameHeight,
                out double scale, out double offsetX, out double offsetY))
        {
            return null;
        }

        double fx1 = Math.Clamp((startX - offsetX) / scale, 0.0, frameWidth);
        double fy1 = Math.Clamp((startY - offsetY) / scale, 0.0, frameHeight);
        double fx2 = Math.Clamp((endX - offsetX) / scale, 0.0, frameWidth);
        double fy2 = Math.Clamp((endY - offsetY) / scale, 0.0, frameHeight);

        double rawLeft = Math.Min(fx1, fx2);
        double rawTop = Math.Min(fy1, fy2);
        double rawRight = Math.Max(fx1, fx2);
        double rawBottom = Math.Max(fy1, fy2);

        int left = Math.Clamp((int)Math.Round(rawLeft, MidpointRounding.AwayFromZero), 0, frameWidth);
        int top = Math.Clamp((int)Math.Round(rawTop, MidpointRounding.AwayFromZero), 0, frameHeight);
        int right = Math.Clamp((int)Math.Round(rawRight, MidpointRounding.AwayFromZero), 0, frameWidth);
        int bottom = Math.Clamp((int)Math.Round(rawBottom, MidpointRounding.AwayFromZero), 0, frameHeight);

        int width = right - left;
        int height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return new Rect(left, top, width, height);
    }

    public static string FormatRoiValue(Rect roi)
        => string.Create(CultureInfo.InvariantCulture, $"{roi.X},{roi.Y},{roi.Width},{roi.Height}");

    public static string FormatCliRoiArgument(Rect roi)
        => "--roi " + FormatRoiValue(roi);

    public static string FormatRoiSummary(Rect? roi)
        => roi is { } r
            ? string.Create(CultureInfo.InvariantCulture, $"x={r.X}, y={r.Y}, width={r.Width}, height={r.Height}")
            : "未框选（在冻结画面上拖拽框选 ROI）";

    public static string BuildSuggestedFullFrameFileName(int width, int height)
        => string.Create(CultureInfo.InvariantCulture, $"rug-frame-{width}x{height}");

    public static string BuildSuggestedRoiFileName(Rect roi)
        => string.Create(CultureInfo.InvariantCulture, $"rug-roi-{roi.X}_{roi.Y}_{roi.Width}x{roi.Height}");

    /// <summary>
    /// Parse a template-matching threshold string strictly as a finite float within [0, 1].
    /// </summary>
    public static bool TryParseThreshold(string? text, out float threshold, out string? error)
    {
        threshold = 0.8f;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "阈值不能为空，请输入 [0, 1] 内的有限数值（默认 0.8）。";
            return false;
        }

        string trimmed = text.Trim();
        if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ||
            !float.IsFinite(parsed) ||
            parsed < 0f || parsed > 1f)
        {
            error = $"阈值 \"{trimmed}\" 无效，必须是 [0, 1] 内的有限数值。";
            return false;
        }

        threshold = parsed;
        return true;
    }

    public static string FormatMatchHitLine(int oneBasedIndex, TemplateMatchResult hit)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"#{oneBasedIndex} x={hit.X}, y={hit.Y}, width={hit.Width}, height={hit.Height}, score={hit.Score:F4}");
}
