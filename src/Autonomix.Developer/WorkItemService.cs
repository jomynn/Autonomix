using Autonomix.Platform.AccessTokens;
using Autonomix.Developer.TaskGraph;
using System.Text;
using System.Text.Json;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Autonomix.Developer;

public sealed class WorkItemException(string message) : Exception(message);

/// <summary>
/// The engineering workflow on top of the platform: project, work item (a git worktree on its own branch),
/// developer task, platform-run verification, independent reviewer task, Owner decision.
/// It reuses the platform's agent runtime, tools, policy, approvals and evidence; nothing here runs an agent itself.
/// </summary>
public sealed partial class WorkItemService : ITaskListener
{
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly GitService _git;
    private readonly WorkspaceService _workspaces;
    private readonly AgentService _agents;
    private readonly TaskService _tasks;
    private readonly ContainerRunner _runner;
    private readonly EvidenceService _evidence;
    private readonly IEventPublisher _events;
    private readonly AutonomixOptions _opts;
    private readonly ILogger<WorkItemService> _log;
    private readonly TaskGraphStore _graph;

    public WorkItemService(IDbContextFactory<AutonomixDb> factory, GitService git, WorkspaceService workspaces, AgentService agents,
        TaskService tasks, ContainerRunner runner, EvidenceService evidence, IEventPublisher events, IOptions<AutonomixOptions> opts,
        ILogger<WorkItemService> log, TaskGraphStore graph)
    {
        _factory = factory; _git = git; _workspaces = workspaces; _agents = agents; _tasks = tasks;
        _runner = runner; _evidence = evidence; _events = events; _opts = opts.Value; _log = log; _graph = graph;
    }

    // ---------- projects ----------

    public async Task<Project> CreateProjectAsync(string name, string repoPath, string baseRef, string verifyProfile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80) throw new WorkItemException("name must be 1-80 characters");
        if (_runner.Find(verifyProfile) == null) throw new WorkItemException("unknown verification profile");
        string canon, baseSha;
        try
        {
            canon = await _git.ValidateRepositoryAsync(repoPath, ct);
            baseSha = await _git.ResolveCommitAsync(canon, baseRef, ct);
        }
        catch (GitException e) { throw new WorkItemException(e.Message); }

