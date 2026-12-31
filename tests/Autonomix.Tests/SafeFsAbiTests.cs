using System.Runtime.InteropServices;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Tests;

/// <summary>
/// Round 2, work item 1. The open flags differ per system and architecture, and a wrong O_NOFOLLOW or O_DIRECTORY silently makes the safe
/// open follow links. (1) The table is pinned to values printed by the C headers on real systems. (2) The running platform's table is proved by
/// behaviour: a link at any step is refused. Only the platform the tests run on is exercised at runtime; the other rows are pinned values.
/// </summary>
public class SafeFsAbiTests
{
    [Fact]
    public void Linux_arm64_uses_the_arm_values_that_gcc_prints_there_and_not_the_x86_ones()
    {
        // printed by gcc in a native linux/arm64 container: O_NOFOLLOW=0x8000 O_DIRECTORY=0x4000 O_NONBLOCK=0x800 O_NOCTTY=0x100 O_CLOEXEC=0x80000 st_mode offset=16
        var t = SafeFsAbi.For(macOs: false, linux: true, Architecture.Arm64)!;
        Assert.Equal((0x8000, 0x4000, 0x800, 0x100, 0x80000, 0x40, 0x80, 16, false), (t.NoFollow, t.Directory, t.NonBlock, t.NoCtty, t.CloExec, t.Creat, t.Excl, t.ModeOffset, t.Inode64Stat));
        Assert.NotEqual(SafeFsAbi.LinuxX64.NoFollow, t.NoFollow);
        Assert.NotEqual(SafeFsAbi.LinuxX64.Directory, t.Directory);
    }

    [Fact]
    public void Linux_x64_uses_the_values_that_gcc_prints_there()
    {
        // linux/amd64: O_NOFOLLOW=0x20000 O_DIRECTORY=0x10000 O_NOCTTY=0x100 st_mode offset=24
        var t = SafeFsAbi.For(macOs: false, linux: true, Architecture.X64)!;
        Assert.Equal((0x20000, 0x10000, 0x800, 0x100, 0x80000, 0x40, 0x80, 24, false), (t.NoFollow, t.Directory, t.NonBlock, t.NoCtty, t.CloExec, t.Creat, t.Excl, t.ModeOffset, t.Inode64Stat));
    }

    [Theory]
    [InlineData(Architecture.Arm64, false)]
    [InlineData(Architecture.X64, true)]
    public void MacOs_keeps_its_values_and_Intel_uses_the_INODE64_fstat(Architecture arch, bool inode64)
    {
        // macOS headers (clang -E -dM): O_NOFOLLOW=0x100 O_DIRECTORY=0x100000 O_NONBLOCK=0x4 O_NOCTTY=0x20000 O_CLOEXEC=0x1000000 O_CREAT=0x200 O_EXCL=0x800;
        // st_mode at 4, 2 bytes, in the 64-bit-inode struct; sys/stat.h declares fstat as __DARWIN_INODE64(fstat), which is "fstat$INODE64" on Intel
        // (arm64 has only that layout under the plain name). The Intel row has never been run: no Intel Mac was available.
        var t = SafeFsAbi.For(macOs: true, linux: false, arch)!;
        Assert.Equal((0x100, 0x100000, 0x4, 0x20000, 0x1000000, 0x200, 0x800, 4, 2, inode64), (t.NoFollow, t.Directory, t.NonBlock, t.NoCtty, t.CloExec, t.Creat, t.Excl, t.ModeOffset, t.ModeSize, t.Inode64Stat));
    }

    [Theory]
    [InlineData(false, true, Architecture.Arm)]        // 32-bit ARM
    [InlineData(false, true, Architecture.Armv6)]
    [InlineData(false, true, Architecture.X86)]
    [InlineData(false, true, Architecture.RiscV64)]
    [InlineData(false, true, Architecture.Ppc64le)]
    [InlineData(false, true, Architecture.S390x)]
    [InlineData(false, true, Architecture.LoongArch64)]
    [InlineData(true, false, Architecture.X86)]
    [InlineData(true, false, Architecture.Arm)]
    [InlineData(false, false, Architecture.X64)]       // neither macOS nor Linux
    [InlineData(false, false, Architecture.Arm64)]
    public void An_unverified_platform_gets_no_table_so_nothing_is_guessed(bool mac, bool linux, Architecture arch) =>
        Assert.Null(SafeFsAbi.For(mac, linux, arch));

