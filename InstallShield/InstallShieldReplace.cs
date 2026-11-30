using static Mnx.Cabinets.CabinetBinary;

namespace Mnx.Cabinets;

internal static partial class InstallShieldCabinet {
    // Installer groups and components refer to file slots. Replace just the
    // selected record and append its new payload, keeping those slot IDs intact.
    internal static PluginResponse Replace(ArchiveSession session, PluginRequest request, Action check) {
        string entry = ArchivePaths.Entry(request.EntryPath);
        if (!session.Replacements.TryGetValue(entry, out InstallShieldLocation? location)) {
            throw new NotSupportedException("This InstallShield member is linked, split or stored in a different volume.");
            }
        if (request.Sources?.Length != 1) { throw new IOException("Choose one replacement file."); }
        string source = ArchivePaths.AbsoluteFile(request.Sources[0]);
        ArchivePaths.CheckFile(source);
        if (session.BackingFiles.Contains(source)) { throw new IOException("A cabinet or header cannot replace its own entry."); }

        string cab = session.File.Name;
        bool separate = !ArchivePaths.DiskComparer.Equals(cab, location.Header);
        long length = session.File.Length;
        DateTime modified = File.GetLastWriteTimeUtc(cab);
        using PendingFile volume = new PendingFile(cab);
        using PendingFile? metadata = separate ? new PendingFile(location.Header) : null;
        session.File.Position = 0;
        Streams.CopyExactly(session.File, volume.Output, length, check);
        byte[] record = (byte[])location.Record.Clone();
        using (FileStream input = ArchiveInput.OpenRead(new FileInfo(source))) {
            WritePayload(input, input.Length, volume.Output, record, check);
            }
        volume.Output.WriteByte(0);
        Stream index = volume.Output;
        if (metadata != null) {
            using FileStream original = ArchiveInput.OpenRead(new FileInfo(location.Header));
            Streams.CopyExactly(original, metadata.Output, location.HeaderLength, check);
            index = metadata.Output;
            }
        index.Position = location.RecordOffset;
        index.Write(record);
        if (!OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(volume.Output.SafeFileHandle, File.GetUnixFileMode(cab));
            if (metadata != null) { File.SetUnixFileMode(metadata.Output.SafeFileHandle, File.GetUnixFileMode(location.Header)); }
            }
        metadata?.Finish();
        volume.Finish();
        session.Dispose();
        check();
        if (length != new FileInfo(cab).Length || modified != File.GetLastWriteTimeUtc(cab) ||
            location.HeaderLength != new FileInfo(location.Header).Length || location.HeaderTime != File.GetLastWriteTimeUtc(location.Header)) {
            throw new IOException("Cabinet or header changed during replacement.");
            }
        // For sidecar sets, the new data volume still contains every old byte.
        // Publishing it first leaves the old catalogue usable until its own rename.
        volume.Commit(true);
        metadata?.Commit(true);
        using ArchiveSession result = new ArchiveSession(cab, check);
        return result.Listing();
        }
    }
