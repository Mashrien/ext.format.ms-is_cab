using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal static class MicrosoftCabinet {
    internal static ArchiveView Open(ArchiveSession session, Action check) {
        FileStream file = session.File;
        byte[] header = At(file, 0, 36);
        long limit = U32(header, 8);
        End(36, 0, limit);
        End(0, limit, file.Length);
        if (header[24] != 3 || header[25] != 1) { throw new NotSupportedException("Expected Microsoft CAB 1.3."); }
        int flags = U16(header, 30);
        if ((flags & ~4) != 0 || U16(header, 34) != 0) {
            throw new NotSupportedException("Spanned Microsoft cabinets require a cabinet-set reader.");
            }
        int folders = U16(header, 26);
        int fileCount = U16(header, 28);
        int folderExtra = 0, blockExtra = 0;
        long next = 36;
        if ((flags & 4) != 0) {
            byte[] reserve = At(file, next, 4);
            next = End(40, U16(reserve, 0), limit);
            folderExtra = reserve[2];
            blockExtra = reserve[3];
            }
        long filesAt = U32(header, 16);
        End(next, folders * (8 + folderExtra), filesAt);
        End(filesAt, 0, limit);
        List<(long Start, int Blocks, int Method)> descriptors = new();
        for (int i = 0; i < folders; i++) {
            byte[] folder = At(file, next, 8);
            next += 8 + folderExtra;
            descriptors.Add((U32(folder, 0), U16(folder, 4), U16(folder, 6)));
            }
        List<(string Name, uint Size, uint Offset, int Folder, ushort Date, ushort Time, ushort Attributes)> entries = new();
        next = filesAt;
        for (int i = 0; i < fileCount; i++) {
            check();
            End(next, 16, limit);
            byte[] record = At(file, next, 16);
            ushort attrs = U16(record, 14);
            string name = Name(file, next + 16, limit, (attrs & 128) != 0 ? Utf8 : Western);
            next = file.Position;
            int folder = U16(record, 8);
            if (folder >= folders) { throw new InvalidDataException("Missing or continuation cabinet folder."); }
            entries.Add((ArchivePaths.Entry(name), U32(record, 0), U32(record, 4), folder, U16(record, 10), U16(record, 12), attrs));
            }
        List<MicrosoftFolder> streams = new();
        List<long> lengths = new();
        long previousEnd = next;
        foreach ((long start, int count, int method) in descriptors) {
            check();
            if ((method & 15) > 3 || start < previousEnd) { throw new InvalidDataException("Overlapping or unsupported cabinet folder."); }
            long blockAt = start;
            int length = 0;
            List<CabBlock> blocks = new();
            for (int i = 0; i < count; i++) {
                check();
                byte[] data = At(file, blockAt, 8);
                int stored = U16(data, 4), plain = U16(data, 6);
                if (plain is < 1 or > 32768 || stored == 0 || ((method & 15) == 0 && stored != plain)) {
                    throw new InvalidDataException("Invalid or split cabinet data block.");
                    }
                long payload = End(blockAt, 8 + blockExtra, limit);
                blockAt = End(payload, stored, limit);
                blocks.Add(new CabBlock(payload, stored, plain, U32(data, 0)));
                length = checked(length + plain);
                }
            MicrosoftFolder folder = new MicrosoftFolder(file, method, blocks, length, check);
            streams.Add(folder);
            lengths.Add(length);
            session.Own(folder);
            previousEnd = blockAt;
            }
        List<Member> members = new();
        foreach (var entry in entries) {
            End(entry.Offset, entry.Size, lengths[entry.Folder]);
            members.Add(new Member(entry.Name, entry.Size, () => streams[entry.Folder].MemberStream(entry.Offset, entry.Size)) {
                DosDate = entry.Date, DosTime = entry.Time, Attributes = entry.Attributes
                });
            }
        // Reserved headers or trailing data may carry an Authenticode signature.
        return new ArchiveView(members, flags == 0 && limit == file.Length && previousEnd == limit);
        }

    internal static uint Checksum(ReadOnlySpan<byte> data, int plain) {
        uint checksum = (uint)data.Length | ((uint)plain << 16);
        // CAB XORs little-endian words; CRC32 instructions implement a different checksum.
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && data.Length >= 16) {
            Vector128<uint> words = Vector128<uint>.Zero;
            if (Avx2.IsSupported && data.Length >= 32) {
                Vector256<uint> wideWords = Vector256<uint>.Zero;
                while (data.Length >= 32) {
                    wideWords ^= Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(data)).AsUInt32();
                    data = data[32..];
                    }
                words = wideWords.GetLower() ^ wideWords.GetUpper();
                }
            while (data.Length >= 16) {
                words ^= Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(data)).AsUInt32();
                data = data[16..];
                }
            checksum ^= words.GetElement(0) ^ words.GetElement(1) ^ words.GetElement(2) ^ words.GetElement(3);
            }
        while (data.Length >= 4) {
            checksum ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
            data = data[4..];
            }
        uint tail = 0;
        // The final one to three bytes use the opposite packing order from complete words.
        foreach (byte value in data) { tail = (tail << 8) | value; }
        return checksum ^ tail;
        }

    internal static void Write(FileStream output, List<Member> members, Action check) {
        List<Member> files = members.Where(m => !m.IsDirectory).ToList();
        if (files.Count > ushort.MaxValue) { throw new IOException("Microsoft CAB permits at most 65,535 files."); }
        // Independent folders let readers reach a file without inflating earlier files.
        int folderCount = Math.Max(1, files.Count);
        int fileTable = 36 + 8 * folderCount;
        byte[] header = new byte[36];
        "MSCF"u8.CopyTo(header);
        Put32(header, 16, fileTable);
        header[24] = 3; header[25] = 1;
        Put16(header, 26, folderCount); Put16(header, 28, files.Count);
        output.Position = fileTable;
        for (int i = 0; i < files.Count; i++) {
            check();
            Member member = files[i];
            if (member.Length > 65535L * 32768) { throw new IOException("File exceeds the single CAB folder limit: " + member.Path); }
            byte[] record = new byte[16];
            Put32(record, 0, member.Length); Put16(record, 8, i);
            Put16(record, 10, member.DosDate); Put16(record, 12, member.DosTime);
            Put16(record, 14, member.Attributes | 128);
            output.Write(record);
            output.Write(Utf8.GetBytes(member.Path.Replace('/', '\\')));
            output.WriteByte(0);
            }

        byte[] buffer = new byte[32768];
        using MemoryStream packed = new MemoryStream(34000);
        for (int i = 0; i < folderCount; i++) {
            check();
            long start = output.Position;
            long remaining = files.Count == 0 ? 0 : files[i].Length;
            int count = checked((int)((remaining + 32767) / 32768));
            byte[] folder = new byte[8];
            Put32(folder, 0, start); Put16(folder, 4, count); Put16(folder, 6, 1);
            output.Position = 36 + i * 8; output.Write(folder); output.Position = start;
            if (files.Count == 0) { break; }
            using Stream input = files[i].OpenRead();
            while (remaining > 0) {
                check();
                int size = (int)Math.Min(buffer.Length, remaining);
                input.ReadExactly(buffer.AsSpan(0, size));
                packed.SetLength(0);
                packed.Write("CK"u8);
                using (DeflateStream zip = new DeflateStream(packed, CompressionLevel.Fastest, true)) {
                    zip.Write(buffer, 0, size);
                    }
                ReadOnlySpan<byte> payload = packed.GetBuffer().AsSpan(0, (int)packed.Length);
                byte[] data = new byte[8];
                Put32(data, 0, Checksum(payload, size)); Put16(data, 4, payload.Length); Put16(data, 6, size);
                output.Write(data); output.Write(payload);
                remaining -= size;
                }
            if (input.ReadByte() != -1) { throw new IOException("Source grew during creation: " + files[i].Path); }
            }
        if (output.Position > int.MaxValue) { throw new IOException("Single Microsoft cabinet exceeds 2 GiB."); }
        Put32(header, 8, output.Position);
        output.Position = 0;
        output.Write(header);
        }
    }