    [Fact]
    public void Supported_follows_the_table()
    {
        Assert.Equal(SafeFsAbi.Current() != null, SafeFs.Supported);
    }

    private sealed class Ws : IDisposable
    {
        public readonly string Base = Path.Combine(Path.GetTempPath(), "autonomix-abi-" + Guid.NewGuid().ToString("N"));
        public readonly string Root, Outside;
        public Ws()
        {
            Root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Base, "ws")).FullName);
            Outside = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Base, "outside")).FullName);
            File.WriteAllText(Path.Combine(Outside, "secret.txt"), "HOST SECRET");
            Directory.CreateDirectory(Path.Combine(Root, "src"));
            File.WriteAllText(Path.Combine(Root, "src", "ok.txt"), "inside");
        }
        public void Dispose() { try { Directory.Delete(Base, true); } catch { } }
    }

    [Fact]
    public void A_link_to_a_file_outside_the_workspace_is_refused_and_nothing_is_read()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        File.CreateSymbolicLink(Path.Combine(ws.Root, "src", "leak.txt"), Path.Combine(ws.Outside, "secret.txt"));   // O_NOFOLLOW on the last part
        Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "src/leak.txt"));
        Assert.Throws<ToolFailure>(() => FileToolSupport.OpenRead(ws.Root, "src/leak.txt", Path.Combine(ws.Root, "src", "leak.txt")));
        using var ok = SafeFs.OpenRead(ws.Root, "src/ok.txt");
        Assert.Equal("inside", new StreamReader(ok).ReadToEnd());
    }

    [Fact]
    public void A_link_to_a_folder_outside_the_workspace_is_refused_for_read_list_and_write()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        File.WriteAllText(Path.Combine(ws.Outside, "note.txt"), "HOST SECRET");
        Directory.CreateSymbolicLink(Path.Combine(ws.Root, "src", "out"), ws.Outside);   // O_NOFOLLOW | O_DIRECTORY on a middle part
        Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "src/out/note.txt"));
        Assert.Throws<IOException>(() => SafeFs.List(ws.Root, "src/out"));
        Assert.Throws<IOException>(() => SafeFs.WriteAtomic(ws.Root, "src/out/new.txt", "ESCAPED"));
        Assert.False(File.Exists(Path.Combine(ws.Outside, "new.txt")));
        Assert.Empty(Directory.GetFiles(ws.Outside, ".ax-*"));
        // the link is seen as a link by the listing, never as a folder to enter
        Assert.True(SafeFs.List(ws.Root, "src").Single(e => e.Name == "out").IsLink);
    }

    [Fact]
    public void A_link_as_the_workspace_folder_part_of_a_deeper_path_is_refused_at_every_depth()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        Directory.CreateDirectory(Path.Combine(ws.Outside, "deep"));
        File.WriteAllText(Path.Combine(ws.Outside, "deep", "x.txt"), "HOST SECRET");
        Directory.CreateDirectory(Path.Combine(ws.Root, "a"));
        Directory.CreateSymbolicLink(Path.Combine(ws.Root, "a", "b"), ws.Outside);
        Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "a/b/deep/x.txt"));
        Assert.Throws<IOException>(() => SafeFs.List(ws.Root, "a/b/deep"));
    }

    [DllImport("libc", SetLastError = true)] private static extern int mkfifo([System.Runtime.InteropServices.MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [Fact]
    public void Refusing_a_non_regular_file_again_and_again_leaves_no_descriptor_open()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        Assert.Equal(0, mkfifo(Path.Combine(ws.Root, "src", "pipe"), 0x1A4));
        int Open() => Directory.GetFileSystemEntries(OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd").Length;
        for (var i = 0; i < 50; i++) Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "src/pipe"));   // warm-up
        var before = Open();
        for (var i = 0; i < 3000; i++) Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "src/pipe"));
        Assert.True(Open() < before + 1500, $"descriptors went from {before} to {Open()} over 3000 refused opens (a leak would add about 3000; other tests run in parallel and add a few)");
    }
}
