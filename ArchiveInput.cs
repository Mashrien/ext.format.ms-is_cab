using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;


namespace Mnx.Cabinets;

/// <summary>Distinguish disk files from Unix streams before scanning or reading their contents.</summary>
internal static class ArchiveInput {
    // Linux statx has one 256-byte layout across architectures; only the mask and mode are needed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStatus {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
        }

    private const int CurrentDirectory = -100;
    private const int NoFollow = 0x100;
    private const int EmptyPath = 0x1000;
    private const uint RequestType = 1;
    private const int TypeMask = 0xf000;
    private const int Regular = 0x8000;
    private const int DirectoryType = 0x4000;

    private static readonly bool LockSharedReads = SharedReadLockEnabled();

    private static bool SharedReadLockEnabled() {
        if (AppContext.TryGetSwitch("System.IO.DisableFileLocking", out bool disabled)) {
            return !disabled;
            }
        string? setting = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        return setting != "1" && !string.Equals(setting, "true", StringComparison.OrdinalIgnoreCase);
        }

    internal static bool SkipFile(FileInfo source) {
        if (!OperatingSystem.IsLinux()) {
            return (source.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0;
            }

        int type = ReadType(CurrentDirectory, source.FullName, NoFollow, source.FullName);
        // Leave missing files and directory arguments to the caller's existing error handling.
        return type != -1 && type != Regular && type != DirectoryType;
        }

    internal static FileStream OpenRead(FileInfo source) {
        if (!OperatingSystem.IsLinux()) {
            return source.OpenRead();
            }

        // The file may have become a FIFO since the scan. O_NONBLOCK prevents open from
        // waiting for a writer; check the opened inode before reading any payload.
        const int nonBlocking = 0x800;
        const int closeOnExec = 0x80000;
        const int noControllingTerminal = 0x100;
        bool arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        int noFollow = arm ? 1 << 15 : 1 << 17;
        int descriptor = Open(source.FullName, nonBlocking | closeOnExec | noControllingTerminal | noFollow);
        if (descriptor < 0) {
            throw InputError(source.FullName, Marshal.GetLastPInvokeError());
            }

        SafeFileHandle handle = new SafeFileHandle(descriptor, ownsHandle: true);
        try {
            if (ReadType(descriptor, string.Empty, EmptyPath, source.FullName) != Regular) {
                throw new IOException("The queued source is no longer a regular file: " + source.FullName);
                }
            // Match File.OpenRead on files protected by a cooperating writer's exclusive flock.
            const int sharedNonBlocking = 1 | 4;
            if (LockSharedReads && Flock(descriptor, sharedNonBlocking) != 0) {
                const int wouldBlock = 11;
                if (Marshal.GetLastPInvokeError() == wouldBlock) {
                    throw new IOException("The source file is locked: " + source.FullName);
                    }
                }
            return new FileStream(handle, FileAccess.Read);
            }
        catch {
            handle.Dispose();
            throw;
            }
        }

    private static int ReadType(int directory, string name, int flags, string displayPath) {
        if (Statx(directory, name, flags, RequestType, out LinuxFileStatus status) != 0) {
            int error = Marshal.GetLastPInvokeError();
            if (error is 2 or 20) { // ENOENT or ENOTDIR
                return -1;
                }
            throw InputError(displayPath, error);
            }
        if ((status.Mask & RequestType) == 0) {
            throw new IOException("The filesystem did not report the source type: " + displayPath);
            }
        return status.Mode & TypeMask;
        }

    private static Exception InputError(string path, int error) {
        Win32Exception cause = new Win32Exception(error);
        string message = path + ": " + cause.Message;
        return error switch {
            2 or 20 => new FileNotFoundException(message, path, cause),
            1 or 13 => new UnauthorizedAccessException(message, cause),
            _ => new IOException(message, cause)
            };
        }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxFileStatus status);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int descriptor, int operation);
    }
