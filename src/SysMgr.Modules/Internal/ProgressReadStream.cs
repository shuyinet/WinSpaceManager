namespace SysMgr.Modules.Internal;

/// <summary>只读计量包装；不拥有底层流，由调用者负责释放。</summary>
internal sealed class ProgressReadStream(Stream inner, Action<long> report) : Stream
{
    private long _bytesRead;
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
    private int Track(int count) { _bytesRead += count; report(_bytesRead); return count; }
    public override int Read(byte[] buffer, int offset, int count) => Track(inner.Read(buffer, offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => Track(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => Track(await inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false));
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
