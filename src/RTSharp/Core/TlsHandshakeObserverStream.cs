using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;

namespace RTSharp.Core;

public sealed class TlsHandshakeObserverStream(Stream Inner, Action<TlsCipherSuite> OnCipherSuite, Action<string> OnKeyExchange) : Stream
{
    const byte RECORD_HANDSHAKE = 22;
    const byte HANDSHAKE_SERVER_HELLO = 2;
    const ushort EXTENSION_KEY_SHARE = 51;
    const int MAX_OBSERVED_BYTES = 64 * 1024;

    bool HandshakeWritten;
    bool Done;

    readonly ArrayBufferWriter<byte> Records = new();
    int RecordsOffset;
    readonly ArrayBufferWriter<byte> Handshake = new();

    void OnWrite(ReadOnlySpan<byte> Data)
    {
        if (!HandshakeWritten && Data.Length != 0 && Data[0] == RECORD_HANDSHAKE)
            HandshakeWritten = true;
    }

    // Observing never affects the connection: any failure, including in the callbacks, only stops observing
    void OnRead(ReadOnlySpan<byte> Data)
    {
        if (!HandshakeWritten || Done || Data.IsEmpty)
            return;

        try {
            Records.Write(Data);
            if (Records.WrittenCount > MAX_OBSERVED_BYTES) {
                Done = true;
                return;
            }

            while (true) {
                var record = Records.WrittenSpan[RecordsOffset..];
                if (record.Length < 5)
                    return;

                var length = BinaryPrimitives.ReadUInt16BigEndian(record[3..]);
                if (record.Length < 5 + length)
                    return;

                // Alert: the handshake failed before a ServerHello
                if (record[0] != RECORD_HANDSHAKE) {
                    Done = true;
                    return;
                }

                Handshake.Write(record.Slice(5, length));
                RecordsOffset += 5 + length;

                var message = Handshake.WrittenSpan;
                if (message.Length >= 4 && message.Length >= 4 + ((message[1] << 16) | (message[2] << 8) | message[3]))
                    break;
            }

            // ServerHello / HelloRetryRequest
            Done = true;

            var hello = Handshake.WrittenSpan;
            if (hello[0] != HANDSHAKE_SERVER_HELLO)
                return;

            var body = hello.Slice(4, (hello[1] << 16) | (hello[2] << 8) | hello[3]);

            // ServerHello: legacy_version (2) -> random (32) -> session_id (1 + length) -> cipher_suite (2) -> compression_method (1) -> extensions (2 + length)
            var offset = 2 + 32;
            offset += 1 + body[offset];
            var cipherSuite = (TlsCipherSuite)BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            offset += 2 + 1;

            ushort? group = null;
            var extensions = body.Slice(offset + 2, BinaryPrimitives.ReadUInt16BigEndian(body[offset..]));
            while (extensions.Length >= 4) {
                var type = BinaryPrimitives.ReadUInt16BigEndian(extensions);
                var data = extensions.Slice(4, BinaryPrimitives.ReadUInt16BigEndian(extensions[2..]));
                extensions = extensions[(4 + data.Length)..];

                if (type == EXTENSION_KEY_SHARE) {
                    group = BinaryPrimitives.ReadUInt16BigEndian(data);
                    break;
                }
            }

            OnCipherSuite(cipherSuite);
            if (group != null)
                OnKeyExchange(GroupName(group.Value));
        } catch {
            Done = true;
        }
    }

    // IANA TLS Supported Groups registry
    static string GroupName(ushort Group) => Group switch {
        0x0017 => "secp256r1",
        0x0018 => "secp384r1",
        0x0019 => "secp521r1",
        0x001D => "X25519",
        0x001E => "X448",
        0x001F => "brainpoolP256r1tls13",
        0x0020 => "brainpoolP384r1tls13",
        0x0021 => "brainpoolP512r1tls13",
        0x0100 => "ffdhe2048",
        0x0101 => "ffdhe3072",
        0x0102 => "ffdhe4096",
        0x0103 => "ffdhe6144",
        0x0104 => "ffdhe8192",
        0x0200 => "MLKEM512",
        0x0201 => "MLKEM768",
        0x0202 => "MLKEM1024",
        0x11EB => "SecP256r1MLKEM768",
        0x11EC => "X25519MLKEM768",
        0x11ED => "SecP384r1MLKEM1024",
        _ => $"0x{Group:X4}"
    };

    public override int Read(Span<byte> buffer)
    {
        var read = Inner.Read(buffer);
        OnRead(buffer[..read]);
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await Inner.ReadAsync(buffer, cancellationToken);
        OnRead(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        OnWrite(buffer);
        Inner.Write(buffer);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        OnWrite(buffer.Span);
        return Inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => Inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);

    public override bool CanRead => Inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => Inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Inner.Dispose();
        base.Dispose(disposing);
    }
}
