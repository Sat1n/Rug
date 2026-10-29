#nullable enable
using Rug.UI.Core.Models;
namespace Rug.UI.Core.Services;

/// <summary>PNG overhead is57 bytes for this encoder. Check IDAT budget before buffer growth.</summary>
internal sealed class PngBudgetStream(VlmImagePolicy? policy, int width, int height) : Stream
{
    private readonly MemoryStream _stream = new();
    public byte[] ToArray() => _stream.ToArray();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> bytes)
    {
        if (policy?.Check("encodedBytes", checked(_stream.Length + bytes.Length + 57), width, height) is {} rejected)
            throw new VlmImageBudgetException(rejected);
        _stream.Write(bytes);
    }
    protected override void Dispose(bool disposing) { if (disposing) _stream.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _stream.Length;
    public override long Position { get => _stream.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
