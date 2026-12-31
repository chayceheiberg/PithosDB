using System.Runtime.InteropServices;

namespace PithosDB.Core.Storage;

/// <summary>Helpers for making file creation and renames survive an OS crash or power loss.</summary>
internal static class DurableIO
{
    private const int EINVAL = 22;

    /// <summary>
    /// Forces the entries of <paramref name="directory"/> to the drive, so files just created in
    /// or renamed into it are still there after a power loss. Does nothing on Windows, where
    /// NTFS journals directory changes itself.
    /// </summary>
    public static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) return;

        int fd = open(directory, 0 /* O_RDONLY */);
        if (fd < 0) throw Error("open", directory);
        try
        {
            // Some file systems don't support fsync on directories and report EINVAL.
            if (fsync(fd) != 0 && Marshal.GetLastPInvokeError() != EINVAL)
                throw Error("fsync", directory);
        }
        finally { close(fd); }
    }

    /// <summary>Calls <see cref="SyncDirectory"/> on the directory that contains <paramref name="path"/>.</summary>
    public static void SyncParentDirectory(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } parent) SyncDirectory(parent);
    }

    private static IOException Error(string call, string directory) =>
        new($"{call} failed for directory '{directory}' (errno {Marshal.GetLastPInvokeError()}).");

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
