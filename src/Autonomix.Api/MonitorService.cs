using Autonomix.Developer;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Api;

/// <summary>
/// Read-only snapshot for the team monitor: who is doing what right now. No prompts, messages or tool output are included,
/// only names, statuses and counts.
/// </summary>
public sealed class MonitorService(IDbContextFactory<AutonomixDb> factory)
{
    public async Task<object> SnapshotAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = DateTime.UtcNow.AddHours(-24);

        var agents = await db.Agents.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
        var tasks = await db.Tasks.AsNoTracking().Where(t => !(t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed
            || t.Status == AgentTaskStatus.Cancelled || t.Status == AgentTaskStatus.TimedOut || t.Status == AgentTaskStatus.Interrupted) || t.CreatedAt >= since).ToListAsync(ct);
        var pendingByTask = await db.Approvals.AsNoTracking().Where(a => a.Status == ApprovalStatus.Pending).Select(a => a.TaskId).ToListAsync(ct);
        var items = await db.Set<WorkItem>().AsNoTracking().Where(w => w.Status != WorkItemStatus.ReadyForOwner && w.Status != WorkItemStatus.Failed || w.UpdatedAt >= since)
            .OrderByDescending(w => w.UpdatedAt).Take(50).ToListAsync(ct);
        var teams = await db.Set<Team>().AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var byId = agents.ToDictionary(a => a.Id);
        var taskAgent = tasks.ToDictionary(t => t.Id, t => t.AgentId);

        object AgentRow(AgentProfile a)
        {
            var mine = tasks.Where(t => t.AgentId == a.Id).ToList();
            var active = mine.Where(t => t.Status is AgentTaskStatus.Running or AgentTaskStatus.WaitingApproval).OrderBy(t => t.StartedAt).FirstOrDefault();
            var last = mine.Where(t => t.IsFinal).OrderByDescending(t => t.FinishedAt).FirstOrDefault();
            var mr = ModelRef.Parse(a.Model);
            return new
            {
                a.Id, a.Name, role = a.Role.ToString(), a.Model, provider = mr.Provider ?? "ollama",
                state = active?.Status.ToString() ?? (mine.Any(t => t.Status == AgentTaskStatus.Queued) ? "Queued" : "Idle"),
                active = active == null ? null : new { active.Id, kind = active.Kind.ToString(), active.StartedAt, active.Iterations, active.ToolCalls, active.WorkItemId },
                queued = mine.Count(t => t.Status == AgentTaskStatus.Queued),
                waitingApprovals = pendingByTask.Count(id => taskAgent.TryGetValue(id, out var ag) && ag == a.Id),
                last = last == null ? null : new { status = last.Status.ToString(), last.FinishedAt },
                done24h = mine.Count(t => t.Status == AgentTaskStatus.Succeeded && t.FinishedAt >= since),
                failed24h = mine.Count(t => t.IsFinal && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Cancelled && t.FinishedAt >= since),
            };
        }

        object ItemRow(WorkItem w)
        {
            var chainIds = w.GetReviewerChain() ?? (w.ReviewerAgentId != null ? [w.ReviewerAgentId] : []);
            var reviews = w.GetReviews();
            var chain = chainIds.Select((id, i) => new
            {
                agent = byId.TryGetValue(id, out var ag) ? ag.Name : "(deleted)",
                state = i < reviews.Count ? "done" : i == reviews.Count && w.Status == WorkItemStatus.Reviewing ? "reviewing" : "waiting",
                verdict = i < reviews.Count ? reviews[i].Verdict : null,
            }).ToList();
            return new
            {
                w.Id, w.Title, status = w.Status.ToString(), w.UpdatedAt,
                team = w.TeamId != null && teams.TryGetValue(w.TeamId, out var tn) ? tn : null,
                developer = w.DeveloperAgentId != null && byId.TryGetValue(w.DeveloperAgentId, out var d) ? d.Name : "Developer",
                verification = w.VerificationPassed, chain,
            };
        }

        return new
        {
            at = DateTime.UtcNow,
            agents = agents.Select(AgentRow),
            workItems = items.Select(ItemRow),
            queue = tasks.Count(t => t.Status == AgentTaskStatus.Queued),
            pendingApprovals = pendingByTask.Count,
        };
    }
}
