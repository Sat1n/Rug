using Rug.UI.Core.Models;
namespace Rug.Agent;

/// <summary>Reject before growing persistent JSON body beyond its scoped limit. Base64 bytes are never truncated.</summary>
internal sealed class ImageBodyStream(VlmImagePolicy? policy, VlmImage? image) : Stream
{
    private readonly MemoryStream _stream = new();
    public byte[] ToArray() => _stream.ToArray();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> bytes)
    {
        long size = checked(_stream.Length + bytes.Length);
        var rejection = policy?.Check("requestBodyBytes", size, image?.Width, image?.Height);
        if (rejection is not null) throw new VlmImageBudgetException(rejection);
        if (size > VlmImagePolicy.AbsoluteMaxRequestBodyBytes)
            throw new VlmImageBudgetException(new("requestBodyBytes", ImageBudgetOrigin.Service, size, VlmImagePolicy.AbsoluteMaxRequestBodyBytes, image?.Width, image?.Height, policy?.PolicyId, policy?.Revision));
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
