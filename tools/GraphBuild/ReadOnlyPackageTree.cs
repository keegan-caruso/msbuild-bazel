using System.Runtime.InteropServices;

namespace RulesMSBuild.GraphBuild;

// Only a read-only bind of the same verified files can replace copying and the
// final package-content pass. This is not a timestamp or manifest-only shortcut.
internal static class ReadOnlyPackageTree
{
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct FileSystemStatus
    {
        [FieldOffset(72)] public ulong Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [DllImport("libc", EntryPoint = "statvfs", SetLastError = true)]
    private static extern int FileSystem(string path, out FileSystemStatus status);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Status(int directory, string path, int flags, uint mask, out FileStatus status);

    // Linux statvfs and statx ABI on the supported 64-bit hosts.
    private const ulong ReadOnlyMount = 1; // ST_RDONLY
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const int NoFollow = 0x100; // AT_SYMLINK_NOFOLLOW
    private const uint Identity = 0x103; // STATX_INO | STATX_MODE | STATX_TYPE
    private const int FileTypeMask = 0xf000;
    private const int RegularFile = 0x8000;

    internal static void RequireReadOnly(string root)
    {
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8)
        {
            throw new InvalidDataException("Prepared package reuse requires a read-only Linux mount: " + root);
        }
        if (FileSystem(root, out var status) != 0)
        {
            throw new InvalidDataException($"statvfs failed ({Marshal.GetLastPInvokeError()}): {root}");
        }
        if ((status.Flags & ReadOnlyMount) == 0)
        {
            throw new InvalidDataException("Prepared package reuse requires a read-only Linux mount: " + root);
        }
    }

    private static FileStatus Inspect(string path)
    {
        if (Status(CurrentDirectory, path, NoFollow, Identity, out var status) != 0)
        {
            throw new InvalidDataException($"statx failed ({Marshal.GetLastPInvokeError()}): {path}");
        }
        if ((status.Mask & Identity) != Identity || (status.Mode & FileTypeMask) != RegularFile)
        {
            throw new InvalidDataException("Expected a regular package file: " + path);
        }
        return status;
    }

    internal static void RequireSameFile(string source, string destination, int mode)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new InvalidDataException("Prepared package reuse requires Linux");
        }
        var left = Inspect(source);
        var right = Inspect(destination);
        if (left.Inode != right.Inode || left.DeviceMajor != right.DeviceMajor || left.DeviceMinor != right.DeviceMinor ||
            (right.Mode & ~FileTypeMask) != mode)
        {
            throw new InvalidDataException("Prepared package mount does not match verified content and mode: " + destination);
        }
    }
}
