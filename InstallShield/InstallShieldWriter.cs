using System.IO.Compression;
using System.Security.Cryptography;
using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal static partial class InstallShieldCabinet {
    internal static void Write(FileStream output, List<Member> members, Action check) {
        List<Member> files = members.Where(item => !item.IsDirectory).ToList();
        List<string> dirs = [""];
        Dictionary<string, int> dirIndex = new(StringComparer.Ordinal) { [""] = 0 };
        foreach (Member member in members) {
            check();
            string name = member.IsDirectory ? member.Path : Parent(member.Path);
            if (dirIndex.TryAdd(name, dirs.Count)) { dirs.Add(name); }
            }
        if (dirs.Count > 65536) { throw new IOException("InstallShield can address up to 65,536 directories."); }

        int offsetsSize = checked(4 * (dirs.Count + files.Count));
        int namesAt = checked(offsetsSize + files.Count * RecordSize);
        byte[] offsets = new byte[offsetsSize];
        using MemoryStream names = new MemoryStream();
        int SaveName(string value) {
            int address = checked(namesAt + (int)names.Position);
            if (address > PluginProtocol.MaxMessageBytes) { throw new IOException("InstallShield file table too large."); }
            names.Write(Utf16.GetBytes(value.Replace('/', '\\')));
            names.WriteByte(0); names.WriteByte(0);
            return address;
            }
        for (int i = 0; i < dirs.Count; i++) { Put32(offsets, 4 * i, SaveName(dirs[i])); }
        int[] fileNames = new int[files.Count];
        for (int i = 0; i < files.Count; i++) {
            string name = files[i].Path;
            fileNames[i] = SaveName(name[(name.LastIndexOf('/') + 1)..]);
            Put32(offsets, 4 * (dirs.Count + i), offsetsSize + i * RecordSize);
            }
        int tableSize = checked(namesAt + (int)names.Length);
        long tableStart = DescriptorAt + TableAt;
        long dataStart = tableStart + tableSize;
        byte[] descriptor = new byte[TableAt];
        Put32(descriptor, 12, TableAt); Put32(descriptor, 20, tableSize); Put32(descriptor, 24, tableSize);
        Put32(descriptor, 28, dirs.Count); Put32(descriptor, 40, files.Count); Put32(descriptor, 44, offsetsSize);
        Producer.CopyTo(descriptor.AsSpan(0x30));

        // One standard file group spans all entries. Other installer tools use
        // this group to enumerate files, even when an entry index exists.
        const int list = 0x278, group = 0x284, groupName = 0x2c0;
        Put32(descriptor, 0x3e, list);
        Put32(descriptor, list, groupName); Put32(descriptor, list + 4, group);
        Put32(descriptor, group, groupName);
        Put32(descriptor, group + 0x16, files.Count == 0 ? uint.MaxValue : 0);
        Put32(descriptor, group + 0x1a, files.Count == 0 ? uint.MaxValue : files.Count - 1L);
        Utf16.GetBytes("Files").CopyTo(descriptor, groupName);

        byte[] header = new byte[DescriptorAt];
        "ISc("u8.CopyTo(header); Put32(header, 4, AuthoredVersion); Put32(header, 8, 1);
        Put32(header, 12, DescriptorAt); Put32(header, 16, TableAt + tableSize);
        Put64(header, 20, dataStart); Put32(header, 32, Math.Max(0, files.Count - 1));
        output.Write(header); output.Write(descriptor); output.Write(offsets);
        output.Position = tableStart + namesAt;
        names.Position = 0; names.CopyTo(output);
        for (int i = 0; i < files.Count; i++) {
            check();
            long start = output.Position;
            Member file = files[i];
            byte[] record = new byte[RecordSize];
            using Stream source = file.OpenRead();
            WritePayload(source, file.Length, output, record, check);
            Put32(record, 58, fileNames[i]); Put16(record, 62, dirIndex[Parent(file.Path)]);
            Put16(record, 85, 1);
            long end = output.Position;
            // An empty member still needs a valid data address inside the cabinet.
            if (i == 0 || i == files.Count - 1) {
                int slot = i == 0 ? 36 : 60;
                Put64(header, slot, start); Put64(header, slot + 8, file.Length); Put64(header, slot + 16, U64(record, 10));
                if (files.Count == 1) { header.AsSpan(36, 24).CopyTo(header.AsSpan(60)); }
                }
            output.Position = tableStart + offsetsSize + (long)i * RecordSize;
            output.Write(record);
            output.Position = end;
            }
        output.WriteByte(0);
        output.Position = 0; output.Write(header);
        }

    private static string Parent(string name) {
        int slash = name.LastIndexOf('/');
        return slash < 0 ? "" : name[..slash];
        }

    internal static void WritePayload(Stream input, long size, Stream output, byte[] record, Action check) {
        long start = output.Position;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] block = System.Buffers.ArrayPool<byte>.Shared.Rent(32768);
        long remaining = size;
        try {
            using MemoryStream compressed = new MemoryStream(34000);
            Span<byte> prefix = stackalloc byte[2];
            while (remaining > 0) {
                check();
                int count = (int)Math.Min(32768, remaining);
                input.ReadExactly(block.AsSpan(0, count));
                hash.AppendData(block, 0, count);
                compressed.SetLength(0);
                using (DeflateStream zip = new DeflateStream(compressed, CompressionLevel.Fastest, true)) {
                    zip.Write(block, 0, count);
                    }
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(prefix, checked((ushort)compressed.Length));
                output.Write(prefix);
                output.Write(compressed.GetBuffer(), 0, (int)compressed.Length);
                remaining -= count;
                }
            if (input.ReadByte() != -1) { throw new IOException("Source length changed during cabinet creation."); }
            }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(block); }
        Put16(record, 0, size == 0 ? 0 : 4);
        Put64(record, 2, size); Put64(record, 10, output.Position - start); Put64(record, 18, start);
        hash.GetHashAndReset().CopyTo(record, 26);
        }
    }
