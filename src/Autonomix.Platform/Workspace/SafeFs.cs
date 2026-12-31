using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Autonomix.Platform.Workspaces;

/// <summary>
/// File operations below a workspace root that cannot be redirected by swapping a folder for a symbolic link between the check and the use
/// (the gap named in docs/04). The root is opened once; every further folder and the file itself are opened relative to the folder before
/// it, with O_NOFOLLOW, so a link at any step is refused instead of followed, and the work is done on the opened descriptors, never on a path
/// that could change. <see cref="PathGuard.Resolve"/> still decides what is allowed; this makes the use match the decision.
/// Unix only (macOS, Linux); elsewhere callers use the path-based code and the residual risk stays as documented.
/// </summary>
internal static class SafeFs
{
    /// <summary>True only where <see cref="SafeFsAbi"/> knows the open flags and the stat layout: macOS and Linux on x86-64 and arm64. Elsewhere the callers use the path-based code (documented residual risk), never guessed flags.</summary>
    public static bool Supported => Abi != null;

    private static readonly SafeFsAbi.Table? Abi = SafeFsAbi.Current();

    private static SafeFsAbi.Table T => Abi ?? throw new PlatformNotSupportedException("SafeFs: no verified flag table for this operating system and architecture");
    private static int O_WRONLY => 1;
    private static int O_CREAT => T.Creat;
    private static int O_EXCL => T.Excl;
    private static int O_NOFOLLOW => T.NoFollow;
    private static int O_DIRECTORY => T.Directory;
    private static int O_NONBLOCK => T.NonBlock;
    private static int O_NOCTTY => T.NoCtty;
    private static int O_CLOEXEC => T.CloExec;
    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private const int EEXIST = 17, ELOOP_MAC = 62, ELOOP_LINUX = 40, ENOENT = 2, ENOTDIR = 20, EMLINK_MAC = 31, ENXIO = 6, EOPNOTSUPP_MAC = 102;

