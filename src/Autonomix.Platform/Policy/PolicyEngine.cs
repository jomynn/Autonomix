using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Policy;

public enum PolicyOutcome { Allow, Deny, RequireApproval }

public sealed record PolicyDecision(PolicyOutcome Outcome, string Reason, AuthorizedCall? Call);

/// <summary>
/// The only way to obtain an <see cref="AuthorizedCall"/>. Every tool call is evaluated here, in this order:
/// role ceiling, grant, task kind, workspace state, path rules, run profile, approval requirement.
/// The first failing check denies the call; there is no override.
/// </summary>
public sealed class PolicyEngine
{
    private readonly AutonomixOptions _opts;

    public PolicyEngine(IOptions<AutonomixOptions> opts) => _opts = opts.Value;

    public PolicyDecision Evaluate(ToolContext ctx, ITool tool, Args args, ToolPlan plan)
    {
        var agent = ctx.Agent;
        var grants = agent.GetGrants();

        // 1. Role ceiling: whatever is stored in the agent's grants, a reviewer can only read and review.
        if (!ToolNames.RoleMayUse(agent.Role, tool.Name))
            return Deny($"role {agent.Role} may not use {tool.Name}");

        // 2. Explicit grant.
        if (!grants.Tools.Contains(tool.Name)) return Deny($"{tool.Name} is not granted to this agent");

        // 3. Review tools exist only inside review tasks.
        if (tool.Kind == ToolKind.Review && ctx.Task.Kind != TaskKind.Review)
            return Deny($"{tool.Name} can only be used in a review task");

        // 4. Workspace state.
        if (tool.Kind == ToolKind.Write)
        {
            if (ctx.Workspace.ReadOnly) return Deny("the workspace is read-only");
            if (ctx.WriteRoots.Length == 0) return Deny("this task has no folders it may write");
        }
        if (tool.Kind == ToolKind.Execute && ctx.Workspace.ReadOnly)
            return Deny("commands cannot run against a read-only workspace");

        // 5. Path rules, enforced here and nowhere else.
        var resolved = new List<ResolvedPath>();
        foreach (var r in plan.Resources)
        {
            var g = PathGuard.Resolve(ctx.Workspace.RootPath, r.RelPath, r.Access, ctx.WriteRoots, r.AllowRoot);
            if (!g.Allowed) return Deny($"path '{Shorten(r.RelPath)}': {g.Reason}");
            resolved.Add(new ResolvedPath(g.RelPath, g.FullPath, r.Access, r.AllowRoot));
        }

        // 6. Run profiles: granted, and defined by the Owner in configuration.
        RunProfile? profile = null;
        if (tool.Kind == ToolKind.Execute)
        {
            if (plan.RunProfile == null) return Deny("no run profile named");
            if (!grants.RunProfiles.Contains(plan.RunProfile)) return Deny($"run profile '{Shorten(plan.RunProfile)}' is not granted to this agent");
            profile = _opts.RunProfiles.FirstOrDefault(p => p.Id == plan.RunProfile);
            if (profile == null) return Deny($"run profile '{Shorten(plan.RunProfile)}' does not exist");
        }

        var call = new AuthorizedCall(ctx, args, resolved, profile?.Id);

        // 7. Approval.
        // A hand-off starts work for another agent, so the Owner always approves it, whatever the grants say.
        var needs = grants.ApprovalRequired.Contains(tool.Name) || profile?.RequiresApproval == true || tool.Kind == ToolKind.Delegate;
        return needs
            ? new PolicyDecision(PolicyOutcome.RequireApproval, "the Owner must approve this call", call)
            : new PolicyDecision(PolicyOutcome.Allow, "allowed", call);
    }

    private static PolicyDecision Deny(string reason) => new(PolicyOutcome.Deny, reason, null);
    private static string Shorten(string s) => s.Length <= 80 ? s : s[..80] + "…";
}
