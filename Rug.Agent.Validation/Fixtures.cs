using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Rug.UI.Core.Models;

namespace Rug.Agent.Validation;

internal sealed record Fixture(string Id, int Seed, int Width, int Height, string Sha256,
    string Color, string Shape, VlmImage Image);
internal static class Fixtures
{
    internal static Fixture Create(int index, string directory)
    {
        const int width = 512, height = 512, seed = 1729;
        var random = new Random(seed + index); int cx = (index == 0 ? 180 : 332) + random.Next(-8, 9), cy = 256;
        byte[] raw = new byte[(width * 4 + 1) * height];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int at = y * (width * 4 + 1) + 1 + x * 4;
            bool colored = index == 0 ? (x-cx)*(x-cx)+(y-cy)*(y-cy) <= 100*100 : Math.Abs(x-cx) <= 100 && Math.Abs(y-cy) <= 100;
            raw[at] = colored ? (byte)(index == 0 ? 235 : 20) : (byte)255;
            raw[at+1] = colored ? (byte)30 : (byte)255;
            raw[at+2] = colored ? (byte)(index == 0 ? 30 : 235) : (byte)255; raw[at+3] = 255;
        }
        using var png = new MemoryStream(); png.Write(new byte[] {137,80,78,71,13,10,26,10});
        byte[] header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6; Chunk(png, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, true)) zlib.Write(raw);
        Chunk(png, "IDAT", compressed.ToArray()); Chunk(png, "IEND", []);
        byte[] bytes = png.ToArray(); string id = index == 0 ? "sample-a" : "sample-b";
        File.WriteAllBytes(Path.Combine(directory, id + ".png"), bytes);
        return new(id, seed + index, width, height, Convert.ToHexString(SHA256.HashData(bytes)),
            index == 0 ? "red" : "blue", index == 0 ? "circle" : "square", new(bytes, "image/png", width, height));
    }
    private static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> n = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(n, data.Length); output.Write(n);
        byte[] name = Encoding.ASCII.GetBytes(type); output.Write(name); output.Write(data);
        uint crc = uint.MaxValue; foreach(byte b in name.Concat(data))
        { crc ^= b; for(int i=0;i<8;i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0); }
        BinaryPrimitives.WriteUInt32BigEndian(n, ~crc); output.Write(n);
    }
}

internal static class FixtureJudge
{
    internal static (bool JsonObjectValid, bool ContentCorrect) JsonObject(string? text, string? color = null, string? shape = null)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text ?? ""); var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return (false, false);
            if (root.EnumerateObject().Count() != 2) return (true, false);
            bool content = color is null ?
                root.TryGetProperty("answer", out var answer) && answer.ValueKind == System.Text.Json.JsonValueKind.Number &&
                    answer.TryGetInt32(out int n) && n == 42 && root.TryGetProperty("unit", out var unit) &&
                    unit.ValueKind == System.Text.Json.JsonValueKind.String && unit.GetString() == "count" :
                root.TryGetProperty("color", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String && c.GetString() == color &&
                    root.TryGetProperty("shape", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String && s.GetString() == shape;
            return (true, content);
        }
        catch (System.Text.Json.JsonException) { return (false, false); }
    }
}
