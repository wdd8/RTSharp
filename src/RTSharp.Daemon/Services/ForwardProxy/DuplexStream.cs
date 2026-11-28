namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// Joins a readable and a writable stream into one bidirectional stream
/// </summary>
public sealed class DuplexStream(Stream Reader, Stream Writer) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] Buffer, int Offset, int Count) => Reader.Read(Buffer, Offset, Count);
    public override ValueTask<int> ReadAsync(Memory<byte> Buffer, CancellationToken CancellationToken = default) => Reader.ReadAsync(Buffer, CancellationToken);
    public override Task<int> ReadAsync(byte[] Buffer, int Offset, int Count, CancellationToken CancellationToken) => Reader.ReadAsync(Buffer, Offset, Count, CancellationToken);

    public override void Write(byte[] Buffer, int Offset, int Count) => Writer.Write(Buffer, Offset, Count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> Buffer, CancellationToken CancellationToken = default) => Writer.WriteAsync(Buffer, CancellationToken);
    public override Task WriteAsync(byte[] Buffer, int Offset, int Count, CancellationToken CancellationToken) => Writer.WriteAsync(Buffer, Offset, Count, CancellationToken);

    public override void Flush() => Writer.Flush();
    public override Task FlushAsync(CancellationToken CancellationToken) => Writer.FlushAsync(CancellationToken);

    public override long Seek(long Offset, SeekOrigin Origin) => throw new NotSupportedException();
    public override void SetLength(long Value) => throw new NotSupportedException();

    protected override void Dispose(bool Disposing)
    {
        if (Disposing) {
            Reader.Dispose();
            Writer.Dispose();
        }
        base.Dispose(Disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await Reader.DisposeAsync();
        await Writer.DisposeAsync();
        await base.DisposeAsync();
    }
}
