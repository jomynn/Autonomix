using System.Diagnostics;
using Autonomix.Platform.Config;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Workspaces;
using Autonomix.Platform.Execution;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

public class ContainerArgsTests
{
    private static RunProfile Profile() => new()
    {
        Id = "t", Image = "python:3.13-alpine", Command = ["python", "-m", "unittest"], Env = { ["FOO"] = "bar" },
    };

    [Fact]
    public void Run_arguments_contain_every_control_and_none_of_the_dangerous_flags()
    {
        var a = ContainerRunner.BuildArgs(Profile(), "ax-1", "/data/runs/1/ws");
        var s = string.Join(' ', a);
        foreach (var must in new[] { "--network none", "--read-only", "--cap-drop ALL", "--security-opt no-new-privileges", "--user 65534:65534",
                     "--pull never", "--pids-limit", "--memory 512m", "--memory-swap 512m", "--cpus", "type=bind,src=/data/runs/1/ws,dst=/workspace,readonly" })
            Assert.Contains(must, s);
        // exact option names: "--pid" must not be confused with the allowed "--pids-limit"
        foreach (var never in new[] { "--privileged", "--cap-add", "--net", "--pid", "--ipc", "--uts", "--device", "--userns", "--volume", "-v", "--volumes-from", "--env-file", "--add-host", "--group-add", "--sysctl" })
            Assert.DoesNotContain(never, a);
        Assert.DoesNotContain("docker.sock", s);
        Assert.DoesNotContain("unconfined", s);
        Assert.DoesNotContain("apparmor", s);
        Assert.Single(a.Where(x => x == "--network"));
        Assert.Single(a.Where(x => x == "--mount"));
        // the image comes after all docker options, and the profile command after the image
        Assert.Equal(new[] { "python:3.13-alpine", "python", "-m", "unittest" }, a.TakeLast(4).ToArray());
        // only the profile's variables and HOME are set
        Assert.Equal(new[] { "HOME=/tmp", "FOO=bar" }, a.Where((x, i) => i > 0 && a[i - 1] == "-e").ToArray());
    }

    [Theory]
    [InlineData("network", "host")]
    [InlineData("image", "--privileged")]
    [InlineData("image", "evil image")]
    [InlineData("mem", "0")]
    [InlineData("cpus", "64")]
    [InlineData("timeout", "0")]
    [InlineData("env", "A B")]
    [InlineData("command", "")]
    public void Unsafe_profiles_are_refused(string field, string value)
    {
        var p = Profile();
        switch (field)
        {
            case "network": p.Network = value; break;
            case "image": p.Image = value; break;
            case "mem": p.MemoryMb = int.Parse(value); break;
            case "cpus": p.Cpus = double.Parse(value); break;
            case "timeout": p.TimeoutSeconds = int.Parse(value); break;
            case "env": p.Env[value] = "x"; break;
            case "command": p.Command.Clear(); break;
        }
        Assert.Throws<ContainerException>(() => ContainerRunner.ValidateProfile(p));
    }

    [Fact]
    public void Snapshot_copies_regular_files_only_and_the_hash_follows_the_content()
    {
        var root = Path.Combine(Path.GetTempPath(), "ax-snap-" + Guid.NewGuid().ToString("N"));
        var d1 = Path.Combine(Path.GetTempPath(), "ax-snap-d1-" + Guid.NewGuid().ToString("N"));
        var d2 = Path.Combine(Path.GetTempPath(), "ax-snap-d2-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src")); Directory.CreateDirectory(Path.Combine(root, ".git"));
            File.WriteAllText(Path.Combine(root, "src", "a.py"), "print(1)");
            File.WriteAllText(Path.Combine(root, ".git", "config"), "x");
            File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1");
            File.WriteAllText(Path.Combine(root, "server.pem"), "key");
            File.WriteAllText(Path.Combine(root, ".ax-123.tmp"), "tmp");
            File.CreateSymbolicLink(Path.Combine(root, "link"), "/etc/passwd");
            Directory.CreateDirectory(d1); Directory.CreateDirectory(d2);

            var (sha1, n1) = ContainerRunner.Snapshot(root, d1, default);
            Assert.Equal(1, n1);
            Assert.Equal(new[] { "src" }, Directory.GetFileSystemEntries(d1).Select(Path.GetFileName).ToArray());
            File.WriteAllText(Path.Combine(root, "src", "a.py"), "print(2)");
            var (sha2, _) = ContainerRunner.Snapshot(root, d2, default);
            Assert.NotEqual(sha1, sha2);
        }
        finally { foreach (var d in new[] { root, d1, d2 }) try { Directory.Delete(d, true); } catch { } }
    }
}

