using System.Diagnostics;
using System.Text.Json;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Policy;
using Autonomix.Platform.Providers;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Tools;

/// <summary>Validate, decide, wait for approval if needed, run with a timeout, record. In that order, for every call.</summary>
public sealed class ToolExecutor : IToolExecutor
{
    private readonly ToolRegistry _registry;
    private readonly PolicyEngine _policy;
    private readonly ApprovalService _approvals;
    private readonly EvidenceService _evidence;
    private readonly AutonomixOptions _opts;

    public ToolExecutor(ToolRegistry registry, PolicyEngine policy, ApprovalService approvals, EvidenceService evidence, IOptions<AutonomixOptions> opts)
    {
        _registry = registry;
        _policy = policy;
        _approvals = approvals;
        _evidence = evidence;
        _opts = opts.Value;
    }

    public IReadOnlyList<ToolSpec> SpecsFor(AgentProfile agent) => _registry.SpecsFor(agent);

    public async Task<ToolOutcome> ExecuteAsync(ToolContext ctx, ToolCallRequest call, CancellationToken ct)
    {
        var taskId = ctx.Task.Id;
        var tool = _registry.Find(call.Name);
        if (tool == null)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_denied", taskId, new { tool = Short(call.Name), reason = "unknown tool" }, ct);
            return new(ToolOutcomeStatus.Denied, "denied: no such tool");
        }

        var bad = ArgSchema.Validate(tool.Schema, call.Arguments);
        if (bad != null)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_invalid_args", taskId, new { tool = tool.Name, error = bad }, ct);
            return new(ToolOutcomeStatus.Failed, "invalid arguments: " + bad);
        }
        var args = new Args(call.Arguments);
        var plan = tool.Plan(args);
        if (plan.Error != null)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_invalid_args", taskId, new { tool = tool.Name, error = plan.Error }, ct);
            return new(ToolOutcomeStatus.Failed, "invalid arguments: " + plan.Error);
        }

        var decision = _policy.Evaluate(ctx, tool, args, plan);
        await _evidence.AppendAsync(EvidenceKind.Observed, "policy_decision", taskId,
            new { tool = tool.Name, outcome = decision.Outcome.ToString(), decision.Reason, args = Summary(call.Arguments) }, ct);
        if (decision.Outcome == PolicyOutcome.Deny)
            return new(ToolOutcomeStatus.Denied, "denied by policy: " + decision.Reason);

        string? approvalId = null;
        if (decision.Outcome == PolicyOutcome.RequireApproval)
        {
            var (result, id, hash) = await _approvals.RequestAsync(taskId, ctx.Workspace.Id, tool.Name, call.Arguments,
                ctx.Budget, TimeSpan.FromSeconds(_opts.Engine.ApprovalTimeoutSeconds), ct);
            if (!result.Approved) return new(ToolOutcomeStatus.Rejected, "not approved: " + result.Reason);
            // The approval is spent against the hash of the call that is about to run. A different call cannot use it.
            var currentHash = ApprovalService.HashFor(taskId, ctx.Workspace.Id, tool.Name, call.Arguments);
            if (!await _approvals.ConsumeAsync(id!, taskId, currentHash, ct))
                return new(ToolOutcomeStatus.Denied, "denied: the approval is no longer valid for this call");
            approvalId = id;
        }

        var sw = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ctx.Agent.ToolTimeoutSeconds));
        try
        {
            var text = await tool.RunAsync(decision.Call!, timeout.Token);
            if (text.Length > _opts.Engine.MaxToolOutputChars) text = text[.._opts.Engine.MaxToolOutputChars] + "\n... (output truncated)";
            await _evidence.AppendAsync(EvidenceKind.Executed, "tool_executed", taskId,
                new { tool = tool.Name, args = Summary(call.Arguments), ms = sw.ElapsedMilliseconds, approvalId, resultChars = text.Length, preview = Preview(text) }, ct);
            return new(ToolOutcomeStatus.Executed, text);
        }
        catch (ToolFailure f)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_failed", taskId, new { tool = tool.Name, error = f.Message }, ct);
            return new(ToolOutcomeStatus.Failed, "error: " + f.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_timed_out", taskId, new { tool = tool.Name, seconds = ctx.Agent.ToolTimeoutSeconds }, ct);
            return new(ToolOutcomeStatus.TimedOut, $"error: the tool timed out after {ctx.Agent.ToolTimeoutSeconds}s");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await _evidence.AppendAsync(EvidenceKind.Observed, "tool_failed", taskId, new { tool = tool.Name, error = e.GetType().Name }, ct);
            return new(ToolOutcomeStatus.Failed, "error: file operation failed");
        }
    }

    private static string Short(string s) => s.Length <= 60 ? s : s[..60] + "…";

    /// <summary>Arguments for the evidence log: long values (file contents) are replaced by their length.</summary>
    private static Dictionary<string, object?> Summary(JsonElement args)
    {
        var d = new Dictionary<string, object?>();
        if (args.ValueKind != JsonValueKind.Object) return d;
        foreach (var p in args.EnumerateObject())
            d[p.Name] = p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length > 120
                ? $"<{p.Value.GetString()!.Length} chars, sha256 {FileToolSupport.Sha(p.Value.GetString()!)[..12]}>"
                : p.Value.Clone();
        return d;
    }

    private static string Preview(string s) => s.Length <= 400 ? s : s[..400] + "…";
}
