using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Mnx.Cabinets;

internal static class Program {
    private static void Main(string[] arguments) {
        CheckCabinetChecksum();
        CheckInstallShieldTransform();
        Console.WriteLine($"CPU parity passed (AVX2={Avx2.IsSupported}, Vector128={Vector128.IsHardwareAccelerated}).");
        if (arguments.Contains("--benchmark")) { Benchmark(); }
        }

    private static void CheckCabinetChecksum() {
        Random random = new Random(71032);
        byte[] bytes = new byte[65544];
        random.NextBytes(bytes);
        int[] lengths = Enumerable.Range(0, 145).Concat(new[] { 255, 256, 257, 4095, 4096, 4097, 32767, 32768, 65535 }).ToArray();
        foreach (int length in lengths) {
            for (int offset = 0; offset < 8; offset++) {
                foreach (int plain in new[] { 0, 1, 255, 32768, 65535 }) {
                    ReadOnlySpan<byte> data = bytes.AsSpan(offset, length);
                    if (MicrosoftCabinet.Checksum(data, plain) != ScalarChecksum(data, plain)) {
                        throw new Exception($"CAB checksum differs: length={length}, offset={offset}, plain={plain}.");
                        }
                    }
                }
            }
        // The final three bytes are packed most significant first, unlike the complete words.
        if (MicrosoftCabinet.Checksum(new byte[] { 1, 2, 3 }, 0) != 0x010200) {
            throw new Exception("CAB three-byte tail packing changed.");
            }
        }

    private static void CheckInstallShieldTransform() {
        int[] lengths = Enumerable.Range(0, 145).Concat(new[] { 255, 256, 257, 4096, 32768 }).ToArray();
        Random random = new Random(7132);
        foreach (int length in lengths) {
            byte[] packed = new byte[length];
            random.NextBytes(packed);
            long[] starts = Enumerable.Range(0, 72).Select(value => (long)value)
                .Concat(new[] { 141L, 142L, (1L << 32) + 70, long.MaxValue - length }).ToArray();
            foreach (long start in starts) {
                byte[] expected = (byte[])packed.Clone();
                ScalarDecode(expected, start);
                foreach (int readSize in new[] { Math.Max(1, length), 31, 32, 33, 71 }) {
                    using OffsetMemoryStream input = new OffsetMemoryStream(packed, start);
                    using InstallShieldMember member = new InstallShieldMember(input, length, 2, null, () => { }, false);
                    byte[] output = Enumerable.Repeat((byte)0xa5, length + 14).ToArray();
                    int position = 0;
                    while (position < length) {
                        int read = member.Read(output.AsSpan(7 + position, Math.Min(readSize, length - position)));
                        if (read == 0) { throw new Exception("InstallShield member ended early."); }
                        position += read;
                        }
                    if (!output.AsSpan(7, length).SequenceEqual(expected) ||
                        output.AsSpan(0, 7).ContainsAnyExcept((byte)0xa5) ||
                        output.AsSpan(length + 7).ContainsAnyExcept((byte)0xa5)) {
                        throw new Exception($"InstallShield transform differs: length={length}, start={start}, readSize={readSize}.");
                        }
                    if (member.Read(new byte[1]) != 0) { throw new Exception("InstallShield EOF changed."); }
                    }
                }
            }
        using MemoryStream truncated = new MemoryStream(new byte[33], false);
        using InstallShieldMember incomplete = new InstallShieldMember(truncated, 34, 2, null, () => { }, false);
        if (incomplete.Read(new byte[34]) != 33) { throw new Exception("Truncated member read length changed."); }
        try {
            _ = incomplete.Read(new byte[1]);
            throw new Exception("Truncated InstallShield member was accepted.");
            }
        catch (EndOfStreamException) { }
        }

    private static uint ScalarChecksum(ReadOnlySpan<byte> data, int plain) {
        uint checksum = (uint)data.Length | ((uint)plain << 16);
        while (data.Length >= 4) {
            checksum ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
            data = data[4..];
            }
        uint tail = 0;
        foreach (byte value in data) { tail = (tail << 8) | value; }
        return checksum ^ tail;
        }

    private static void ScalarDecode(Span<byte> data, long start) {
        for (int index = 0; index < data.Length; index++) {
            int value = data[index] ^ 0xd5;
            data[index] = unchecked((byte)(((value >> 2) | (value << 6)) - ((start + index) % 71)));
            }
        }

    private static void Benchmark() {
        byte[] data = new byte[32768];
        new Random(71).NextBytes(data);
        uint checksum = 0;
        Measure("CAB scalar", () => checksum ^= ScalarChecksum(data, 32768));
        Measure("CAB current", () => checksum ^= MicrosoftCabinet.Checksum(data, 32768));
        Measure("InstallShield scalar", () => ScalarDecode(data, 70));
        Measure("InstallShield stream", () => {
            using OffsetMemoryStream input = new OffsetMemoryStream(data, 70);
            using InstallShieldMember member = new InstallShieldMember(input, data.Length, 2, null, () => { }, false);
            if (member.Read(data) != data.Length) { throw new Exception("Benchmark member ended early."); }
            });
        GC.KeepAlive(checksum);
        }

    private static void Measure(string name, Action operation) {
        for (int index = 0; index < 500; index++) { operation(); }
        Stopwatch clock = Stopwatch.StartNew();
        for (int index = 0; index < 4000; index++) { operation(); }
        Console.WriteLine($"{name}: {clock.Elapsed.TotalMilliseconds:F2} ms for 4000 x 32 KiB");
        }

    private sealed class OffsetMemoryStream(byte[] data, long start) : MemoryStream(data, false) {
        public override long Length => start + base.Length;
        public override long Position {
            get => start + base.Position;
            set => base.Position = value - start;
            }
        }
    }
