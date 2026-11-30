using System.Text;
using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal static partial class InstallShieldCabinet {
    private const uint AuthoredVersion = 0x040006a4; // InstallShield 17 uses UTF-16LE names.
    private const int DescriptorAt = 84;
    private const int TableAt = 0x300;
    private const int RecordSize = 0x57;
    private static ReadOnlySpan<byte> Producer => "MNXCAB01"u8;

    internal static ArchiveView Open(ArchiveSession session, string path, Action check) {
        FileStream cab = session.File;
        byte[] common = At(cab, 0, 20);
        uint version = U32(common, 4);
        int major = (version >> 24) switch {
            1 => (int)(version >> 12) & 15,
            2 or 4 => (int)(version & 65535) / 100,
            _ => throw new NotSupportedException("Unknown InstallShield cabinet version.")
            };
        bool legacy = major is 0 or 5;
        if (!legacy && major < 6) { throw new NotSupportedException("Unsupported InstallShield cabinet generation."); }
        Encoding names = major >= 17 ? Utf16 : Western;
        FileStream header = cab;
        if (U32(common, 16) == 0) {
            string sidecar = session.StagedHeader ?? FindSibling(HeaderName(path));
            header = session.OpenBacking(sidecar);
            common = At(header, 0, 20);
            if (!common.AsSpan(0, 4).SequenceEqual("ISc("u8) || U32(common, 4) != version) {
                throw new InvalidDataException("InstallShield header does not match this volume.");
                }
            }
        long descriptor = U32(common, 12);
        byte[] info = At(header, descriptor, 0x276);
        long table = End(descriptor, U32(info, 12), header.Length);
        int dirs = checked((int)U32(info, 28)), files = checked((int)U32(info, 40));
        if (dirs > ushort.MaxValue + 1 || files > PluginProtocol.MaxEntries - dirs) {
            throw new InvalidDataException("InstallShield directory or file table exceeds MNX limits.");
            }
        End(table, 4L * (dirs + files), header.Length);
        Dictionary<int, FileStream> volumes = new();
        int openedVolume = VolumeNumber(path);
        volumes[openedVolume] = cab;
        FileStream Volume(int number) {
            if (!volumes.TryGetValue(number, out FileStream? found)) {
                found = session.OpenBacking(FindSibling(VolumeName(path, number)));
                byte[] magic = At(found, 0, 8);
                if (!magic.AsSpan(0, 4).SequenceEqual("ISc("u8) || U32(magic, 4) != version) {
                    throw new InvalidDataException("InstallShield volume version mismatch.");
                    }
                volumes.Add(number, found);
                }
            return found;
            }
        List<Member> members = new();
        string[] directories = new string[dirs];
        for (int i = 0; i < dirs; i++) {
            check();
            string name = TableName(header, table, U32(At(header, table + 4L * i, 4), 0), names);
            directories[i] = name is "" or "." ? "" : ArchivePaths.Entry(name.TrimEnd('\\', '/'));
            }
        foreach (string name in directories.Distinct(StringComparer.Ordinal)) {
            if (name.Length > 0) { members.Add(new Member(name, 0, () => Stream.Null, true)); }
            }
        long records = End(table, U32(info, 44), header.Length);
        if (!legacy) { End(records, files * (long)RecordSize, header.Length); }
        bool authored = header == cab && version == AuthoredVersion && descriptor == DescriptorAt &&
            U32(info, 12) == TableAt && info.AsSpan(0x30, 8).SequenceEqual(Producer);
        InstallShieldCatalog? catalog = null;
        if (!authored && !legacy && openedVolume == 1 && U32(info, 20) == U32(info, 24)) {
            long group = SingleGroup(header, descriptor, info, files);
            if (group != 0) {
                End(table, U32(info, 20), header.Length);
                catalog = new InstallShieldCatalog { Header = header.Name, Descriptor = descriptor, Table = table,
                    TableSize = U32(info, 20), Group = group, Directories = directories,
                    Names = names, FileCount = files, Records = records };
                }
            }
        Func<Stream>?[] payloads = new Func<Stream>?[files];
        int[] previous = Enumerable.Repeat(-1, files).ToArray();
        long[] sizes = new long[files];
        Stream OpenSlot(int slot) {
            long expected = sizes[slot];
            for (int hops = 0; hops < files; hops++) {
                if ((uint)slot >= (uint)files || sizes[slot] != expected) { break; }
                if (previous[slot] < 0) {
                    return payloads[slot]?.Invoke() ?? throw new IOException("InstallShield file has no stored payload.");
                    }
                slot = previous[slot];
                }
            throw new InvalidDataException("Invalid or cyclic InstallShield file link.");
            }
        for (int i = 0; i < files; i++) {
            check();
            long at = legacy ? table + U32(At(header, table + 4L * (dirs + i), 4), 0) : records + i * RecordSize;
            byte[] record = At(header, at, legacy ? 42 : RecordSize);
            int flags = U16(record, legacy ? 8 : 0);
            if ((flags & 8) != 0) { continue; }
            uint nameOffset = U32(record, legacy ? 0 : 58);
            if (nameOffset == 0) { continue; }
            int directory = U16(record, legacy ? 4 : 62);
            if (directory >= dirs) { throw new InvalidDataException("Invalid InstallShield directory index."); }
            string name = TableName(header, table, nameOffset, names);
            if (directories[directory].Length > 0) { name = directories[directory] + "/" + name; }
            long size = legacy ? U32(record, 10) : U64(record, 2);
            long packed = (flags & 4) == 0 ? size : legacy ? U32(record, 14) : U64(record, 10);
            long offset = legacy ? U32(record, 38) : U64(record, 18);
            int volume = legacy ? 1 : U16(record, 85);
            int index = i;
            bool linked = !legacy && (record[84] & 1) != 0;
            byte[]? md5 = legacy ? null : record[26..42];
            string safe = ArchivePaths.Entry(name);
            if (!legacy && ((flags & ~4) != 0 || record[84] != 0 || Math.Max(1, volume) != openedVolume)) { catalog = null; }
            catalog?.Slots.Add(safe, i);
            sizes[index] = size;
            if (linked) { previous[index] = checked((int)U32(record, 76)); }
            else if (offset != 0) {
                payloads[index] = () => {
                    Stream data = InstallShieldVolumes.Open(Volume, Math.Max(1, volume), index, files, major, flags, offset, packed, check);
                    return new InstallShieldMember(data, size, flags, md5, check, legacy);
                    };
                }
            members.Add(new Member(safe, size, () => OpenSlot(index)));
            if (!legacy && record[84] == 0 && (flags & ~4) == 0 && Math.Max(1, volume) == openedVolume && offset > 0) {
                session.Replacements.Add(safe, new InstallShieldLocation(header.Name, at, record, header.Length, File.GetLastWriteTimeUtc(header.Name)));
                }
            }
        session.EditableCatalog = catalog;
        return new ArchiveView(members, authored);
        }

    private static long SingleGroup(Stream header, long descriptor, byte[] info, int files) {
        long group = 0;
        for (int i = 0; i < 71; i++) {
            uint offset = U32(info, 0x3e + i * 4);
            if (offset == 0) { continue; }
            byte[] node = At(header, descriptor + offset, 12);
            if (group != 0 || U32(node, 8) != 0 || U32(node, 4) == 0) { return 0; }
            group = descriptor + U32(node, 4);
            byte[] span = At(header, group + 0x16, 8);
            if (files != 0 && (U32(span, 0) != 0 || U32(span, 4) != files - 1)) { return 0; }
            }
        return group;
        }

    private static string TableName(Stream file, long table, uint offset, Encoding encoding) {
        long start = End(table, offset, file.Length);
        return Name(file, start, file.Length, encoding);
        }

    private static int VolumeNumber(string path) {
        string stem = Path.GetFileNameWithoutExtension(path);
        int i = stem.Length;
        while (i > 0 && char.IsAsciiDigit(stem[i - 1])) { i--; }
        return int.TryParse(stem.AsSpan(i), out int n) && n > 0 ? n : 1;
        }

    private static string VolumeName(string path, int number) {
        string stem = Path.GetFileNameWithoutExtension(path);
        string prefix = stem.TrimEnd("0123456789".ToCharArray());
        return Path.Combine(Path.GetDirectoryName(path)!, prefix + number + ".cab");
        }

    internal static string HeaderName(string path) => Path.ChangeExtension(VolumeName(path, 1), ".hdr");

    internal static bool IsCompanion(string source, string target) {
        if (!ArchivePaths.DiskComparer.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target))) { return false; }
        if (Path.GetFileName(target).Equals(Path.GetFileName(HeaderName(source)), StringComparison.OrdinalIgnoreCase)) { return true; }
        return Path.GetFileName(target).Equals(Path.GetFileName(VolumeName(source, VolumeNumber(target))), StringComparison.OrdinalIgnoreCase);
        }

    private static string FindSibling(string expected) {
        if (File.Exists(expected)) { return expected; }
        string name = Path.GetFileName(expected);
        foreach (string item in Directory.EnumerateFiles(Path.GetDirectoryName(expected)!)) {
            if (Path.GetFileName(item).Equals(name, StringComparison.OrdinalIgnoreCase)) { return item; }
            }
        throw new FileNotFoundException("Missing InstallShield cabinet companion: " + name, expected);
        }
    }

internal sealed record InstallShieldLocation(string Header, long RecordOffset, byte[] Record, long HeaderLength, DateTime HeaderTime);
