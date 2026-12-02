using Autonomix.Platform.Execution;

namespace Autonomix.Api;

public sealed record DockerStatus(bool Available, string? Version, string? Error = null);

/// <summary>Reports whether Docker answers, for the status page and the monitor. A failure here changes nothing else.</summary>
public sealed class ApiProbe
{
    public async Task<DockerStatus> DockerAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var r = await SafeProcess.RunAsync("docker", ["version", "--format", "{{.Server.Version}}"], null, SafeProcess.MinimalEnv(), TimeSpan.FromSeconds(5), cts.Token);
            return new DockerStatus(r.ExitCode == 0, r.ExitCode == 0 ? r.Stdout.Trim() : null);
        }
        catch (Exception e) { return new DockerStatus(false, null, e.Message); }
    }
}
