using Autonomix.Platform.Execution;

namespace Autonomix.Api;

/// <summary>Reports whether Docker answers, for the status page. A failure here changes nothing else.</summary>
public sealed class ApiProbe
{
    public async Task<object> DockerAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var r = await SafeProcess.RunAsync("docker", ["version", "--format", "{{.Server.Version}}"], null, SafeProcess.MinimalEnv(), TimeSpan.FromSeconds(5), cts.Token);
            return new { available = r.ExitCode == 0, version = r.ExitCode == 0 ? r.Stdout.Trim() : null };
        }
        catch (Exception e) { return new { available = false, version = (string?)null, error = e.Message }; }
    }
}
