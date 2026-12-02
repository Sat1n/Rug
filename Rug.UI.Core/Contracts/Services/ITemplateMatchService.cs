using Rug.UI.Core.Models;

namespace Rug.UI.Core.Contracts.Services;

/// <summary>High-level OpenCV template matching over image files.</summary>
public interface ITemplateMatchService
{
    /// <summary>Native result ceiling. A full list does not prove all matches were returned.</summary>
    public const int ResultCapacity = 64;
    /// <summary>
    /// Locate every occurrence of <paramref name="templateImagePath"/> inside
    /// <paramref name="targetImagePath"/> scoring at least <paramref name="threshold"/>.
    /// </summary>
    Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(
        string targetImagePath,
        string templateImagePath,
        float threshold = 0.8f,
        CancellationToken cancellationToken = default);

    /// <summary>Match directly against a managed WGC BGRA8 frame without writing it to disk.</summary>
    Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(
        CapturedFrame frame,
        string templateImagePath,
        float threshold = 0.8f,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Match an immutable pre-validated template PNG byte snapshot directly against an in-memory
    /// BGRA8 frame (optionally restricted to physical-pixel <paramref name="roi"/>), translating
    /// hits back into full-frame physical pixel coordinates exactly once.
    /// </summary>
    Task<TemplateMatchFileReport> MatchFrameWithTemplateBytesAsync(
        CapturedFrame frame,
        ReadOnlyMemory<byte> templateImagePng,
        Rect? roi = null,
        float threshold = 0.8f,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("MatchFrameWithTemplateBytesAsync is not implemented by this service.");
}
