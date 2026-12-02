using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Platform.Tools;

public sealed record ResourceUse(string RelPath, Access Access, bool AllowRoot = false);

/// <summary>What a call will touch, declared before anything runs so the policy engine can decide.</summary>
public sealed record ToolPlan(string? Error, IReadOnlyList<ResourceUse> Resources, string? RunProfile = null)
{
    public static ToolPlan Invalid(string error) => new(error, []);
    public static ToolPlan Uses(params ResourceUse[] r) => new(null, r);
    public static ToolPlan Nothing { get; } = new(null, []);
}

public sealed record ResolvedPath(string Rel, string Full, Access Access, bool AllowRoot);

/// <summary>Raised by a tool for an expected failure; the message is returned to the model.</summary>
public sealed class ToolFailure(string message) : Exception(message);

/// <summary>
/// A tool served from outside the platform (an MCP server). The policy engine asks it, on every call, whether it may run at all
/// and whether the Owner must approve the call.
/// </summary>
public interface IExternalTool
{
    /// <summary>Null when the tool may run now; otherwise why not (server disabled, changed since approval, feature off).</summary>
    string? BlockedReason { get; }
    /// <summary>True unless the Owner explicitly allowed this tool to run without approval.</summary>
    bool RequiresApproval { get; }
}

/// <summary>A built-in tool that exists only while its feature is turned on. While unavailable it is not offered to any model.</summary>
public interface IOptionalTool
{
    bool Available { get; }
}

public interface ITool
{
    string Name { get; }
    string Description { get; }
    ToolKind Kind { get; }
    JsonObject Schema { get; }
    ToolPlan Plan(Args args);
    Task<string> RunAsync(AuthorizedCall call, CancellationToken ct);
}

/// <summary>
/// Proof that the policy engine allowed this exact call. Only the policy engine can create one (the constructor is
/// internal), and tools take it as their only way in, so a tool cannot be run without a policy decision.
/// </summary>
public sealed class AuthorizedCall
{
    internal AuthorizedCall(ToolContext ctx, Args args, IReadOnlyList<ResolvedPath> paths, string? runProfile)
    {
        Context = ctx;
        Arguments = args;
        Paths = paths;
        RunProfile = runProfile;
    }

    public ToolContext Context { get; }
    public Args Arguments { get; }
    public IReadOnlyList<ResolvedPath> Paths { get; }
    public string? RunProfile { get; }
    public string WorkspaceRoot => Context.Workspace.RootPath;

    /// <summary>
    /// Re-checks the path immediately before use. Closes the gap between the policy decision and the file operation
    /// for anything that changes the tree between the two (only platform processes run in the workspace, but the check is cheap).
    /// </summary>
    public ResolvedPath Recheck(int index = 0)
    {
        var p = Paths[index];
        var r = PathGuard.Resolve(WorkspaceRoot, p.Rel, p.Access, Context.WriteRoots, p.AllowRoot);
        if (!r.Allowed) throw new ToolFailure("path no longer allowed: " + r.Reason);
        return p with { Full = r.FullPath };
    }
}
