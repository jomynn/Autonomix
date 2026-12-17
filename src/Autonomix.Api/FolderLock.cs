using System.Runtime.InteropServices;

namespace Autonomix.Api;

/// <summary>
/// An exclusive <c>flock</c> on the data folder itself (Unix). The file lock alone is lost when the lock file is deleted: the next instance
/// creates a new file and takes its lock. The folder cannot be replaced by a new object while it is in use, so a lock on it cannot be
/// bypassed that way. The descriptor is opened close-on-exec, so processes this one starts (git, docker) do not inherit it and a killed
/// platform releases the lock even if one of them is still alive.
/// </summary>
internal sealed class FolderLock : IDisposable
{
    private const int LOCK_EX = 2, LOCK_NB = 4, LOCK_UN = 8, F_GETFD = 1, FD_CLOEXEC = 1;
    // O_RDONLY is 0 on both. O_CLOEXEC differs: Linux 0x80000, macOS and the BSDs 0x1000000.
    private static int OCloexec => OperatingSystem.IsLinux() ? 0x80000 : 0x1000000;

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int op);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int cmd);

    public static bool Supported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD();

    private int _fd;

    private FolderLock(int fd) => _fd = fd;

    /// <summary>True when the descriptor is not inherited by a started process.</summary>
    internal bool IsCloseOnExec => fcntl(_fd, F_GETFD) is var f && f >= 0 && (f & FD_CLOEXEC) != 0;

    /// <summary>The lock, or null if another holder has it. Any other failure throws <see cref="IOException"/> (never a weaker lock).</summary>
    public static FolderLock? TryTake(string folder)
    {
        var fd = open(folder, OCloexec);
        if (fd < 0) throw new IOException($"cannot open the folder to lock it (errno {Marshal.GetLastPInvokeError()})", Marshal.GetLastPInvokeError());
        if (flock(fd, LOCK_EX | LOCK_NB) == 0) return new FolderLock(fd);
        var errno = Marshal.GetLastPInvokeError();
        close(fd);
        if (errno == 35 || errno == 11) return null;   // EWOULDBLOCK: macOS 35, Linux 11
        throw new IOException($"the folder lock failed (errno {errno})", errno);
    }

    /// <summary>Takes the lock a second time while the first is held. True means this file system does not enforce the lock.</summary>
    public static bool SecondLockSucceeds(string folder)
    {
        using var second = TryTake(folder);
        return second != null;
    }

    public void Dispose()
    {
        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) { flock(fd, LOCK_UN); close(fd); }
    }
}
