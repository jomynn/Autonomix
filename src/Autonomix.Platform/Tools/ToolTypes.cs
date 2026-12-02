using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;

namespace Autonomix.Platform.Tools;

/// <summary>Everything a tool call needs to know about who is calling and where.</summary>
public sealed record ToolContext(
    AgentTask Task,
    AgentProfile Agent,
    Workspace Workspace,
    string[] WriteRoots,
    TaskBudget Budget);

public enum ToolOutcomeStatus { Executed, Denied, Rejected, Failed, TimedOut }

/// <summary>What the model is told after a call. The model sees only <see cref="Content"/>.</summary>
public sealed record ToolOutcome(ToolOutcomeStatus Status, string Content);

/// <summary>The single entry point from the agent loop to tools. Implemented in the tool runtime.</summary>
public interface IToolExecutor
{
    IReadOnlyList<ToolSpec> SpecsFor(AgentProfile agent);
    Task<ToolOutcome> ExecuteAsync(ToolContext ctx, ToolCallRequest call, CancellationToken ct);
}

/// <summary>Used when no tools are registered (chat only).</summary>
public sealed class NoTools : IToolExecutor
{
    public IReadOnlyList<ToolSpec> SpecsFor(AgentProfile agent) => [];
    public Task<ToolOutcome> ExecuteAsync(ToolContext ctx, ToolCallRequest call, CancellationToken ct) =>
        Task.FromResult(new ToolOutcome(ToolOutcomeStatus.Denied, "no tools are available"));
}
