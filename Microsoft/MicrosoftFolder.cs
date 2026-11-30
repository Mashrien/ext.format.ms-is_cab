using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal sealed record CabBlock(long Offset, int Stored, int Plain, uint Checksum);

// One folder shares a compression dictionary across its files. Keep the last
// sequential decoder so bulk extraction need not restart at each file.
internal sealed class MicrosoftFolder(FileStream file, int method, List<CabBlock> blocks, int length, Action check) : IDisposable {
    private FolderReader? _idle;

    internal Stream MemberStream(long offset, long size) {
        End(offset, size, length);
        FolderReader? reader = _idle;
        _idle = null;
        if (reader != null && reader.Consumed > offset) {
            reader.Dispose();
            reader = null;
            }
        reader ??= new FolderReader(file, method, blocks, length, check);
        try {
            Streams.CopyExactly(reader, Stream.Null, offset - reader.Consumed, check);
            return new FolderMember(reader, size, this);
            }
        catch {
            reader.Dispose();
            throw;
            }
        }

    private sealed class FolderMember(FolderReader reader, long remaining, MicrosoftFolder owner) : SequentialStream {
        private bool _released;
        public override int Read(Span<byte> buffer) {
            ObjectDisposedException.ThrowIf(_released, this);
            int count = reader.Read(buffer[..(int)Math.Min(remaining, buffer.Length)]);
            remaining -= count;
            return count;
            }
        protected override void Dispose(bool disposing) {
            if (disposing && !_released) {
                _released = true;
                owner._idle?.Dispose();
                owner._idle = reader;
                }
            base.Dispose(disposing);
            }
        }

    public void Dispose() { _idle?.Dispose(); _idle = null; }
    }

internal sealed unsafe class FolderReader : SequentialStream {
    private readonly FileStream _file;
    private readonly List<CabBlock> _blocks;
    private readonly int _method;
    private readonly int _length;
    private readonly Action _check;
    private readonly byte[] _block = new byte[65536 + 1];
    private int _index, _position, _available;
    private Exception? _failure;
    private nint _decoder;
    private GCHandle _self;
    internal long Consumed { get; private set; }

    internal FolderReader(FileStream file, int method, List<CabBlock> blocks, int length, Action check) {
        _file = file;
        _blocks = blocks;
        _method = method & 15;
        _length = length;
        _check = check;
        if (_method == 0) { return; }
        _self = GCHandle.Alloc(this);
        try {
            _decoder = mnxcab_open(method, length, GCHandle.ToIntPtr(_self), &ReadInput);
            if (_decoder == 0) { throw new InvalidDataException("Invalid cabinet compression parameters."); }
            }
        catch { _self.Free(); throw; }
        }

    public override int Read(Span<byte> output) {
        int count = (int)Math.Min(output.Length, _length - Consumed);
        if (count == 0) { return 0; }
        _check();
        if (_method == 0) {
            count = CopyInput(output[..count]);
            }
        else {
            fixed (byte* pointer = output) {
                if (mnxcab_read(_decoder, pointer, count) != 0 || _failure != null) {
                    if (_failure != null) { throw _failure; }
                    throw new InvalidDataException("Corrupt compressed Microsoft cabinet data.");
                    }
                }
            }
        Consumed += count;
        return count;
        }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadInput(nint state, byte* data, int count) {
        FolderReader reader = (FolderReader)GCHandle.FromIntPtr(state).Target!;
        try { return reader.CopyInput(new Span<byte>(data, count)); }
        catch (Exception error) {
            reader._failure = error;
            return -1;
            }
        }

    private int CopyInput(Span<byte> output) {
        int copied = 0;
        while (copied < output.Length) {
            if (_position == _available) {
                if (_index == _blocks.Count) { break; }
                _check();
                CabBlock block = _blocks[_index++];
                using SliceStream slice = new SliceStream(_file, block.Offset, block.Stored);
                slice.ReadExactly(_block.AsSpan(0, block.Stored));
                if (block.Checksum != 0 && MicrosoftCabinet.Checksum(_block.AsSpan(0, block.Stored), block.Plain) != block.Checksum) {
                    throw new InvalidDataException("CAB data block checksum mismatch.");
                    }
                _position = 0;
                _available = block.Stored;
                // Quantum uses a sentinel between cabinet blocks for byte alignment.
                if (_method == 2) { _block[_available++] = 0xff; }
                }
            int count = Math.Min(output.Length - copied, _available - _position);
            _block.AsSpan(_position, count).CopyTo(output[copied..]);
            _position += count;
            copied += count;
            }
        return copied;
        }

    protected override void Dispose(bool disposing) {
        if (_decoder != 0) { mnxcab_close(_decoder); _decoder = 0; }
        if (_self.IsAllocated) { _self.Free(); }
        base.Dispose(disposing);
        }

    [DllImport("mnxcabcodec", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint mnxcab_open(int method, int length, nint state, delegate* unmanaged[Cdecl]<nint, byte*, int, int> read);
    [DllImport("mnxcabcodec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mnxcab_read(nint decoder, byte* output, int length);
    [DllImport("mnxcabcodec", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mnxcab_close(nint decoder);
    }
