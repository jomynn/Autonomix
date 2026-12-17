using System.Diagnostics;

namespace Autonomix.Tests.Support;

/// <summary>
/// Runs only when Docker and the pinned Python image are present; otherwise it is reported as skipped, not passed.
/// With AUTONOMIX_REQUIRE_DOCKER=1 (set in CI) nothing is skipped: the test runs and fails if Docker is missing, and
/// <see cref="DockerRequirementTests"/> names the cause.
/// </summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public const string Image = "python:3.13-alpine";
    public static bool Required => Environment.GetEnvironmentVariable("AUTONOMIX_REQUIRE_DOCKER") == "1";

    public static readonly Lazy<string?> Reason = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker", ["image", "inspect", Image]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(20000);
            return p.ExitCode == 0 ? null : $"Docker image {Image} is not available";
        }
        catch (Exception e) { return "Docker is not available: " + e.Message; }
    });

    public DockerFactAttribute() { if (!Required) Skip = Reason.Value; }
}

public class DockerRequirementTests
{
    /// <summary>Where Docker is required, a missing Docker or image is a failure with a clear cause, not a skipped group of tests.</summary>
    [Fact]
    public void Docker_and_the_pinned_image_are_present_where_they_are_required()
    {
        if (!DockerFactAttribute.Required) return;
        Assert.True(DockerFactAttribute.Reason.Value == null, DockerFactAttribute.Reason.Value);
    }
}
