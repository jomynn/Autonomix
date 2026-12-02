using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tools;

namespace Autonomix.Developer;

/// <summary>The three tools only the review workflow uses. Reading and reporting only: nothing here changes the repository.</summary>
public sealed class GetDiffTool : ITool
{
    private readonly WorkItemService _items;
    public GetDiffTool(WorkItemService items) => _items = items;
    public string Name => ToolNames.GetDiff;
    public string Description => "Return the full diff of the work item against its base commit.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Schema { get; } = ArgSchema.Object();
    public ToolPlan Plan(Args a) => ToolPlan.Nothing;

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var id = call.Context.Task.WorkItemId ?? throw new ToolFailure("this task is not attached to a work item");
        var wi = await _items.GetAsync(id, ct) ?? throw new ToolFailure("unknown work item");
        var d = await _items.DiffAsync(wi, ct);
        return d.Patch.Length == 0 ? "(no changes)" : d.Patch;
    }
}

public sealed class GetVerificationTool : ITool
{
    private readonly WorkItemService _items;
    public GetVerificationTool(WorkItemService items) => _items = items;
    public string Name => ToolNames.GetVerification;
    public string Description => "Return the platform's verification result for the work item (test run in a container, scope checks).";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Schema { get; } = ArgSchema.Object();
    public ToolPlan Plan(Args a) => ToolPlan.Nothing;

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var id = call.Context.Task.WorkItemId ?? throw new ToolFailure("this task is not attached to a work item");
        var wi = await _items.GetAsync(id, ct) ?? throw new ToolFailure("unknown work item");
        if (wi.VerificationJson == null) return "not verified yet";
        var r = JsonSerializer.Deserialize<VerificationReport>(wi.VerificationJson, JsonOpts.Default)!;
        return WorkItemService.VerificationText(r) + "\n--- test output (end) ---\n" + r.OutputTail;
    }
}

public sealed class SubmitReviewTool : ITool
{
    private readonly WorkItemService _items;
    public SubmitReviewTool(WorkItemService items) => _items = items;
    public string Name => ToolNames.SubmitReview;
    public string Description => "Submit the review. verdict is 'pass' (no blocking problem) or 'revise' (changes needed). Call once.";
    public ToolKind Kind => ToolKind.Review;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("verdict", "string", "pass or revise", true, 10),
        ("summary", "string", "One short paragraph", true, 2000),
        ("findings", "string", "Specific problems, one per line; empty if none", false, 4000));

    public ToolPlan Plan(Args a) => a.Str("verdict") is "pass" or "revise" ? ToolPlan.Nothing : ToolPlan.Invalid("verdict must be 'pass' or 'revise'");

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var task = call.Context.Task;
        var id = task.WorkItemId ?? throw new ToolFailure("this task is not attached to a work item");
        try
        {
            await _items.RecordReviewAsync(id, task.Id, call.Arguments.Str("verdict")!, call.Arguments.Str("summary")!, call.Arguments.Str("findings") ?? "", ct);
        }
        catch (WorkItemException e) { throw new ToolFailure(e.Message); }
        return "review recorded; finish with a one-line statement";
    }
}
