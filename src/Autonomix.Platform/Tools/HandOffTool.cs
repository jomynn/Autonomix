using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Platform.Tools;

/// <summary>
/// Lets a General agent ask another General agent to do a piece of work. Every call needs the Owner's approval
/// (see the policy engine), the new task gets its own empty sandbox with no write access, and it runs under the
/// target agent's own grants. Hand-offs between Developer and Reviewer agents are not possible: that pipeline is the work-item workflow.
/// </summary>
public sealed class HandOffTool(AgentService agents, TaskService tasks, WorkspaceService workspaces) : ITool
{
    public string Name => ToolNames.HandOff;
    public string Description => "Ask another agent (by name) to do a task and report back in its own session. The Owner must approve each hand-off. The other agent gets your message only, not your files.";
    public ToolKind Kind => ToolKind.Delegate;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("agent", "string", "Name of the agent to hand the task to", true, 60),
        ("message", "string", "What the other agent should do, with all the context it needs", true, 4000));
    public ToolPlan Plan(Args a) => ToolPlan.Nothing;

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var name = call.Arguments.Str("agent").Trim();
        var message = call.Arguments.Str("message");
        var from = call.Context.Agent;
        var target = await agents.GetByNameAsync(name, ct) ?? throw new ToolFailure("no agent with that name");
        if (target.Id == from.Id) throw new ToolFailure("an agent cannot hand a task to itself");
        if (target.Role != AgentRole.General) throw new ToolFailure("tasks can only be handed to General agents");

        var ws = await workspaces.CreateSandboxAsync($"handoff {from.Name} to {target.Name}", ct);
        var task = await tasks.CreateAsync(new CreateTaskRequest(target.Id, ws.Id,
            $"[Handed off by agent '{from.Name}' (task {call.Context.Task.Id}). Approved by the Owner.]\n\n{message}",
            SessionTitle: $"Hand-off from {from.Name}"), ct);
        return $"handed to {target.Name} as task {task.Id}. It runs in its own session; you will not see its answer in this conversation.";
    }
}