public class TestResultParserTests
{
    [Fact]
    public void Unittest_ok() => Assert.Equal(new TestTotals(3, 0, 0, 3, "unittest"), TestResultParser.Parse("...\n----\nRan 3 tests in 0.001s\n\nOK\n"));

    [Fact]
    public void Unittest_failures_and_skips()
    {
        var t = TestResultParser.Parse("Ran 5 tests in 0.01s\n\nFAILED (failures=1, errors=1, skipped=1)\n")!;
        Assert.Equal((2, 2, 1, 5), (t.Passed, t.Failed, t.Skipped, t.Total));
    }

    [Fact]
    public void Unittest_with_skips_but_ok()
    {
        var t = TestResultParser.Parse("Ran 4 tests in 0.01s\n\nOK (skipped=2)\n")!;
        Assert.Equal((2, 0, 2), (t.Passed, t.Failed, t.Skipped));
    }

    [Fact] public void Missing_summary_is_not_guessed() => Assert.Null(TestResultParser.Parse("Ran 3 tests in 0.1s\n"));
    [Fact] public void No_tests_text_is_null() => Assert.Null(TestResultParser.Parse("all good, trust me"));

    [Fact]
    public void Pytest_and_dotnet()
    {
        var p = TestResultParser.Parse("=== 2 failed, 8 passed, 1 skipped in 0.5s ===")!;
        Assert.Equal((8, 2, 1, 11), (p.Passed, p.Failed, p.Skipped, p.Total));
        var d = TestResultParser.Parse("Passed!  - Failed:     0, Passed:    134, Skipped:     0, Total:   134, Duration: 5 s")!;
        Assert.Equal((134, 0, 0, 134), (d.Passed, d.Failed, d.Skipped, d.Total));
    }

    [Theory]
    [InlineData(0, false, 3, 0, 0, true)]
    [InlineData(1, false, 3, 0, 0, false)]
    [InlineData(0, true, 3, 0, 0, false)]
    [InlineData(0, false, 3, 1, 0, false)]
    [InlineData(0, false, 3, 0, 1, false)]
    [InlineData(0, false, 0, 0, 0, false)]    // "no tests ran" is never a pass
    public void Clean_pass_needs_a_real_full_green_run(int exit, bool timedOut, int passed, int failed, int skipped, bool expected) =>
        Assert.Equal(expected, TestResultParser.IsCleanPass(exit, timedOut, new TestTotals(passed, failed, skipped, passed + failed + skipped, "x")));

    [Fact] public void Missing_totals_is_never_a_pass() => Assert.False(TestResultParser.IsCleanPass(0, false, null));
}

[Trait("Category", "Docker")]
[Collection("docker")]
public class ContainerIsolationTests : IDisposable
{
    private readonly TestHost _h;
    private readonly ContainerRunner _runner;
    private readonly string _ws;
    private readonly string _outside;

