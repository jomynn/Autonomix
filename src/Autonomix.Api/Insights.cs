using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Autonomix.Api;

public sealed record Alert(string Id, string Severity, string Title, string Detail, string Page);
public sealed record Segment(string Stage, string Label, string? Agent, string? Model, DateTime Start, DateTime? End, double Seconds, bool Running, string? Status);
public sealed record OwnerWait(DateTime Start, DateTime? End, double Seconds, bool Waiting, string? Decision);
public sealed record TimelineRow(string Id, string Title, string Status, string? Team, DateTime CreatedAt, List<Segment> Segments, double MachineSeconds, OwnerWait? Owner);
public sealed record ModelRow(string Model, int Tasks, int Succeeded, int Failed, int Cancelled, double? AvgSeconds, double? AvgTurns, double? AvgToolCalls, int DeniedCalls,
    int DevItems, int DevVerified, int DevReady, int Reviews, int ReviewPass, int ReviewRevise);
public sealed record DayRow(string Day, int Succeeded, int Failed, int Other);
public sealed record DeniedRow(string Tool, string Reason, int Count);
public sealed record QueueRow(string Id, string Kind, string Status, string Agent, string Model, string Prompt, DateTime CreatedAt, DateTime? StartedAt, string? WorkItemId);

/// <summary>
/// Read-only history, comparison and alert numbers for the dashboard (the live "who is doing what" view is MonitorService), computed from the records the platform already keeps. Nothing here is estimated or
/// invented: counts come from tasks, approvals, work items and policy evidence. Small samples are reported with their size, never as rates alone.
/// </summary>
public sealed class InsightsService
{
    public const int PendingApprovalWarnMinutes = 5;
    public const int StuckMinutes = 5;
    public const int DeniedBurstPerHour = 5;
    public const int PolicyRowLimit = 20000;
    private static readonly TimeSpan ChainCacheFor = TimeSpan.FromSeconds(60);

    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly IModelProvider _models;
    private readonly ApiProbe _probe;
    private readonly AutonomixOptions _opts;
    private readonly TimeProvider _clock;
    private (DateTime At, ChainCheck Result)? _chain;

