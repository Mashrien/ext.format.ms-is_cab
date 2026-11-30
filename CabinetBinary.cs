using System.Buffers.Binary;
using System.Text;

namespace Mnx.Cabinets;

internal static class CabinetBinary {
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    internal static readonly Encoding Western = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    internal static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    internal static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    internal static long U64(byte[] data, int offset) => checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset, 8)));
    internal static void Put16(byte[] data, int offset, int n) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), checked((ushort)n));
    internal static void Put32(byte[] data, int offset, long n) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), checked((uint)n));
    internal static void Put64(byte[] data, int offset, long n) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), checked((ulong)n));

    internal static long End(long start, long size, long limit) {
        if (start < 0 || size < 0 || start > limit || size > limit - start) {
            throw new InvalidDataException("A cabinet record extends beyond its containing region.");
            }
        return start + size;
        }

    internal static byte[] At(Stream stream, long offset, int count) {
        End(offset, count, stream.Length);
        byte[] data = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(data);
        return data;
        }

    internal static string Name(Stream stream, long offset, long limit, Encoding encoding) {
        int step = encoding == Utf16 ? 2 : 1;
        stream.Position = offset;
        using MemoryStream text = new MemoryStream();
        while (text.Length <= 4 * PluginProtocol.MaxPathCharacters && stream.Position <= limit - step) {
            int lo = stream.ReadByte();
            int hi = step == 2 ? stream.ReadByte() : 0;
            if (lo < 0 || hi < 0) { break; }
            if ((lo | hi) == 0) { return encoding.GetString(text.GetBuffer(), 0, (int)text.Length); }
            text.WriteByte((byte)lo);
            if (step == 2) { text.WriteByte((byte)hi); }
            }
        throw new InvalidDataException("Unterminated or oversized cabinet name.");
        }
    }

internal abstract class SequentialStream : Stream {
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Length => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public abstract override int Read(Span<byte> buffer);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long length) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    }
