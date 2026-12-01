#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;

namespace Rug.Cli;

/// <summary>Offline fixed-PNG template matcher backed by Rug.UI.Core.Services.TemplateMatchService.
/// Validates PNG file size, header integrity, pixel budget and ROI bounds before invoking OpenCV.</summary>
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

    public delegate Task<TemplateMatchFileReport> MatchFileDelegate(
        string imagePath,
        string templatePath,
        Rect? roi,
        float threshold,
        CancellationToken cancellationToken);

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly MatchFileDelegate _matchFile;
    private readonly VisionImageLimits _limits;

    public VisionMatcher(MatchFileDelegate? matchFile = null, VisionImageLimits? limits = null)
    {
        _matchFile = matchFile ?? new TemplateMatchService().MatchImageFileAsync;
        _limits = limits ?? DefaultLimits;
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

        var imageCheck = InspectPngInput(fullImagePath, isTemplate: false, _limits);
        if (imageCheck.Error is { } imgErr)
            return ErrorReport(query, imageCheck.Dimensions, null, imgErr.ExitCode, imgErr.Code, imgErr.Stage, fullImagePath, imgErr.Message);

        var templateCheck = InspectPngInput(fullTemplatePath, isTemplate: true, _limits);
        if (templateCheck.Error is { } tmplErr)
            return ErrorReport(query, imageCheck.Dimensions, templateCheck.Dimensions, tmplErr.ExitCode, tmplErr.Code, tmplErr.Stage, fullTemplatePath, tmplErr.Message);

        VisionImageDimensions imageDims = imageCheck.Dimensions!;
        VisionImageDimensions templateDims = templateCheck.Dimensions!;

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
            TemplateMatchFileReport nativeReport = await _matchFile(
                fullImagePath, fullTemplatePath, roi, threshold, token).ConfigureAwait(false);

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
    private sealed record InputCheckResult(VisionImageDimensions? Dimensions, InputCheckError? Error);

    private static InputCheckResult InspectPngInput(string fullPath, bool isTemplate, VisionImageLimits limits)
    {
        string label = isTemplate ? "Template" : "Target";
        string stage = isTemplate ? "template" : "image";
        string notFoundCode = isTemplate ? CliErrorCodes.TemplateFileNotFound : CliErrorCodes.ImageFileNotFound;
        string notFileCode = isTemplate ? CliErrorCodes.TemplatePathNotFile : CliErrorCodes.ImagePathNotFile;
        string invalidCode = isTemplate ? CliErrorCodes.TemplateInvalid : CliErrorCodes.ImageInvalid;
        string tooLargeCode = isTemplate ? CliErrorCodes.TemplateFileTooLarge : CliErrorCodes.ImageFileTooLarge;
        string pixelsCode = isTemplate ? CliErrorCodes.TemplatePixelsExceeded : CliErrorCodes.ImagePixelsExceeded;

        if (Directory.Exists(fullPath))
            return new(null, new(CliExitCodes.EnvironmentError, notFileCode, "read", $"{label} image path points to a directory, not a PNG file."));

        if (!File.Exists(fullPath))
            return new(null, new(CliExitCodes.EnvironmentError, notFoundCode, "read", $"{label} image file does not exist."));

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long fileLength = stream.Length;
            if (fileLength == 0)
                return new(null, new(CliExitCodes.PluginInvalid, invalidCode, stage, $"{label} PNG file is empty."));

            if (fileLength > limits.MaxFileBytes)
                return new(null, new(CliExitCodes.PluginInvalid, tooLargeCode, stage,
                    $"{label} PNG file size ({fileLength} bytes) exceeds limit ({limits.MaxFileBytes} bytes)."));

            Span<byte> header = stackalloc byte[33];
            int totalRead = 0;
            while (totalRead < header.Length)
            {
                int read = stream.Read(header[totalRead..]);
                if (read == 0) break;
                totalRead += read;
            }

            string? reason = null;
            if (totalRead < header.Length || !TryParsePngIhdr(header, out int width, out int height, out byte bitDepth, out byte colorType, out byte interlace, out reason))
            {
                return new(null, new(CliExitCodes.PluginInvalid, invalidCode, stage,
                    $"{label} file is not a valid PNG: {reason ?? "truncated header"}."));
            }

            var dims = new VisionImageDimensions(width, height);
            long pixels = (long)width * height;
            long bgraBytes = pixels * 4L;
            if (width > limits.MaxDimension || height > limits.MaxDimension ||
                pixels > limits.MaxDecodedPixels || bgraBytes > limits.MaxDecodedFrameBytes)
            {
                return new(dims, new(CliExitCodes.PluginInvalid, pixelsCode, stage,
                    $"{label} PNG dimensions ({width}x{height} = {pixels} pixels, {bgraBytes} BGRA bytes) exceed limits (maxDimension={limits.MaxDimension}, maxDecodedPixels={limits.MaxDecodedPixels}, maxDecodedFrameBytes={limits.MaxDecodedFrameBytes})."));
            }

            // Validate remaining PNG chunks (CRC-32, IEND) and IDAT zlib stream in managed code so
            // corrupt payloads fail cleanly with empty stderr before reaching native libpng.
            if (!TryValidatePngPayload(stream, fileLength, width, height, bitDepth, colorType, interlace, out string? payloadReason))
            {
                return new(dims, new(CliExitCodes.PluginInvalid, invalidCode, stage,
                    $"{label} PNG payload is corrupt: {payloadReason}."));
            }

            return new(dims, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, new(CliExitCodes.EnvironmentError, CliErrorCodes.VisionIoReadFailed, "read",
                $"Failed to read {label.ToLowerInvariant()} PNG file: {ex.Message}"));
        }
    }

    internal static bool TryParsePngIhdr(
        ReadOnlySpan<byte> header,
        out int width,
        out int height,
        out byte bitDepth,
        out byte colorType,
        out byte interlace,
        out string? error)
    {
        width = 0;
        height = 0;
        bitDepth = 0;
        colorType = 0;
        interlace = 0;
        error = null;

        if (header.Length < 33)
        {
            error = "file is shorter than 33-byte PNG signature + IHDR";
            return false;
        }
        if (!header[..8].SequenceEqual(PngSignature))
        {
            error = "invalid PNG signature";
            return false;
        }

        uint ihdrLen = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        if (ihdrLen != 13)
        {
            error = $"unexpected IHDR length {ihdrLen}";
            return false;
        }
        if (header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
        {
            error = "first chunk is not IHDR";
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(29, 4));
        uint actualCrc = ComputeCrc32(header.Slice(12, 17));
        if (actualCrc != expectedCrc)
        {
            error = "IHDR CRC-32 mismatch";
            return false;
        }

        uint rawW = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(16, 4));
        uint rawH = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(20, 4));
        if (rawW == 0 || rawW > int.MaxValue || rawH == 0 || rawH > int.MaxValue)
        {
            error = $"invalid IHDR dimensions {rawW}x{rawH}";
            return false;
        }

        bitDepth = header[24];
        colorType = header[25];
        byte compression = header[26];
        byte filter = header[27];
        interlace = header[28];

        bool validColorDepth = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false
        };
        if (!validColorDepth || compression != 0 || filter != 0 || interlace is not (0 or 1))
        {
            error = $"unsupported or corrupt IHDR fields (bitDepth={bitDepth}, colorType={colorType}, compression={compression}, filter={filter}, interlace={interlace})";
            return false;
        }

        width = (int)rawW;
        height = (int)rawH;
        return true;
    }

    private static bool TryValidatePngPayload(
        Stream stream,
        long fileLength,
        int width,
        int height,
        byte bitDepth,
        byte colorType,
        byte interlace,
        out string? error)
    {
        error = null;
        using var idat = new MemoryStream();
        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> crcBuf = stackalloc byte[4];
        byte[] scratch = new byte[8192];
        bool sawIend = false;
        bool sawPlte = false;

        while (stream.Position < fileLength)
        {
            if (fileLength - stream.Position < 12)
            {
                error = "truncated PNG chunk header";
                return false;
            }
            if (!ReadExact(stream, chunkHeader))
            {
                error = "unexpected EOF in chunk header";
                return false;
            }
            uint len = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            if (len > int.MaxValue || len > fileLength - stream.Position - 4)
            {
                error = "PNG chunk length exceeds file bounds";
                return false;
            }

            uint crc = UpdateCrc32(0xFFFFFFFFu, chunkHeader.Slice(4, 4));
            bool isIdat = chunkHeader[4] == (byte)'I' && chunkHeader[5] == (byte)'D' && chunkHeader[6] == (byte)'A' && chunkHeader[7] == (byte)'T';
            bool isIend = chunkHeader[4] == (byte)'I' && chunkHeader[5] == (byte)'E' && chunkHeader[6] == (byte)'N' && chunkHeader[7] == (byte)'D';
            bool isPlte = chunkHeader[4] == (byte)'P' && chunkHeader[5] == (byte)'L' && chunkHeader[6] == (byte)'T' && chunkHeader[7] == (byte)'E';

            if (isPlte) sawPlte = true;

            long remaining = len;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remaining, scratch.Length);
                int read = stream.Read(scratch, 0, toRead);
                if (read <= 0)
                {
                    error = "unexpected EOF in chunk data";
                    return false;
                }
                crc = UpdateCrc32(crc, scratch.AsSpan(0, read));
                if (isIdat) idat.Write(scratch, 0, read);
                remaining -= read;
            }

            if (!ReadExact(stream, crcBuf))
            {
                error = "unexpected EOF in chunk CRC-32";
                return false;
            }
            uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(crcBuf);
            if ((crc ^ 0xFFFFFFFFu) != expectedCrc)
            {
                error = "PNG chunk CRC-32 mismatch";
                return false;
            }

            if (isIend)
            {
                if (len != 0)
                {
                    error = "non-empty IEND chunk";
                    return false;
                }
                sawIend = true;
                break;
            }
        }

        if (!sawIend)
        {
            error = "missing IEND chunk";
            return false;
        }
        if (colorType == 3 && !sawPlte)
        {
            error = "indexed-color PNG missing PLTE chunk";
            return false;
        }
        if (idat.Length == 0)
        {
            error = "missing IDAT image data";
            return false;
        }

        long expectedRawBytes = ComputeExpectedPngRawBytes(width, height, bitDepth, colorType, interlace);
        idat.Position = 0;
        try
        {
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
            long decompressed = 0;
            int read;
            while ((read = zlib.Read(scratch, 0, scratch.Length)) > 0)
            {
                decompressed += read;
                if (decompressed > expectedRawBytes)
                {
                    error = $"IDAT decompressed stream exceeds expected {expectedRawBytes} bytes";
                    return false;
                }
            }
            if (decompressed != expectedRawBytes)
            {
                error = $"IDAT decompressed length ({decompressed} bytes) does not match expected scanline bytes ({expectedRawBytes})";
                return false;
            }
        }
        catch (InvalidDataException ex)
        {
            error = $"invalid IDAT zlib stream ({ex.Message})";
            return false;
        }

        return true;
    }

    private static long ComputeExpectedPngRawBytes(int width, int height, byte bitDepth, byte colorType, byte interlace)
    {
        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => 4
        };
        int bitsPerPixel = channels * bitDepth;

        if (interlace == 0)
        {
            long rowBytes = ((long)width * bitsPerPixel + 7) / 8;
            return height * (1 + rowBytes);
        }

        // Adam7 interlace passes
        int[] startX = [0, 4, 0, 2, 0, 1, 0];
        int[] startY = [0, 0, 4, 0, 2, 0, 1];
        int[] stepX = [8, 8, 4, 4, 2, 2, 1];
        int[] stepY = [8, 8, 8, 4, 4, 2, 2];
        long total = 0;
        for (int p = 0; p < 7; p++)
        {
            int pw = width > startX[p] ? (width - startX[p] + stepX[p] - 1) / stepX[p] : 0;
            int ph = height > startY[p] ? (height - startY[p] + stepY[p] - 1) / stepY[p] : 0;
            if (pw > 0 && ph > 0)
            {
                long rowBytes = ((long)pw * bitsPerPixel + 7) / 8;
                total += ph * (1 + rowBytes);
            }
        }
        return total;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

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

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data) =>
        UpdateCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
