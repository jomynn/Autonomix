using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Autonomix.Platform.Schedules;

/// <summary>An Owner-defined recurring prompt for one General agent. It runs in its own sandbox with no write access.</summary>
public sealed class Schedule : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Prompt { get; set; } = "";
    public int IntervalMinutes { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastTaskId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record ScheduleInput(string Name, string AgentId, string Prompt, int IntervalMinutes, bool Enabled);
public sealed class ScheduleException(string message) : Exception(message);

public sealed class ScheduleService(IDbContextFactory<AutonomixDb> factory, TaskService tasks, WorkspaceService workspaces, EvidenceService evidence)
{
    public const int MinIntervalMinutes = 5, MaxSchedules = 20;

    public async Task<List<Schedule>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<Schedule>().AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
    }

    private async Task ValidateAsync(AutonomixDb db, ScheduleInput i, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(i.Name) || i.Name.Length > 60) throw new ScheduleException("name must be 1-60 characters");
        if (string.IsNullOrWhiteSpace(i.Prompt) || i.Prompt.Length > 4000) throw new ScheduleException("prompt must be 1-4000 characters");
        if (i.IntervalMinutes < MinIntervalMinutes || i.IntervalMinutes > 60 * 24 * 30) throw new ScheduleException($"interval must be {MinIntervalMinutes} minutes to 30 days");
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == i.AgentId, ct) ?? throw new ScheduleException("unknown agent");
        if (agent.Role != AgentRole.General) throw new ScheduleException("only General agents can be scheduled");
    }

    public async Task<Schedule> CreateAsync(ScheduleInput i, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await ValidateAsync(db, i, ct);
        if (await db.Set<Schedule>().CountAsync(ct) >= MaxSchedules) throw new ScheduleException($"at most {MaxSchedules} schedules");
        var ws = await workspaces.CreateSandboxAsync($"schedule {i.Name}", ct);
        var s = new Schedule { Name = i.Name.Trim(), AgentId = i.AgentId, WorkspaceId = ws.Id, Prompt = i.Prompt, IntervalMinutes = i.IntervalMinutes,
            Enabled = i.Enabled, NextRunAt = DateTime.UtcNow.AddMinutes(i.IntervalMinutes) };
        db.Set<Schedule>().Add(s);
        // A schedule is a standing permission to run an agent: it is stored with its record or not at all.
        await evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "schedule_created", null, new { s.Id, s.Name, s.AgentId, s.IntervalMinutes, s.Enabled }, ct);
        return s;
    }

    public async Task<Schedule?> UpdateAsync(string id, ScheduleInput i, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var s = await db.Set<Schedule>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return null;
        await ValidateAsync(db, i, ct);
        if (i.IntervalMinutes != s.IntervalMinutes || (i.Enabled && !s.Enabled)) s.NextRunAt = DateTime.UtcNow.AddMinutes(i.IntervalMinutes);
        s.Name = i.Name.Trim(); s.AgentId = i.AgentId; s.Prompt = i.Prompt; s.IntervalMinutes = i.IntervalMinutes; s.Enabled = i.Enabled;
        await evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "schedule_updated", null, new { s.Id, s.Name, s.AgentId, s.IntervalMinutes, s.Enabled }, ct);
        return s;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var s = await db.Set<Schedule>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return false;
        db.Set<Schedule>().Remove(s);
        await evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "schedule_deleted", null, new { id }, ct);
        return true;
    }

    /// <summary>Starts every enabled schedule that is due. A schedule whose previous task is still unfinished is skipped, so runs never pile up.</summary>
    public async Task<int> TickAsync(DateTime now, CancellationToken ct = default)
    {
        List<string> due;
        await using (var db = await factory.CreateDbContextAsync(ct))
            due = await db.Set<Schedule>().AsNoTracking().Where(s => s.Enabled && s.NextRunAt <= now).Select(s => s.Id).ToListAsync(ct);
        var started = 0;
        foreach (var id in due) if (await RunAsync(id, now, onlyIfIdle: true, ct)) started++;
        return started;
    }

    public async Task<bool> RunAsync(string id, DateTime now, bool onlyIfIdle, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var s = await db.Set<Schedule>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return false;
        // Next run is counted from now, not from the missed slot: after downtime it runs once, not once per missed slot.
        s.NextRunAt = now.AddMinutes(s.IntervalMinutes);
        if (onlyIfIdle && s.LastTaskId != null)
        {
            var last = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == s.LastTaskId, ct);
            if (last is { IsFinal: false })
            {
                await db.SaveChangesAsync(ct);
                await evidence.AppendAsync(EvidenceKind.Observed, "schedule_skipped", s.LastTaskId, new { s.Id, s.Name, reason = "previous run still unfinished" }, ct);
                return false;
            }
        }
        try
        {
            var t = await tasks.CreateAsync(new CreateTaskRequest(s.AgentId, s.WorkspaceId, s.Prompt, SessionTitle: $"Schedule: {s.Name}"), ct);
            s.LastTaskId = t.Id; s.LastRunAt = now;
            await db.SaveChangesAsync(ct);
            await evidence.AppendAsync(EvidenceKind.Observed, "schedule_fired", t.Id, new { s.Id, s.Name, s.AgentId }, ct);
            return true;
        }
        catch (TaskValidationException e)
        {
            await db.SaveChangesAsync(ct);
            await evidence.AppendAsync(EvidenceKind.Observed, "schedule_failed", null, new { s.Id, s.Name, error = e.Message }, ct);
            return false;
        }
    }
}

public sealed class ScheduleRunner(ScheduleService schedules, ILogger<ScheduleRunner> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await schedules.TickAsync(DateTime.UtcNow, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "schedule tick failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
