using System.Text;
using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Execution;

namespace Autonomix.Platform.Tools;

public sealed class RunProfileTool : ITool
{
    private readonly ContainerRunner _runner;
    public RunProfileTool(ContainerRunner runner) => _runner = runner;

    public string Name => ToolNames.RunProfile;
    public string Description => "Run one of the predefined, Owner-approved commands (for example the test suite) in an isolated container against a copy of the workspace. You choose only the profile id.";
    public ToolKind Kind => ToolKind.Execute;
    public JsonObject Schema { get; } = ArgSchema.Object(("profile", "string", "Profile id", true, 64));
    public ToolPlan Plan(Args a) => new(null, [], a.Str("profile"));

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var profile = _runner.Find(call.RunProfile!) ?? throw new ToolFailure("profile does not exist");
        ContainerRun run;
        try { run = await _runner.RunAsync(profile, call.WorkspaceRoot, call.Context.Task.Id, ct); }
        catch (ContainerException e) { throw new ToolFailure(e.Message); }

        var totals = TestResultParser.Parse(run.Combined);
        var sb = new StringBuilder();
        sb.Append($"exit code {run.ExitCode}");
        if (run.TimedOut) sb.Append(" (timed out and was stopped)");
        if (run.Cancelled) sb.Append(" (cancelled)");
        sb.AppendLine($", {run.Ms} ms");
        if (totals != null) sb.AppendLine($"tests (read by the platform): {totals.Passed} passed, {totals.Failed} failed, {totals.Skipped} skipped, {totals.Total} total");
        else sb.AppendLine("tests: no test totals found in the output");
        var text = Redactor.Redact(run.Combined);
        sb.AppendLine("--- output (end) ---");
        sb.Append(text.Length <= 3500 ? text : "…" + text[^3500..]);
        return sb.ToString();
    }
}
