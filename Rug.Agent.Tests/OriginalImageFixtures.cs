using System.Buffers.Binary;
using System.IO.Compression;
using Rug.UI.Core.Models;

// Synthetic fixtures only. Decoder supports precisely this fixture's filter0 RGBA PNG.
internal static class OriginalImageFixtures
{
    /// <summary>@shape result: owned BGRA width*height plus explicit row padding, seed1729.
    /// @source tests: OriginalImageTests.cs#class:OriginalImageTests</summary>
    internal static CapturedFrame Frame(int width, int height, bool noise = false, int padding = 0)
    {
        int stride = checked(width * 4 + padding); var pixels = new byte[checked(stride * height)];
        if (noise) new Random(1729).NextBytes(pixels);
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        { int i = y * stride + x * 4; if (!noise) { pixels[i] = 35; pixels[i + 1] = 190; pixels[i + 2] = 70; } pixels[i + 3] = 255; }
        return new(pixels, width, height, stride);
    }
    /// <summary>@shape BGRA input -> filter0 RGBA PNG with identical logical pixels/dimensions.
    /// @source fixture: OriginalImageFixtures.cs#class:OriginalImageFixtures</summary>
    internal static byte[] Png(CapturedFrame frame)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < frame.Height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < frame.Width; x++)
            { int i = y * frame.Stride + x * 4; raw.WriteByte(frame.Pixels[i + 2]); raw.WriteByte(frame.Pixels[i + 1]); raw.WriteByte(frame.Pixels[i]); raw.WriteByte(frame.Pixels[i + 3]); }
        }
        using var compressed = new MemoryStream(); raw.Position = 0;
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true)) raw.CopyTo(z);
        using var output = new MemoryStream(); output.Write(new byte[] {137,80,78,71,13,10,26,10});
        byte[] header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, frame.Width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), frame.Height); header[8] = 8; header[9] = 6;
        Chunk(output, "IHDR"u8, header); Chunk(output, "IDAT"u8, compressed.ToArray()); Chunk(output, "IEND"u8, []); return output.ToArray();
    }
    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> n = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(n, data.Length); output.Write(n); output.Write(type); output.Write(data);
        uint crc = 0xffffffff;
        foreach (byte b in type) crc = Crc(crc, b); foreach (byte b in data) crc = Crc(crc, b);
        BinaryPrimitives.WriteUInt32BigEndian(n, ~crc); output.Write(n);
    }
    private static uint Crc(uint crc, byte b) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1; return crc; }
    /// <summary>@shape actual received PNG -> per-pixel comparison, including original dimensions.
    /// @source transport: OriginalImageTests.cs#class:OriginalImageTests</summary>
    internal static bool SamePixels(byte[] png, CapturedFrame source)
    {
        if (!png.AsSpan(0,8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != source.Width || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != source.Height) return false;
        using var compressed = new MemoryStream();
        for (int i = 8; i < png.Length;)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(i));
            if (png.AsSpan(i+4,4).SequenceEqual("IDAT"u8)) compressed.Write(png, i+8, n);
            i = checked(i + n + 12);
        }
        compressed.Position = 0; using var z = new ZLibStream(compressed, CompressionMode.Decompress); using var raw = new MemoryStream(); z.CopyTo(raw); byte[] bytes = raw.ToArray();
        if (bytes.Length != (source.Width * 4 + 1) * source.Height) return false;
        for (int y = 0; y < source.Height; y++)
        {
            int row = y * (source.Width * 4 + 1); if (bytes[row] != 0) return false;
            for (int x = 0; x < source.Width; x++)
            {
                int dst = row+1+x*4, src = y*source.Stride+x*4;
                if (bytes[dst] != source.Pixels[src+2] || bytes[dst+1] != source.Pixels[src+1] || bytes[dst+2] != source.Pixels[src] || bytes[dst+3] != source.Pixels[src+3]) return false;
            }
        }
        return true;
    }
}
