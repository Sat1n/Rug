#nullable enable
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;

namespace Rug.Cli;

/// <summary>Offline fixed-PNG template matcher backed by Rug.UI.Core.Services.TemplateMatchService.
/// Reads each input file once into a bounded immutable byte snapshot, validates PNG structure/CRCs/
/// zlib stream/scanline filter bytes/pixel budget and ROI bounds on that snapshot, and passes the
/// exact validated bytes to native OpenCV without re-reading user paths.</summary>
public sealed class VisionMatcher
{
    public const float DefaultThreshold = 0.8f;
    public const long MaxImageFileBytes = 16L * 1024 * 1024;
    public const int MaxImageDimension = 8192;
    public const long MaxDecodedPixels = 16L * 1024 * 1024; // 16,777,216 px = 64 MiB BGRA8 (ObservationLimits.MaxFrameBytes)
    public const long MaxDecodedFrameBytes = 64L * 1024 * 1024;
    public const int ResultCapacity = ITemplateMatchService.ResultCapacity;

    public static VisionImageLimits DefaultLimits { get; } = new(
        MaxImageFileBytes,
        MaxImageDimension,
        MaxDecodedPixels,
        MaxDecodedFrameBytes,
        ResultCapacity);

    public delegate Task<TemplateMatchFileReport> MatchBytesDelegate(
        ReadOnlyMemory<byte> targetImagePng,
        ReadOnlyMemory<byte> templateImagePng,
        Rect? roi,
        float threshold,
        CancellationToken cancellationToken);

    private static readonly SemaphoreSlim NativeStderrGate = new(1, 1);

    private readonly MatchBytesDelegate _matchBytes;
    private readonly VisionImageLimits _limits;
    private readonly Action? _beforeNativeMatch;

    public VisionMatcher(MatchBytesDelegate? matchBytes = null, VisionImageLimits? limits = null)
        : this(matchBytes, limits, beforeNativeMatch: null)
    {
    }

    internal VisionMatcher(MatchBytesDelegate? matchBytes, VisionImageLimits? limits, Action? beforeNativeMatch)
    {
        _matchBytes = matchBytes ?? new TemplateMatchService().MatchPngBytesAsync;
        _limits = limits ?? DefaultLimits;
        _beforeNativeMatch = beforeNativeMatch;
    }