    public ContainerIsolationTests()
    {
        _h = new TestHost(o => o.RunProfiles.Add(Profile()));
        _runner = _h.Get<ContainerRunner>();
        var baseDir = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(_h.DataDir, "t")).FullName);
        _ws = Directory.CreateDirectory(Path.Combine(baseDir, "ws")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(baseDir, "outside")).FullName;
        File.WriteAllText(Path.Combine(_outside, "host.txt"), "HOST");
        File.WriteAllText(Path.Combine(_ws, ".env"), "SECRET=1");
        Directory.CreateDirectory(Path.Combine(_ws, ".git")); File.WriteAllText(Path.Combine(_ws, ".git", "config"), "x");
        File.CreateSymbolicLink(Path.Combine(_ws, "link"), Path.Combine(_outside, "host.txt"));
        File.WriteAllText(Path.Combine(_ws, "probe.py"), Probe);
    }

    public static RunProfile Profile(string id = "probe", string[]? cmd = null, int timeout = 60) => new()
    {
        Id = id, Image = DockerFactAttribute.Image, Command = (cmd ?? ["python", "probe.py"]).ToList(), TimeoutSeconds = timeout, MemoryMb = 256, PidsLimit = 64,
    };

    private const string Probe = """
        import os, socket
        print("uid", os.getuid())
        print("env", sorted(k for k in os.environ if k.startswith("AX_") or "SECRET" in k or "TOKEN" in k or "PASSWORD" in k or k.endswith("_API_KEY")))
        print("ls", sorted(os.listdir("/workspace")))
        try: open("/workspace/x.txt", "w").write("x"); print("workspace WRITABLE")
        except OSError: print("workspace read-only")
        try: open("/etc/x", "w").write("x"); print("rootfs WRITABLE")
        except OSError: print("rootfs read-only")
        print("sock", os.path.exists("/var/run/docker.sock") or os.path.exists("/run/docker.sock"))
        print("host paths", [p for p in ("/Users", "/Volumes", "/private", "/Library") if os.path.exists(p)])
        s = socket.socket(); s.settimeout(3)
        try: s.connect(("1.1.1.1", 53)); print("NETWORK REACHABLE")
        except OSError: print("network blocked")
        print("caps", [l.split()[1] for l in open("/proc/self/status") if l.startswith("CapEff")])
        """;

    public void Dispose() => _h.Dispose();

    [DockerFact]
    public async Task Test_code_runs_with_the_expected_isolation()
    {
        Environment.SetEnvironmentVariable("AX_HOST_SECRET", "leak-me");
        try
        {
            var r = await _runner.RunAsync(_runner.Find("probe")!, _ws, null, default);
            Assert.Equal(0, r.ExitCode);
            var o = r.Stdout;
            void Has(string text) => Assert.True(o.Contains(text), $"missing '{text}' in output:\n{o}\n{r.Stderr}");
            Has("uid 65534");
            Has("env []");                       // host variables are not inherited
            Assert.DoesNotContain("leak-me", o);
            Has("ls ['probe.py']");              // no .env, no .git, no symlink in the snapshot
            Has("workspace read-only");
            Has("rootfs read-only");
            Has("sock False");
            Has("host paths []");
            Has("network blocked");
            Assert.DoesNotContain("NETWORK REACHABLE", o);
            Has("caps ['0000000000000000']");
        }
        finally { Environment.SetEnvironmentVariable("AX_HOST_SECRET", null); }
        Assert.False(File.Exists(Path.Combine(_ws, "x.txt")));  // the real workspace is untouched
    }

    [DockerFact]
    public async Task Timeout_stops_the_container()
    {
        var p = Profile("slow", ["python", "-c", "import time; time.sleep(60)"], timeout: 2);
        var sw = Stopwatch.StartNew();
        var r = await _runner.RunAsync(p, _ws, null, default);
        Assert.True(r.TimedOut);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "took " + sw.Elapsed);
        Assert.Empty(await Containers());
    }

    [DockerFact]
    public async Task Cancellation_stops_the_container()
    {
        var p = Profile("slow", ["python", "-c", "import time; time.sleep(60)"], timeout: 120);
        using var cts = new CancellationTokenSource();
        var run = _runner.RunAsync(p, _ws, null, cts.Token);
        await Task.Delay(2500);
        cts.Cancel();
        var r = await run;
        Assert.True(r.Cancelled);
        Assert.Empty(await Containers());
    }

    [DockerFact]
    public async Task Process_bomb_is_contained_by_the_pids_limit()
    {
        var code = "import os\nn=0\nfor _ in range(400):\n    try:\n        if os.fork()==0:\n            import time; time.sleep(5); os._exit(0)\n        n+=1\n    except OSError: break\nprint('forks',n)";
        var r = await _runner.RunAsync(Profile("bomb", ["python", "-c", code], 20), _ws, null, default);
        var n = int.Parse(r.Stdout.Split("forks")[1].Trim().Split()[0]);
        Assert.InRange(n, 1, 70);
    }

    [DockerFact]
    public async Task Huge_output_is_capped_not_stored_whole()
    {
        var r = await _runner.RunAsync(Profile("loud", ["python", "-c", "print('x'*5_000_000)"], 30), _ws, null, default);
        Assert.True(r.OutputTruncated);
        Assert.True(r.Stdout.Length <= SafeProcess.MaxCapture);
    }

    [DockerFact]
    public async Task Missing_or_swapped_image_is_refused_and_never_pulled()
    {
        var sw = Stopwatch.StartNew();
        var missing = Profile(); missing.Image = "autonomix-does-not-exist:1";
        await Assert.ThrowsAsync<ContainerException>(() => _runner.RunAsync(missing, _ws, null, default));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15));
        var pinned = Profile(); pinned.ImageId = "sha256:0000000000000000000000000000000000000000000000000000000000000000";
        var e = await Assert.ThrowsAsync<ContainerException>(() => _runner.RunAsync(pinned, _ws, null, default));
        Assert.Contains("image id changed", e.Message);
    }

    [DockerFact]
    public async Task Snapshot_leaves_no_run_folder_behind()
    {
        await _runner.RunAsync(_runner.Find("probe")!, _ws, null, default);
        Assert.Empty(Directory.Exists(_runner.RunsRoot) ? Directory.GetDirectories(_runner.RunsRoot) : []);
    }

    private static async Task<string[]> Containers()
    {
        var r = await SafeProcess.RunAsync("docker", ["ps", "-a", "--filter", "name=ax-", "--format", "{{.Names}}"], Path.GetTempPath(), SafeProcess.MinimalEnv(), TimeSpan.FromSeconds(20), default);
        return r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}
