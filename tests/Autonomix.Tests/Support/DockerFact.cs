using System.Diagnostics;

namespace Autonomix.Tests.Support;

/// <summary>Runs only when Docker and the pinned Python image are present; otherwise it is reported as skipped, not passed.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public const string Image = "python:3.13-alpine";
    private static readonly Lazy<string?> Reason = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker", ["image", "inspect", Image]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(20000);
            return p.ExitCode == 0 ? null : $"Docker image {Image} is not available";
        }
        catch (Exception e) { return "Docker is not available: " + e.Message; }
    });

    public DockerFactAttribute() { Skip = Reason.Value; }
}
