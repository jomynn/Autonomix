using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.Tasks;

public sealed record CreateTaskRequest(
    string AgentId, string WorkspaceId, string Prompt,
    string? SessionId = null, TaskKind Kind = TaskKind.Chat,
    IReadOnlyList<string>? WriteRoots = null, string? WorkItemId = null, string? SessionTitle = null, string? TaskId = null);

public sealed class TaskValidationException(string message) : Exception(message);

public sealed class TaskService
{
    public const int MaxPromptChars = 40_000;

    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly TaskQueue _queue;
    private readonly IEventPublisher _events;

    public TaskService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, TaskQueue queue, IEventPublisher events)
    {
        _factory = factory;
        _evidence = evidence;
        _queue = queue;
        _events = events;
    }

    public async Task<AgentTask> CreateAsync(CreateTaskRequest r, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(r.Prompt)) throw new TaskValidationException("prompt is empty");
        if (r.Prompt.Length > MaxPromptChars) throw new TaskValidationException($"prompt is longer than {MaxPromptChars} characters");

        await using var db = await _factory.CreateDbContextAsync(ct);
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == r.AgentId, ct)
            ?? throw new TaskValidationException("unknown agent");
        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == r.WorkspaceId, ct)
            ?? throw new TaskValidationException("unknown workspace");

        var roots = (r.WriteRoots ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToArray();
        if (ws.ReadOnly && roots.Length > 0) throw new TaskValidationException("workspace is read-only; no write roots allowed");
        if (roots.Contains(".") && ws.Kind != WorkspaceKind.Sandbox)
            throw new TaskValidationException("whole-workspace write access is only allowed in sandbox workspaces");

        Session session;
        if (r.SessionId != null)
        {
            session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == r.SessionId, ct)
                ?? throw new TaskValidationException("unknown session");
            if (session.AgentId != agent.Id) throw new TaskValidationException("session belongs to another agent");
        }
        else
        {
            session = new Session { AgentId = agent.Id, Title = r.SessionTitle ?? Truncate(r.Prompt, 60) };
            db.Sessions.Add(session);
        }

        var task = new AgentTask
        {
            Id = r.TaskId ?? Guid.NewGuid().ToString("N"),
            SessionId = session.Id, AgentId = agent.Id, WorkspaceId = ws.Id, Kind = r.Kind,
            Prompt = r.Prompt, WorkItemId = r.WorkItemId,
        };
        task.SetWriteRoots(roots);
        db.Tasks.Add(task);
        db.Messages.Add(new Message { SessionId = session.Id, TaskId = task.Id, Role = "user", Content = r.Prompt });
        // The task, its session and message and the record are one save. A task stored without its record would be queued again at the
        // next start and run unrecorded.
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "task_created", task.Id,
            new { task.Id, agent = agent.Name, role = agent.Role, workspace = ws.Name, ws.ReadOnly, task.Kind, writeRoots = roots, promptChars = r.Prompt.Length }, ct);
        await _events.PublishAsync("task", new { task.Id, task.SessionId, status = task.Status.ToString() });
        _queue.Enqueue(task.Id);
        return task;
    }

    public async Task<bool> CancelAsync(string taskId, CancellationToken ct = default)
    {
        if (await CancelQueuedAsync(taskId, ct)) return true;
        // Running (or it started while the cancel waited for its save): the engine is asked to stop it.
        var signalled = _queue.SignalCancel(taskId);
        if (signalled) await _evidence.AppendAsync(EvidenceKind.Observed, "cancel_requested", taskId, new { }, CancellationToken.None);   // the run is already told to stop
        return signalled;
    }

    /// <summary>
    /// Cancels a queued task in the database; the worker skips anything that is no longer queued. The change and its record are one save. False when the
    /// task is not queued, also when it left the queue between the read and the save: then nothing is stored.
    /// </summary>
    private async Task<bool> CancelQueuedAsync(string taskId, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var queued = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued, ct);
        if (queued == null) return false;
        queued.Status = AgentTaskStatus.Cancelled;
        queued.FinishedAt = DateTime.UtcNow;
        try { await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "task_cancelled_before_start", taskId, new { }, ct); }
        catch (DbUpdateConcurrencyException) { return false; }
        await _events.PublishAsync("task", new { Id = taskId, status = nameof(AgentTaskStatus.Cancelled) });
        return true;
    }

    public async Task<AgentTask?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    public async Task<List<AgentTask>> ListAsync(int take = 50, AgentTaskStatus? status = null, string? sessionId = null, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Tasks.AsNoTracking().AsQueryable();
        if (status != null) q = q.Where(t => t.Status == status);
        if (sessionId != null) q = q.Where(t => t.SessionId == sessionId);
        return await q.OrderByDescending(t => t.CreatedAt).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
    }

    public async Task<List<Message>> MessagesAsync(string sessionId, string? taskId = null, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Messages.AsNoTracking().Where(m => m.SessionId == sessionId);
        if (taskId != null) q = q.Where(m => m.TaskId == taskId);
        return await q.OrderBy(m => m.Id).ToListAsync(ct);
    }

    public async Task<List<Session>> SessionsAsync(string? agentId, int take = 50, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Sessions.AsNoTracking().AsQueryable();
        if (agentId != null) q = q.Where(s => s.AgentId == agentId);
        return await q.OrderByDescending(s => s.CreatedAt).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