        var p = new Project { Name = name.Trim(), RepoPath = canon, BaseRef = baseRef, VerifyProfile = verifyProfile };
        await using var db = await _factory.CreateDbContextAsync(ct);
        db.Set<Project>().Add(p);
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "project_created", null, new { p.Id, p.Name, p.RepoPath, p.BaseRef, baseSha, p.VerifyProfile }, ct);
        return p;
    }

    public async Task<List<Project>> ListProjectsAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<Project>().AsNoTracking().OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
    }

    // ---------- work items ----------

    public async Task<WorkItem> CreateWorkItemAsync(string projectId, string title, string prompt, IReadOnlyList<string> writeRoots,
        string? developerAgentId = null, string? reviewerAgentId = null, string? teamId = null, string? nodeId = null, CancellationToken ct = default)
    {
        nodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 120) throw new WorkItemException("title must be 1-120 characters");
        if (string.IsNullOrWhiteSpace(prompt)) throw new WorkItemException("prompt is empty");
        var roots = writeRoots.Select(r => r.Trim().TrimEnd('/')).Distinct().ToList();
        if (roots.Count == 0) throw new WorkItemException("at least one folder the developer may write is required");
        foreach (var r in roots)
        {
            if (!PathGuard.TrySplit(r, out var segs, out var err) || segs.Length == 0) throw new WorkItemException($"write root '{r}': {(err.Length > 0 ? err : "must be a sub-folder")}");
        }

        developerAgentId = string.IsNullOrWhiteSpace(developerAgentId) ? null : developerAgentId;
        reviewerAgentId = string.IsNullOrWhiteSpace(reviewerAgentId) ? null : reviewerAgentId;
        teamId = string.IsNullOrWhiteSpace(teamId) ? null : teamId;
        string[]? chain = null;
        if (teamId != null)
        {
            if (developerAgentId != null || reviewerAgentId != null) throw new WorkItemException("choose a team or individual agents, not both");
            await using var tdb = await _factory.CreateDbContextAsync(ct);
            var team = await tdb.Set<Team>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == teamId, ct) ?? throw new WorkItemException("unknown team");
            developerAgentId = team.DeveloperAgentId;
            chain = team.GetReviewerIds();
            await RequireRoleAsync(developerAgentId, AgentRole.Developer, ct);
            foreach (var rid in chain) await RequireRoleAsync(rid, AgentRole.Reviewer, ct);
        }
        if (developerAgentId != null) await RequireRoleAsync(developerAgentId, AgentRole.Developer, ct);
        if (reviewerAgentId != null) await RequireRoleAsync(reviewerAgentId, AgentRole.Reviewer, ct);

        await using var db = await _factory.CreateDbContextAsync(ct);
        var project = await db.Set<Project>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct) ?? throw new WorkItemException("unknown project");

        // For a task of the graph, the check and the insert happen in one turn: a task has at most one open work item.
        if (nodeId != null) await _standing.WaitAsync(ct);
        try
        {
        if (nodeId != null) await RequireGateAsync("create", project, nodeId, null, null, ct);

        var wi = new WorkItem { NodeId = nodeId, ProjectId = project.Id, Title = title.Trim(), Prompt = prompt, DeveloperAgentId = developerAgentId, ReviewerAgentId = reviewerAgentId, TeamId = teamId };
        if (chain != null) wi.ReviewerChainJson = JsonSerializer.Serialize(chain, JsonOpts.Default);
        wi.SetWriteRoots(roots);
        wi.Branch = "autonomix/wi-" + wi.Id[..10];
        wi.WorktreePath = Path.Combine(PathGuard.Canonicalize(Directory.CreateDirectory(_workspaces.WorktreesRoot).FullName), wi.Id);
        try
        {
            await _git.ValidateRepositoryAsync(project.RepoPath, ct);   // re-check: the repository may have changed since registration
            wi.BaseCommit = await _git.ResolveCommitAsync(project.RepoPath, project.BaseRef, ct);
            await _git.AddWorktreeAsync(project.RepoPath, wi.Branch, wi.WorktreePath, wi.BaseCommit, ct);
        }
        catch (GitException e) { throw new WorkItemException(e.Message); }

        var dev = await _workspaces.RegisterWorktreeAsync($"{wi.Title} (developer)", wi.WorktreePath, readOnly: false, ct);
        var rev = await _workspaces.RegisterWorktreeAsync($"{wi.Title} (reviewer, read-only)", wi.WorktreePath, readOnly: true, ct);
        wi.DeveloperWorkspaceId = dev.Id;
        wi.ReviewerWorkspaceId = rev.Id;
        db.Set<WorkItem>().Add(wi);
        try
        {
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "work_item_created", null,
                new { wi.Id, wi.Title, project = project.Name, wi.Branch, wi.BaseCommit, writeRoots = roots, developerAgentId, reviewerAgentId, teamId, reviewerChain = chain, nodeId }, ct);
        }
        catch (Exception e)
        {
            // The row and its record were not stored. The git worktree, its branch and the two workspace registrations were made above,
            // each by its own step, and no transaction can undo them. They carry this call's new id, so nothing else uses them, but they
            // are left in place and named here rather than deleted.
            _log.LogWarning(e, "work item {Id} was not saved; its worktree {Path}, branch {Branch} and workspaces {Dev} and {Rev} were left in place",
                wi.Id, wi.WorktreePath, wi.Branch, dev.Id, rev.Id);
            throw;
        }
        return wi;
        }
        finally { if (nodeId != null) _standing.Release(); }
    }

    private async Task RequireRoleAsync(string agentId, AgentRole role, CancellationToken ct)
    {
        var a = await _agents.GetAsync(agentId, ct) ?? throw new WorkItemException("unknown agent");
        if (a.Role != role) throw new WorkItemException($"agent '{a.Name}' has role {a.Role}; a {role} agent is required here");
    }

    public async Task<WorkItem?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<WorkItem>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
    }

    public async Task<List<WorkItem>> ListAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Set<WorkItem>().AsNoTracking().AsQueryable();
        if (projectId != null) q = q.Where(w => w.ProjectId == projectId);
        return await q.OrderByDescending(w => w.CreatedAt).Take(200).ToListAsync(ct);
    }

    private async Task UpdateAsync(string id, Action<WorkItem> change, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var w = await db.Set<WorkItem>().FirstAsync(x => x.Id == id, ct);
        Change(w, change);
        w.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await _events.PublishAsync("workitem", new { w.Id, status = w.Status.ToString() });
    }

    /// <summary>
    /// Applies a change to a stored work item. A status that could not be read is never written over: a run that ends after the status
    /// was damaged must not turn it into one that can be accepted or run again.
    /// </summary>
    public static void Change(WorkItem w, Action<WorkItem> change)
    {
        var was = w.Status;
        change(w);
        if (was == WorkItemStatus.Unrecognized) w.Status = was;
    }

    /// <summary>Changes a work item and records it as evidence in one transaction: either both are stored or neither is.</summary>
    private async Task UpdateRecordedAsync(string id, Action<WorkItem> change, string type, string? taskId, object data, CancellationToken ct,
        EvidenceKind kind = EvidenceKind.Observed)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var w = await db.Set<WorkItem>().FirstAsync(x => x.Id == id, ct);
        Change(w, change);
        w.UpdatedAt = DateTime.UtcNow;
        await _evidence.SaveWithEvidenceAsync(db, kind, type, taskId, data, ct);
        await _events.PublishAsync("workitem", new { w.Id, status = w.Status.ToString() });
    }

    // ---------- developer ----------

    public Task<AgentTask> StartDeveloperAsync(string workItemId, CancellationToken ct = default, RunBy by = RunBy.Owner) =>
        AloneAsync(workItemId, by, () => StartDeveloperRunAsync(workItemId, ct, by), ct);

    private async Task<AgentTask> StartDeveloperRunAsync(string workItemId, CancellationToken ct, RunBy by)
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        RequireOpen(wi);
        RequireUndecidedForToken(wi, by);
        if (wi.NodeId != null) await RequireGateAsync("start", await ProjectOfAsync(wi, ct), wi.NodeId, wi.Id, wi.BaseCommit, ct);
        if (wi.Status is not (WorkItemStatus.Created or WorkItemStatus.NeedsWork or WorkItemStatus.Failed))
            throw new WorkItemException($"work item is {wi.Status}; it cannot start a developer run now");
        var agent = (wi.DeveloperAgentId != null ? await _agents.GetAsync(wi.DeveloperAgentId, ct) : await _agents.GetByNameAsync(AgentService.DeveloperName, ct))
            ?? throw new WorkItemException("the Developer agent for this work item is missing");
        if (agent.Role != AgentRole.Developer) throw new WorkItemException("the chosen agent does not have the Developer role");

        string verifyProfile;
        await using (var pdb = await _factory.CreateDbContextAsync(ct))
            verifyProfile = (await pdb.Set<Project>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == wi.ProjectId, ct))?.VerifyProfile ?? "";
        var roots = wi.GetWriteRoots();
        var prompt = new StringBuilder()
            .AppendLine($"Work item: {wi.Title}")
            .AppendLine()
            .AppendLine(wi.Prompt)
            .AppendLine()
            .AppendLine($"You may write only under: {string.Join(", ", roots)}. Everything else is read-only for you, including the tests.")
            .AppendLine("Work in this order:")
            .AppendLine("1. Read the relevant source file(s) and the tests with read_file. Do not guess their contents.")
            .AppendLine("2. Make the smallest change that fixes the problem, using replace_in_file (old_text must match the file exactly).")
            .AppendLine($"3. Call run_profile with profile \"{verifyProfile}\" (exactly that id) and read the result.")
            .AppendLine("If the tests still fail, read the output, fix the code, and run it again.")
            .AppendLine("Your final message must say what you changed and what the test run returned. State plainly anything you did not do.");
        if (wi.Status == WorkItemStatus.NeedsWork && wi.ReviewFindings is { Length: > 0 })
            prompt.AppendLine().AppendLine("A previous attempt was reviewed. Findings to address:").AppendLine(wi.ReviewFindings);

        // The id and status are recorded BEFORE the task exists, so a fast task cannot finish ahead of them.
        var taskId = Guid.NewGuid().ToString("N");
        var cleared = await BeginRunAsync(wi.Id, by, w =>
        {
            w.DeveloperTaskId = taskId; w.Status = WorkItemStatus.Developing; w.Note = null;
            w.VerificationJson = null; w.VerificationPassed = null; w.VerifiedDiffSha = null;
            w.ReviewVerdict = null; w.ReviewSummary = null; w.ReviewFindings = wi.ReviewFindings; w.ReviewedDiffSha = null; w.ReviewerTaskId = null; w.ReviewsJson = null;
        }, ct);
        try
        {
            return await _tasks.CreateAsync(new CreateTaskRequest(agent.Id, wi.DeveloperWorkspaceId, prompt.ToString(),
                Kind: TaskKind.Developer, WriteRoots: roots, WorkItemId: wi.Id, SessionTitle: "Dev: " + wi.Title, TaskId: taskId), ct);
        }
        catch
        {
            await UndoRunAsync(wi.Id, cleared, w => { w.Status = wi.Status; w.DeveloperTaskId = wi.DeveloperTaskId; });
            throw;
        }
    }

    // ---------- verification (run by the platform, never by an agent) ----------

    public Task<VerificationReport> VerifyAsync(string workItemId, CancellationToken ct = default, RunBy by = RunBy.Owner) => VerifyAsync(workItemId, by, ct);

    private Task<VerificationReport> VerifyAsync(string workItemId, RunBy by, CancellationToken ct) =>
        AloneAsync(workItemId, by, () => VerifyRunAsync(workItemId, by, ct), ct);

    private async Task<VerificationReport> VerifyRunAsync(string workItemId, RunBy by, CancellationToken ct)
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        RequireReadableStatus(wi);
        Project project;
        await using (var db = await _factory.CreateDbContextAsync(ct))
            project = await db.Set<Project>().AsNoTracking().FirstAsync(p => p.Id == wi.ProjectId, ct);
        // Read the worktree BEFORE the run begins: beginning it clears the Owner's decision, which must not be lost to a run that
        // cannot happen, for example because the worktree was removed after the merge.
        if (!Directory.Exists(wi.WorktreePath)) throw new WorkItemException("the work item's worktree no longer exists, so it cannot be verified");
        DiffResult diff;
        string[] hidden;
        try
        {
            diff = await _git.DiffAsync(wi.WorktreePath, wi.BaseCommit, ct);
            hidden = await _git.IgnoredFilesAsync(wi.WorktreePath, ct);
        }
        catch (GitException e) { throw new WorkItemException("the worktree cannot be read: " + e.Message); }
        var profile = _runner.Find(project.VerifyProfile) ?? throw new WorkItemException("verification profile no longer exists");
        var cleared = await BeginRunAsync(wi.Id, by, w => { w.Status = WorkItemStatus.Verifying; w.VerificationPassed = null; }, ct);

        var roots = wi.GetWriteRoots();
        var outOfScope = diff.Files.Where(f => !PathGuard.InsideWriteRoots(f, roots)).ToArray();

        ContainerRun ran;
        try
        {
            ran = await _runner.RunAsync(profile, wi.WorktreePath, wi.DeveloperTaskId, ct);
            if (ran.Cancelled) throw new OperationCanceledException("the verification was cancelled");
        }
        catch (Exception e)
        {
            await NotVerifiedAsync(wi, cleared, e);
            if (e is ContainerException) throw new WorkItemException("verification could not run: " + e.Message);
            throw;
        }

        var totals = TestResultParser.Parse(ran.Combined);
        var hasChanges = diff.Files.Length > 0;
        var inScope = outOfScope.Length == 0;
        var nothingHidden = hidden.Length == 0;
        var testsClean = TestResultParser.IsCleanPass(ran.ExitCode, ran.TimedOut, totals);
        var failures = new List<string>();
        if (!hasChanges) failures.Add("the developer changed nothing");
        if (!inScope) failures.Add("files changed outside the allowed folders: " + string.Join(", ", outOfScope.Take(10)));
        if (!nothingHidden) failures.Add("ignored files exist in the worktree and are not visible in the diff: " + string.Join(", ", hidden.Take(10)));
        if (!testsClean) failures.Add(ran.TimedOut ? "the test run timed out"
            : totals == null ? "no test totals could be read from the run"
            : totals.Total == 0 ? "no tests ran"
            : $"tests did not pass cleanly (exit {ran.ExitCode}, {totals.Failed} failed, {totals.Skipped} skipped)");

        var passed = failures.Count == 0;
        var tail = Redactor.Redact(ran.Combined);
        var report = new VerificationReport(diff.Sha, diff.Files, outOfScope, hidden, ran.ExitCode, ran.TimedOut,
            totals?.Passed, totals?.Failed, totals?.Skipped, totals?.Total, totals?.Framework ?? "unknown",
            ran.Ms, ran.RunId, ran.SnapshotSha, ran.ImageId, hasChanges, inScope, nothingHidden, testsClean, passed,
            failures.ToArray(), tail.Length <= 2500 ? tail : "…" + tail[^2500..]);

        // "Verified" is written only here, by the platform, and only when every gate held. The result and its record are saved together.
        try
        {
            await UpdateRecordedAsync(wi.Id, w =>
            {
                w.VerificationJson = JsonSerializer.Serialize(report, JsonOpts.Default);
                w.VerificationPassed = passed;
                w.VerifiedDiffSha = diff.Sha;
                w.ReviewsJson = null;
                w.Status = passed ? WorkItemStatus.Verifying : WorkItemStatus.NeedsWork;
                w.Note = passed ? null : string.Join("; ", failures);
            }, passed ? "verification_passed" : "verification_failed", wi.DeveloperTaskId,
                new { wi.Id, report.DiffSha, report.ChangedFiles, report.Passed, report.Failed, report.Total, report.RunId, report.SnapshotSha, failures }, ct,
                passed ? EvidenceKind.Verified : EvidenceKind.Observed);
        }
        catch (OperationCanceledException e)
        {
            // The request was cut (its token revoked or expired) or closed after the run. It may store no result, so there is none, and the item is freed.
            await NotVerifiedAsync(wi, cleared, e);
            throw;
        }
        return report;
    }

    /// <summary>
    /// Puts back a work item whose verification gave no stored result, and records it. Nothing was verified, so an accept or reject that beginning the
    /// run cleared still stands. An item still marked as being developed or reviewed has no run left to move it on, so it is failed rather than put back.
    /// </summary>
    private async Task NotVerifiedAsync(WorkItem was, WorkItem? cleared, Exception e)
    {
        var failed = (e is ContainerException && cleared == null) || was.Status is WorkItemStatus.Developing or WorkItemStatus.Reviewing;
        await UndoRunAsync(was.Id, cleared, w =>
        {
            w.Status = failed ? WorkItemStatus.Failed : was.Status;
            w.VerificationPassed = was.VerificationPassed;
            w.Note = "verification could not run: " + e.Message;
        });
        await LiveRequests.OutsideAsync(() => _evidence.AppendAsync(EvidenceKind.Observed, "verification_unavailable", was.DeveloperTaskId, new { was.Id, error = e.Message }, CancellationToken.None));
    }

    // ---------- review ----------

    /// <summary>Starts a fresh review round: the first reviewer of the chain. Earlier reviews of this work item are discarded.</summary>
    public Task<AgentTask> StartReviewAsync(string workItemId, CancellationToken ct = default, RunBy by = RunBy.Owner) => StartReviewAsync(workItemId, by, ct);

    private Task<AgentTask> StartReviewAsync(string workItemId, RunBy by, CancellationToken ct) =>
        AloneAsync(workItemId, by, () => StartReviewRunAsync(workItemId, by, ct), ct);

    private async Task<AgentTask> StartReviewRunAsync(string workItemId, RunBy by, CancellationToken ct)
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        RequireReadableStatus(wi);
        if (by != RunBy.Pipeline) RequireOpen(wi);
        RequireUndecidedForToken(wi, by);
        if (wi.ReviewsJson != null) await UpdateAsync(wi.Id, w => w.ReviewsJson = null, ct);
        return await StartReviewStepAsync(workItemId, 0, by, ct);
    }

    /// <summary>The reviewers of this work item, in order: the team's chain, else the chosen reviewer, else the agent named Reviewer.</summary>
    private async Task<List<AgentProfile>> ResolveChainAsync(WorkItem wi, CancellationToken ct)
    {
        var ids = wi.GetReviewerChain();
        var list = new List<AgentProfile>();
        if (ids != null)
            foreach (var id in ids) list.Add(await _agents.GetAsync(id, ct) ?? throw new WorkItemException("a reviewer of this work item's team no longer exists"));
        else
            list.Add((wi.ReviewerAgentId != null ? await _agents.GetAsync(wi.ReviewerAgentId, ct) : await _agents.GetByNameAsync(AgentService.ReviewerName, ct))
                ?? throw new WorkItemException("the Reviewer agent for this work item is missing"));
        foreach (var r in list)
            if (r.Role != AgentRole.Reviewer) throw new WorkItemException($"agent '{r.Name}' does not have the Reviewer role");
        return list;
    }

    private async Task<AgentTask> StartReviewStepAsync(string workItemId, int step, RunBy by, CancellationToken ct)
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        if (wi.VerificationJson == null) throw new WorkItemException("the work item has not been verified yet");
        var chain = await ResolveChainAsync(wi, ct);
        if (step < 0 || step >= chain.Count) throw new WorkItemException("no such review step");
        var reviewer = chain[step];

        var diff = await _git.DiffAsync(wi.WorktreePath, wi.BaseCommit, ct);
        if (diff.Sha != wi.VerifiedDiffSha) throw new WorkItemException("the worktree changed after verification; verify again before review");
        var report = JsonSerializer.Deserialize<VerificationReport>(wi.VerificationJson, JsonOpts.Default)!;

        var devTask = wi.DeveloperTaskId == null ? null : await _tasks.GetAsync(wi.DeveloperTaskId, ct);
        var prompt = new StringBuilder()
            .AppendLine($"Review work item: {wi.Title}")
            .AppendLine(chain.Count > 1 ? $"You are reviewer {step + 1} of {chain.Count}. Judge the work yourself; you are not shown the other reviewers' opinions." : "")
            .AppendLine().AppendLine("## The task the developer was given").AppendLine(wi.Prompt)
            .AppendLine().AppendLine($"Allowed write folders: {string.Join(", ", wi.GetWriteRoots())}")
            .AppendLine().AppendLine("## Developer's own report (a CLAIM, not verified)").AppendLine(devTask?.Result ?? "(none)")
            .AppendLine().AppendLine("## Platform verification (run by the platform in a container, not by the developer)")
            .AppendLine(VerificationText(report))
            .AppendLine().AppendLine("## Diff against the base commit").AppendLine(diff.Patch.Length <= 12_000 ? diff.Patch : diff.Patch[..12_000] + "\n... (use get_diff for the rest)")
            .AppendLine().AppendLine("Check that the change does what the task asks, is minimal, and that the developer's claims match the verification. " +
                "You can read files and the diff. You cannot change anything. Finish by calling submit_review once.");

        var taskId = Guid.NewGuid().ToString("N");
        var cleared = await BeginRunAsync(wi.Id, by, w => { w.ReviewerTaskId = taskId; w.Status = WorkItemStatus.Reviewing; w.ReviewVerdict = null; w.ReviewSummary = null; w.ReviewFindings = null; w.ReviewedDiffSha = null; }, ct);
        try
        {
            return await _tasks.CreateAsync(new CreateTaskRequest(reviewer.Id, wi.ReviewerWorkspaceId, prompt.ToString(),
                Kind: TaskKind.Review, WorkItemId: wi.Id, SessionTitle: "Review: " + wi.Title, TaskId: taskId), ct);
        }
        catch
        {
            await UndoRunAsync(wi.Id, cleared, w => { w.Status = wi.Status; w.ReviewerTaskId = wi.ReviewerTaskId; w.ReviewVerdict = wi.ReviewVerdict; w.ReviewSummary = wi.ReviewSummary; w.ReviewFindings = wi.ReviewFindings; w.ReviewedDiffSha = wi.ReviewedDiffSha; });
            throw;
        }
    }

    public static string VerificationText(VerificationReport r) =>
        $"result: {(r.Passed_ ? "PASSED" : "FAILED")}\n" +
        $"tests (read by the platform): {r.Passed} passed, {r.Failed} failed, {r.Skipped} skipped, {r.Total} total ({r.Framework}), exit code {r.ExitCode}{(r.TimedOut ? ", timed out" : "")}\n" +
        $"changed files: {string.Join(", ", r.ChangedFiles)}\n" +
        $"out-of-scope files: {(r.OutOfScope.Length == 0 ? "none" : string.Join(", ", r.OutOfScope))}\n" +
        $"hidden (ignored) files: {(r.HiddenFiles.Length == 0 ? "none" : string.Join(", ", r.HiddenFiles))}\n" +
        $"failures: {(r.Failures.Length == 0 ? "none" : string.Join("; ", r.Failures))}\n" +
        $"diff sha256: {r.DiffSha}";

    /// <summary>Called by the submit_review tool. Records the reviewer's verdict against the diff it actually reviewed.</summary>
    public async Task RecordReviewAsync(string workItemId, string taskId, string verdict, string summary, string findings, CancellationToken ct)
    {
        var wi = await GetAsync(workItemId, ct) ?? throw new WorkItemException("unknown work item");
        if (wi.ReviewerTaskId != taskId) throw new WorkItemException("this review task is not the current review of the work item");
        if (wi.ReviewVerdict != null) throw new WorkItemException("a review was already submitted");
        var diff = await _git.DiffAsync(wi.WorktreePath, wi.BaseCommit, ct);
        // The reviewer's verdict is its own statement: a claim, however careful. It is saved together with its record.
        await UpdateRecordedAsync(wi.Id, w => { w.ReviewVerdict = verdict; w.ReviewSummary = summary; w.ReviewFindings = findings; w.ReviewedDiffSha = diff.Sha; },
            "review_submitted", taskId, new { wi.Id, verdict, summary, findings, diff.Sha }, ct, EvidenceKind.Claimed);
    }

    public Task<DiffResult> DiffAsync(WorkItem wi, CancellationToken ct) => _git.DiffAsync(wi.WorktreePath, wi.BaseCommit, ct);

    // ---------- pipeline ----------

    public async Task OnFinishedAsync(AgentTask task, CancellationToken ct)
    {
        if (task.WorkItemId == null) return;
        var wi = await GetAsync(task.WorkItemId, ct);
        if (wi == null) return;
        if (wi.Status == WorkItemStatus.Unrecognized)
        {
            _log.LogWarning("pipeline stopped for {Id}: its stored status is not recognised", wi.Id);
            return;
        }

        if (task.Kind == TaskKind.Developer && task.Id == wi.DeveloperTaskId)
        {
            if (task.Status != AgentTaskStatus.Succeeded)
            {
                await UpdateAsync(wi.Id, w => { w.Status = WorkItemStatus.Failed; w.Note = $"developer task {task.Status}: {task.Error}"; }, ct);
                return;
            }
            try
            {
                var report = await VerifyAsync(wi.Id, RunBy.Pipeline, ct);
                if (report.Passed_) await StartReviewAsync(wi.Id, RunBy.Pipeline, ct);
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "pipeline stopped for {Id}: {Msg}", wi.Id, e.Message);
                // Stopped before the verification began: the developer task is over, so nothing else would move the item on.
                if ((await GetAsync(wi.Id, CancellationToken.None))?.Status == WorkItemStatus.Developing)
                    await UpdateAsync(wi.Id, w => { w.Status = WorkItemStatus.Failed; w.Note = "verification could not run: " + e.Message; }, CancellationToken.None);
            }
        }
        else if (task.Kind == TaskKind.Review && task.Id == wi.ReviewerTaskId)
        {
            if (task.Status != AgentTaskStatus.Succeeded || wi.ReviewVerdict == null)
            {
                await UpdateAsync(wi.Id, w => { w.Status = WorkItemStatus.Failed; w.Note = $"the reviewer produced no verdict ({task.Status}{(string.IsNullOrEmpty(task.Error) ? "" : ": " + task.Error)})" + (task.ToolCalls == 0 ? ". It made no tool calls at all; its model may not support tool calls (use Test tool calls on the Agents page)." : ""); }, ct);
                return;
            }
            // Keep this reviewer's verdict, then either hand over to the next reviewer or finish.
            var agent = await _agents.GetAsync(task.AgentId, ct);
            RunModel used;
            await using (var db = await _factory.CreateDbContextAsync(ct)) used = (await RunModels.ReadAsync(db, [task.Id], ct))[task.Id];
            var rec = new ReviewRecord(task.AgentId, agent?.Name ?? "?", used.Used.Count > 0 ? string.Join(", ", used.Used.Select(u => u.Model)) : "not recorded", task.Id, wi.ReviewVerdict!, wi.ReviewSummary ?? "", wi.ReviewFindings ?? "", wi.ReviewedDiffSha ?? "");
            var reviews = wi.GetReviews(); reviews.Add(rec);
            await UpdateAsync(wi.Id, w => w.SetReviews(reviews), ct);
            try
            {
                var chain = await ResolveChainAsync(wi, ct);
                if (rec.Verdict == "pass" && reviews.Count < chain.Count) { await AloneAsync(wi.Id, RunBy.Pipeline, () => StartReviewStepAsync(wi.Id, reviews.Count, RunBy.Pipeline, ct), ct); return; }
            }
            catch (WorkItemException e)
            {
                await UpdateAsync(wi.Id, w => { w.Status = WorkItemStatus.NeedsWork; w.Note = "the next review could not start: " + e.Message; }, ct);
                return;
            }
            await FinaliseAsync(wi.Id, ct);
        }
    }

    /// <summary>
    /// "Ready for the Owner" needs all of: platform verification passed, a reviewer verdict of pass, and both referring to the
    /// diff that is in the worktree now. It is a recommendation to the Owner, who alone merges.
    /// </summary>
    private async Task FinaliseAsync(string id, CancellationToken ct)
    {
        var wi = (await GetAsync(id, ct))!;
        var current = (await DiffAsync(wi, ct)).Sha;
        var chainLength = (await ResolveChainAsync(wi, ct)).Count;
        var reviews = wi.GetReviews();
        var allPass = reviews.Count == chainLength && reviews.All(r => r.Verdict == "pass");
        var allCurrent = reviews.All(r => r.DiffSha == current);
        var ready = wi.VerificationPassed == true && allPass && wi.VerifiedDiffSha == current && allCurrent;
        await UpdateRecordedAsync(id, w =>
        {
            w.Status = ready ? WorkItemStatus.ReadyForOwner : WorkItemStatus.NeedsWork;
            w.Note = ready ? (chainLength > 1 ? $"verification passed and all {chainLength} reviewers found no blocking issue; waiting for the Owner" : "verification passed and the reviewer found no blocking issue; waiting for the Owner")
                : w.VerificationPassed != true ? "verification did not pass"
                : reviews.Any(r => r.Verdict != "pass") ? "a reviewer asked for changes"
                : "the worktree changed after verification or review";
        }, ready ? "work_item_ready_for_owner" : "work_item_needs_work", wi.DeveloperTaskId, new { wi.Id, current }, ct);
    }

    /// <summary>Stores an audit report together with its record. Written only by <see cref="AuditService"/>, never by an agent.</summary>
    public Task SaveAuditAsync(string id, AuditReport r, string evidenceType, string? taskId, object evidence, CancellationToken ct) => UpdateRecordedAsync(id, w =>
    {
        w.AuditJson = JsonSerializer.Serialize(r, JsonOpts.Default);
        w.AuditPassed = r.Passed;
        w.AuditedDiffSha = r.DiffSha;
    }, evidenceType, taskId, evidence, ct);

    public Task<WorkItem> RecordOwnerDecisionAsync(string id, bool accept, string note, string by, CancellationToken ct = default) => InTurnAsync(async () =>
    {
        var wi = await GetAsync(id, ct) ?? throw new WorkItemException("unknown work item");
        RequireOpen(wi);
        if (accept && wi.Status != WorkItemStatus.ReadyForOwner) throw new WorkItemException("only a work item that is ready for the Owner can be accepted");
        // What is being accepted, recorded so a later merge check can compare against exactly this.
        // Without the audit gate, accepting never depended on the worktree being readable: record no hash rather than refuse.
        string? current = null;
        if (accept)
        {
            try { current = (await DiffAsync(wi, ct)).Sha; }
            catch (Exception e) when (!_opts.Audit.Required && e is not OperationCanceledException) { }
        }
        if (accept && _opts.Audit.Required)
        {
            if (wi.AuditPassed != true || wi.AuditedDiffSha != current)
                throw new WorkItemException(wi.AuditedDiffSha == null ? "run the local audit first: accepting needs a passed audit of the current diff"
                    : wi.AuditedDiffSha != current ? "the worktree changed after the audit; run the local audit again"
                    : "the local audit did not pass; it must pass before this work item can be accepted");
        }
        await UpdateRecordedAsync(id, w => { w.OwnerDecision = accept ? "accepted" : "rejected"; w.OwnerNote = note; w.AcceptedDiffSha = current; },
            accept ? "owner_accepted_work_item" : "owner_rejected_work_item", wi.DeveloperTaskId, new { wi.Id, wi.Branch, note, by, diffSha = current }, ct);
        return (await GetAsync(id, ct))!;
    }, ct);

    private static void Restore(WorkItem w, WorkItem before)
    {
        w.OwnerDecision = before.OwnerDecision; w.OwnerNote = before.OwnerNote; w.AcceptedDiffSha = before.AcceptedDiffSha;
    }
}
