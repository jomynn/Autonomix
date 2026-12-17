using System.Diagnostics;
using Autonomix.Api;
using Autonomix.Platform.Config;
using Autonomix.Platform.Execution;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Containers a data folder started and left behind (a SIGKILL or a crash during a verification) are removed at the next start, and only those.</summary>
[Collection("docker")]
public class ContainerLeftoverTests : IDisposable
{
    private readonly List<string> _made = new();
    private readonly string _tmp = Directory.CreateTempSubdirectory("amx-left-").FullName;

    private static RunProfile Sleeper() => new()
    {
        Id = "sleep", Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 128,
        Command = ["python", "-c", "import time; time.sleep(120)"],
    };

    private static string Docker(params string[] args)
    {
        var psi = new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000);
        return o.Trim();
    }

    /// <summary>A container started the way a verification starts it (same arguments), but detached and kept after it ends, standing in for one left by a killed platform.</summary>
    private string Leave(string name, string? label)
    {
        var args = ContainerRunner.BuildArgs(Sleeper(), name, _tmp, label);
        args.Remove("--rm"); args.Insert(1, "-d");
        var id = Docker(args.ToArray());
        Assert.Matches("^[0-9a-f]{64}$", id);
        _made.Add(id);
        return id;
    }

    private static bool Exists(string id) => Docker("ps", "-a", "-q", "--no-trunc", "--filter", "id=" + id).Length > 0;

    public void Dispose()
    {
        foreach (var id in _made) Docker("rm", "-f", id);
        try { Directory.Delete(_tmp, true); } catch { }
    }

    [DockerFact]
    public async Task Only_containers_with_this_folders_label_are_removed()
    {
        using var h = new TestHost();
        var runner = h.Get<ContainerRunner>();
        var other = Path.Combine(Path.GetTempPath(), "some-other-data-folder-" + Guid.NewGuid().ToString("N")[..6]);
        var mine = Leave("ax-" + Guid.NewGuid().ToString("N")[..12], runner.Label);
        var another = Leave("ax-" + Guid.NewGuid().ToString("N")[..12], ContainerRunner.LabelKey + "=" + ContainerRunner.LabelValue(other));
        var byNameOnly = Leave("ax-" + Guid.NewGuid().ToString("N")[..12], null);
        var unrelated = Leave("not-autonomix-" + Guid.NewGuid().ToString("N")[..8], runner.Label.Replace("autonomix.data", "other.tool"));
        Directory.CreateDirectory(Path.Combine(runner.RunsRoot, "deadbeef", "ws"));

        var removed = await runner.RemoveLeftoversAsync(default);

        Assert.Equal([mine], removed);
        Assert.False(Exists(mine));
        Assert.True(Exists(another), "a container of another data folder must stay");
        Assert.True(Exists(byNameOnly), "a container matching the name pattern but with no label must stay");
        Assert.True(Exists(unrelated), "a container with a different label key must stay");
        Assert.Empty(Directory.GetDirectories(runner.RunsRoot));
        Assert.Empty(await runner.RemoveLeftoversAsync(default));        // nothing left to do the second time
    }

    [DockerFact]
    public async Task Starting_the_platform_removes_the_containers_a_killed_run_of_the_same_folder_left()
    {
        var dataDir = Path.Combine(_tmp, "data");
        Directory.CreateDirectory(dataDir); Directory.CreateDirectory(Path.Combine(_tmp, "elsewhere"));
        var left = Leave("ax-" + Guid.NewGuid().ToString("N")[..12], ContainerRunner.LabelKey + "=" + ContainerRunner.LabelValue(dataDir));
        var foreign = Leave("ax-" + Guid.NewGuid().ToString("N")[..12], ContainerRunner.LabelKey + "=" + ContainerRunner.LabelValue(Path.Combine(_tmp, "elsewhere")));
        var port = FreePort();
        var app = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", dataDir, "--environment", "Production"]);
        try
        {
            await ApiApp.InitialiseAsync(app);
            Assert.False(Exists(left), "the container this folder left behind is still running after start");
            Assert.True(Exists(foreign));
        }
        finally { await app.DisposeAsync(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
    }

    [Fact]
    public void The_label_follows_the_canonical_folder_and_differs_between_folders()
    {
        var a = Path.Combine(_tmp, "a"); var b = Path.Combine(_tmp, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        var link = Path.Combine(_tmp, "link"); Directory.CreateSymbolicLink(link, a);
        Assert.Equal(ContainerRunner.LabelValue(a), ContainerRunner.LabelValue(link));
        Assert.Equal(ContainerRunner.LabelValue(a), ContainerRunner.LabelValue(a + "/../a"));
        Assert.NotEqual(ContainerRunner.LabelValue(a), ContainerRunner.LabelValue(b));
        Assert.Contains("--label", ContainerRunner.BuildArgs(Sleeper(), "ax-1", "/x", "autonomix.data=abc"));
        Assert.DoesNotContain("--label", ContainerRunner.BuildArgs(Sleeper(), "ax-1", "/x"));
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }
}