    [DllImport("libc", SetLastError = true)] private static extern int openat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] private static extern int fstat_(int fd, byte[] buf);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] private static extern int fstatInode64_(int fd, byte[] buf);   // macOS on Intel only
    [DllImport("libc", EntryPoint = "__fxstat", SetLastError = true)] private static extern int fxstat_(int ver, int fd, byte[] buf);
    [DllImport("libc", SetLastError = true)] private static extern int dup(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(int fromFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, int toFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fchmod(int fd, int mode);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr fdopendir(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int closedir(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)] private static extern IntPtr readdir_(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)] private static extern IntPtr readdirInode64(IntPtr dir);
    private static IntPtr ReadDir(IntPtr d) => Mac && RuntimeInformation.ProcessArchitecture == Architecture.X64 ? readdirInode64(d) : readdir_(d);

    private static IOException Fail(string what, int errno) =>
        errno is ELOOP_MAC or ELOOP_LINUX or ENOTDIR or EMLINK_MAC
            ? new IOException($"{what}: a symbolic link or a non-folder is in the path; links are not followed")
            : new IOException($"{what}: errno {errno}", errno);

    private const int S_IFREG = 0x8000, S_IFDIR = 0x4000;

    /// <summary>
    /// The file type bits (S_IFMT), 0 when they cannot be read. Decided from fstat on the descriptor that is already open (never from a name or from d_type, which can be
    /// stale or unknown). st_mode sits at a fixed place in struct stat: 4 on macOS, 24 on Linux x86-64, 16 on Linux arm64.
    /// </summary>
    private static int FileType(int fd)
    {
        var buf = new byte[256];
        int rc;
        try { rc = T.Inode64Stat ? fstatInode64_(fd, buf) : fstat_(fd, buf); }
        catch (EntryPointNotFoundException)
        {
            if (T.StatVer < 0) return 0;   // macOS has no other entry point to try: refuse
            try { rc = fxstat_(T.StatVer, fd, buf); } catch (EntryPointNotFoundException) { return 0; }   // glibc before 2.33
        }
        if (rc != 0) return 0;
        var mode = T.ModeSize == 2 ? BitConverter.ToUInt16(buf, T.ModeOffset) : BitConverter.ToUInt32(buf, T.ModeOffset);
        return (int)(mode & 0xF000);
    }

    private static string[] Split(string rel)
    {
        if (!PathGuard.TrySplit(rel, out var segs, out var err)) throw new IOException(err);
        return segs;
    }

    /// <summary>
    /// Splits a path whose parts were read from a listing. The rules for paths an agent may name (length, backslash, a leading '~') do not apply to
    /// what is really on disk; a part is one directory entry, so '/' is always a separator, and '..' is still refused.
    /// </summary>
    private static string[] SplitListed(string rel)
    {
        if (rel.Length == 0) return [];
        var segs = rel.Split('/');
        if (segs.Any(s => s is "" or "." or ".." || s.Contains('\0'))) throw new IOException("not a path from a listing");
        return segs;
    }

    /// <summary>Opens the workspace root, then each folder in turn relative to the one before, never following a link. The caller closes the result.</summary>
    private static int OpenDir(string root, string[] segs, int count, bool create)
    {
        var fd = open(root, O_DIRECTORY | O_CLOEXEC, 0);       // the root is a folder the platform chose and canonicalised
        if (fd < 0) throw Fail("cannot open the workspace", Marshal.GetLastPInvokeError());
        try
        {
            for (var i = 0; i < count; i++)
            {
                var next = openat(fd, segs[i], O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
                if (next < 0 && create && Marshal.GetLastPInvokeError() == ENOENT)
                {
                    if (mkdirat(fd, segs[i], 0x1ED /* 0755 */) != 0 && Marshal.GetLastPInvokeError() != EEXIST) throw Fail("cannot create the folder", Marshal.GetLastPInvokeError());
                    next = openat(fd, segs[i], O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
                }
                if (next < 0) throw Fail("cannot open " + segs[i], Marshal.GetLastPInvokeError());
                close(fd);
                fd = next;
            }
            var result = fd; fd = -1; return result;
        }
        finally { if (fd >= 0) close(fd); }
    }

    /// <summary>Opens a file for reading. A link anywhere in the path, the last part included, is refused.</summary>
    public static FileStream OpenRead(string root, string rel) => OpenRead(root, Split(rel));

    /// <summary><see cref="OpenRead(string, string)"/> for a path built from <see cref="ListListed"/>; the caller has left out the names it must not open.</summary>
    public static FileStream OpenReadListed(string root, string rel) => OpenRead(root, SplitListed(rel));

    private static FileStream OpenRead(string root, string[] segs)
    {
        if (segs.Length == 0) throw new IOException("a file path is required");
        var dir = OpenDir(root, segs, segs.Length - 1, create: false);
        try
        {
            // O_NONBLOCK: opening a FIFO for reading would otherwise wait for a writer for ever. O_NOCTTY: opening a terminal device must not make it
            // the controlling terminal. Then only a regular file is accepted; every way out below closes the descriptor.
            var fd = openat(dir, segs[^1], O_NOFOLLOW | O_NONBLOCK | O_NOCTTY | O_CLOEXEC, 0);   // O_RDONLY is 0
            if (fd < 0) throw Fail("cannot open " + segs[^1], Marshal.GetLastPInvokeError());
            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                if (FileType(fd) != S_IFREG) throw new IOException("not a regular file: " + segs[^1]);
                return new FileStream(handle, FileAccess.Read, 4096, false);
            }
            catch { handle.Dispose(); throw; }
        }
        finally { close(dir); }
    }

    /// <summary>Writes through a temporary file in the same folder and renames it over the target, all relative to the verified folder.</summary>
    public static void WriteAtomic(string root, string rel, string content)
    {
        var segs = Split(rel);
        if (segs.Length == 0) throw new IOException("a file path is required");
        var dir = OpenDir(root, segs, segs.Length - 1, create: true);
        var tmp = ".ax-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var renamed = false;
        try
        {
            var fd = openat(dir, tmp, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0x1A4 /* 0644 */);
            if (fd < 0) throw Fail("cannot create the temporary file", Marshal.GetLastPInvokeError());
            // openat is variadic; on some systems the mode argument does not arrive, so the mode is set explicitly.
            fchmod(fd, 0x1A4);
            using (var fs = new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: true), FileAccess.Write, 4096, false))
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                fs.Write(bytes, 0, bytes.Length);
            }
            if (renameat(dir, tmp, dir, segs[^1]) != 0) throw Fail("cannot move the file into place", Marshal.GetLastPInvokeError());
            renamed = true;
        }
        finally
        {
            if (!renamed) unlinkat(dir, tmp, 0);
            close(dir);
        }
    }

    /// <summary>
    /// <paramref name="IsLink"/>: a symbolic link, or something else that is neither a file nor a folder (a FIFO, a socket, a device).
    /// <paramref name="Error"/>: a file that is there but could not be opened, with the reason; callers must not treat it as absent.
    /// </summary>
    public readonly record struct Entry(string Name, bool IsDirectory, bool IsLink, long Length, string? Error = null);

    /// <summary>Test hook: the current thread sees every entry type as unknown, as on a file system that does not report it. False in the program.</summary>
    [ThreadStatic] internal static bool TypesUnknown;

    /// <summary>Lists a folder from its descriptor. The folder is opened without following links, so the names are those of the folder that was checked.</summary>
    public static List<Entry> List(string root, string rel) => List(root, Split(rel));

    /// <summary><see cref="List(string, string)"/> for a folder found by an earlier listing, whatever its name or depth.</summary>
    public static List<Entry> ListListed(string root, string rel) => List(root, SplitListed(rel));

    private static List<Entry> List(string root, string[] segs)
    {
        var dir = OpenDir(root, segs, segs.Length, create: false);
        try
        {
            var names = new List<(string Name, int Type)>();
            var dupFd = dup(dir);
            if (dupFd < 0) throw Fail("cannot list the folder", Marshal.GetLastPInvokeError());
            var d = fdopendir(dupFd);
            if (d == IntPtr.Zero) { var e = Marshal.GetLastPInvokeError(); close(dupFd); throw Fail("cannot list the folder", e); }
            try
            {
                for (var p = ReadDir(d); p != IntPtr.Zero; p = ReadDir(d))
                {
                    string name; int type;
                    if (Mac) { name = Marshal.PtrToStringUTF8(p + 21)!; type = Marshal.ReadByte(p, 20); }
                    else { name = Marshal.PtrToStringUTF8(p + 19)!; type = Marshal.ReadByte(p, 18); }
                    if (name is "." or "..") continue;
                    names.Add((name, TypesUnknown ? 0 : type));
                }
            }
            finally { closedir(d); }

            var result = new List<Entry>();
            foreach (var (name, type) in names)
            {
                // DT_DIR 4, DT_LNK 10. A file is opened for its size; an unknown type is decided by what the opened entry is.
                if (type == 10) result.Add(new Entry(name, false, true, 0));
                else if (type == 4) result.Add(new Entry(name, true, false, 0));
                else if (Look(dir, name) is { } entry) result.Add(entry);
            }
            return result;
        }
        finally { close(dir); }
    }

    /// <summary>What one entry of an opened folder is, from its own descriptor. Null when it is gone since the folder was read.</summary>
    private static Entry? Look(int dir, string name)
    {
        var fd = openat(dir, name, O_NOFOLLOW | O_NONBLOCK | O_NOCTTY | O_CLOEXEC, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == (Mac ? ELOOP_MAC : ELOOP_LINUX)) return new Entry(name, false, true, 0);                          // a link
            if (errno == ENXIO || (Mac && errno == EOPNOTSUPP_MAC)) return new Entry(name, false, true, 0);                 // a socket, or a device with no driver
            if (errno == ENOENT && !name.Contains('\uFFFD')) return null;
            return new Entry(name, false, false, 0, errno == ENOENT ? "its name is not valid UTF-8" : $"it cannot be opened (errno {errno})");
        }
        using var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        return FileType(fd) switch
        {
            S_IFREG => new Entry(name, false, false, RandomAccess.GetLength(handle)),
            S_IFDIR => new Entry(name, true, false, 0),
            0 => new Entry(name, false, false, 0, "its type cannot be read"),
            _ => new Entry(name, false, true, 0),
        };
    }
}
