using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Autonomix.Platform.AccessTokens;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer;

/// <summary>Who asks for a run or review. The pipeline is the automatic steps that follow one already under way.</summary>
public enum RunBy { Owner, Token, Pipeline }

/// <summary>
/// The task graph's hold on work items (AR-TG-01): the start gate, linking, and confirming that accepted work reached the base branch.
/// A work item that is not linked to a task is not affected by the gate.
/// </summary>
public sealed partial class WorkItemService
{
    // Held while a work item's standing with the graph is checked and changed, so that two requests cannot both pass a check:
    // two open work items for one task, or a confirmation racing a new run. Never held while an agent or a container runs.
    private readonly SemaphoreSlim _standing = new(1, 1);

    private async Task<T> InTurnAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _standing.WaitAsync(ct);
        try { return await action(); }
        finally { _standing.Release(); }
    }

    [GeneratedRegex("^[0-9a-fA-F]{7,64}$")] private static partial Regex CommitId();

    // ---------- the start gate ----------

    /// <summary>
    /// Refuses, and records that it refused, unless the graph allows work on this task: it is not deferred, blocked or done, every
    /// prerequisite is done, and it has no other open work item. With a starting commit, that commit must also contain every
    /// prerequisite's completed change.
    /// </summary>
    private async Task RequireGateAsync(string action, Project project, string nodeId, string? workItemId, string? baseCommit, CancellationToken ct)
    {
        var reason = await GateRefusalAsync(project, nodeId, workItemId, baseCommit, ct);
        if (reason == null) return;
        await _evidence.AppendAsync(EvidenceKind.Observed, "graph.start_refused", null, new { action, nodeId, workItemId, reason }, ct);
        throw new WorkItemException("the task graph does not allow this: " + reason);
    }

    private async Task<string?> GateRefusalAsync(Project project, string nodeId, string? workItemId, string? baseCommit, CancellationToken ct)
    {
        Graph graph;
        try
        {
            graph = await _graph.LoadAsync(project.Id, ct);
            if (!graph.CanStart(nodeId, out var why)) return why;
        }
        catch (TaskGraphException e) { return e.Message; }

        await using var db = await _factory.CreateDbContextAsync(ct);
        var linked = await db.Set<WorkItem>().AsNoTracking().Where(w => w.NodeId == nodeId && w.Id != workItemId).ToListAsync(ct);
        if (linked.FirstOrDefault(w => !WorkStates.IsClosed(w)) is { } other)
            return $"the task already has an open work item ({other.Id}); reject it first";
        if (baseCommit == null) return null;

        return await MergedPrerequisiteRefusalAsync(project, graph, nodeId, baseCommit, ct);
    }

    /// <summary>
    /// Why the completed changes the task builds on are not all in the base branch and, when a starting commit is given, in it.
    /// </summary>
    private async Task<string?> MergedPrerequisiteRefusalAsync(Project project, Graph graph, string nodeId, string? baseCommit, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var needed = graph.PrerequisiteTasks(nodeId);
        if (needed.Count > 0 && !Directory.Exists(project.RepoPath))
            return "the repository folder no longer exists, so the merged prerequisites cannot be checked";
        var done = await db.Set<WorkItem>().AsNoTracking().Where(w => w.CompletedAt != null && needed.Contains(w.NodeId!)).ToListAsync(ct);
        foreach (var p in done)
        {
            try
            {
                var baseHead = await _git.ResolveCommitAsync(project.RepoPath, project.BaseRef, ct);
                if (p.CompletedCommit != null && !await IsInBaseAsync(project.RepoPath, p.CompletedCommit, baseHead, ct))
                    return $"the merged change of '{p.Title}' was confirmed as {p.CompletedCommit}, which is no longer in {project.BaseRef}; " +
                        $"confirm work item {p.Id} again, naming the commit that now holds it";
                if (baseCommit != null && (p.CompletedCommit == null || !await _git.IsAncestorAsync(project.RepoPath, p.CompletedCommit, baseCommit, ct)))
                    return $"the work item starts from a commit without the merged change of '{p.Title}'; reject it and create a new one";
            }
            catch (GitException e) { return $"the merged change of '{p.Title}' cannot be checked: {e.Message}"; }
        }
        return null;
    }

    /// <summary>
    /// Whether the base branch holds the commit. A commit git no longer has (pruned after a rewrite) is not held. Throws if the base
    /// branch itself cannot be read.
    /// </summary>
    private async Task<bool> IsInBaseAsync(string repo, string commit, string baseHead, CancellationToken ct)
    {
        try { commit = await _git.ResolveCommitAsync(repo, commit, ct); }
        catch (GitException) { return false; }
        return await _git.IsAncestorAsync(repo, commit, baseHead, ct);
    }

    private async Task<Project> ProjectOfAsync(WorkItem wi, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<Project>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == wi.ProjectId, ct)
            ?? throw new WorkItemException("the work item's project no longer exists");
    }

    private static void RequireReadableStatus(WorkItem wi)
    {
        if (wi.Status == WorkItemStatus.Unrecognized)
            throw new WorkItemException("this work item's stored status is not recognised, so it cannot be run; reject it and create a new one");
    }

    /// <summary>A completed work item is finished, and a rejected one linked to a task is closed: neither can be run or decided again.</summary>
    private static void RequireOpen(WorkItem wi)
    {
        if (wi.CompletedAt != null) throw new WorkItemException("this work item is completed: its change is recorded as part of the base branch");
        if (wi.NodeId != null && wi.OwnerDecision == "rejected")
            throw new WorkItemException("this work item was rejected, which closes it; create a new one for the task");
    }

    /// <summary>Only the Owner supersedes the Owner's own accept or reject; an access token may not run a decided work item.</summary>
    private static void RequireUndecidedForToken(WorkItem wi, RunBy by)
    {
        if (by == RunBy.Token && wi.OwnerDecision != null)
            throw new WorkItemException($"the Owner {wi.OwnerDecision} this work item; running it again needs the Owner token");
    }

    /// <summary>
    /// Moves a work item into a new run or review. A run the Owner asks for supersedes an earlier accept or reject, so the decision is
    /// cleared (the evidence log keeps it). The automatic steps of a run already under way leave it alone: a decision made during the
    /// run must survive it.
    /// </summary>
    // One run of a work item starts, or is verified, at a time. Otherwise two requests could launch two agents in one worktree, or
    // undoing a run that did not happen could write over another. Only needed while this process runs, so kept in memory: after a
    // crash nothing is held.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _busy = new();

    /// <summary>A request is refused while the work item is busy. The automatic pipeline waits: it has no one to tell.</summary>
    private async Task<T> AloneAsync<T>(string workItemId, RunBy by, Func<Task<T>> action, CancellationToken ct)
    {
        var turn = _busy.GetOrAdd(workItemId, _ => new SemaphoreSlim(1, 1));
        if (by == RunBy.Pipeline) await turn.WaitAsync(ct);
        else if (!await turn.WaitAsync(0, ct))
            throw new WorkItemException("this work item is already being started or verified; try again when that has finished");
        try { return await action(); }
        finally { turn.Release(); }
    }

    /// <returns>The work item as it was, if the Owner's decision on it was cleared; otherwise null.</returns>
    private Task<WorkItem?> BeginRunAsync(string workItemId, RunBy by, Action<WorkItem> change, CancellationToken ct) => InTurnAsync<WorkItem?>(async () =>
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        if (by != RunBy.Pipeline || wi.CompletedAt != null) RequireOpen(wi);
        RequireUndecidedForToken(wi, by);
        if (by != RunBy.Owner || wi.OwnerDecision == null)
        {
            await UpdateAsync(workItemId, change, ct);
            return null;
        }
        await UpdateRecordedAsync(workItemId, w => { change(w); w.OwnerDecision = null; w.OwnerNote = null; w.AcceptedDiffSha = null; },
            "owner_decision_cleared", wi.DeveloperTaskId, new { wi.Id, was = wi.OwnerDecision, diffSha = wi.AcceptedDiffSha }, ct);
        return wi;
    }, ct);

    /// <summary>
    /// Undoes the start of a run that did not happen. A cleared decision is put back and recorded, unless the Owner has decided again
    /// in the meantime. Done outside the request: if its access token was cut, the item must still not be left as if a run were going on.
    /// </summary>
    private Task UndoRunAsync(string workItemId, WorkItem? before, Action<WorkItem> change) => LiveRequests.OutsideAsync(() => InTurnAsync(async () =>
    {
        var now = await GetAsync(workItemId) ?? throw new WorkItemException("unknown work item");
        if (before == null || now.OwnerDecision != null) await UpdateAsync(workItemId, change);
        else await UpdateRecordedAsync(workItemId, w => { change(w); Restore(w, before); }, "owner_decision_restored", before.DeveloperTaskId,
            new { before.Id, decision = before.OwnerDecision, diffSha = before.AcceptedDiffSha }, CancellationToken.None);
        return true;
    }, CancellationToken.None));

    // ---------- linking ----------

    /// <summary>Links an existing work item that is not running to a task. The same gate applies as for creating one.</summary>
    public Task<WorkItem> LinkNodeAsync(string workItemId, string nodeId, CancellationToken ct = default) => InTurnAsync(async () =>
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        if (wi.NodeId != null) throw new WorkItemException("this work item is already linked to a task");
        // A verification that has finished leaves the status at Verifying until a review starts: that is not a run.
        if (wi.Status is WorkItemStatus.Developing or WorkItemStatus.Reviewing || (wi.Status == WorkItemStatus.Verifying && wi.VerificationPassed == null))
            throw new WorkItemException($"work item is {wi.Status}; link it when it is not running");
        if (wi.OwnerDecision == "rejected") throw new WorkItemException("a rejected work item cannot be linked");
        if (wi.CompletedAt != null) throw new WorkItemException("a completed work item cannot be linked: it would finish the task without passing the gate");
        await RequireGateAsync("link", await ProjectOfAsync(wi, ct), nodeId, wi.Id, wi.BaseCommit, ct);
        await UpdateRecordedAsync(wi.Id, w => w.NodeId = nodeId, "graph.work_item_linked", null, new { wi.Id, nodeId }, ct);
        return (await GetAsync(wi.Id, ct))!;
    }, ct);

    // ---------- completion ----------

    /// <summary>
    /// Records that an accepted change is in the base branch, which is what finishes a task. Only reads git.
    /// <para>
    /// Without <paramref name="attestedCommit"/> the platform checks it: the Owner committed in the work item's worktree, the committed
    /// change is exactly the accepted one, and the base branch contains it. With it (after a squash or rebase) the Owner's word is taken
    /// for the content: the commit need only be in the base branch and newer than the work item's starting commit.
    /// </para>
    /// </summary>
    public Task<WorkItem> ConfirmMergedAsync(string workItemId, string? attestedCommit = null, string by = "owner", CancellationToken ct = default) =>
        InTurnAsync(async () =>
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        if (wi.Status != WorkItemStatus.ReadyForOwner || wi.OwnerDecision != "accepted")
            throw new WorkItemException("only an accepted work item can be confirmed as merged");
        var project = await ProjectOfAsync(wi, ct);

        string commit;
        CompletionMethod method;
        try
        {
            // Re-checked every time: git would run filters or commands that the repository's configuration defines.
            var repo = await _git.ValidateRepositoryAsync(project.RepoPath, ct);
            var baseHead = await _git.ResolveCommitAsync(repo, project.BaseRef, ct);
            // Confirmed once, unless the base branch was rewritten and no longer holds that commit: then the new one can be confirmed.
            if (wi.CompletedCommit != null && await IsInBaseAsync(repo, wi.CompletedCommit, baseHead, ct))
                throw new WorkItemException("completion is already confirmed");
            if (string.IsNullOrWhiteSpace(attestedCommit))
            {
                method = CompletionMethod.VerifiedMerge;
                if (wi.AcceptedDiffSha == null)
                    throw new WorkItemException("the accepted change was not recorded, so it cannot be checked: accept the work item again, or name the commit yourself");
                if (!Directory.Exists(wi.WorktreePath))
                    throw new WorkItemException("the work item's worktree no longer exists, so its change cannot be checked: name the commit yourself");
                var uncommitted = await _git.UncommittedAsync(wi.WorktreePath, ct);
                if (uncommitted.Length > 0)
                    throw new WorkItemException("the worktree has uncommitted changes (" + string.Join(", ", uncommitted.Take(10)) +
                        "); commit them on the work item's branch first, or delete what does not belong, such as .DS_Store");
                commit = await _git.HeadAsync(wi.WorktreePath, ct);
                if (commit == wi.BaseCommit) throw new WorkItemException("nothing has been committed on the work item's branch");
                if (await _git.CommitDiffShaAsync(wi.WorktreePath, wi.BaseCommit, commit, ct) != wi.AcceptedDiffSha)
                    throw new WorkItemException("the committed change is not the one that was accepted (a file your own git ignores, " +
                        "such as .DS_Store, may have been part of the accepted change)");
                if (!await _git.IsAncestorAsync(repo, commit, baseHead, ct))
                    throw new WorkItemException($"the commit is not in {project.BaseRef} yet; merge it, or for a squash or rebase name the resulting commit");
            }
            else
            {
                method = CompletionMethod.OwnerAttested;
                if (!CommitId().IsMatch(attestedCommit.Trim())) throw new WorkItemException("name the commit by its id");
                commit = await _git.ResolveCommitAsync(repo, attestedCommit.Trim(), ct);
                if (!await _git.IsAncestorAsync(repo, commit, baseHead, ct)) throw new WorkItemException($"that commit is not in {project.BaseRef}");
                // When confirming again after a rewrite took the starting commit too (tasks built on each other and squashed
                // together), there is nothing left to order the commit against: the Owner's word is all there is.
                var startIsGone = wi.CompletedCommit != null && !await IsInBaseAsync(repo, wi.BaseCommit, baseHead, ct);
                if (!startIsGone && (commit == wi.BaseCommit || !await _git.IsAncestorAsync(repo, wi.BaseCommit, commit, ct)))
                    throw new WorkItemException("that commit does not come after the work item's starting commit, so it cannot contain its change");
            }
        }
        catch (GitException e) { throw new WorkItemException(e.Message); }

        // The git checks above are slow and concern this item only. What the graph says is checked here, with graph changes held off
        // until the completion is saved, so a prerequisite cannot stop being eligible in between.
        return await _graph.WhileUnchangedAsync(async () =>
        {
            if (wi.NodeId != null && await ConfirmRefusalAsync(project, wi.NodeId, ct) is { } reason)
            {
                await _evidence.AppendAsync(EvidenceKind.Observed, "graph.confirm_refused", null, new { wi.Id, wi.NodeId, reason }, ct);
                throw new WorkItemException("the task graph does not allow this: " + reason);
            }
            await UpdateRecordedAsync(wi.Id, w => { w.CompletedCommit = commit; w.CompletedAt = DateTime.UtcNow; w.CompletionRecord = method.ToString(); },
                "work_item_completed", wi.DeveloperTaskId,
                new { wi.Id, wi.NodeId, commit, method = method.ToString(), diffSha = wi.AcceptedDiffSha, by, replaces = wi.CompletedCommit }, ct);
            return (await GetAsync(wi.Id, ct))!;
        }, ct);
    }, ct);

    /// <summary>
    /// Why this task's work must not be confirmed: something it depends on is no longer done and verified, or its change has left the
    /// base branch. A blocker on or a deferral of the task itself does not refuse it: confirming records what was merged.
    /// </summary>
    private async Task<string?> ConfirmRefusalAsync(Project project, string nodeId, CancellationToken ct)
    {
        Graph graph;
        try
        {
            graph = await _graph.LoadAsync(project.Id, ct);
            // A dependency that cannot be read is not in the waiting list, so it has to be refused here.
            if (!graph.IsReadable(nodeId)) return "the task or a parent of it has unreadable data";
            var waiting = graph.State(nodeId).WaitingOn;
            if (waiting.Count > 0) return "its prerequisites are not all done and verified: " + graph.Names(waiting);
        }
        catch (TaskGraphException e) { return e.Message; }
        return await MergedPrerequisiteRefusalAsync(project, graph, nodeId, null, ct);
    }
}
