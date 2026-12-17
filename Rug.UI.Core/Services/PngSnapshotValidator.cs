#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;

namespace Rug.UI.Core.Services;

/// <summary>Bounded input limits for managed PNG pre-validation (shared by CLI and DevTools).</summary>
public sealed record PngValidationLimits(
    long MaxFileBytes,
    int MaxDimension,
    long MaxDecodedPixels,
    long MaxDecodedFrameBytes)
{
    public const long DefaultMaxFileBytes = 16L * 1024 * 1024;
    public const int DefaultMaxDimension = 8192;
    public const long DefaultMaxDecodedPixels = 16L * 1024 * 1024;
    public const long DefaultMaxDecodedFrameBytes = 64L * 1024 * 1024;

    public static PngValidationLimits Default { get; } = new(
        DefaultMaxFileBytes,
        DefaultMaxDimension,
        DefaultMaxDecodedPixels,
        DefaultMaxDecodedFrameBytes);
}

public enum PngSnapshotErrorKind
{
    None = 0,
    InvalidPath,
    PathIsDirectory,
    FileNotFound,
    IoReadFailed,
    FileTooLarge,
    InvalidPng,
    PixelsExceeded,
}

public sealed record PngSnapshotResult(
    byte[]? PngBytes,
    int Width,
    int Height,
    PngSnapshotErrorKind ErrorKind,
    string? ErrorMessage)
{
    public bool IsValid => ErrorKind == PngSnapshotErrorKind.None && PngBytes is not null && Width > 0 && Height > 0;
}

