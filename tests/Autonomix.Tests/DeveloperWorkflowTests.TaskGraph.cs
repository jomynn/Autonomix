using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

/// <summary>The task graph's hold on work items: the start gate, linking and confirming a merge (AR-TG-01 WP-06).</summary>
public partial class DeveloperWorkflowTests
{
    private static FakeProvider FullRun() => Dev(new FakeProvider())
        .Call("get_diff", new { })
        .Call("submit_review", new { verdict = "pass", summary = "Minimal, correct fix.", findings = "" })
        .Say("Review submitted.")
        .Say("{\"verdict\":\"pass\",\"findings\":[]}");

    private static async Task<WorkItem> FixAsync(Setup s, string? nodeId) =>
        await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"], nodeId: nodeId);

    private static async Task<WorkItem> RunToOwnerAsync(Setup s, WorkItem wi)
    {
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.True(done.Status == WorkItemStatus.ReadyForOwner, $"{done.Status}: {done.Note}");
        return done;
    }

    /// <summary>An item ready for the Owner without running any agent: the change is written by hand. The audit gate is off.</summary>
    private static async Task<WorkItem> HandMadeAsync(Setup s, string? nodeId, string content = RepoFixture.FixedCalc)
    {
        s.H.Get<IOptions<AutonomixOptions>>().Value.Audit.Required = false;
        var wi = await FixAsync(s, nodeId);
        await File.WriteAllTextAsync(Path.Combine(wi.WorktreePath, "src", "calc.py"), content);
        await SetAsync(s, wi.Id, w => w.Status = WorkItemStatus.ReadyForOwner);
        return (await s.Svc.GetAsync(wi.Id))!;
    }

    private static async Task SetAsync(Setup s, string id, Action<WorkItem> change)
    {
        await using var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        change(await db.Set<WorkItem>().SingleAsync(w => w.Id == id));
        await db.SaveChangesAsync();
    }

    private static async Task<string> CommitAsync(WorkItem wi)
    {
        await RepoFixture.GitAsync(wi.WorktreePath, "add", "-A");
        await RepoFixture.GitAsync(wi.WorktreePath, "commit", "-q", "-m", "the Owner commits the accepted change");
        return await RepoFixture.GitAsync(wi.WorktreePath, "rev-parse", "HEAD");
    }

    private static Task<string> MergeAsync(Setup s, WorkItem wi) => RepoFixture.GitAsync(s.Repo, "merge", "-q", "--no-ff", "-m", "merge", wi.Branch);

    private static async Task RefusedAsync(Func<Task> action, string part) =>
        Assert.Contains(part, (await Assert.ThrowsAsync<WorkItemException>(action)).Message);

    private static async Task<NodeStatus> StatusAsync(Setup s, string nodeId) =>
        (await s.H.Get<TaskGraphStore>().LoadAsync(s.Project.Id)).State(nodeId).Status;

    private static Task<DevelopmentNode> NodeAsync(Setup s, string name, NodeType type = NodeType.Task, string? parent = null) =>
        s.H.Get<TaskGraphStore>().AddNodeAsync(s.Project.Id, parent, type, name);

    // ---------- end to end: real git, real container ----------

    [DockerFact]
    public async Task A_dependent_task_starts_only_after_the_accepted_change_is_merged_into_the_base_branch()
    {
        var s = await SetupAsync(FullRun());
        using var _ = s.H;
        var graph = s.H.Get<TaskGraphStore>();
        var a = await NodeAsync(s, "fix add");
        var b = await NodeAsync(s, "use add");
        await graph.AddDependencyAsync(a.Id, b.Id);

        await RefusedAsync(() => FixAsync(s, b.Id), "waiting for: fix add");
        var wi = await RunToOwnerAsync(s, await FixAsync(s, a.Id));
        Assert.Equal(NodeStatus.AwaitingOwner, await StatusAsync(s, a.Id));
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "only an accepted");
        Assert.True((await s.H.Get<AuditService>().AuditAsync(wi.Id)).Passed);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");

