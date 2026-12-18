using System.Runtime.InteropServices;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Tests;

/// <summary>
/// A FIFO (named pipe) in the workspace. open(O_RDONLY) on a FIFO blocks until a writer appears, so a listing, a search or a snapshot that opens
/// every entry used to hang. Each call runs with a timeout; the file is opened without blocking and only regular files are accepted.
/// </summary>
public class FifoTests
{
    [DllImport("libc", SetLastError = true)] private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private sealed class Ws : IDisposable
    {
        public string Base = Path.Combine(Path.GetTempPath(), "autonomix-fifo-" + Guid.NewGuid().ToString("N"));
        public string Root;
        public string Fifo;
        public Ws()
        {
            Root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Base, "ws")).FullName);
            Directory.CreateDirectory(Path.Combine(Root, "src"));
            File.WriteAllText(Path.Combine(Root, "src", "plain.txt"), "needle in a plain file");
            Fifo = Path.Combine(Root, "src", "pipe");
            Assert.Equal(0, mkfifo(Fifo, 0x1A4));
        }
        public void Dispose()
        {
            // a call that is still blocked in open() is released by opening the other end, so no thread is left behind
            try { Directory.Delete(Base, true); } catch { }
        }
    }

    private static async Task<T> Within<T>(Func<T> work, Ws ws, string what)
    {
        var task = Task.Run(work);
        if (await Task.WhenAny(task, Task.Delay(Limit)) != task)
        {
            // release the blocked open() by giving the FIFO a writer, then fail
            try { using var w = File.Open(ws.Fifo, FileMode.Open, FileAccess.Write); } catch { }
            throw new Xunit.Sdk.XunitException($"{what} hung on a FIFO in the workspace (no result in {Limit.TotalSeconds:0} s)");
        }
        return await task;
    }

    [Fact]
    public async Task Listing_a_folder_with_a_FIFO_returns_and_does_not_list_the_FIFO_as_a_file()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        var entries = await Within(() => SafeFs.List(ws.Root, "src"), ws, "SafeFs.List");
        var pipe = entries.Single(e => e.Name == "pipe");
        Assert.False(pipe.IsDirectory);
        Assert.True(pipe.IsLink, "a FIFO is not a plain file and must not be shown as one");
        Assert.Contains(entries, e => e.Name == "plain.txt" && !e.IsLink && e.Length > 0);
    }

    [Fact]
    public async Task Reading_a_FIFO_is_refused_without_blocking()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        await Within(() =>
        {
            Assert.Throws<ToolFailure>(() => FileToolSupport.OpenRead(ws.Root, "src/pipe", ws.Fifo));
            Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "src/pipe"));
            return 0;
        }, ws, "OpenRead");
        using var ok = SafeFs.OpenRead(ws.Root, "src/plain.txt");     // a regular file is still read
        Assert.True(ok.Length > 0);
    }

    [Fact]
    public async Task Searching_a_workspace_with_a_FIFO_finds_the_regular_file_and_returns()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        // the walk the search tool does: list, then open every listed file
        var found = await Within(() =>
        {
            var hits = new List<string>();
            foreach (var e in SafeFs.List(ws.Root, "src").Where(e => !e.IsDirectory && !e.IsLink))
            {
                try { using var fs = FileToolSupport.OpenRead(ws.Root, "src/" + e.Name, Path.Combine(ws.Root, "src", e.Name)); if (new StreamReader(fs).ReadToEnd().Contains("needle")) hits.Add(e.Name); }
                catch (ToolFailure) { }
            }
            return hits;
        }, ws, "search walk");
        Assert.Equal(["plain.txt"], found);
    }

    [Fact]
    public async Task A_run_snapshot_of_a_workspace_with_a_FIFO_completes_and_leaves_the_FIFO_out()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        var dest = Path.Combine(ws.Base, "snap");
        Directory.CreateDirectory(dest);
        var (_, files) = await Within(() => ContainerRunner.Snapshot(ws.Root, dest, CancellationToken.None), ws, "Snapshot");
        Assert.Equal(1, files);
        Assert.True(File.Exists(Path.Combine(dest, "src", "plain.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "src", "pipe")));
    }
}
