using System.Diagnostics;
using System.Globalization;
using Autonomix.Platform.Execution;

namespace Autonomix.Platform.Mcp;

/// <summary>
/// Starts an MCP server as a long-lived container talking over stdin/stdout. Same hardening as run profiles
/// (<see cref="ContainerRunner.BuildArgs"/>): no network, read-only root, all capabilities dropped, no new privileges, nobody user,
/// memory/CPU/process limits, a fixed environment. Unlike a run profile it gets no workspace: nothing of the host is mounted.
/// </summary>
public sealed class DockerMcpSessionFactory : IMcpSessionFactory
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public static List<string> BuildArgs(McpServer s, string containerName)
    {
        var a = new List<string>
        {
            "run", "-i", "--rm", "--name", containerName, "--pull", "never",
            "--network", "none",
            "--read-only",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--pids-limit", "64",
            "--memory", s.MemoryMb + "m", "--memory-swap", s.MemoryMb + "m",
            "--cpus", s.Cpus.ToString(CultureInfo.InvariantCulture),
            "--ulimit", "nofile=1024:1024",
            "--user", "65534:65534",
            "--init",
            "--log-driver", "none",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=64m",
            "--workdir", "/tmp",
            "-e", "HOME=/tmp",
        };
        foreach (var (k, v) in s.GetEnv().OrderBy(x => x.Key, StringComparer.Ordinal)) { a.Add("-e"); a.Add($"{k}={v}"); }
        a.Add(s.Image);
        a.AddRange(s.GetCommand());
        return a;
    }

    public async Task<(IMcpSession Session, string ImageId)> StartAsync(McpServer server, CancellationToken ct)
    {
        if (server.Transport != McpTransport.Stdio) throw new McpException("only stdio servers are supported");
        var env = SafeProcess.MinimalEnv("DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG");

        var inspect = await SafeProcess.RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", server.Image], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), ct);
        if (inspect.ExitCode != 0) throw new McpException($"image '{server.Image}' is not available locally (or Docker is not running)");
        var imageId = inspect.Stdout.Trim();

        var name = "ax-mcp-" + Guid.NewGuid().ToString("N")[..12];
        var psi = new ProcessStartInfo("docker")
        {
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildArgs(server, name)) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var (k, v) in env) psi.Environment[k] = v;

        var proc = Process.Start(psi) ?? throw new McpException("docker did not start");
        // Server logs go to stderr. They are read and dropped so the pipe never fills; they are not evidence and may hold anything.
        _ = Task.Run(async () => { try { await proc.StandardError.BaseStream.CopyToAsync(Stream.Null); } catch { } });

        var session = new McpStdioSession(proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream, async () =>
        {
            try { await SafeProcess.RunAsync("docker", ["rm", "-f", name], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), CancellationToken.None); } catch { }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
        });
        try
        {
            using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
            start.CancelAfter(StartTimeout);
            await session.StartAsync(start.Token);
            return (session, imageId);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }
}
