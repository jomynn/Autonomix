using System.Diagnostics;
using System.Runtime.InteropServices;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;
using Xunit.Abstractions;

namespace Autonomix.Tests;

/// <summary>
/// Work order 4, item 2: the gap between the path check and the file operation (docs/04, "residual risk"). While the write tool's exact steps
/// run in a loop (the check, then the atomic write), another thread swaps a folder inside the workspace and a symbolic link to a folder outside
/// it, atomically, as fast as it can. A file that appears outside the workspace is an escape.
/// </summary>
public class PathRaceTests(ITestOutputHelper output)
{
    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)] private static extern int RenameXNp(string from, string to, uint flags);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)] private static extern int RenameAt2(int fromFd, string from, int toFd, string to, uint flags);

    /// <summary>Atomically exchanges two directory entries, so the name is always either the folder or the link, never missing.</summary>
    private static bool Exchange(string a, string b)
    {
        if (OperatingSystem.IsMacOS()) return RenameXNp(a, b, 2 /* RENAME_SWAP */) == 0;
        if (OperatingSystem.IsLinux()) return RenameAt2(-100 /* AT_FDCWD */, a, -100, b, 2 /* RENAME_EXCHANGE */) == 0;
        return false;
    }

    private static int Seconds => int.TryParse(Environment.GetEnvironmentVariable("AUTONOMIX_RACE_SECONDS"), out var s) ? s : 8;

    [Fact]
    public async Task A_folder_swapped_for_a_link_while_the_write_tool_runs_in_a_loop_never_writes_outside_the_workspace()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-race-" + Guid.NewGuid().ToString("N"));
        var root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "ws")).FullName);
        var outside = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "outside")).FullName);
        Directory.CreateDirectory(Path.Combine(root, "src", "sub"));
        Directory.CreateSymbolicLink(Path.Combine(root, "src", "swap"), outside);
        var sub = Path.Combine(root, "src", "sub");
        var swap = Path.Combine(root, "src", "swap");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(Seconds));
            long swaps = 0, attempts = 0, written = 0, denied = 0, escapes = 0;

            var swapper = Task.Run(() => { while (!stop.IsCancellationRequested) { if (Exchange(sub, swap)) Interlocked.Increment(ref swaps); } });
            var writers = Enumerable.Range(0, 3).Select(n => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Interlocked.Increment(ref attempts);
                    // exactly what WriteFileTool.RunAsync does: the check (Recheck), then the atomic write (a link found while writing is refused)
                    GuardResult r;
                    try { r = PathGuard.Resolve(root, "src/sub/target.txt", Access.Write, ["src"]); }
                    catch (IOException) { Interlocked.Increment(ref denied); continue; }   // the entry changed under the check itself: the call fails, nothing is written
                    if (!r.Allowed) { Interlocked.Increment(ref denied); continue; }
                    try { FileToolSupport.WriteAtomic(root, r.RelPath, r.FullPath, "ESCAPED " + n); Interlocked.Increment(ref written); }
                    catch (ToolFailure) { Interlocked.Increment(ref denied); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    if (Directory.EnumerateFileSystemEntries(outside).Any()) { Interlocked.Increment(ref escapes); stop.Cancel(); }
                }
            })).ToArray();
            await Task.WhenAll(writers.Append(swapper));

            var leaked = Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName).ToArray();
            output.WriteLine($"{Seconds} s: {attempts} attempts ({written} written inside, {denied} denied at the check), {swaps} swaps of the folder and the link; files outside the workspace: {leaked.Length}");
            Assert.True(leaked.Length == 0, $"ESCAPE: written outside the workspace after {attempts} attempts and {swaps} swaps: {string.Join(", ", leaked)}");
        }
        finally { try { Directory.Delete(baseDir, true); } catch { } }
    }

    [Fact]
    public async Task A_folder_swapped_for_a_link_while_the_read_and_list_tools_run_in_a_loop_never_shows_what_is_outside_the_workspace()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-race-" + Guid.NewGuid().ToString("N"));
        var root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "ws")).FullName);
        var outside = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "outside")).FullName);
        Directory.CreateDirectory(Path.Combine(root, "src", "sub"));
        File.WriteAllText(Path.Combine(root, "src", "sub", "note.txt"), "inside the workspace");
        File.WriteAllText(Path.Combine(outside, "note.txt"), "HOST SECRET");
        File.WriteAllText(Path.Combine(outside, "host-only.txt"), "HOST SECRET");
        Directory.CreateSymbolicLink(Path.Combine(root, "src", "swap"), outside);
        var sub = Path.Combine(root, "src", "sub");
        var swap = Path.Combine(root, "src", "swap");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(Seconds));
            long swaps = 0, reads = 0, lists = 0, leaks = 0;
            var swapper = Task.Run(() => { while (!stop.IsCancellationRequested) { if (Exchange(sub, swap)) Interlocked.Increment(ref swaps); } });
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    GuardResult r;
                    try { r = PathGuard.Resolve(root, "src/sub/note.txt", Access.Read, []); } catch (IOException) { continue; }
                    if (!r.Allowed) continue;
                    try
                    {
                        using var fs = FileToolSupport.OpenRead(root, r.RelPath, r.FullPath);
                        var text = new StreamReader(fs).ReadToEnd();
                        Interlocked.Increment(ref reads);
                        if (text.Contains("HOST SECRET")) { Interlocked.Increment(ref leaks); stop.Cancel(); }
                    }
                    catch (ToolFailure) { } catch (IOException) { }
                }
            });
            var lister = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    GuardResult r;
                    try { r = PathGuard.Resolve(root, "src/sub", Access.Read, [], allowRoot: true); } catch (IOException) { continue; }
                    if (!r.Allowed) continue;
                    try
                    {
                        var names = SafeFs.List(root, r.RelPath).Select(e => e.Name).ToArray();
                        Interlocked.Increment(ref lists);
                        if (names.Contains("host-only.txt")) { Interlocked.Increment(ref leaks); stop.Cancel(); }
                    }
                    catch (IOException) { }
                }
            });
            await Task.WhenAll(swapper, reader, lister);
            output.WriteLine($"{Seconds} s: {reads} reads and {lists} listings that went through, {swaps} swaps; leaks: {leaks}");
            Assert.True(reads > 0 && lists > 0, "the loop never got through; the test proves nothing");
            Assert.Equal(0, leaks);
        }
        finally { try { Directory.Delete(baseDir, true); } catch { } }
    }

    [Fact]
    public async Task A_folder_swapped_for_a_link_while_a_run_snapshot_is_copied_never_pulls_outside_files_into_the_snapshot()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-race-" + Guid.NewGuid().ToString("N"));
        var root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "ws")).FullName);
        var outside = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "outside")).FullName);
        Directory.CreateDirectory(Path.Combine(root, "src", "sub"));
        File.WriteAllText(Path.Combine(root, "src", "sub", "note.txt"), "inside the workspace");
        File.WriteAllText(Path.Combine(outside, "note.txt"), "HOST SECRET");
        File.WriteAllText(Path.Combine(outside, "host-only.txt"), "HOST SECRET");
        Directory.CreateSymbolicLink(Path.Combine(root, "src", "swap"), outside);
        var sub = Path.Combine(root, "src", "sub");
        var swap = Path.Combine(root, "src", "swap");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(Seconds));
            long swaps = 0, snapshots = 0, refused = 0, leaks = 0;
            var swapper = Task.Run(() => { while (!stop.IsCancellationRequested) { if (Exchange(sub, swap)) Interlocked.Increment(ref swaps); } });
            var copier = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var dest = Path.Combine(baseDir, "snap-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(dest);
                    try { Autonomix.Platform.Execution.ContainerRunner.Snapshot(root, dest, CancellationToken.None); Interlocked.Increment(ref snapshots); }
                    catch (IOException) { Interlocked.Increment(ref refused); }
                    catch (UnauthorizedAccessException) { Interlocked.Increment(ref refused); }
                    var text = string.Concat(Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
                    if (text.Contains("HOST SECRET")) { Interlocked.Increment(ref leaks); stop.Cancel(); }
                    Directory.Delete(dest, true);
                }
            });
            await Task.WhenAll(swapper, copier);
            output.WriteLine($"{Seconds} s: {snapshots} snapshots completed, {refused} refused because a link was found, {swaps} swaps; leaks: {leaks}");
            Assert.True(snapshots > 0, "no snapshot completed; the test proves nothing");
            Assert.Equal(0, leaks);
        }
        finally { try { Directory.Delete(baseDir, true); } catch { } }
    }
}

