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
    private const int EEXIST = 17, ELOOP_MAC = 62, ELOOP_LINUX = 40, ENOENT = 2, ENOTDIR = 20, EMLINK_MAC = 31;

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

    /// <summary>
    /// True only for a regular file, decided from fstat on the descriptor that is already open (never from a name or from d_type, which can be
    /// stale or unknown). st_mode sits at a fixed place in struct stat: 4 on macOS, 24 on Linux x86-64, 16 on Linux arm64.
    /// </summary>
    private static bool IsRegularFile(int fd)
    {
        var buf = new byte[256];
        int rc;
        try { rc = T.Inode64Stat ? fstatInode64_(fd, buf) : fstat_(fd, buf); }
        catch (EntryPointNotFoundException)
        {
            if (T.StatVer < 0) return false;   // macOS has no other entry point to try: refuse
            try { rc = fxstat_(T.StatVer, fd, buf); } catch (EntryPointNotFoundException) { return false; }   // glibc before 2.33
        }
        if (rc != 0) return false;
        var mode = T.ModeSize == 2 ? BitConverter.ToUInt16(buf, T.ModeOffset) : BitConverter.ToUInt32(buf, T.ModeOffset);
        return (mode & 0xF000) == 0x8000;   // S_IFREG
    }

    private static string[] Split(string rel)
    {
        if (!PathGuard.TrySplit(rel, out var segs, out var err)) throw new IOException(err);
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
    public static FileStream OpenRead(string root, string rel)
    {
        var segs = Split(rel);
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
                if (!IsRegularFile(fd)) throw new IOException("not a regular file: " + segs[^1]);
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

    public readonly record struct Entry(string Name, bool IsDirectory, bool IsLink, long Length);

    /// <summary>Lists a folder from its descriptor. The folder is opened without following links, so the names are those of the folder that was checked.</summary>
    public static List<Entry> List(string root, string rel)
    {
        var segs = Split(rel);
        var dir = OpenDir(root, segs, segs.Length, create: false);
        var names = new List<(string Name, int Type)>();
        var dupFd = dup(dir);
        close(dir);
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
                names.Add((name, type));
            }
        }
        finally { closedir(d); }

        var result = new List<Entry>();
        foreach (var (name, type) in names)
        {
            // DT_DIR 4, DT_REG 8, DT_LNK 10; anything else (or unknown) is looked at through the verified folder.
            if (type == 10) { result.Add(new Entry(name, false, true, 0)); continue; }
            if (type == 4) { result.Add(new Entry(name, true, false, 0)); continue; }
            var rel2 = segs.Length == 0 ? name : string.Join('/', segs) + "/" + name;
            try { using var fs = OpenRead(root, rel2); result.Add(new Entry(name, false, false, fs.Length)); }
            catch (IOException) { result.Add(new Entry(name, false, true, 0)); }   // refused to open: a link, or not a plain file; not listed as one
        }
        return result;
    }
}
