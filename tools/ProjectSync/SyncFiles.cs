using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RulesMSBuild.ProjectSync;

// Private writable copies must not share inodes with declared inputs.
// CoW clones preserve that boundary; unsupported filesystems use ordinary copies.
internal static class SyncFiles
{
    private static int linuxCloneUnsupported;

    internal static void Copy(string source, string destination, bool overwrite = false, bool ensureDirectory = true)
    {
        if (!overwrite && Path.Exists(destination))
        {
            throw new IOException("Sync copy destination already exists: " + destination);
        }
        if (ensureDirectory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        }
        File.Delete(destination);
        if (!TryClone(source, destination))
        {
            File.Copy(source, destination, overwrite: true);
        }
        if (OperatingSystem.IsWindows())
        {
            // File.Copy preserves the Bazel output's read-only attribute. Only
            // the private copy must be writable for evaluation and cleanup.
            var attributes = File.GetAttributes(destination);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    private static bool TryClone(string source, string destination)
    {
        if (OperatingSystem.IsMacOS())
        {
            return CloneFile(source, destination, 0) == 0;
        }
        if (OperatingSystem.IsLinux() && IntPtr.Size == 8 && Volatile.Read(ref linuxCloneUnsupported) == 0)
        {
            using var input = File.OpenHandle(source, FileMode.Open, FileAccess.Read);
            using (var output = File.OpenHandle(destination, FileMode.CreateNew, FileAccess.Write))
            {
                if (CloneLinux(output, 0x40049409, input) != 0)
                {
                    // EXDEV across mounts, or ENOTTY/EOPNOTSUPP. Avoid two
                    // opens and an unsupported ioctl for every staged input.
                    if (Marshal.GetLastPInvokeError() is 18 or 25 or 95)
                    {
                        Interlocked.Exchange(ref linuxCloneUnsupported, 1);
                    }
                    return false;
                }
            }
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            return true;
        }
        return false;
    }

    [DllImport("libc", EntryPoint = "clonefile", SetLastError = true)]
    private static extern int CloneFile(string source, string destination, int flags);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int CloneLinux(SafeFileHandle destination, ulong request, SafeFileHandle source);
}
