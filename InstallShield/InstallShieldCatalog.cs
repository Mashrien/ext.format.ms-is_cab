using System.Text;
using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

// Preserve installer slot numbers, raw file records, components and groups.
// A removed record is marked inactive. New records extend the same file group.
internal sealed class InstallShieldCatalog {
    internal required string Header;
    internal required long Descriptor;
    internal required long Table;
    internal required long TableSize;
    internal required long Group;
    internal required Encoding Names;
    internal required string[] Directories;
    internal required int FileCount;
    internal Dictionary<string, int> Slots { get; } = new(StringComparer.Ordinal);
    internal long Records;

    internal PluginResponse Edit(ArchiveSession session, Dictionary<string, Member> desired, Action check) {
        string cab = session.File.Name;
        bool separate = !ArchivePaths.DiskComparer.Equals(Header, cab);
        (long Size, DateTime Time) Stamp(string file) => (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file));
        var originalCab = Stamp(cab);
        var originalHeader = Stamp(Header);
        using PendingFile volume = new PendingFile(cab);
        using PendingFile? sidecar = separate ? new PendingFile(Header) : null;
        using (FileStream oldHeader = ArchiveInput.OpenRead(new FileInfo(Header))) {
            session.File.Position = 0;
            Streams.CopyExactly(session.File, volume.Output, originalCab.Size, check);
            FileStream metadata = sidecar?.Output ?? volume.Output;
            if (separate) { Streams.CopyExactly(oldHeader, metadata, originalHeader.Size, check); }

            List<string> directories = new(Directories);
            Dictionary<string, int> indices = new(StringComparer.Ordinal);
            for (int i = 0; i < directories.Count; i++) {
                if (directories[i].Length != 0 && !desired.ContainsKey(directories[i])) { directories[i] = ""; }
                indices.TryAdd(directories[i], i);
                }
            foreach (Member item in desired.Values) {
                if (item.IsDirectory && indices.TryAdd(item.Path, directories.Count)) { directories.Add(item.Path); }
                }
            if (!indices.ContainsKey("")) { indices.Add("", directories.Count); directories.Add(""); }
            if (directories.Count > 65536) { throw new IOException("Too many InstallShield directories."); }

            List<Member> additions = desired.Values.Where(m => !m.IsDirectory && !Slots.ContainsKey(m.Path)).ToList();
            int count = checked(FileCount + additions.Count);
            if (count > PluginProtocol.MaxEntries - directories.Count) { throw new IOException("InstallShield catalogue is full."); }
            int prefix = checked((count + directories.Count) * 4);
            using MemoryStream table = new MemoryStream();
            // Retain opaque table data at its original relative offsets. All live
            // name and slot pointers below are refreshed in the new index.
            if (TableSize > PluginProtocol.MaxMessageBytes) { throw new IOException("InstallShield metadata is too large to edit."); }
            oldHeader.Position = Table;
            Streams.CopyExactly(oldHeader, table, TableSize, check);
            table.Position = Math.Max(prefix, table.Length);
            int recordsAt = checked((int)table.Position);
            int afterRecords = checked(recordsAt + count * 0x57);
            if (afterRecords > PluginProtocol.MaxMessageBytes) { throw new IOException("InstallShield catalogue too large."); }
            table.SetLength(afterRecords);
            table.Position = afterRecords;
            byte[] offsets = new byte[prefix];
            int WriteName(string text) {
                int offset = checked((int)table.Position);
                byte[] bytes = Names.GetBytes(text.Replace('/', '\\'));
                if (Names.GetString(bytes) != text.Replace('/', '\\')) {
                    throw new IOException("This InstallShield generation cannot encode the name: " + text);
                    }
                if (offset + bytes.Length + 2L > PluginProtocol.MaxMessageBytes) { throw new IOException("Cabinet name table too large."); }
                table.Write(bytes); table.WriteByte(0);
                if (Names == Utf16) { table.WriteByte(0); }
                return offset;
                }
            for (int i = 0; i < directories.Count; i++) { Put32(offsets, i * 4, WriteName(directories[i])); }
            Dictionary<int, string> live = Slots.ToDictionary(pair => pair.Value, pair => pair.Key);
            long lastOffset = 0, lastSize = 0, lastPacked = 0;
            for (int i = 0; i < count; i++) {
                check();
                long recordAt = recordsAt + i * 0x57L;
                Put32(offsets, (directories.Count + i) * 4, recordAt);
                byte[] record;
                string? name = null;
                if (i < FileCount) {
                    record = At(oldHeader, Records + i * 0x57L, 0x57);
                    if (live.TryGetValue(i, out string? existing) && desired.ContainsKey(existing)) { name = existing; }
                    else { Put16(record, 0, U16(record, 0) | 8); }
                    }
                else {
                    Member item = additions[i - FileCount];
                    name = item.Path;
                    record = new byte[0x57];
                    using Stream source = item.OpenRead();
                    InstallShieldCabinet.WritePayload(source, item.Length, volume.Output, record, check);
                    Put16(record, 85, 1);
                    lastOffset = U64(record, 18); lastSize = item.Length; lastPacked = U64(record, 10);
                    }
                if (name != null) {
                    int slash = name.LastIndexOf('/');
                    Put32(record, 58, WriteName(name[(slash + 1)..]));
                    Put16(record, 62, indices[slash < 0 ? "" : name[..slash]]);
                    }
                long end = table.Position;
                table.Position = recordAt; table.Write(record); table.Position = end;
                }
            volume.Output.WriteByte(0);
            table.Position = 0; table.Write(offsets); table.Position = 0;
            metadata.Position = metadata.Length;
            long newTable = metadata.Position;
            table.CopyTo(metadata);

            void Patch32(Stream output, long offset, long value) {
                byte[] field = new byte[4];
                Put32(field, 0, value); output.Position = offset; output.Write(field);
                }
            Patch32(metadata, Descriptor + 12, newTable - Descriptor);
            Patch32(metadata, Descriptor + 20, table.Length);
            Patch32(metadata, Descriptor + 24, table.Length);
            Patch32(metadata, Descriptor + 28, directories.Count);
            Patch32(metadata, Descriptor + 40, count);
            Patch32(metadata, Descriptor + 44, recordsAt);
            Patch32(metadata, 16, metadata.Length - Descriptor);
            if (additions.Count > 0) {
                Patch32(metadata, Group + 0x16, 0);
                Patch32(metadata, Group + 0x1a, count - 1);
                // An external header is the commit point. Its old slot ranges
                // remain valid in the enlarged data volume until it is replaced.
                Patch32(volume.Output, 32, count - 1);
                byte[] bounds = new byte[24]; Put64(bounds, 0, lastOffset); Put64(bounds, 8, lastSize); Put64(bounds, 16, lastPacked);
                volume.Output.Position = 60; volume.Output.Write(bounds);
                }
            }

        if (!OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(volume.Output.SafeFileHandle, File.GetUnixFileMode(cab));
            if (sidecar != null) { File.SetUnixFileMode(sidecar.Output.SafeFileHandle, File.GetUnixFileMode(Header)); }
            }
        sidecar?.Finish(); volume.Finish();
        PluginResponse listing;
        using (ArchiveSession staged = new ArchiveSession(volume.Name, check, sidecar?.Name)) {
            if (staged.Index.Count != desired.Count || desired.Values.Any(m => !staged.Index.TryGetValue(m.Path, out Member? written) ||
                written.IsDirectory != m.IsDirectory || written.Length != m.Length)) {
                throw new InvalidDataException("The edited InstallShield catalogue failed validation.");
                }
            listing = staged.Listing();
            }
        session.Dispose();
        check();
        if (Stamp(cab) != originalCab || Stamp(Header) != originalHeader) { throw new IOException("Cabinet set changed during editing."); }
        volume.Commit(true);
        sidecar?.Commit(true);
        return listing;
        }
    }
