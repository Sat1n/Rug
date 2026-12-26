using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;

namespace Rug.UI.Core.Services;

/// <summary>
/// Managed template-matching facade over Rug_MatchTemplate. Accepts a loaded
/// target path or a pinned managed BGRA frame, passes the template path for
/// OpenCV decoding, and copies hits into managed records on a background thread.
/// </summary>
public sealed class TemplateMatchService : ITemplateMatchService
{
    private const int Capacity = ITemplateMatchService.ResultCapacity;

    public Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(
        string targetImagePath, string templateImagePath, float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => Task.Run(() => Match(targetImagePath, templateImagePath, threshold), cancellationToken);

    public Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(
        CapturedFrame frame, string templateImagePath, float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => Task.Run(() => MatchFrame(frame, templateImagePath, threshold), cancellationToken);

    /// <summary>
    /// Load <paramref name="targetImagePath"/> once through Rug.Core, optionally slice a physical-pixel
    /// <paramref name="roi"/>, run native template matching, and translate hit coordinates back into
    /// original image physical pixels exactly once.
    /// </summary>
    public Task<TemplateMatchFileReport> MatchImageFileAsync(
        string targetImagePath, string templateImagePath, Rect? roi = null, float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => Task.Run(() => MatchImageFile(targetImagePath, templateImagePath, roi, threshold), cancellationToken);

    /// <summary>
    /// Match immutable pre-validated PNG byte snapshots for both target and template images.
    /// Materializes both buffers into a private temporary directory held under read-only file locks
    /// for the native OpenCV call so pre-validation and native decoding always see the exact same bytes.
    /// </summary>
    public Task<TemplateMatchFileReport> MatchPngBytesAsync(
        ReadOnlyMemory<byte> targetImagePng, ReadOnlyMemory<byte> templateImagePng, Rect? roi = null, float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => Task.Run(() => MatchPngBytes(targetImagePng, templateImagePng, roi, threshold), cancellationToken);

    /// <summary>
    /// Match an immutable pre-validated template PNG byte snapshot directly against an in-memory
    /// BGRA8 frame (with optional physical-pixel ROI). Only the template bytes are materialized into
    /// a read-locked temporary file for OpenCV; target pixels are read directly from the frozen frame.
    /// </summary>
    public Task<TemplateMatchFileReport> MatchFrameWithTemplateBytesAsync(
        CapturedFrame frame, ReadOnlyMemory<byte> templateImagePng, Rect? roi = null, float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => Task.Run(() => MatchFrameWithTemplateBytes(frame, templateImagePng, roi, threshold, cancellationToken), cancellationToken);

    private static unsafe TemplateMatchFileReport MatchFrameWithTemplateBytes(
        CapturedFrame frame, ReadOnlyMemory<byte> templateImagePng, Rect? roi, float threshold, CancellationToken cancellationToken)
    {
        FramePngEncoder.ValidateFrame(frame);
        if (templateImagePng.IsEmpty)
            throw new ArgumentException("Template image PNG bytes cannot be empty.", nameof(templateImagePng));
        if (!float.IsFinite(threshold) || threshold is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be finite and within [0, 1].");

        Rect effectiveRoi = roi ?? new Rect(0, 0, frame.Width, frame.Height);
        if (effectiveRoi.X < 0 || effectiveRoi.Y < 0 || effectiveRoi.Width <= 0 || effectiveRoi.Height <= 0 ||
            (long)effectiveRoi.X + effectiveRoi.Width > frame.Width ||
            (long)effectiveRoi.Y + effectiveRoi.Height > frame.Height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(roi),
                $"ROI ({effectiveRoi.X},{effectiveRoi.Y},{effectiveRoi.Width},{effectiveRoi.Height}) must fit completely inside target frame ({frame.Width}x{frame.Height}).");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string tempDir = Path.Combine(Path.GetTempPath(), "rug-vision-tmpl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempTemplate = Path.Combine(tempDir, "template.png");
        FileStream templateLock = null;

        try
        {
            using (var fs = new FileStream(tempTemplate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(templateImagePng.Span);

            // Hold read-only share so pre-validated template bytes remain immutable during native OpenCV decode.
            templateLock = new FileStream(tempTemplate, FileMode.Open, FileAccess.Read, FileShare.Read);

            cancellationToken.ThrowIfCancellationRequested();

            fixed (byte* pixels = frame.Pixels)
            {
                long byteOffset = checked((long)effectiveRoi.Y * frame.Stride + (long)effectiveRoi.X * 4);
                uint sliceBytes = checked((uint)((long)(effectiveRoi.Height - 1) * frame.Stride + (long)effectiveRoi.Width * 4));
                var targetView = new RugFrame
                {
                    Data = (nint)(pixels + byteOffset),
                    DataLength = sliceBytes,
                    Width = effectiveRoi.Width,
                    Height = effectiveRoi.Height,
                    Stride = frame.Stride,
                    Format = RugPixelFormat.Bgra8
                };

                (IReadOnlyList<TemplateMatchResult> localHits, bool reachedLimit) =
                    RunMatch(in targetView, tempTemplate, threshold);

                if (effectiveRoi.X == 0 && effectiveRoi.Y == 0)
                    return new TemplateMatchFileReport(frame.Width, frame.Height, effectiveRoi, localHits, reachedLimit);

                var translated = new List<TemplateMatchResult>(localHits.Count);
                foreach (TemplateMatchResult hit in localHits)
                {
                    translated.Add(new TemplateMatchResult(hit.X + effectiveRoi.X, hit.Y + effectiveRoi.Y, hit.Score)
                    {
                        Width = hit.Width,
                        Height = hit.Height
                    });
                }
                return new TemplateMatchFileReport(frame.Width, frame.Height, effectiveRoi, translated, reachedLimit);
            }
        }
        finally
        {
            templateLock?.Dispose();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp snapshot directory.
            }
        }
    }

    private static TemplateMatchFileReport MatchPngBytes(
        ReadOnlyMemory<byte> targetImagePng, ReadOnlyMemory<byte> templateImagePng, Rect? roi, float threshold)
    {
        if (targetImagePng.IsEmpty)
            throw new ArgumentException("Target image PNG bytes cannot be empty.", nameof(targetImagePng));
        if (templateImagePng.IsEmpty)
            throw new ArgumentException("Template image PNG bytes cannot be empty.", nameof(templateImagePng));
        if (!float.IsFinite(threshold) || threshold is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be finite and within [0, 1].");

        string tempDir = Path.Combine(Path.GetTempPath(), "rug-vision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempTarget = Path.Combine(tempDir, "target.png");
        string tempTemplate = Path.Combine(tempDir, "template.png");
        FileStream targetLock = null;
        FileStream templateLock = null;

        try
        {
            using (var fs = new FileStream(tempTarget, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(targetImagePng.Span);
            using (var fs = new FileStream(tempTemplate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(templateImagePng.Span);

            // Hold read-only shares (no write/delete share) so the exact validated bytes remain immutable during native decode.
            targetLock = new FileStream(tempTarget, FileMode.Open, FileAccess.Read, FileShare.Read);
            templateLock = new FileStream(tempTemplate, FileMode.Open, FileAccess.Read, FileShare.Read);

            return MatchImageFile(tempTarget, tempTemplate, roi, threshold);
        }
        finally
        {
            targetLock?.Dispose();
            templateLock?.Dispose();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp snapshot directory.
            }
        }
    }

    private static IReadOnlyList<TemplateMatchResult> Match(string targetImagePath, string templateImagePath, float threshold)
    {
        int rc = RugCoreNative.Rug_LoadImageFile(targetImagePath, out RugFrame frame);
        if (rc != RugStatus.Ok)
            throw new RugNativeException(nameof(RugCoreNative.Rug_LoadImageFile), rc);

        try
        {
            return RunMatch(in frame, templateImagePath, threshold).Matches;
        }
        finally
        {
            if (frame.Data != 0) RugCoreNative.Rug_FreeBuffer(frame.Data);
        }
    }

    private static TemplateMatchFileReport MatchImageFile(
        string targetImagePath, string templateImagePath, Rect? roi, float threshold)
    {
        if (!float.IsFinite(threshold) || threshold is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be finite and within [0, 1].");

        int rc = RugCoreNative.Rug_LoadImageFile(targetImagePath, out RugFrame fullFrame);
        if (rc != RugStatus.Ok)
            throw new RugNativeException(nameof(RugCoreNative.Rug_LoadImageFile), rc);

        try
        {
            int imgW = fullFrame.Width;
            int imgH = fullFrame.Height;
            Rect effectiveRoi = roi ?? new Rect(0, 0, imgW, imgH);
            if (effectiveRoi.X < 0 || effectiveRoi.Y < 0 || effectiveRoi.Width <= 0 || effectiveRoi.Height <= 0 ||
                (long)effectiveRoi.X + effectiveRoi.Width > imgW || (long)effectiveRoi.Y + effectiveRoi.Height > imgH)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(roi),
                    $"ROI ({effectiveRoi.X},{effectiveRoi.Y},{effectiveRoi.Width},{effectiveRoi.Height}) must fit completely inside target image ({imgW}x{imgH}).");
            }

            RugFrame targetView;
            if (effectiveRoi.X == 0 && effectiveRoi.Y == 0 && effectiveRoi.Width == imgW && effectiveRoi.Height == imgH)
            {
                targetView = fullFrame;
            }
            else
            {
                long byteOffset = checked((long)effectiveRoi.Y * fullFrame.Stride + (long)effectiveRoi.X * 4);
                uint sliceBytes = checked((uint)((long)(effectiveRoi.Height - 1) * fullFrame.Stride + (long)effectiveRoi.Width * 4));
                targetView = new RugFrame
                {
                    Data = (nint)((long)fullFrame.Data + byteOffset),
                    DataLength = sliceBytes,
                    Width = effectiveRoi.Width,
                    Height = effectiveRoi.Height,
                    Stride = fullFrame.Stride,
                    Format = fullFrame.Format
                };
            }

            (IReadOnlyList<TemplateMatchResult> localHits, bool reachedLimit) =
                RunMatch(in targetView, templateImagePath, threshold);

            if (effectiveRoi.X == 0 && effectiveRoi.Y == 0)
                return new TemplateMatchFileReport(imgW, imgH, effectiveRoi, localHits, reachedLimit);

            var translated = new List<TemplateMatchResult>(localHits.Count);
            foreach (TemplateMatchResult hit in localHits)
            {
                translated.Add(new TemplateMatchResult(hit.X + effectiveRoi.X, hit.Y + effectiveRoi.Y, hit.Score)
                {
                    Width = hit.Width,
                    Height = hit.Height
                });
            }
            return new TemplateMatchFileReport(imgW, imgH, effectiveRoi, translated, reachedLimit);
        }
        finally
        {
            if (fullFrame.Data != 0) RugCoreNative.Rug_FreeBuffer(fullFrame.Data);
        }
    }

    private static unsafe IReadOnlyList<TemplateMatchResult> MatchFrame(
        CapturedFrame frame, string templateImagePath, float threshold)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < checked(frame.Width * 4) ||
            frame.Pixels.Length < checked(frame.Stride * frame.Height))
            throw new ArgumentException("Invalid BGRA frame dimensions or buffer length.", nameof(frame));

        // Native only reads this buffer during Rug_MatchTemplate; no ownership transfer.
        fixed (byte* pixels = frame.Pixels)
        {
            var native = new RugFrame
            {
                Data = (nint)pixels,
                DataLength = checked((uint)frame.Pixels.Length),
                Width = frame.Width,
                Height = frame.Height,
                Stride = frame.Stride,
                Format = RugPixelFormat.Bgra8
            };
            return RunMatch(in native, templateImagePath, threshold).Matches;
        }
    }

    private static (IReadOnlyList<TemplateMatchResult> Matches, bool ReachedLimit) RunMatch(
        in RugFrame frame, string templateImagePath, float threshold)
    {
        var boxes = new RugMatchBox[Capacity];
        int count = Capacity;
        int rc = RugCoreNative.Rug_MatchTemplate(in frame, templateImagePath, threshold, boxes, ref count);
        if (rc != RugStatus.Ok && rc != RugStatus.ErrBufferTooSmall)
            throw new RugNativeException(nameof(RugCoreNative.Rug_MatchTemplate), rc);

        bool reachedLimit = rc == RugStatus.ErrBufferTooSmall || count >= Capacity;
        count = Math.Clamp(count, 0, Capacity);
        var results = new List<TemplateMatchResult>(count);
        for (int i = 0; i < count; i++)
            results.Add(new TemplateMatchResult(boxes[i].X, boxes[i].Y, boxes[i].Confidence)
                { Width = boxes[i].Width, Height = boxes[i].Height });
        return (results, reachedLimit);
    }
}
