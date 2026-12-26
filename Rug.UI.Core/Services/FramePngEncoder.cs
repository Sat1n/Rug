#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>
/// Pure-managed BGRA8 frame cloning, physical-pixel ROI cropping, lossless 8-bit RGBA PNG encoding,
/// and atomic file writing shared by anomaly logging and DevTools freeze-frame export.
/// </summary>
public static class FramePngEncoder
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static void ValidateFrame(CapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Pixels is null || frame.Width <= 0 || frame.Height <= 0 ||
            frame.Stride < checked(frame.Width * 4) ||
            frame.Pixels.Length < checked(frame.Stride * frame.Height))
        {
            throw new ArgumentException("Capture frame has invalid BGRA dimensions or buffer length.", nameof(frame));
        }
    }

    public static CapturedFrame CloneFrame(CapturedFrame frame)
    {
        ValidateFrame(frame);
        int byteCount = checked(frame.Stride * frame.Height);
        byte[] copy = new byte[byteCount];
        Buffer.BlockCopy(frame.Pixels, 0, copy, 0, byteCount);
        return new CapturedFrame(copy, frame.Width, frame.Height, frame.Stride)
        {
            CaptureFacts = frame.CaptureFacts,
            NativeCaptureFacts = frame.NativeCaptureFacts,
        };
    }

    public static CapturedFrame Crop(CapturedFrame frame, Rect roi)
    {
        ValidateFrame(frame);
        if (roi.Width <= 0 || roi.Height <= 0 ||
            roi.X < 0 || roi.Y < 0 ||
            (long)roi.X + roi.Width > frame.Width ||
            (long)roi.Y + roi.Height > frame.Height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(roi),
                $"ROI ({roi.X},{roi.Y},{roi.Width},{roi.Height}) is outside frame bounds ({frame.Width}x{frame.Height}).");
        }

        int dstStride = checked(roi.Width * 4);
        byte[] dst = new byte[checked(dstStride * roi.Height)];
        for (int y = 0; y < roi.Height; y++)
        {
            int srcOffset = checked((roi.Y + y) * frame.Stride + roi.X * 4);
            int dstOffset = checked(y * dstStride);
            Buffer.BlockCopy(frame.Pixels, srcOffset, dst, dstOffset, dstStride);
        }

        return new CapturedFrame(dst, roi.Width, roi.Height, dstStride);
    }

    public static byte[] EncodePng(CapturedFrame frame, VlmImagePolicy? policy = null, Action? check = null)
    {
        ValidateFrame(frame);

        using var raw = new MemoryStream(checked((frame.Width * 4 + 1) * frame.Height));
        for (int y = 0; y < frame.Height; y++)
        {
            check?.Invoke();
            raw.WriteByte(0); // PNG filter: none
            int offset = y * frame.Stride;
            for (int x = 0; x < frame.Width; x++)
            {
                int pixel = offset + x * 4;
                raw.WriteByte(frame.Pixels[pixel + 2]);
                raw.WriteByte(frame.Pixels[pixel + 1]);
                raw.WriteByte(frame.Pixels[pixel]);
                raw.WriteByte(frame.Pixels[pixel + 3]);
            }
        }

        using var compressed = new PngBudgetStream(policy, frame.Width, frame.Height);
        raw.Position = 0;
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.WriteTo(zlib);
        }

        using var output = new MemoryStream();
        output.Write(PngSignature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, frame.Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], frame.Height);
        header[8] = 8; // bits per channel
        header[9] = 6; // RGBA
        WriteChunk(output, "IHDR"u8, header);
        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    public static async Task WritePngAtomicallyAsync(
        string path,
        CapturedFrame frame,
        Rect? roi = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateFrame(frame);

        CapturedFrame target = roi is { } cropRect ? Crop(frame, cropRect) : frame;
        byte[] png = EncodePng(target, check: cancellationToken.ThrowIfCancellationRequested);

        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, png, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
                // Best-effort temp cleanup; never mask the primary write error.
            }
        }
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(data);
        uint crc = 0xffffffff;
        foreach (byte value in type) crc = UpdateCrc(crc, value);
        foreach (byte value in data) crc = UpdateCrc(crc, value);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        stream.Write(number);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        }
        return crc;
    }
}
