using System.Security.Cryptography;
using Autonomix.Api;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

/// <summary>ENH-010: one running instance per data folder, on one machine. This is not distributed locking.</summary>
public class InstanceLockTests
{
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-lock-" + Guid.NewGuid().ToString("N"));

    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];

    [Fact]
    public async Task A_second_host_in_this_process_on_the_same_folder_is_refused_before_it_touches_anything()
    {
        var dir = NewDir();
        try
        {
            await using var first = ApiApp.Build(Args(dir));
            await ApiApp.InitialiseAsync(first);
            await first.StartAsync();
            var token = Path.Combine(dir, ApiApp.TokenFileName);
            var before = (File.GetLastWriteTimeUtc(token), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(token))));

            var e = Assert.ThrowsAny<Exception>(() => ApiApp.Build(Args(dir)));
            Assert.Contains("another", e.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, (File.GetLastWriteTimeUtc(token), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(token)))));
            await first.StopAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task The_folder_can_be_used_again_after_a_normal_stop()
    {
        var dir = NewDir();
        try
        {
            var first = ApiApp.Build(Args(dir));
            await ApiApp.InitialiseAsync(first);
            await first.StartAsync();
            await first.StopAsync();
            await first.DisposeAsync();

            await using var second = ApiApp.Build(Args(dir));
            await ApiApp.InitialiseAsync(second);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_second_process_is_refused_with_a_message_and_an_exit_code_and_the_first_ones_running_task_stays_running()
    {
        var dir = NewDir();
        try
        {
            using var first = await ChildHost.StartAsync(dir);
            Assert.False(first.Process.HasExited, first.Output);
            var running = ChildHost.InsertTask(dir, "Running");

            using var second = await ChildHost.StartAsync(dir);
            Assert.True(await second.WaitForExitAsync(), "the second instance should have exited: " + second.Output);
            Assert.NotEqual(0, second.Process.ExitCode);
            Assert.Contains("another", second.Output, StringComparison.OrdinalIgnoreCase);

            Assert.False(first.Process.HasExited);
            Assert.Equal("Running", ChildHost.StatusOf(dir, running));   // the second one's recovery did not mark it Interrupted
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task The_lock_is_free_after_the_process_is_killed()
    {
        var dir = NewDir();
        try
        {
            using (var first = await ChildHost.StartAsync(dir))
            {
                Assert.False(first.Process.HasExited, first.Output);
                first.Kill();
                Assert.True(await first.WaitForExitAsync());
            }
            using var second = await ChildHost.StartAsync(dir);
            Assert.False(second.Process.HasExited, second.Output);   // started, so the lock was free
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task The_health_check_does_not_need_the_lock()
    {
        var dir = NewDir();
        try
        {
            using var first = await ChildHost.StartAsync(dir);
            Assert.False(first.Process.HasExited, first.Output);
            var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(ChildHost.ApiDll()); psi.ArgumentList.Add("--healthcheck");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            // It asks the fixed production address, so its exit code says nothing about this folder; what matters is that it never reached the lock.
            Assert.DoesNotContain("another", text, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(3, p.ExitCode);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_file_system_that_ignores_locks_is_refused_with_a_clear_message()
    {
        var dir = NewDir();
        try
        {
            // Stands in for a disk where a second open of a locked file succeeds.
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir, _ => true));
            Assert.Contains("does not enforce file locks", e.Message);
            using var again = InstanceLock.Acquire(dir);   // and the failed attempt released its handle
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void The_second_acquire_of_a_held_folder_names_the_folder_and_says_nothing_was_changed()
    {
        var dir = NewDir();
        try
        {
            using var held = InstanceLock.Acquire(dir);
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
            Assert.Contains(dir, e.Message);
            Assert.Contains("changed nothing", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static int Errno(string what) => what == "locked"
        ? (OperatingSystem.IsWindows() ? unchecked((int)0x80070020) : OperatingSystem.IsLinux() ? 11 : 35)
        : 28;   // ENOSPC: no space left on device

    [Fact]
    public void A_lock_held_by_another_is_reported_as_another_instance()
    {
        var dir = NewDir();
        try
        {
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir, _ => false, _ => throw new IOException("busy", Errno("locked"))));
            Assert.Contains("Another Autonomix instance", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_full_disk_is_not_reported_as_another_instance_and_the_original_error_is_kept()
    {
        var dir = NewDir();
        try
        {
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir, _ => false, _ => throw new IOException("No space left on device", Errno("full"))));
            Assert.DoesNotContain("Another", e.Message);
            Assert.Contains("No space left on device", e.Message);
            Assert.Contains("did not start", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_folder_that_cannot_be_written_is_refused_with_the_original_error_not_as_another_instance()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;   // root ignores file modes
        var dir = NewDir();
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
            Assert.DoesNotContain("Another", e.Message);
            Assert.Contains("denied", e.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_lock_file_that_is_a_folder_is_refused_with_the_original_error()
    {
        var dir = NewDir();
        Directory.CreateDirectory(Path.Combine(dir, InstanceLock.FileName));
        try
        {
            var e = Assert.Throws<InstanceLockException>(() => InstanceLock.Acquire(dir));
            Assert.DoesNotContain("Another", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
