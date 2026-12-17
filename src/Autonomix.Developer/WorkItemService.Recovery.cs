using Microsoft.Extensions.Logging;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer;

public sealed partial class WorkItemService
{
    public const string RecoveredEvidenceType = "work_item_recovered_after_restart";

    /// <summary>
    /// Startup recovery (N-2). Call it once, under the instance lock, after the schema upgrade and before any task worker starts.
    /// A work item that is Developing, Verifying or Reviewing without a run behind it can never move on, so the Owner is given back
    /// control: it is set to Failed with a note, and the change is recorded as evidence in the same transaction.
    /// What counts is whether a run is really pending, not the task's name for what happened:
    ///  - the task is Queued: it goes back in the queue, so the work item is left alone;
    ///  - the task was Running or WaitingApproval, already ended (the pipeline listener never ran), or has no row: stuck;
    ///  - Verifying: verification runs inside the platform process, so none can be running now: stuck. A passed result is kept.
    /// Nothing is resumed and no agent is started. Each work item is handled on its own: one that cannot be read or saved is logged by id and skipped, never written to, and the others are still recovered. An unrecognised status, a completed work item and the Owner's decision are never
    /// changed. A second run finds nothing to do.
    /// </summary>
    /// <returns>How many work items were moved.</returns>
    public async Task<int> RecoverAfterRestartAsync(CancellationToken ct = default)
    {
        List<string> ids;
        await using (var db = await _factory.CreateDbContextAsync(ct))
            ids = await db.Set<WorkItem>().AsNoTracking()
                .Where(w => w.CompletedAt == null && (w.Status == WorkItemStatus.Developing || w.Status == WorkItemStatus.Verifying || w.Status == WorkItemStatus.Reviewing))
                .OrderBy(w => w.CreatedAt).Select(w => w.Id).ToListAsync(ct);

        var moved = 0;
        foreach (var id in ids)
        {
            // Each work item stands alone: one that cannot be read or saved is logged by id and skipped, never written to, and the rest go on.
            try { if (await RecoverOneAsync(id, ct)) moved++; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { _log.LogError(e, "work item {Id} could not be recovered after the restart and was left as it is; it is checked again at the next start", id); }
        }
        return moved;
    }

    private async Task<bool> RecoverOneAsync(string id, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var w = await db.Set<WorkItem>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (w == null || w.CompletedAt != null) return false;
        var was = w.Status;
        if (was is not (WorkItemStatus.Developing or WorkItemStatus.Verifying or WorkItemStatus.Reviewing)) return false;

        var taskId = was == WorkItemStatus.Developing ? w.DeveloperTaskId : was == WorkItemStatus.Reviewing ? w.ReviewerTaskId : null;
        var what = was == WorkItemStatus.Developing ? "the developer run" : was == WorkItemStatus.Reviewing ? "the review" : "verification";
        AgentTaskStatus? taskStatus = null;
        if (taskId != null) taskStatus = (await db.Tasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (AgentTaskStatus?)t.Status).FirstOrDefaultAsync(ct));

        string reason;
        if (was == WorkItemStatus.Verifying)
            reason = w.VerificationPassed == true
                ? "after verification passed and before the review started. The verification result is kept"
                : "during verification";
        else if (taskStatus == AgentTaskStatus.Queued) return false;                         // put back in the queue: a run is pending
        else if (taskStatus == null) reason = $"before {what} had a task to run";
        else if (taskStatus is AgentTaskStatus.Running or AgentTaskStatus.WaitingApproval) reason = $"during {what}";
        else reason = $"after the task of {what} ended ({taskStatus}) and before the work item was moved on";

        var note = $"The platform stopped {reason}, so this work item was marked Failed. Nothing was resumed. " +
            "You can run the developer again, re-run verification, request a review, or reject it.";
        Change(w, x => { x.Status = WorkItemStatus.Failed; x.Note = note; });
        if (w.Status != WorkItemStatus.Failed) return false;                                  // an unreadable status is never written over
        w.UpdatedAt = DateTime.UtcNow;
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, RecoveredEvidenceType, taskId,
            new { w.Id, was = was.ToString(), now = nameof(WorkItemStatus.Failed), taskStatus = taskStatus?.ToString(), note }, ct);
        await _events.PublishAsync("workitem", new { w.Id, status = w.Status.ToString() });
        return true;
    }
}
