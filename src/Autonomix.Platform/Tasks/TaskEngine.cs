using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Tasks;

/// <summary>Called after a task reaches a final state. Used by the developer workflow to chain verification and review.</summary>
public interface ITaskListener
{
    Task OnFinishedAsync(AgentTask task, CancellationToken ct);
}

/// <summary>Background execution of queued tasks, with cancellation, a time limit, and recovery after a restart.</summary>
public sealed class TaskEngine : BackgroundService
{
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly TaskQueue _queue;
    private readonly IServiceProvider _sp;
    private readonly EvidenceService _evidence;
    private readonly IEventPublisher _events;
    private readonly AutonomixOptions _opts;
    private readonly ILogger<TaskEngine> _log;

    public TaskEngine(IDbContextFactory<AutonomixDb> factory, TaskQueue queue, IServiceProvider sp, EvidenceService evidence,
        IEventPublisher events, IOptions<AutonomixOptions> opts, ILogger<TaskEngine> log)
    {
        _factory = factory;
        _queue = queue;
        _sp = sp;
        _evidence = evidence;
        _events = events;
        _opts = opts.Value;
        _log = log;
    }

    /// <summary>
    /// After a restart nothing that was running can still be running: mark it Interrupted and expire open approvals.
    /// Queued tasks are put back in the queue. Nothing is silently resumed.
    /// </summary>
    public async Task RecoverAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        List<string> stuck;
        await using (var q = await _factory.CreateDbContextAsync(ct))
            stuck = await q.Tasks.Where(t => t.Status == AgentTaskStatus.Running || t.Status == AgentTaskStatus.WaitingApproval)
                .Select(t => t.Id).ToListAsync(ct);
        foreach (var id in stuck)
        {
            // Each task and its record are one save; one that fails is logged by id and the others still go on.
            try
            {
                await using var one = await _factory.CreateDbContextAsync(ct);
                var t = await one.Tasks.FirstOrDefaultAsync(x => x.Id == id && (x.Status == AgentTaskStatus.Running || x.Status == AgentTaskStatus.WaitingApproval), ct);
                if (t == null) continue;
                t.Status = AgentTaskStatus.Interrupted;
                t.Error = "the platform stopped while this task was running";
                t.FinishedAt = DateTime.UtcNow;
                await _evidence.SaveWithEvidenceAsync(one, EvidenceKind.Observed, "task_interrupted_by_restart", id, new { }, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogError(ex, "task {TaskId} could not be marked interrupted at startup; it stays as it is and is retried at the next start", id); }
        }
        await _sp.GetRequiredService<Autonomix.Platform.Approvals.ApprovalService>()
            .ExpireOpenAfterRestartAsync(ct, (id, ex) => _log.LogError(ex, "approval {ApprovalId} could not be expired at startup; it is retried at the next start", id));

        foreach (var id in await db.Tasks.Where(t => t.Status == AgentTaskStatus.Queued).OrderBy(t => t.CreatedAt).Select(t => t.Id).ToListAsync(ct))
            _queue.Enqueue(id);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        var workers = Enumerable.Range(0, Math.Max(1, _opts.Engine.Concurrency)).Select(_ => Task.Run(async () =>
        {
            await foreach (var id in _queue.ReadAllAsync(stoppingToken))
            {
                try { await ProcessAsync(id, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception e) { _log.LogError(e, "task {Id} failed in the engine", id); }
            }
        }, stoppingToken));
        await Task.WhenAll(workers);
    }

    public async Task ProcessAsync(string taskId, CancellationToken stopping)
    {
        // Registered before Running is stored, so a cancel that finds the task no longer queued always has something to signal.
        using var userCts = new CancellationTokenSource();
        if (!_queue.Register(taskId, userCts)) return;      // the same task was queued twice; the other run of this method has it
        try { await ProcessAsync(taskId, userCts, stopping); }
        finally { _queue.Unregister(taskId, userCts); }
    }

    private async Task ProcessAsync(string taskId, CancellationTokenSource userCts, CancellationToken stopping)
    {
        AgentTask task; AgentProfile agent; Workspace ws;
        await using (var db = await _factory.CreateDbContextAsync(stopping))
        {
            var t = await db.Tasks.FirstOrDefaultAsync(x => x.Id == taskId, stopping);
            if (t == null || t.Status != AgentTaskStatus.Queued) return; // cancelled while queued, or already handled
            var a = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == t.AgentId, stopping);
            var w = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(x => x.Id == t.WorkspaceId, stopping);
            if (a == null || w == null)
            {
                await FinishAsync(taskId, AgentTaskStatus.Failed, null, "agent or workspace no longer exists", 0, stopping);
                return;
            }
            t.Status = AgentTaskStatus.Running;
            t.StartedAt = DateTime.UtcNow;
            // Running and its record are one save: nothing runs that has no start record. If the save fails the task stays Queued (it is
            // queued again at the next start) and the failure reaches the worker, which logs it.
            try
            {
                await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "task_started", taskId,
                    new { agent = a.Name, a.Model, limits = new { a.MaxIterations, a.MaxToolCalls, a.MaxDurationSeconds } }, stopping);
            }
            catch (DbUpdateConcurrencyException) { return; }   // cancelled between the read and the save: it does not run
            task = t; agent = a; ws = w;
        }
        await _events.PublishAsync("task", new { task.Id, task.SessionId, status = nameof(AgentTaskStatus.Running) });

