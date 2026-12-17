using System.Diagnostics;
using Autonomix.Api;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

/// <summary>
/// Work order 3, Fix 3: the lock on the data folder itself. Deleting the lock file must not let a second instance start; the lock must not be
/// inherited by processes the platform starts; and it must not be bypassed by another spelling of the same folder.
/// </summary>
public class FolderLockTests
{
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-flock-" + Guid.NewGuid().ToString("N"));
    private static void Clean(string d) { try { Directory.Delete(d, true); } catch { } }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    [Fact]
    public void Deleting_the_lock_file_does_not_let_a_second_instance_in()
    {
        var dir = NewDir();
        try
        {
            using var held = InstanceLock.Acquire(dir);
            File.Delete(Path.Combine(dir, InstanceLock.FileName));

            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
            Assert.Contains("already using", e.Message);
            Assert.Contains("changed nothing", e.Message);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void Replacing_the_lock_file_with_a_copy_does_not_let_a_second_instance_in()
    {
        var dir = NewDir();
        try
        {
            using var held = InstanceLock.Acquire(dir);
            var f = Path.Combine(dir, InstanceLock.FileName);
            File.Delete(f); File.WriteAllText(f, "");
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void A_symlink_to_the_folder_is_the_same_folder()
    {
        var dir = NewDir();
        var link = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            Directory.CreateSymbolicLink(link, dir);
            using var held = InstanceLock.Acquire(dir);
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(link));
            File.Delete(Path.Combine(dir, InstanceLock.FileName));
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(link));   // also with the lock file gone
        }
        finally { try { File.Delete(link); } catch { } Clean(dir); }
    }

    [Fact]
    public void A_path_with_dot_dot_is_the_same_folder()
    {
        var dir = NewDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            using var held = InstanceLock.Acquire(dir);
            File.Delete(Path.Combine(dir, InstanceLock.FileName));
            var roundabout = Path.Combine(dir, "sub", "..", "sub", "..");
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(roundabout));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void A_hard_link_to_the_lock_file_in_another_folder_does_not_make_a_second_lock()
    {
        var dir = NewDir();
        var other = NewDir();
        try
        {
            using var held = InstanceLock.Acquire(dir);
            Directory.CreateDirectory(other);
            Run("ln", Path.Combine(dir, InstanceLock.FileName), Path.Combine(other, InstanceLock.FileName));
            // The linked file is the same file, so the file lock is the same lock: the other folder is refused, not started beside the first.
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(other));
            // And the folder itself is still held although its lock file is gone.
            File.Delete(Path.Combine(dir, InstanceLock.FileName));
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
        }
        finally { Clean(dir); Clean(other); }
    }

    [Fact]
    public void A_process_this_one_starts_does_not_inherit_the_lock()
    {
        var dir = NewDir();
        try
        {
            var held = InstanceLock.Acquire(dir);
            using var child = Process.Start(new ProcessStartInfo("sleep", "60") { RedirectStandardError = true })!;
            try
            {
                held.Dispose();
                // If the child had inherited the descriptor, the folder would still be locked while it lives.
                using var again = InstanceLock.Acquire(dir);
                Assert.False(child.HasExited);
            }
            finally { child.Kill(); child.WaitForExit(); }
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task A_second_process_is_refused_with_exit_code_3_although_the_first_ones_lock_file_was_deleted_and_its_task_stays_running()
    {
        var dir = NewDir();
        try
        {
            using var first = await ChildHost.StartAsync(dir);
            Assert.False(first.Process.HasExited, first.Output);
            var running = ChildHost.InsertTask(dir, "Running");
            File.Delete(Path.Combine(dir, InstanceLock.FileName));

            using var second = await ChildHost.StartAsync(dir);
            Assert.True(await second.WaitForExitAsync(), "the second instance should have exited: " + second.Output);
            Assert.Equal(InstanceLock.ExitCode, second.Process.ExitCode);
            Assert.Contains("another", second.Output, StringComparison.OrdinalIgnoreCase);
            Assert.False(first.Process.HasExited);
            Assert.Equal("Running", ChildHost.StatusOf(dir, running));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void The_folder_lock_works_on_an_external_volume_when_one_is_mounted_here()
    {
        // Evidence for a machine that keeps the repository on an external volume: the volume this test runs from, when it is one. Skipped
        // elsewhere (CI). No volume name is written here.
        var parts = AppContext.BaseDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!OperatingSystem.IsMacOS() || parts.Length < 2 || parts[0] != "Volumes") return;
        var volume = "/" + parts[0] + "/" + parts[1];
        var dir = Path.Combine(volume, "autonomix-flock-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var held = InstanceLock.Acquire(dir);
            File.Delete(Path.Combine(dir, InstanceLock.FileName));
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void The_descriptor_is_close_on_exec_and_is_released_on_dispose()
    {
        var dir = NewDir();
        try
        {
            Directory.CreateDirectory(dir);
            var f = FolderLock.TryTake(dir)!;
            Assert.True(f.IsCloseOnExec);
            Assert.Null(FolderLock.TryTake(dir));
            f.Dispose();
            using var again = FolderLock.TryTake(dir);
            Assert.NotNull(again);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void A_file_system_that_ignores_folder_locks_is_refused_and_releases_everything()
    {
        var dir = NewDir();
        try
        {
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir, _ => false, p => new FileStream(p, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1), _ => true));
            Assert.Contains("does not enforce folder locks", e.Message);
            using var again = InstanceLock.Acquire(dir);   // the failed attempt released both locks
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void A_folder_that_cannot_be_locked_is_refused_not_started_without_a_lock()
    {
        var dir = NewDir();
        try
        {
            // The folder is made, then replaced by a file: opening it for the folder lock works as a file, but the lock file cannot be created inside.
            File.WriteAllText(dir, "x");
            Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
        }
        finally { try { File.Delete(dir); } catch { } }
    }
}