    public async Task<VisionMatchReport> MatchAsync(
        string imagePath,
        string templatePath,
        Rect? roi = null,
        float threshold = DefaultThreshold,
        CancellationToken token = default)
    {
        VisionRectDto? roiDto = roi is { } r ? ToDto(r) : null;

        string fullImagePath;
        string fullTemplatePath;
        try
        {
            fullImagePath = Path.GetFullPath(imagePath);
            fullTemplatePath = Path.GetFullPath(templatePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var invalidQuery = new VisionMatchQuery(imagePath, templatePath, roiDto, threshold);
            return ErrorReport(invalidQuery, null, null, CliExitCodes.EnvironmentError, CliErrorCodes.VisionIoReadFailed,
                "read", null, $"Invalid file path: {ex.Message}");
        }

        var query = new VisionMatchQuery(fullImagePath, fullTemplatePath, roiDto, threshold);

        var imageCheck = ReadAndInspectPngInput(fullImagePath, isTemplate: false, _limits);
        if (imageCheck.Error is { } imgErr)
            return ErrorReport(query, imageCheck.Dimensions, null, imgErr.ExitCode, imgErr.Code, imgErr.Stage, fullImagePath, imgErr.Message);

        var templateCheck = ReadAndInspectPngInput(fullTemplatePath, isTemplate: true, _limits);
        if (templateCheck.Error is { } tmplErr)
            return ErrorReport(query, imageCheck.Dimensions, templateCheck.Dimensions, tmplErr.ExitCode, tmplErr.Code, tmplErr.Stage, fullTemplatePath, tmplErr.Message);

        VisionImageDimensions imageDims = imageCheck.Dimensions!;
        VisionImageDimensions templateDims = templateCheck.Dimensions!;
        byte[] imageBytes = imageCheck.PngBytes!;
        byte[] templateBytes = templateCheck.PngBytes!;

        if (roi is { } requestedRoi)
        {
            if (requestedRoi.X < 0 || requestedRoi.Y < 0 || requestedRoi.Width <= 0 || requestedRoi.Height <= 0 ||
                (long)requestedRoi.X + requestedRoi.Width > imageDims.Width ||
                (long)requestedRoi.Y + requestedRoi.Height > imageDims.Height)
            {
                return ErrorReport(
                    query,
                    imageDims,
                    templateDims,
                    CliExitCodes.PluginInvalid,
                    CliErrorCodes.RoiOutOfBounds,
                    "roi",
                    fullImagePath,
                    $"ROI ({requestedRoi.X},{requestedRoi.Y},{requestedRoi.Width},{requestedRoi.Height}) exceeds target image physical bounds ({imageDims.Width}x{imageDims.Height}).");
            }
        }

        try
        {
            _beforeNativeMatch?.Invoke();

            TemplateMatchFileReport nativeReport;
            await NativeStderrGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Silence OpenCV internal INFO/WARN console logs (OpenCV Debug writes INFO to stdout)
                // before the native library initializes its logging subsystem.
                Environment.SetEnvironmentVariable("OPENCV_LOG_LEVEL", "SILENT");
                using var _ = NativeStderrScope.Enter();
                nativeReport = await _matchBytes(
                    imageBytes, templateBytes, roi, threshold, token).ConfigureAwait(false);
            }
            finally
            {
                NativeStderrGate.Release();
            }

            var finalImageDims = new VisionImageDimensions(nativeReport.ImageWidth, nativeReport.ImageHeight);
            var effectiveRoi = ToDto(nativeReport.EffectiveRoi);

            var matches = new List<VisionMatchBox>(nativeReport.Matches.Count);
            foreach (TemplateMatchResult hit in nativeReport.Matches)
                matches.Add(new VisionMatchBox(hit.X, hit.Y, hit.Width, hit.Height, hit.Score));

            bool reachedLimit = nativeReport.ReachedResultLimit || matches.Count >= _limits.ResultCapacity;
            string? limitWarning = reachedLimit
                ? $"Returned {matches.Count} matches, reaching the native {_limits.ResultCapacity}-result capacity limit; additional matches may not be listed."
                : null;
            IReadOnlyList<CliDiagnostic> diagnostics = reachedLimit
                ? [new CliDiagnostic("warning", CliErrorCodes.MatchResultLimitReached, "match", null, null, null, limitWarning!)]
                : [];

            string resultLabel = matches.Count > 0 ? "Matched" : "NoMatch";
            return new VisionMatchReport(
                VisionMatchReport.CurrentSchemaVersion,
                VisionMatchReport.CommandName,
                Ok: true,
                ExitCode: CliExitCodes.Valid,
                Result: resultLabel,
                Query: query,
                Image: finalImageDims,
                Template: templateDims,
                EffectiveRoi: effectiveRoi,
                Threshold: threshold,
                CoordinateSpace: VisionMatchReport.PhysicalPixelSpace,
                MatchCount: matches.Count,
                ResultCapacity: _limits.ResultCapacity,
                ReachedResultLimit: reachedLimit,
                LimitWarning: limitWarning,
                Limits: _limits,
                Matches: matches,
                Diagnostics: diagnostics);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException ||
                                   ex.InnerException is DllNotFoundException or BadImageFormatException)
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.EnvironmentError,
                CliErrorCodes.NativeDependencyMissing,
                "native",
                null,
                $"Required native matching dependency could not be loaded (Rug.Core.dll and Windows x64 OpenCV/image runtime DLLs must sit alongside rug.exe): {ex.Message}");
        }
        catch (RugNativeException ex) when (ex.Status == RugStatus.ErrUnsupported)
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.EnvironmentError,
                CliErrorCodes.NativeDependencyMissing,
                "native",
                null,
                $"Native matching engine is unavailable (Rug.Core.dll returned ErrUnsupported/{ex.Status} in {ex.Function}; verify OpenCV-enabled x64 Rug.Core build).");
        }
        catch (RugNativeException ex) when (ex.Status == RugStatus.ErrInvalidParam && ex.Function == nameof(RugCoreNative.Rug_LoadImageFile))
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.PluginInvalid,
                CliErrorCodes.ImageInvalid,
                "image",
                fullImagePath,
                $"Target PNG image could not be decoded by OpenCV ({ex.Message}).");
        }
        catch (RugNativeException ex) when (ex.Status == RugStatus.ErrInvalidParam && ex.Function == nameof(RugCoreNative.Rug_MatchTemplate))
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.PluginInvalid,
                CliErrorCodes.TemplateInvalid,
                "template",
                fullTemplatePath,
                $"Template PNG image could not be decoded by OpenCV ({ex.Message}).");
        }
        catch (RugNativeException ex)
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.EnvironmentError,
                CliErrorCodes.NativeMatchFailed,
                "native",
                null,
                $"Native template matching failed: {ex.Message}");
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "roi")
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.PluginInvalid,
                CliErrorCodes.RoiOutOfBounds,
                "roi",
                fullImagePath,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.EnvironmentError,
                CliErrorCodes.VisionIoReadFailed,
                "read",
                null,
                ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorReport(
                query, imageDims, templateDims,
                CliExitCodes.EnvironmentError,
                CliErrorCodes.RuntimeError,
                "runtime",
                null,
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private sealed record InputCheckError(int ExitCode, string Code, string Stage, string Message);
    private sealed record InputCheckResult(byte[]? PngBytes, VisionImageDimensions? Dimensions, InputCheckError? Error);

    private static InputCheckResult ReadAndInspectPngInput(string fullPath, bool isTemplate, VisionImageLimits limits)
    {
        string label = isTemplate ? "Template" : "Target";
        string stage = isTemplate ? "template" : "image";
        string notFoundCode = isTemplate ? CliErrorCodes.TemplateFileNotFound : CliErrorCodes.ImageFileNotFound;
        string notFileCode = isTemplate ? CliErrorCodes.TemplatePathNotFile : CliErrorCodes.ImagePathNotFile;
        string invalidCode = isTemplate ? CliErrorCodes.TemplateInvalid : CliErrorCodes.ImageInvalid;
        string tooLargeCode = isTemplate ? CliErrorCodes.TemplateFileTooLarge : CliErrorCodes.ImageFileTooLarge;
        string pixelsCode = isTemplate ? CliErrorCodes.TemplatePixelsExceeded : CliErrorCodes.ImagePixelsExceeded;

        var coreLimits = new PngValidationLimits(
            limits.MaxFileBytes,
            limits.MaxDimension,
            limits.MaxDecodedPixels,
            limits.MaxDecodedFrameBytes);
        PngSnapshotResult snapshot = PngSnapshotValidator.ReadAndValidate(fullPath, label, coreLimits);
        VisionImageDimensions? dims = snapshot.Width > 0 && snapshot.Height > 0
            ? new VisionImageDimensions(snapshot.Width, snapshot.Height)
            : null;

        if (snapshot.IsValid)
            return new(snapshot.PngBytes, dims, null);

        string message = snapshot.ErrorMessage ?? $"{label} PNG validation failed.";
        return snapshot.ErrorKind switch
        {
            PngSnapshotErrorKind.PathIsDirectory => new(null, null, new(CliExitCodes.EnvironmentError, notFileCode, "read", message)),
            PngSnapshotErrorKind.FileNotFound => new(null, null, new(CliExitCodes.EnvironmentError, notFoundCode, "read", message)),
            PngSnapshotErrorKind.IoReadFailed or PngSnapshotErrorKind.InvalidPath => new(null, null, new(CliExitCodes.EnvironmentError, CliErrorCodes.VisionIoReadFailed, "read", message)),
            PngSnapshotErrorKind.FileTooLarge => new(null, dims, new(CliExitCodes.PluginInvalid, tooLargeCode, stage, message)),
            PngSnapshotErrorKind.PixelsExceeded => new(null, dims, new(CliExitCodes.PluginInvalid, pixelsCode, stage, message)),
            _ => new(null, dims, new(CliExitCodes.PluginInvalid, invalidCode, stage, message)),
        };
    }

    internal static bool TryParsePngIhdr(
        ReadOnlySpan<byte> header,
        out int width,
        out int height,
        out byte bitDepth,
        out byte colorType,
        out byte interlace,
        out string? error)
        => PngSnapshotValidator.TryParsePngIhdr(header, out width, out height, out bitDepth, out colorType, out interlace, out error);

    private static VisionRectDto ToDto(Rect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private VisionMatchReport ErrorReport(
        VisionMatchQuery query,
        VisionImageDimensions? image,
        VisionImageDimensions? template,
        int exitCode,
        string code,
        string stage,
        string? file,
        string message) =>
        new(
            VisionMatchReport.CurrentSchemaVersion,
            VisionMatchReport.CommandName,
            Ok: false,
            ExitCode: exitCode,
            Result: "Error",
            Query: query,
            Image: image,
            Template: template,
            EffectiveRoi: null,
            Threshold: query.Threshold,
            CoordinateSpace: VisionMatchReport.PhysicalPixelSpace,
            MatchCount: 0,
            ResultCapacity: _limits.ResultCapacity,
            ReachedResultLimit: false,
            LimitWarning: null,
            Limits: _limits,
            Matches: [],
            Diagnostics: [new CliDiagnostic("error", code, stage, file, null, null, message)]);
}
