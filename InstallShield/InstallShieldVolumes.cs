using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal sealed class InstallShieldVolumes : Stream {
    private readonly List<(long End, SliceStream Data)> _parts = new();
    private int _part;
    private long _position;
    public override long Length => _parts.Count == 0 ? 0 : _parts[_parts.Count - 1].End;

    internal static Stream Open(Func<int, FileStream> open, int first, int index, int totalFiles,
        int major, int flags, long offset, long packed, Action check) {
        bool legacy = major is 0 or 5;
        FileStream file = open(first);
        byte[] header = At(file, 20, legacy ? 40 : 64);
        while (legacy && index > U32(header, 12)) {
            check();
            file = open(++first);
            header = At(file, 20, 40);
            }
        bool compressed = (flags & 4) != 0;
        bool split = (flags & 1) != 0;
        if (major == 5) {
            if (index < totalFiles - 1 && index == U32(header, 12) && U32(header, 36) != packed) { split = true; }
            if (index > 0 && index == U32(header, 8) && U32(header, 24) != packed) { split = true; }
            }
        if (!split) { return new SliceStream(file, offset, packed); }

        InstallShieldVolumes chain = new();
        while (chain.Length < packed) {
            check();
            int stride = legacy ? 4 : 8;
            int slot;
            if (index == U32(header, 12) && U32(header, 16 + 3 * stride) is not (0 or 0x7fffffff)) {
                slot = 16 + 3 * stride;
                }
            else if (index == U32(header, 8)) { slot = 16; }
            else { throw new InvalidDataException("InstallShield volume has no continuation for the selected file."); }
            long Field(int n) => legacy ? U32(header, slot + n * stride) : U64(header, slot + n * stride);
            long count = Field(compressed ? 2 : 1);
            if (count <= 0 || count > packed - chain.Length) { throw new InvalidDataException("Invalid InstallShield continuation length."); }
            chain._parts.Add((chain.Length + count, new SliceStream(file, Field(0), count)));
            if (chain.Length < packed) {
                file = open(++first); header = At(file, 20, legacy ? 40 : 64);
                }
            }
        return chain;
        }

    public override long Position {
        get => _position;
        set {
            End(0, value, Length);
            if (value < _position) { _part = 0; }
            while (_part < _parts.Count && value >= _parts[_part].End) { _part++; }
            _position = value;
            }
        }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> output) {
        if (_part == _parts.Count || output.IsEmpty) { return 0; }
        SliceStream slice = _parts[_part].Data;
        slice.Position = _position - (_parts[_part].End - slice.Length);
        int used = slice.Read(output); Position = _position + used;
        return used;
        }
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => true;
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch {
        SeekOrigin.Begin => offset, SeekOrigin.Current => checked(Position + offset),
        SeekOrigin.End => checked(Length + offset), _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
    public override void Flush() { }
    public override void SetLength(long length) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