        using var budget = new TaskBudget(TimeSpan.FromSeconds(agent.MaxDurationSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, budget.Token, stopping);

        RunOutcome outcome;
        try
        {
            var runtime = _sp.GetRequiredService<AgentRuntime>();
            outcome = await runtime.RunAsync(task, agent, ws, budget, linked.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = stopping.IsCancellationRequested ? new(AgentTaskStatus.Interrupted, null, "the platform is shutting down")
                : userCts.IsCancellationRequested ? new(AgentTaskStatus.Cancelled, null, "cancelled by the Owner")
                : new(AgentTaskStatus.TimedOut, null, $"time limit reached ({agent.MaxDurationSeconds}s)");
        }
        catch (ProviderException e) { outcome = new(AgentTaskStatus.Failed, null, e.Message); }
        catch (Exception e)
        {
            _log.LogError(e, "task {Id} crashed", taskId);
            outcome = new(AgentTaskStatus.Failed, null, "internal error: " + e.GetType().Name);
        }
        finally { _queue.Unregister(taskId, userCts); }   // it has ended: a cancel from here on is not reported as done

        await FinishAsync(taskId, outcome.Status, outcome.Result, outcome.Error, 0, CancellationToken.None);
    }

    private async Task FinishAsync(string taskId, AgentTaskStatus status, string? result, string? error, int _, CancellationToken ct)
    {
        AgentTask final;
        await using (var db = await _factory.CreateDbContextAsync(ct))
        {
            // The result and its record are one save: no task is Succeeded (or anything final) without a matching "task_finished". If the
            // save fails the task stays as it was (Running) and is marked Interrupted at the next start; nothing is reported as a success.
            final = await db.Tasks.FirstAsync(t => t.Id == taskId, ct);
            final.Status = status; final.Result = result; final.Error = error; final.FinishedAt = DateTime.UtcNow;
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "task_finished", taskId,
                new { status = status.ToString(), error, final.Iterations, final.ToolCalls }, ct);
        }
        await _events.PublishAsync("task", new { final.Id, final.SessionId, status = status.ToString() });

        foreach (var l in _sp.GetServices<ITaskListener>())
        {
            try { await l.OnFinishedAsync(final, ct); }
            catch (Exception e) { _log.LogError(e, "listener failed for task {Id}", taskId); }
        }
    }
}