/// <summary>
/// Single-read bounded PNG file loader and structural validator shared by Rug.Cli (5A-03) and
/// DevTools template matching (5B-02). Validates signature, IHDR CRC/fields, pixel budget,
/// chunk ordering/CRCs through IEND, and IDAT zlib stream including every scanline filter byte
/// before native OpenCV/libpng ever sees the bytes.
/// </summary>
public static class PngSnapshotValidator
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static PngSnapshotResult ReadAndValidate(
        string path,
        string label = "Template",
        PngValidationLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        PngValidationLimits effective = limits ?? PngValidationLimits.Default;

        if (string.IsNullOrWhiteSpace(path))
            return new(null, 0, 0, PngSnapshotErrorKind.InvalidPath, $"{label} image path cannot be empty.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(null, 0, 0, PngSnapshotErrorKind.InvalidPath, $"Invalid file path: {ex.Message}");
        }

        if (Directory.Exists(fullPath))
            return new(null, 0, 0, PngSnapshotErrorKind.PathIsDirectory, $"{label} image path points to a directory, not a PNG file.");

        if (!File.Exists(fullPath))
            return new(null, 0, 0, PngSnapshotErrorKind.FileNotFound, $"{label} image file does not exist.");

        byte[] pngBytes;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.CanSeek && stream.Length > effective.MaxFileBytes)
            {
                return new(null, 0, 0, PngSnapshotErrorKind.FileTooLarge,
                    $"{label} PNG file size ({stream.Length} bytes) exceeds limit ({effective.MaxFileBytes} bytes).");
            }

            using var ms = new MemoryStream();
            byte[] buffer = new byte[16384];
            long totalRead = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalRead += read;
                if (totalRead > effective.MaxFileBytes)
                {
                    return new(null, 0, 0, PngSnapshotErrorKind.FileTooLarge,
                        $"{label} PNG file size exceeds limit ({effective.MaxFileBytes} bytes).");
                }
                ms.Write(buffer, 0, read);
            }

            if (totalRead == 0)
                return new(null, 0, 0, PngSnapshotErrorKind.InvalidPng, $"{label} PNG file is empty.");

            pngBytes = ms.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, 0, 0, PngSnapshotErrorKind.IoReadFailed,
                $"Failed to read {label.ToLowerInvariant()} PNG file: {ex.Message}");
        }

        return ValidateBytes(pngBytes, label, effective, cancellationToken);
    }

    public static PngSnapshotResult ValidateBytes(
        byte[] pngBytes,
        string label = "Template",
        PngValidationLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        PngValidationLimits effective = limits ?? PngValidationLimits.Default;

        if (pngBytes.Length == 0)
            return new(null, 0, 0, PngSnapshotErrorKind.InvalidPng, $"{label} PNG file is empty.");
        if (pngBytes.Length > effective.MaxFileBytes)
        {
            return new(null, 0, 0, PngSnapshotErrorKind.FileTooLarge,
                $"{label} PNG file size ({pngBytes.Length} bytes) exceeds limit ({effective.MaxFileBytes} bytes).");
        }

        string? reason = null;
        if (pngBytes.Length < 33 || !TryParsePngIhdr(pngBytes.AsSpan(0, 33), out int width, out int height,
            out byte bitDepth, out byte colorType, out byte interlace, out reason))
        {
            return new(null, 0, 0, PngSnapshotErrorKind.InvalidPng,
                $"{label} file is not a valid PNG: {reason ?? "truncated header"}.");
        }

        long pixels = (long)width * height;
        long bgraBytes = pixels * 4L;
        if (width > effective.MaxDimension || height > effective.MaxDimension ||
            pixels > effective.MaxDecodedPixels || bgraBytes > effective.MaxDecodedFrameBytes)
        {
            return new(null, width, height, PngSnapshotErrorKind.PixelsExceeded,
                $"{label} PNG dimensions ({width}x{height} = {pixels} pixels, {bgraBytes} BGRA bytes) exceed limits (maxDimension={effective.MaxDimension}, maxDecodedPixels={effective.MaxDecodedPixels}, maxDecodedFrameBytes={effective.MaxDecodedFrameBytes}).");
        }

        if (!TryValidatePngPayload(pngBytes, width, height, bitDepth, colorType, interlace, cancellationToken, out string? payloadReason))
        {
            return new(null, width, height, PngSnapshotErrorKind.InvalidPng,
                $"{label} PNG payload is corrupt: {payloadReason}.");
        }

        return new(pngBytes, width, height, PngSnapshotErrorKind.None, null);
    }

    /// <summary>
    /// Verifies that a previously validated PNG has non-zero variance in its 8-bit RGB color channels
    /// (matching OpenCV cv::IMREAD_COLOR / TM_CCOEFF_NORMED, which ignores Alpha). Rejects 1x1,
    /// all-black, all-white, solid-color, and alpha-only-varying templates without touching disk.
    /// </summary>
    public static bool HasNonZeroColorVariance(byte[] pngBytes, out string? error)
    {
        error = null;
        if (pngBytes.Length < 33) { error = "PNG shorter than IHDR"; return false; }
        int width = (int)BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(16, 4));
        int height = (int)BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(20, 4));
        byte bitDepth = pngBytes[24];
        byte colorType = pngBytes[25];
        byte interlace = pngBytes[28];
        if (width <= 0 || height <= 0) { error = "invalid PNG dimensions"; return false; }

        using var idat = new MemoryStream();
        byte[]? palette = null;
        int offset = 33;
        while (offset + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(offset, 4));
            if (len > int.MaxValue || (long)len > pngBytes.Length - offset - 12) { error = "truncated PNG chunk"; return false; }
            ReadOnlySpan<byte> type = pngBytes.AsSpan(offset + 4, 4);
            int dataOffset = offset + 8;
            int dataLen = (int)len;
            if (type.SequenceEqual("PLTE"u8))
            {
                palette = new byte[dataLen];
                Buffer.BlockCopy(pngBytes, dataOffset, palette, 0, dataLen);
            }
            else if (type.SequenceEqual("IDAT"u8) && dataLen > 0)
            {
                idat.Write(pngBytes, dataOffset, dataLen);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            offset = dataOffset + dataLen + 4;
        }

        if (colorType == 3 && palette is null) { error = "missing PLTE"; return false; }

        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0) { error = "unsupported colorType"; return false; }
        int bpp = Math.Max(1, (channels * bitDepth) / 8);

        var passes = BuildScanlinePasses(width, height, bitDepth, colorType, interlace, out _);
        idat.Position = 0;
        bool hasFirst = false;
        byte r0 = 0, g0 = 0, b0 = 0;

        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
        }

        static byte ScaleSubByte(int sample, int bits) => bits switch
        {
            1 => sample == 0 ? (byte)0 : (byte)255,
            2 => (byte)(sample * 85),
            4 => (byte)(sample * 17),
            _ => (byte)sample
        };

        using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
        foreach (var pass in passes)
        {
            int rowDataBytes = checked((int)(pass.RowStride - 1));
            byte[] prev = new byte[rowDataBytes];
            byte[] curr = new byte[rowDataBytes];
            byte[] filterBuf = new byte[1];
            int pixelCount = pass.PixelWidth;

            for (int row = 0; row < pass.RowCount; row++)
            {
                zlib.ReadExactly(filterBuf, 0, 1);
                zlib.ReadExactly(curr, 0, rowDataBytes);
                byte filter = filterBuf[0];
                switch (filter)
                {
                    case 0: break;
                    case 1:
                        for (int i = bpp; i < rowDataBytes; i++) curr[i] = unchecked((byte)(curr[i] + curr[i - bpp]));
                        break;
                    case 2:
                        for (int i = 0; i < rowDataBytes; i++) curr[i] = unchecked((byte)(curr[i] + prev[i]));
                        break;
                    case 3:
                        for (int i = 0; i < rowDataBytes; i++)
                        {
                            byte left = i >= bpp ? curr[i - bpp] : (byte)0;
                            curr[i] = unchecked((byte)(curr[i] + ((left + prev[i]) >> 1)));
                        }
                        break;
                    case 4:
                        for (int i = 0; i < rowDataBytes; i++)
                        {
                            byte left = i >= bpp ? curr[i - bpp] : (byte)0;
                            byte up = prev[i];
                            byte upLeft = i >= bpp ? prev[i - bpp] : (byte)0;
                            curr[i] = unchecked((byte)(curr[i] + Paeth(left, up, upLeft)));
                        }
                        break;
                    default:
                        error = $"invalid filter {filter}";
                        return false;
                }

                for (int x = 0; x < pixelCount; x++)
                {
                    byte r, g, b;
                    switch (colorType)
                    {
                        case 0: // Grayscale
                            if (bitDepth < 8)
                            {
                                int bitPos = x * bitDepth;
                                int shift = 8 - bitDepth - (bitPos & 7);
                                int sample = (curr[bitPos >> 3] >> shift) & ((1 << bitDepth) - 1);
                                r = g = b = ScaleSubByte(sample, bitDepth);
                            }
                            else
                            {
                                int off = x * (bitDepth / 8);
                                r = g = b = curr[off];
                            }
                            break;
                        case 2: // RGB
                        {
                            int step = bitDepth / 8;
                            int off = x * 3 * step;
                            r = curr[off]; g = curr[off + step]; b = curr[off + 2 * step];
                            break;
                        }
                        case 3: // Indexed palette
                        {
                            int idx;
                            if (bitDepth < 8)
                            {
                                int bitPos = x * bitDepth;
                                int shift = 8 - bitDepth - (bitPos & 7);
                                idx = (curr[bitPos >> 3] >> shift) & ((1 << bitDepth) - 1);
                            }
                            else
                            {
                                idx = curr[x];
                            }
                            int pOff = idx * 3;
                            if (pOff + 2 >= palette!.Length) { error = "palette index out of bounds"; return false; }
                            r = palette[pOff]; g = palette[pOff + 1]; b = palette[pOff + 2];
                            break;
                        }
                        case 4: // Grayscale + Alpha (ignore Alpha, matching IMREAD_COLOR)
                        {
                            int step = bitDepth / 8;
                            int off = x * 2 * step;
                            r = g = b = curr[off];
                            break;
                        }
                        case 6: // RGBA (ignore Alpha, matching IMREAD_COLOR)
                        {
                            int step = bitDepth / 8;
                            int off = x * 4 * step;
                            r = curr[off]; g = curr[off + step]; b = curr[off + 2 * step];
                            break;
                        }
                        default:
                            error = "unsupported colorType";
                            return false;
                    }

                    if (!hasFirst)
                    {
                        hasFirst = true; r0 = r; g0 = g; b0 = b;
                    }
                    else if (r != r0 || g != g0 || b != b0)
                    {
                        return true;
                    }
                }
                Buffer.BlockCopy(curr, 0, prev, 0, rowDataBytes);
            }
        }

        error = $"template has zero color variance in RGB channels (constant RGB=({r0},{g0},{b0}))";
        return false;
    }

    public static bool TryParsePngIhdr(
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
        byte[] pngBytes,
        int width,
        int height,
        byte bitDepth,
        byte colorType,
        byte interlace,
        CancellationToken cancellationToken,
        out string? error)
    {
        error = null;
        using var idat = new MemoryStream();
        int offset = 33;
        bool sawIend = false;
        bool sawPlte = false;
        bool sawTrns = false;
        bool sawIdat = false;
        bool prevWasIdat = false;
        int paletteEntries = 0;

        while (offset < pngBytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pngBytes.Length - offset < 12)
            {
                error = "truncated PNG chunk header";
                return false;
            }

            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(offset, 4));
            if (len > int.MaxValue || (long)len > pngBytes.Length - offset - 12)
            {
                error = "PNG chunk length exceeds file bounds";
                return false;
            }

            ReadOnlySpan<byte> chunkType = pngBytes.AsSpan(offset + 4, 4);
            for (int i = 0; i < 4; i++)
            {
                byte c = chunkType[i];
                if (!((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'a' && c <= (byte)'z')))
                {
                    error = "invalid non-ASCII PNG chunk type";
                    return false;
                }
            }

            int dataOffset = offset + 8;
            int dataLen = (int)len;
            uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(dataOffset + dataLen, 4));
            uint actualCrc = ComputeCrc32(pngBytes.AsSpan(offset + 4, 4 + dataLen));
            if (actualCrc != expectedCrc)
            {
                error = "PNG chunk CRC-32 mismatch";
                return false;
            }

            bool isIhdr = chunkType.SequenceEqual("IHDR"u8);
            bool isPlte = chunkType.SequenceEqual("PLTE"u8);
            bool isTrns = chunkType.SequenceEqual("tRNS"u8);
            bool isIdat = chunkType.SequenceEqual("IDAT"u8);
            bool isIend = chunkType.SequenceEqual("IEND"u8);

            if (isIhdr)
            {
                error = "duplicate IHDR chunk";
                return false;
            }

            if (isPlte)
            {
                if (sawPlte || sawIdat || colorType is 0 or 4)
                {
                    error = "misplaced or duplicate PLTE chunk";
                    return false;
                }
                if (dataLen == 0 || dataLen > 768 || (dataLen % 3) != 0)
                {
                    error = $"invalid PLTE chunk length {dataLen}";
                    return false;
                }
                sawPlte = true;
                paletteEntries = dataLen / 3;
            }

            if (isTrns)
            {
                if (sawTrns || sawIdat || colorType is 4 or 6)
                {
                    error = "misplaced or duplicate tRNS chunk";
                    return false;
                }
                bool validTrns = colorType switch
                {
                    0 => dataLen == 2,
                    2 => dataLen == 6,
                    3 => sawPlte && dataLen > 0 && dataLen <= paletteEntries,
                    _ => false
                };
                if (!validTrns)
                {
                    error = $"invalid tRNS chunk length {dataLen} for colorType {colorType}";
                    return false;
                }
                sawTrns = true;
            }

            if (isIdat)
            {
                if (sawIdat && !prevWasIdat)
                {
                    error = "non-consecutive IDAT chunks";
                    return false;
                }
                sawIdat = true;
                prevWasIdat = true;
                if (dataLen > 0)
                    idat.Write(pngBytes, dataOffset, dataLen);
            }
            else
            {
                prevWasIdat = false;
            }

            offset = dataOffset + dataLen + 4;

            if (isIend)
            {
                if (dataLen != 0)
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

        var passes = BuildScanlinePasses(width, height, bitDepth, colorType, interlace, out long expectedRawBytes);
        idat.Position = 0;
        byte[] scratch = new byte[8192];
        try
        {
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
            long decompressed = 0;
            int passIdx = 0;
            int passRow = 0;
            long posInRow = 0;
            int read;
            while ((read = zlib.Read(scratch, 0, scratch.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                decompressed += read;
                if (decompressed > expectedRawBytes)
                {
                    error = $"IDAT decompressed stream exceeds expected {expectedRawBytes} bytes";
                    return false;
                }

                int idx = 0;
                while (idx < read)
                {
                    if (passIdx >= passes.Count)
                    {
                        error = "unexpected trailing scanline bytes";
                        return false;
                    }

                    (long rowStride, int rowCount, _) = passes[passIdx];
                    if (posInRow == 0)
                    {
                        byte filterType = scratch[idx];
                        if (filterType > 4)
                        {
                            error = $"invalid PNG scanline filter type {filterType} at pass {passIdx + 1} row {passRow}";
                            return false;
                        }
                        posInRow = 1;
                        idx++;
                    }
                    else
                    {
                        long remainingInRow = rowStride - posInRow;
                        int step = (int)Math.Min(remainingInRow, read - idx);
                        posInRow += step;
                        idx += step;
                    }

                    if (posInRow == rowStride)
                    {
                        posInRow = 0;
                        passRow++;
                        if (passRow == rowCount)
                        {
                            passRow = 0;
                            passIdx++;
                        }
                    }
                }
            }

            if (decompressed != expectedRawBytes)
            {
                error = $"IDAT decompressed length ({decompressed} bytes) does not match expected scanline bytes ({expectedRawBytes})";
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            error = $"invalid IDAT zlib stream ({ex.Message})";
            return false;
        }

        return true;
    }

    private static List<(long RowStride, int RowCount, int PixelWidth)> BuildScanlinePasses(
        int width, int height, byte bitDepth, byte colorType, byte interlace, out long totalBytes)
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
        var passes = new List<(long, int, int)>(interlace == 0 ? 1 : 7);
        totalBytes = 0;

        if (interlace == 0)
        {
            long rowStride = 1 + ((long)width * bitsPerPixel + 7) / 8;
            passes.Add((rowStride, height, width));
            totalBytes = height * rowStride;
            return passes;
        }

        int[] startX = [0, 4, 0, 2, 0, 1, 0];
        int[] startY = [0, 0, 4, 0, 2, 0, 1];
        int[] stepX = [8, 8, 4, 4, 2, 2, 1];
        int[] stepY = [8, 8, 8, 4, 4, 2, 2];
        for (int p = 0; p < 7; p++)
        {
            int pw = width > startX[p] ? (width - startX[p] + stepX[p] - 1) / stepX[p] : 0;
            int ph = height > startY[p] ? (height - startY[p] + stepY[p] - 1) / stepY[p] : 0;
            if (pw > 0 && ph > 0)
            {
                long rowStride = 1 + ((long)pw * bitsPerPixel + 7) / 8;
                passes.Add((rowStride, ph, pw));
                totalBytes += ph * rowStride;
            }
        }
        return passes;
    }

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

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
