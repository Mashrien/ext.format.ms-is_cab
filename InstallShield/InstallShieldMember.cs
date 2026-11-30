using System.IO.Compression;
using System.Security.Cryptography;

namespace Mnx.Cabinets;

// Each compressed chunk is a separate raw DEFLATE stream. The MD5 covers
// the full expanded file and is verified when the caller reaches its end.
internal sealed class InstallShieldMember : SequentialStream {
    private readonly Stream _data;
    private readonly long _size;
    private readonly int _flags;
    private readonly byte[]? _expected;
    private readonly IncrementalHash? _hash;
    private readonly Action _check;
    private DeflateStream? _chunk;
    private long _position;
    private bool _verified;
    private bool _oldBlocks;

    internal InstallShieldMember(Stream data, long size, int flags, byte[]? md5, Action check, bool legacy) {
        _data = data;
        long packed = data.Length;
        _size = size;
        _flags = flags;
        _expected = md5;
        _check = check;
        if (legacy && (flags & 4) != 0 && packed >= 4) {
            Span<byte> tail = stackalloc byte[4];
            _data.Position = packed - 4;
            ReadPacked(tail);
            _oldBlocks = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tail) == 0xffff0000;
            _data.Position = 0;
            }
        if (md5 != null) { _hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5); }
        }

    public override int Read(Span<byte> target) {
        if (target.IsEmpty || _verified) { return 0; }
        _check();
        int wanted = (int)Math.Min(target.Length, _size - _position);
        int count = 0;
        if (wanted > 0) {
            if ((_flags & 4) == 0) { count = ReadPacked(target[..wanted]); }
            else {
                while (count == 0) {
                    _chunk ??= NextChunk();
                    count = _chunk.Read(target[..wanted]);
                    if (count == 0) { _chunk.Dispose(); _chunk = null; }
                    }
                }
            if (count == 0) { throw new EndOfStreamException("Incomplete InstallShield member."); }
            _position += count;
            _hash?.AppendData(target[..count]);
            }
        if (_position == _size) {
            if (_data.Position != _data.Length || (_chunk != null && _chunk.ReadByte() >= 0)) {
                throw new InvalidDataException("InstallShield entry length mismatch.");
                }
            if (_hash != null && !_hash.GetHashAndReset().AsSpan().SequenceEqual(_expected)) {
                throw new InvalidDataException("InstallShield member MD5 mismatch.");
                }
            _verified = true;
            }
        return count;
        }

    private DeflateStream NextChunk() {
        if (_oldBlocks) { return NextLegacyChunk(); }
        Span<byte> prefix = stackalloc byte[2];
        if (ReadPacked(prefix) != 2) { throw new InvalidDataException("Incomplete InstallShield compression block."); }
        int size = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(prefix);
        if (size == 0 || size > _data.Length - _data.Position) {
            throw new InvalidDataException("Invalid InstallShield chunk length or legacy unframed compression.");
            }
        byte[] packed = new byte[size];
        if (ReadPacked(packed) != size) { throw new EndOfStreamException(); }
        return new DeflateStream(new MemoryStream(packed, false), CompressionMode.Decompress);
        }

    private DeflateStream NextLegacyChunk() {
        // Early cabinets end each independent raw stream with a sync-flush marker.
        // Read ahead in bounded blocks and put unused bytes back for the next call.
        using MemoryStream block = new MemoryStream();
        byte[] buffer = new byte[4096];
        uint marker = 0;
        while (block.Length <= 128 * 1024) {
            int count = ReadPacked(buffer);
            if (count == 0) { break; }
            for (int i = 0; i < count; i++) {
                marker = (marker << 8) | buffer[i];
                if (marker != 0x0000ffff || block.Length + i < 3) { continue; }
                long next = _data.Position - count + i + 1;
                if (next < _data.Length) {
                    Span<byte> following = new byte[1];
                    long end = _data.Position;
                    _data.Position = next; ReadPacked(following); _data.Position = end;
                    if ((following[0] & 1) != 0) { continue; }
                    }
                block.Write(buffer, 0, i + 1);
                _data.Position = next;
                // Supply the empty final DEFLATE block omitted after Z_SYNC_FLUSH.
                block.Write(new byte[] { 1, 0, 0, 255, 255 });
                return new DeflateStream(new MemoryStream(block.ToArray(), false), CompressionMode.Decompress);
                }
            block.Write(buffer, 0, count);
            }
        throw new InvalidDataException("Invalid legacy InstallShield DEFLATE block.");
        }

    private int ReadPacked(Span<byte> target) {
        long start = _data.Position;
        int length = (int)Math.Min(target.Length, _data.Length - start);
        _data.ReadExactly(target[..length]);
        if ((_flags & 2) != 0) {
            for (int i = 0; i < length; i++) {
                int value = target[i] ^ 0xd5;
                target[i] = unchecked((byte)(((value >> 2) | (value << 6)) - ((start + i) % 71)));
                }
            }
        return length;
        }

    protected override void Dispose(bool disposing) {
        if (disposing) { _chunk?.Dispose(); _hash?.Dispose(); _data.Dispose(); }
        base.Dispose(disposing);
        }
    }