    public InsightsService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IModelProvider models, ApiProbe probe, IOptions<AutonomixOptions> opts, TimeProvider? clock = null)
    { _factory = factory; _evidence = evidence; _models = models; _probe = probe; _opts = opts.Value; _clock = clock ?? TimeProvider.System; }

    private static bool IsFailure(AgentTaskStatus s) => s is AgentTaskStatus.Failed or AgentTaskStatus.TimedOut or AgentTaskStatus.Interrupted;
    private static bool IsActive(AgentTaskStatus s) => s is AgentTaskStatus.Queued or AgentTaskStatus.Running or AgentTaskStatus.WaitingApproval;
    private static double Secs(DateTime a, DateTime b) => Math.Max(0, (b - a).TotalSeconds);

    public async Task<object> BuildAsync(int hours, CancellationToken ct = default)
    {
        hours = Math.Clamp(hours, 1, 720);
        var now = _clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddHours(-hours);

        var ollamaTask = _models.GetStatusAsync(ct);
        var dockerTask = _probe.DockerAsync(ct);

        await using var db = await _factory.CreateDbContextAsync(ct);
        var agents = await db.Agents.AsNoTracking().ToDictionaryAsync(a => a.Id, ct);
        var tasks = await db.Tasks.AsNoTracking().Where(t => t.CreatedAt >= cutoff || t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Running || t.Status == AgentTaskStatus.WaitingApproval)
            .OrderByDescending(t => t.CreatedAt).Take(5000).ToListAsync(ct);
        var approvals = await db.Approvals.AsNoTracking().Where(a => a.CreatedAt >= cutoff || a.Status == ApprovalStatus.Pending).ToListAsync(ct);
        var items = await db.Set<WorkItem>().AsNoTracking().Where(w => w.UpdatedAt >= cutoff || w.CreatedAt >= cutoff).OrderByDescending(w => w.CreatedAt).Take(200).ToListAsync(ct);
        var teams = await db.Set<Team>().AsNoTracking().ToListAsync(ct);
        var policy = await db.Evidence.AsNoTracking().Where(e => e.Type == "policy_decision" && e.At >= cutoff)
            .OrderByDescending(e => e.Id).Select(e => new { e.TaskId, e.DataJson, e.At }).Take(PolicyRowLimit + 1).ToListAsync(ct);
        // Newest first, so a cap drops the oldest decisions, never the last hour's. One extra row tells whether anything was dropped.
        var policyTruncated = policy.Count > PolicyRowLimit;
        if (policyTruncated) policy.RemoveAt(policy.Count - 1);

        string ModelOf(string agentId) => agents.TryGetValue(agentId, out var a) ? a.Model : "(deleted agent)";
        string NameOf(string agentId) => agents.TryGetValue(agentId, out var a) ? a.Name : "(deleted agent)";

        // ---- policy decisions
        var denied = new List<(string? TaskId, string Tool, string Reason, DateTime At)>();
        int allow = 0, deny = 0, ask = 0;
        foreach (var e in policy)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.DataJson);
                var outcome = doc.RootElement.GetProperty("outcome").GetString();
                if (outcome == "Allow") allow++;
                else if (outcome == "Deny") { deny++; denied.Add((e.TaskId, doc.RootElement.GetProperty("tool").GetString() ?? "?", doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "", e.At)); }
                else ask++;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { }
        }
        var deniedByTask = denied.Where(d => d.TaskId != null).GroupBy(d => d.TaskId!).ToDictionary(g => g.Key, g => g.Count());

        // ---- totals (tasks created in the window)
        var inWindow = tasks.Where(t => t.CreatedAt >= cutoff).ToList();
        var finished = inWindow.Where(t => t.IsFinal).ToList();
        var ok = finished.Count(t => t.Status == AgentTaskStatus.Succeeded);
        var timed = finished.Where(t => t.StartedAt != null && t.FinishedAt != null).Select(t => Secs(t.StartedAt!.Value, t.FinishedAt!.Value)).ToList();
        var totals = new
        {
            tasks = inWindow.Count, finished = finished.Count, succeeded = ok,
            failed = finished.Count(t => IsFailure(t.Status)), cancelled = finished.Count(t => t.Status == AgentTaskStatus.Cancelled),
            active = tasks.Count(t => IsActive(t.Status)),
            successRate = finished.Count == 0 ? (double?)null : (double)ok / finished.Count,
            avgSeconds = timed.Count == 0 ? (double?)null : timed.Average(),
            deniedCalls = deny, allowedCalls = allow, approvalRequests = ask,
            pendingApprovals = approvals.Count(a => a.Status == ApprovalStatus.Pending),
        };

        // ---- per day (server-local days, oldest first)
        var days = Math.Clamp((int)Math.Ceiling(hours / 24.0), 1, 30);
        var today = now.ToLocalTime().Date;
        var daily = Enumerable.Range(0, days).Select(i => today.AddDays(i - (days - 1))).Select(d =>
        {
            var day = finished.Where(t => (t.FinishedAt ?? t.CreatedAt).ToLocalTime().Date == d).ToList();
            return new DayRow(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), day.Count(t => t.Status == AgentTaskStatus.Succeeded), day.Count(t => IsFailure(t.Status)), day.Count(t => t.Status == AgentTaskStatus.Cancelled));
        }).ToList();

        // ---- per model
        var reviewsByModel = items.SelectMany(w => w.GetReviews()).GroupBy(r => r.Model).ToDictionary(g => g.Key, g => g.ToList());
        var itemsByDevModel = items.Where(w => w.DeveloperAgentId != null || true)
            .GroupBy(w => w.DeveloperAgentId != null ? ModelOf(w.DeveloperAgentId) : (agents.Values.FirstOrDefault(a => a.Name == AgentNameDefaults.Developer)?.Model ?? "(default developer)"))
            .ToDictionary(g => g.Key, g => g.ToList());
        var modelNames = inWindow.Select(t => ModelOf(t.AgentId)).Concat(reviewsByModel.Keys).Concat(itemsByDevModel.Keys).Distinct().OrderBy(m => m).ToList();
        var models = modelNames.Select(m =>
        {
            var ts = inWindow.Where(t => ModelOf(t.AgentId) == m).ToList();
            var fin = ts.Where(t => t.IsFinal).ToList();
            var tm = fin.Where(t => t.StartedAt != null && t.FinishedAt != null).Select(t => Secs(t.StartedAt!.Value, t.FinishedAt!.Value)).ToList();
            var dev = itemsByDevModel.GetValueOrDefault(m) ?? [];
            var rev = reviewsByModel.GetValueOrDefault(m) ?? [];
            return new ModelRow(m, ts.Count, fin.Count(t => t.Status == AgentTaskStatus.Succeeded), fin.Count(t => IsFailure(t.Status)), fin.Count(t => t.Status == AgentTaskStatus.Cancelled),
                tm.Count == 0 ? null : tm.Average(), fin.Count == 0 ? null : fin.Average(t => (double)t.Iterations), fin.Count == 0 ? null : fin.Average(t => (double)t.ToolCalls),
                ts.Sum(t => deniedByTask.GetValueOrDefault(t.Id)),
                dev.Count, dev.Count(w => w.VerificationPassed == true), dev.Count(w => w.Status == WorkItemStatus.ReadyForOwner || w.OwnerDecision == "accepted"),
                rev.Count, rev.Count(r => r.Verdict == "pass"), rev.Count(r => r.Verdict != "pass"));
        }).ToList();

        // ---- denied breakdown
        var topDenied = denied.GroupBy(d => (d.Tool, d.Reason)).Select(g => new DeniedRow(g.Key.Tool, g.Key.Reason, g.Count())).OrderByDescending(r => r.Count).Take(8).ToList();

        // ---- work item timelines
        var itemIds = items.Select(i => i.Id).ToList();
        var itemTasks = itemIds.Count == 0 ? [] : await db.Tasks.AsNoTracking().Where(t => t.WorkItemId != null && itemIds.Contains(t.WorkItemId)).ToListAsync(ct);
        var devTaskIds = items.Where(i => i.DeveloperTaskId != null).Select(i => i.DeveloperTaskId!).ToList();
        var marks = devTaskIds.Count == 0 ? [] : await db.Evidence.AsNoTracking()
            .Where(e => e.TaskId != null && devTaskIds.Contains(e.TaskId) &&
                (e.Type == "verification_passed" || e.Type == "verification_failed" || e.Type == "work_item_ready_for_owner" || e.Type == "work_item_needs_work" || e.Type == "owner_accepted_work_item" || e.Type == "owner_rejected_work_item"))
            .Select(e => new { e.TaskId, e.Type, e.At }).ToListAsync(ct);
        var teamNames = teams.ToDictionary(t => t.Id, t => t.Name);

        var timelines = new List<TimelineRow>();
        foreach (var w in items.Take(15))
        {
            var segs = new List<Segment>();
            var dev = itemTasks.FirstOrDefault(t => t.Id == w.DeveloperTaskId);
            DateTime? t0 = null;
            if (dev?.StartedAt != null)
            {
                t0 = dev.StartedAt;
                var end = dev.FinishedAt;
                segs.Add(new Segment("develop", "Develop", NameOf(dev.AgentId), ModelOf(dev.AgentId), dev.StartedAt.Value, end, Secs(dev.StartedAt.Value, end ?? now), end == null, dev.Status.ToString()));
                if (end != null)
                {
                    var v = marks.Where(m => m.TaskId == dev.Id && m.Type.StartsWith("verification_") && m.At >= end).OrderBy(m => m.At).FirstOrDefault();
                    var vend = v?.At;
                    if (vend != null || w.Status == WorkItemStatus.Verifying)
                        segs.Add(new Segment("verify", "Verify (platform)", null, null, end.Value, vend, Secs(end.Value, vend ?? now), vend == null, v?.Type == "verification_passed" ? "passed" : v == null ? "running" : "failed"));
                }
            }
            var reviews = itemTasks.Where(t => t.WorkItemId == w.Id && t.Kind == TaskKind.Review && dev != null && t.CreatedAt >= dev.CreatedAt).OrderBy(t => t.CreatedAt).ToList();
            var rec = w.GetReviews();
            for (var i = 0; i < reviews.Count; i++)
            {
                var r = reviews[i]; if (r.StartedAt == null) continue;
                var verdict = rec.FirstOrDefault(x => x.TaskId == r.Id)?.Verdict;
                segs.Add(new Segment("review", reviews.Count > 1 ? $"Review {i + 1}" : "Review", NameOf(r.AgentId), ModelOf(r.AgentId), r.StartedAt.Value, r.FinishedAt, Secs(r.StartedAt.Value, r.FinishedAt ?? now), r.FinishedAt == null, verdict ?? r.Status.ToString()));
            }
            OwnerWait? owner = null;
            var ready = marks.Where(m => m.TaskId == w.DeveloperTaskId && m.Type == "work_item_ready_for_owner").OrderByDescending(m => m.At).FirstOrDefault();
            if (ready != null)
            {
                // The latest decision since the item became ready, and only while nothing has changed the item since:
                // a re-verify or re-review after a rejection updates the item, and then the old decision no longer describes it.
                var dec = marks.Where(m => m.TaskId == w.DeveloperTaskId && m.Type.StartsWith("owner_") && m.At >= ready.At).OrderByDescending(m => m.At).FirstOrDefault();
                if (dec != null && w.UpdatedAt > dec.At) dec = null;
                var waiting = dec == null && w.Status == WorkItemStatus.ReadyForOwner;
                owner = new OwnerWait(ready.At, dec?.At, Secs(ready.At, dec?.At ?? now), waiting, dec == null ? null : dec.Type == "owner_accepted_work_item" ? "accepted" : "rejected");
            }
            timelines.Add(new TimelineRow(w.Id, w.Title, w.Status.ToString(), w.TeamId != null && teamNames.TryGetValue(w.TeamId, out var tn) ? tn : null, w.CreatedAt, segs, segs.Sum(s => s.Seconds), owner));
        }

        // ---- live queue
        var queue = tasks.Where(t => IsActive(t.Status)).OrderBy(t => t.CreatedAt)
            .Select(t => new QueueRow(t.Id, t.Kind.ToString(), t.Status.ToString(), NameOf(t.AgentId), ModelOf(t.AgentId), t.Prompt.Length > 100 ? t.Prompt[..100] : t.Prompt, t.CreatedAt, t.StartedAt, t.WorkItemId)).ToList();

        // ---- alerts
        var alerts = new List<Alert>();
        var ollama = await ollamaTask; var docker = await dockerTask;
        if (!ollama.Reachable) alerts.Add(new("ollama-down", "critical", "The model provider is not reachable", "Agents cannot run. Start the provider of the default model. " + ollama.Error, "Settings"));
        // In the Docker image there is no Docker CLI by design (see docs/11-DOCKER.md), so this is a known limit, not an outage.
        var inContainer = _opts.ContainerListen && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        if (!docker.Available)
            alerts.Add(inContainer
                ? new("docker-unavailable-in-container", "info", "Test runs are not available in the Docker setup", "Run profiles and the verification step need Docker, which this container is not given. Run Autonomix natively for verified developer runs.", "Settings")
                : new("docker-down", "critical", "Docker is not available", "Test runs and verification cannot happen. Start Docker Desktop. " + docker.Error, "Settings"));
        var chain = await ChainAsync(ct);
        if (!chain.Ok) alerts.Add(new("chain-broken", "critical", "Evidence chain does not verify", $"Record #{chain.FirstBadId}: {chain.Reason}. Treat the evidence log as untrusted until explained.", "Evidence"));

        var waitingTask = tasks.FirstOrDefault(t => t.Status == AgentTaskStatus.WaitingApproval);
        foreach (var a in approvals.Where(a => a.Status == ApprovalStatus.Pending))
        {
            var age = (now - a.CreatedAt).TotalMinutes;
            var blocking = tasks.Count(t => t.Status == AgentTaskStatus.Queued);
            alerts.Add(new($"approval-{a.Id}", age >= PendingApprovalWarnMinutes ? "warning" : "info",
                $"Approval waiting for you: {a.Tool}",
                $"Waiting {(int)age} min; expires {a.ExpiresAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC." + (waitingTask != null && blocking > 0 ? $" The queue is blocked: {blocking} task(s) wait behind it." : waitingTask != null ? " The task queue is paused while it waits." : ""), "Approvals"));
        }
        foreach (var w in items.Where(w => w.Status is WorkItemStatus.Developing or WorkItemStatus.Verifying or WorkItemStatus.Reviewing))
        {
            var live = itemTasks.Any(t => t.WorkItemId == w.Id && IsActive(t.Status));
            if (!live && (now - w.UpdatedAt).TotalMinutes >= StuckMinutes && w.Status != WorkItemStatus.Verifying)
                alerts.Add(new($"stuck-{w.Id}", "warning", $"Work item looks stuck: {w.Title}", $"Status {w.Status} for {(int)(now - w.UpdatedAt).TotalMinutes} min with no task running. Open it in Developer to restart a step.", "Developer"));
        }
        var lastHourDenied = denied.Count(d => d.At >= now.AddHours(-1));
        if (lastHourDenied >= DeniedBurstPerHour)
            alerts.Add(new("denied-burst", "warning", $"{lastHourDenied} tool calls were refused in the last hour", "An agent keeps asking for things it is not allowed to do. Check its instructions and the Evidence log.", "Evidence"));
        var failed24 = tasks.Count(t => t.FinishedAt >= now.AddHours(-24) && IsFailure(t.Status));
        if (failed24 > 0) alerts.Add(new("failed-recent", "info", $"{failed24} task(s) failed or were interrupted in the last 24 hours", "Open the Evidence log for the reason.", "Evidence"));
        foreach (var p in _opts.RunProfiles.Where(p => string.IsNullOrWhiteSpace(p.ImageId)))
            alerts.Add(new($"unpinned-{p.Id}", "info", $"Run profile '{p.Id}' is not pinned to an image id", "A different local image with the same name would run your tests without notice. Pin it in configuration (ImageId).", "Settings"));
        foreach (var t in teams)
        {
            var dm = agents.TryGetValue(t.DeveloperAgentId, out var d) ? d.Model : null;
            var same = t.GetReviewerIds().Where(id => agents.TryGetValue(id, out var r) && r.Model == dm).Select(NameOf).ToList();
            if (dm != null && same.Count > 0) alerts.Add(new($"team-model-{t.Id}", "info", $"Team '{t.Name}': reviewer shares the developer's model", $"{string.Join(", ", same)} {(same.Count == 1 ? "uses" : "use")} {dm}, so it may share its blind spots.", "Teams"));
        }
        var order = new[] { "critical", "warning", "info" };
        alerts = alerts.OrderBy(a => Array.IndexOf(order, a.Severity)).ToList();

        return new
        {
            generatedAt = now, windowHours = hours, totals, daily, models,
            policy = new { allow, deny, requireApproval = ask, topDenied, truncated = policyTruncated, limit = PolicyRowLimit },
            timelines, queue, alerts,
            health = new { ollama = new { ollama.Reachable, ollama.Version, models = ollama.Models.Count(m => !m.Remote) }, docker = new { docker.Available, docker.Version, notExpected = inContainer }, chain = new { chain.Ok, chain.Records } },
        };
    }

    private async Task<ChainCheck> ChainAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_chain is { } c && now - c.At < ChainCacheFor) return c.Result;
        var r = await _evidence.VerifyChainAsync(ct);
        _chain = (now, r);
        return r;
    }
}

internal static class AgentNameDefaults { public const string Developer = "Developer"; }