        // accepting alone unlocks nothing
        Assert.Equal((NodeStatus.AwaitingMerge, NodeStatus.Locked), (await StatusAsync(s, a.Id), await StatusAsync(s, b.Id)));
        await RefusedAsync(() => FixAsync(s, b.Id), "waiting for: fix add");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "uncommitted");
        var commit = await CommitAsync(wi);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "not in main yet");
        await MergeAsync(s, wi);
        var head = await RepoFixture.GitAsync(s.Repo, "rev-parse", "main");

        var done = await s.Svc.ConfirmMergedAsync(wi.Id);
        Assert.Equal((CompletionMethod.VerifiedMerge, commit), (done.CompletionMethod, done.CompletedCommit));
        Assert.Equal(head, await RepoFixture.GitAsync(s.Repo, "rev-parse", "main"));     // the platform only read
        Assert.Equal((NodeStatus.Done, NodeStatus.Available), (await StatusAsync(s, a.Id), await StatusAsync(s, b.Id)));
        var next = await FixAsync(s, b.Id);
        Assert.Equal(head, next.BaseCommit);
        Assert.Equal(RepoFixture.FixedCalc, await File.ReadAllTextAsync(Path.Combine(next.WorktreePath, "src", "calc.py")));

        var evidence = await s.H.Get<EvidenceService>().ListAsync(null, 500);
        Assert.Contains(evidence, e => e.Type == "graph.start_refused");
        Assert.Contains(evidence, e => e.Type == "work_item_completed");
        Assert.True((await s.H.Get<EvidenceService>().VerifyChainAsync()).Ok);
    }

    [DockerFact]
    public async Task A_run_the_Owner_asks_for_clears_the_decision_and_the_steps_that_follow_automatically_do_not()
    {
        var s = await SetupAsync(FullRun());
        using var _ = s.H;
        var wi = await FixAsync(s, null);
        await s.Svc.StartDeveloperAsync(wi.Id);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, false, "stop", "owner");          // while it is still running
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal((WorkItemStatus.ReadyForOwner, "rejected"), (done.Status, done.OwnerDecision));   // verify and review ran and left it

        await s.Svc.VerifyAsync(wi.Id);
        var rerun = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null), (rerun.OwnerDecision, rerun.OwnerNote));
        Assert.Contains(await s.H.Get<EvidenceService>().ListAsync(null, 500), e => e.Type == "owner_decision_cleared");
    }

    // ---------- the gate ----------

    [Fact]
    public async Task A_linked_work_item_is_refused_at_create_link_and_start_while_the_graph_does_not_allow_it()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var graph = s.H.Get<TaskGraphStore>();
        var feature = await NodeAsync(s, "feature", NodeType.Feature);
        var task = await NodeAsync(s, "task", parent: feature.Id);
        var elsewhere = await s.Svc.CreateProjectAsync("other", await RepoFixture.CreateDisposableRepoAsync(Path.Combine(s.H.DataDir, "repos"), "other"), "main", Verify);
        var foreign = await graph.AddNodeAsync(elsewhere.Id, null, NodeType.Task, "foreign");

        await RefusedAsync(() => FixAsync(s, feature.Id), "only a task");
        await RefusedAsync(() => FixAsync(s, foreign.Id), "unknown node");
        await RefusedAsync(() => FixAsync(s, "nothing"), "unknown node");
        var wi = await FixAsync(s, task.Id);
        var loose = await FixAsync(s, null);
        await RefusedAsync(() => FixAsync(s, task.Id), "already has an open work item");
        await RefusedAsync(() => s.Svc.LinkNodeAsync(loose.Id, task.Id), "already has an open work item");
        await RefusedAsync(() => s.Svc.LinkNodeAsync(wi.Id, task.Id), "already linked");

        var blocker = await graph.OpenBlockerAsync(feature.Id, BlockerCategory.TechnicalConstraint, BlockerSeverity.Low, "d", "c");
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "open blocker");
        await graph.ResolveBlockerAsync(blocker.Id, "n");
        await graph.UpdateNodeAsync(feature.Id, "feature", "", 0, deferred: true);
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "deferred");
        await graph.UpdateNodeAsync(feature.Id, "feature", "", 0, deferred: false);
        Assert.Null((await s.Svc.GetAsync(wi.Id))!.DeveloperTaskId);                     // nothing was started by the refusals

        // rejecting closes it: it can no longer be run or decided, and the task is free again
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, false, "", "owner");
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "rejected");
        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "rejected");
        await RefusedAsync(() => s.Svc.StartReviewAsync(wi.Id), "rejected");
        await RefusedAsync(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner"), "rejected");
        var linked = await s.Svc.LinkNodeAsync(loose.Id, task.Id);
        Assert.Equal(task.Id, linked.NodeId);
        await s.Svc.StartDeveloperAsync(linked.Id);                                      // the gate is open
    }

    [Fact]
    public async Task Two_requests_at_once_cannot_give_a_task_two_open_work_items()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var task = await NodeAsync(s, "task");
        var both = new[] { Task.Run(() => FixAsync(s, task.Id)), Task.Run(() => FixAsync(s, task.Id)) };
        await Assert.ThrowsAsync<WorkItemException>(() => Task.WhenAll(both));
        Assert.Single(both, t => t.IsCompletedSuccessfully);
        Assert.Single(await s.Svc.ListAsync(s.Project.Id));
    }

    [Fact]
    public async Task A_work_item_whose_starting_commit_lacks_a_prerequisite_is_refused()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var graph = s.H.Get<TaskGraphStore>();
        var feature = await NodeAsync(s, "feature", NodeType.Feature);
        var a = await NodeAsync(s, "a", parent: feature.Id);
        var b = await NodeAsync(s, "b");
        var c = await NodeAsync(s, "c");
        var early = await FixAsync(s, b.Id);                     // created before b depended on anything
        var loose = await FixAsync(s, null);
        await graph.AddDependencyAsync(feature.Id, b.Id);
        await graph.AddDependencyAsync(feature.Id, c.Id);
        var wi = await HandMadeAsync(s, a.Id);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await s.Svc.ConfirmMergedAsync(wi.Id);
        Assert.Equal(NodeStatus.Available, await StatusAsync(s, b.Id));

        await RefusedAsync(() => s.Svc.StartDeveloperAsync(early.Id), "without the merged change of 'Fix add'");
        await RefusedAsync(() => s.Svc.LinkNodeAsync(loose.Id, c.Id), "without the merged change");
        await s.Svc.RecordOwnerDecisionAsync(early.Id, false, "", "owner");
        await s.Svc.StartDeveloperAsync((await FixAsync(s, b.Id)).Id);   // created from the merged base: allowed
    }

    // ---------- confirming completion ----------

    [Fact]
    public async Task Only_the_accepted_change_counts_as_merged_and_a_squash_needs_the_Owners_word()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var task = await NodeAsync(s, "task");
        var wi = await HandMadeAsync(s, task.Id);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "uncommitted");
        var empty = await HandMadeAsync(s, null, RepoFixture.BuggyCalc);      // no change at all
        await s.Svc.RecordOwnerDecisionAsync(empty.Id, true, "", "owner");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(empty.Id), "nothing has been committed");

        // something other than what was accepted is committed
        var file = Path.Combine(wi.WorktreePath, "src", "calc.py");
        await File.WriteAllTextAsync(file, RepoFixture.FixedCalc + "\n# extra\n");
        await CommitAsync(wi);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "not the one that was accepted");

        // squashed into the base branch: the branch commit is not there, the squash commit is
        await File.WriteAllTextAsync(file, RepoFixture.FixedCalc);
        await CommitAsync(wi);
        await RepoFixture.GitAsync(s.Repo, "merge", "-q", "--squash", wi.Branch);
        await RepoFixture.GitAsync(s.Repo, "commit", "-q", "-m", "squash");
        var squash = await RepoFixture.GitAsync(s.Repo, "rev-parse", "HEAD");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "not in main yet");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id, "main"), "by its id");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id, s.BaseSha), "does not come after");
        var branchHead = await RepoFixture.GitAsync(wi.WorktreePath, "rev-parse", "HEAD");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id, branchHead), "not in main");

        var done = await s.Svc.ConfirmMergedAsync(wi.Id, squash[..12]);
        Assert.Equal((CompletionMethod.OwnerAttested, squash), (done.CompletionMethod, done.CompletedCommit));
        Assert.Equal(NodeStatus.Done, await StatusAsync(s, task.Id));

        // a completed item is finished
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "already confirmed");
        await RefusedAsync(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, false, "", "owner"), "completed");
        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "completed");
        await RefusedAsync(() => s.Svc.StartReviewAsync(wi.Id), "completed");
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "completed");
        await RefusedAsync(() => FixAsync(s, task.Id), "already done");
    }

    [Fact]
    public async Task An_item_accepted_before_the_hash_was_recorded_is_accepted_again_or_attested()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await SetAsync(s, wi.Id, w => w.OwnerDecision = "accepted");       // as an older version left it
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "accept the work item again");

        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "again", "owner");
        Assert.Equal(CompletionMethod.VerifiedMerge, (await s.Svc.ConfirmMergedAsync(wi.Id)).CompletionMethod);
    }

    [Fact]
    public async Task What_is_verified_is_the_commit_not_the_files_in_the_worktree()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;

        // an ignored file, forced into the commit beside the accepted change
        var forced = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(forced.Id, true, "", "owner");
        await File.WriteAllTextAsync(Path.Combine(forced.WorktreePath, "src", "evil.pyc"), "not accepted");
        await RepoFixture.GitAsync(forced.WorktreePath, "add", "-f", "src/evil.pyc");
        await CommitAsync(forced);
        await MergeAsync(s, forced);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(forced.Id), "not the one that was accepted");
        await RepoFixture.GitAsync(s.Repo, "reset", "-q", "--hard", s.BaseSha);

        // other content committed, then hidden from git status while the worktree shows the accepted content
        var hidden = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(hidden.Id, true, "", "owner");
        var file = Path.Combine(hidden.WorktreePath, "src", "calc.py");
        await File.WriteAllTextAsync(file, "evil = True\n");
        await CommitAsync(hidden);
        await RepoFixture.GitAsync(hidden.WorktreePath, "update-index", "--assume-unchanged", "src/calc.py");
        await File.WriteAllTextAsync(file, RepoFixture.FixedCalc);
        Assert.Equal("", await RepoFixture.GitAsync(hidden.WorktreePath, "status", "--porcelain"));
        await MergeAsync(s, hidden);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(hidden.Id), "not the one that was accepted");
    }

    [Fact]
    public async Task A_repository_setting_cannot_hide_part_of_the_commit_from_the_check()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await RepoFixture.GitAsync(s.Repo, "config", "diff.ignoreSubmodules", "all");
        await RepoFixture.GitAsync(wi.WorktreePath, "add", "-A");
        await RepoFixture.GitAsync(wi.WorktreePath, "update-index", "--add", "--cacheinfo", $"160000,{s.BaseSha},src/sub");
        await RepoFixture.GitAsync(wi.WorktreePath, "commit", "-q", "-m", "with a submodule link");
        Directory.CreateDirectory(Path.Combine(wi.WorktreePath, "src", "sub"));
        await MergeAsync(s, wi);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "not the one that was accepted");
    }

    [Theory]
    [InlineData(WorkItemStatus.Developing)]
    [InlineData(WorkItemStatus.Verifying)]
    [InlineData(WorkItemStatus.Reviewing)]
    public async Task Rejecting_frees_the_task_whatever_the_status_says(WorkItemStatus status)
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var task = await NodeAsync(s, "task");
        var wi = await FixAsync(s, task.Id);
        await SetAsync(s, wi.Id, w => w.Status = status);       // as a run that was interrupted leaves it
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, false, "", "owner");

        Assert.Equal(NodeStatus.Available, await StatusAsync(s, task.Id));
        await FixAsync(s, task.Id);
    }

    [Fact]
    public async Task An_access_token_cannot_run_a_work_item_the_Owner_has_decided()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        foreach (var accept in new[] { true, false })
        {
            await s.Svc.RecordOwnerDecisionAsync(wi.Id, accept, "mine", "owner");
            await SetAsync(s, wi.Id, w => { w.Status = accept ? WorkItemStatus.ReadyForOwner : WorkItemStatus.NeedsWork; w.ReviewsJson = "[]"; });
            await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id, default, RunBy.Token), "needs the Owner token");
            await RefusedAsync(() => s.Svc.StartReviewAsync(wi.Id, default, RunBy.Token), "needs the Owner token");
            if (!accept) await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id, default, RunBy.Token), "needs the Owner token");
            var kept = (await s.Svc.GetAsync(wi.Id))!;
            Assert.Equal((accept ? "accepted" : "rejected", "mine", "[]"), (kept.OwnerDecision, kept.OwnerNote, kept.ReviewsJson));
        }
    }

    [Fact]
    public async Task A_run_that_cannot_be_queued_leaves_the_decision_in_place()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "fine", "owner");
        await SetAsync(s, wi.Id, w => { w.Status = WorkItemStatus.NeedsWork; w.DeveloperWorkspaceId = "gone"; });

        await Assert.ThrowsAnyAsync<Exception>(() => s.Svc.StartDeveloperAsync(wi.Id));

        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal((WorkItemStatus.NeedsWork, "accepted", "fine"), (after.Status, after.OwnerDecision, after.OwnerNote));
        Assert.NotNull(after.AcceptedDiffSha);
    }

    [Fact]
    public async Task Confirming_happens_once_rechecks_the_repository_and_a_completed_item_cannot_be_linked()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);

        // a filter added to the repository after registration would make git run a program
        await RepoFixture.GitAsync(s.Repo, "config", "filter.x.clean", "cat");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "filters");
        await RepoFixture.GitAsync(s.Repo, "config", "--unset", "filter.x.clean");

        var both = new[] { Task.Run(() => s.Svc.ConfirmMergedAsync(wi.Id)), Task.Run(() => s.Svc.ConfirmMergedAsync(wi.Id)) };
        await Assert.ThrowsAsync<WorkItemException>(() => Task.WhenAll(both));
        Assert.Single(both, t => t.IsCompletedSuccessfully);
        Assert.Single(await s.H.Get<EvidenceService>().ListAsync(null, 500), e => e.Type == "work_item_completed");

        var task = await NodeAsync(s, "task");
        await RefusedAsync(() => s.Svc.LinkNodeAsync(wi.Id, task.Id), "completed work item cannot be linked");
    }

    [Fact]
    public async Task A_refused_review_keeps_the_decision_and_a_new_developer_run_clears_it()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "fine", "owner");
        await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.StartReviewAsync(wi.Id));        // never verified
        Assert.Equal("accepted", (await s.Svc.GetAsync(wi.Id))!.OwnerDecision);

        await SetAsync(s, wi.Id, w => w.Status = WorkItemStatus.NeedsWork);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null, null), (after.OwnerDecision, after.OwnerNote, after.AcceptedDiffSha));
    }

    [Fact]
    public async Task Verifying_after_the_worktree_is_removed_keeps_the_acceptance()
    {
        var s = await SetupAsync(new FakeProvider());
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        var accepted = (await s.Svc.GetAsync(wi.Id))!;
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await RepoFixture.GitAsync(s.Repo, "worktree", "remove", "--force", wi.WorktreePath);

        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "worktree no longer exists");

        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal((accepted.Status, "accepted", accepted.AcceptedDiffSha), (after.Status, after.OwnerDecision, after.AcceptedDiffSha));
    }

    [Fact]
    public async Task A_completion_lost_from_a_rewritten_base_branch_can_be_confirmed_again()
    {
        var s = await SetupAsync(new FakeProvider());
        var first = await NodeAsync(s, "first");
        var second = await NodeAsync(s, "second");
        var link = await s.H.Get<TaskGraphStore>().AddDependencyAsync(first.Id, second.Id);
        var before = (await RepoFixture.GitAsync(s.Repo, "rev-parse", "HEAD")).Trim();
        var wi = await HandMadeAsync(s, first.Id);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await s.Svc.ConfirmMergedAsync(wi.Id);
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "already confirmed");

        await RepoFixture.GitAsync(s.Repo, "reset", "-q", "--hard", before);
        await RepoFixture.GitAsync(s.Repo, "merge", "-q", "--squash", wi.Branch);
        await RepoFixture.GitAsync(s.Repo, "-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-qm", "squashed");
        var squashed = (await RepoFixture.GitAsync(s.Repo, "rev-parse", "HEAD")).Trim();
        var next = await s.Svc.CreateWorkItemAsync(s.Project.Id, "t", "p", ["src"], nodeId: second.Id);
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(next.Id), "confirm work item");

        var again = await s.Svc.ConfirmMergedAsync(wi.Id, squashed);

        Assert.Equal((squashed, CompletionMethod.OwnerAttested), (again.CompletedCommit, again.CompletionMethod!.Value));
        Assert.Equal(CompletionMethod.OwnerAttested, (await s.H.Get<TaskGraphStore>().ViewAsync(s.Project.Id)).Nodes.Single(n => n.Node.Id == first.Id).Completion);
        // Changed with NEXORA-DIM-01: this used to start. The new commit is taken on the Owner's word, and that unlocks nothing.
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(next.Id), "waiting for verification of: first");
        await s.H.Get<TaskGraphStore>().RemoveDependencyAsync(link.Id);   // the Owner's recorded way on
        await s.Svc.StartDeveloperAsync(next.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // git has thrown the old commits away
    public async Task Chained_tasks_squashed_together_can_both_be_confirmed_again(bool pruned)
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var first = await NodeAsync(s, "first");
        var second = await NodeAsync(s, "second");
        var third = await NodeAsync(s, "third");
        var one2 = await s.H.Get<TaskGraphStore>().AddDependencyAsync(first.Id, second.Id);
        var two3 = await s.H.Get<TaskGraphStore>().AddDependencyAsync(second.Id, third.Id);
        var before = (await RepoFixture.GitAsync(s.Repo, "rev-parse", "HEAD")).Trim();
        async Task<WorkItem> Merged(string node, string content)
        {
            var wi = await HandMadeAsync(s, node, content);
            await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
            await CommitAsync(wi);
            await MergeAsync(s, wi);
            return await s.Svc.ConfirmMergedAsync(wi.Id);
        }
        var one = await Merged(first.Id, RepoFixture.FixedCalc);
        var two = await Merged(second.Id, RepoFixture.FixedCalc + "\n# second\n");

        // one squash commit replaces both merges
        await RepoFixture.GitAsync(s.Repo, "reset", "-q", "--soft", before);
        await RepoFixture.GitAsync(s.Repo, "-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-qm", "squashed");
        var squashed = (await RepoFixture.GitAsync(s.Repo, "rev-parse", "HEAD")).Trim();
        if (pruned)
        {
            foreach (var wi in new[] { one, two })
            {
                await RepoFixture.GitAsync(s.Repo, "worktree", "remove", "--force", wi.WorktreePath);
                await RepoFixture.GitAsync(s.Repo, "branch", "-q", "-D", wi.Branch);
            }
            File.Delete(Path.Combine(s.Repo, ".git", "ORIG_HEAD"));
            await RepoFixture.GitAsync(s.Repo, "reflog", "expire", "--expire=now", "--all");
            await RepoFixture.GitAsync(s.Repo, "gc", "-q", "--prune=now");
            await Assert.ThrowsAnyAsync<Exception>(() => RepoFixture.GitAsync(s.Repo, "cat-file", "-e", one.CompletedCommit!));
        }

        await s.Svc.ConfirmMergedAsync(one.Id, squashed);
        // Changed with NEXORA-DIM-01: 'one' is now only attested, so 'two', which builds on it, cannot be confirmed again
        // while the dependency stands.
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(two.Id, squashed), "not all done and verified: first");
        await s.H.Get<TaskGraphStore>().RemoveDependencyAsync(one2.Id);
        await s.Svc.ConfirmMergedAsync(two.Id, squashed);

        await RefusedAsync(() => s.Svc.CreateWorkItemAsync(s.Project.Id, "t", "p", ["src"], nodeId: third.Id), "waiting for verification of: second");
        await s.H.Get<TaskGraphStore>().RemoveDependencyAsync(two3.Id);
        var next = await s.Svc.CreateWorkItemAsync(s.Project.Id, "t", "p", ["src"], nodeId: third.Id);
        await s.Svc.StartDeveloperAsync(next.Id);
    }

    [Fact]
    public async Task A_change_too_large_to_capture_whole_is_not_verified_as_merged()
    {
        var s = await SetupAsync(new FakeProvider());
        var wi = await HandMadeAsync(s, null);
        File.WriteAllText(Path.Combine(wi.WorktreePath, "src", "aaa.txt"), new string('x', Autonomix.Platform.Execution.SafeProcess.MaxCapture + 10_000));
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);

        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "too large to check");
    }

    [Fact]
    public async Task A_link_or_confirmation_that_cannot_be_recorded_is_not_saved()
    {
        var s = await SetupAsync(new FakeProvider());
        var task = await NodeAsync(s, "task");
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await using var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_evidence BEFORE INSERT ON \"Evidence\" BEGIN SELECT RAISE(ABORT, 'no'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => s.Svc.LinkNodeAsync(wi.Id, task.Id));
        await Assert.ThrowsAnyAsync<Exception>(() => s.Svc.ConfirmMergedAsync(wi.Id));

        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Null(after.NodeId);
        Assert.Null(after.CompletedAt);
    }

    [Fact]
    public async Task The_accepted_change_is_recognised_however_long_git_abbreviates_ids()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        await RepoFixture.GitAsync(s.Repo, "config", "core.abbrev", "20");   // as a grown repository would

        await s.Svc.ConfirmMergedAsync(wi.Id);
    }

    [Fact]
    public async Task A_verification_that_cannot_run_leaves_the_decision_in_place()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        var before = (await s.Svc.GetAsync(wi.Id))!;
        var profiles = s.H.Get<IOptions<AutonomixOptions>>().Value.RunProfiles;
        var image = profiles[0].Image;
        profiles[0].Image = "autonomix-test/no-such-image";

        await Assert.ThrowsAnyAsync<WorkItemException>(() => s.Svc.VerifyAsync(wi.Id));
        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal((before.Status, "accepted", before.AcceptedDiffSha), (after.Status, after.OwnerDecision, after.AcceptedDiffSha));
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            Assert.Equal(["owner_decision_cleared", "owner_decision_restored"], (await db.Evidence.OrderBy(e => e.Id).Select(e => e.Type).ToListAsync())
                .Where(t => t.StartsWith("owner_decision_")));

        profiles[0].Image = image;
        profiles.Clear();                                                    // no such profile at all
        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "profile no longer exists");
        Assert.Equal("accepted", (await s.Svc.GetAsync(wi.Id))!.OwnerDecision);
    }

    [Fact]
    public async Task An_item_verified_by_hand_can_be_linked_and_uncommitted_files_are_named()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var task = await NodeAsync(s, "task");
        var wi = await HandMadeAsync(s, null);
        await SetAsync(s, wi.Id, w => { w.Status = WorkItemStatus.Verifying; w.VerificationPassed = null; });
        await RefusedAsync(() => s.Svc.LinkNodeAsync(wi.Id, task.Id), "not running");
        await SetAsync(s, wi.Id, w => w.VerificationPassed = true);
        await s.Svc.LinkNodeAsync(wi.Id, task.Id);

        await SetAsync(s, wi.Id, w => w.Status = WorkItemStatus.ReadyForOwner);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await File.WriteAllTextAsync(Path.Combine(wi.WorktreePath, "src", ".DS_Store"), "x");
        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(wi.Id), "src/.DS_Store");
    }

    [Fact]
    public async Task A_pipeline_that_cannot_verify_fails_the_item_instead_of_leaving_it_developing()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await SetAsync(s, wi.Id, w => { w.Status = WorkItemStatus.Developing; w.DeveloperTaskId = "finished"; });
        s.H.Get<IOptions<AutonomixOptions>>().Value.RunProfiles.Clear();

        await s.Svc.OnFinishedAsync(new AgentTask { Id = "finished", WorkItemId = wi.Id, Kind = TaskKind.Developer, Status = AgentTaskStatus.Succeeded },
            CancellationToken.None);

        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal(WorkItemStatus.Failed, after.Status);
        Assert.Contains("profile no longer exists", after.Note);
    }

    [DockerFact]
    public async Task One_run_of_a_work_item_at_a_time_and_the_pipeline_waits_its_turn()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await SetAsync(s, wi.Id, w => w.DeveloperTaskId = "finished");

        var first = s.Svc.VerifyAsync(wi.Id);
        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "already being started or verified");
        await RefusedAsync(() => s.Svc.StartReviewAsync(wi.Id), "already being started or verified");
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "already being started or verified");
        var pipeline = s.Svc.OnFinishedAsync(new AgentTask { Id = "finished", WorkItemId = wi.Id, Kind = TaskKind.Developer, Status = AgentTaskStatus.Succeeded },
            CancellationToken.None);

        await first;
        await pipeline;
        await using var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.Equal(2, await db.Evidence.CountAsync(e => e.Type == "verification_passed" || e.Type == "verification_failed"));
    }
}
