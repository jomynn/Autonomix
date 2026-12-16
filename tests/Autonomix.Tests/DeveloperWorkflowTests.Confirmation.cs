using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Tests;

/// <summary>NEXORA-DIM-01: what the graph says is checked again when a merge is confirmed.</summary>
public partial class DeveloperWorkflowTests
{
    private static async Task<WorkItem> MergedAsync(Setup s, string nodeId, string content)
    {
        var wi = await HandMadeAsync(s, nodeId, content);
        await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        await CommitAsync(wi);
        await MergeAsync(s, wi);
        return wi;
    }

    /// <summary>A confirmed prerequisite, and a dependent that is merged but not yet confirmed.</summary>
    private static async Task<(DevelopmentNode First, DevelopmentNode Second, WorkItem Pending)> PendingDependentAsync(Setup s)
    {
        var first = await NodeAsync(s, "first");
        var second = await NodeAsync(s, "second");
        await s.H.Get<TaskGraphStore>().AddDependencyAsync(first.Id, second.Id);
        var one = await MergedAsync(s, first.Id, RepoFixture.FixedCalc);
        await s.Svc.ConfirmMergedAsync(one.Id);
        return (first, second, await MergedAsync(s, second.Id, RepoFixture.FixedCalc + "\n# second\n"));
    }

    private static async Task<List<string>> RecordedAsync(Setup s)
    {
        await using var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.OrderBy(e => e.Id).Select(e => e.Type).ToListAsync();
    }

    [Fact]
    public async Task A_dependent_is_not_confirmed_after_its_prerequisite_is_blocked()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var graph = s.H.Get<TaskGraphStore>();
        var (first, _, pending) = await PendingDependentAsync(s);
        var blocker = await graph.OpenBlockerAsync(first.Id, BlockerCategory.VerificationFailure, BlockerSeverity.High, "regressed", "fixed");
        var completions = (await RecordedAsync(s)).Count(t => t == "work_item_completed");

        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(pending.Id), "not all done and verified: first");

        var after = (await s.Svc.GetAsync(pending.Id))!;
        Assert.Equal((null, null, null), (after.CompletedAt, after.CompletedCommit, after.CompletionRecord));
        var recorded = await RecordedAsync(s);
        Assert.Contains("graph.confirm_refused", recorded);
        Assert.Equal(completions, recorded.Count(t => t == "work_item_completed"));

        await graph.ResolveBlockerAsync(blocker.Id, "fixed");
        Assert.Equal(CompletionMethod.VerifiedMerge, (await s.Svc.ConfirmMergedAsync(pending.Id)).CompletionMethod);
    }

    [Fact]
    public async Task A_dependent_is_not_confirmed_when_an_unmet_prerequisite_was_added_after_it_started()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var graph = s.H.Get<TaskGraphStore>();
        var (_, second, pending) = await PendingDependentAsync(s);
        var late = await NodeAsync(s, "late");
        await graph.AddDependencyAsync(late.Id, second.Id);

        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(pending.Id), "not all done and verified: late");
        Assert.Null((await s.Svc.GetAsync(pending.Id))!.CompletedAt);
    }

    [Fact]
    public async Task A_dependent_is_not_confirmed_when_its_prerequisites_record_no_longer_reads_as_verified()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var (first, _, pending) = await PendingDependentAsync(s);
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("UPDATE \"WorkItem\" SET \"CompletionMethod\" = 'verifiedmerge' WHERE \"NodeId\" = {0}", first.Id);

        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(pending.Id), "not all done and verified: first");
    }

    [Fact]
    public async Task A_dependent_is_not_confirmed_when_its_dependency_cannot_be_read()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var (_, _, pending) = await PendingDependentAsync(s);
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("UPDATE \"NodeDependency\" SET \"DependencyType\" = 'finishtostart'");

        await RefusedAsync(() => s.Svc.ConfirmMergedAsync(pending.Id), "unreadable data");
        Assert.Null((await s.Svc.GetAsync(pending.Id))!.CompletedAt);
    }

    [Fact]
    public async Task A_work_item_with_an_unreadable_status_is_not_reviewed_or_verified_but_can_be_rejected()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("UPDATE \"WorkItem\" SET \"Status\" = 'bogus'");

        await RefusedAsync(() => s.Svc.StartReviewAsync(wi.Id), "not recognised");
        await RefusedAsync(() => s.Svc.VerifyAsync(wi.Id), "not recognised");
        await RefusedAsync(() => s.Svc.StartDeveloperAsync(wi.Id), "Unrecognized");
        Assert.Equal("rejected", (await s.Svc.RecordOwnerDecisionAsync(wi.Id, false, "damaged", "owner")).OwnerDecision);
    }

    [Theory]
    [InlineData(TaskKind.Review, AgentTaskStatus.Succeeded)]
    [InlineData(TaskKind.Review, AgentTaskStatus.Failed)]
    [InlineData(TaskKind.Developer, AgentTaskStatus.Failed)]
    public async Task A_run_that_ends_after_the_status_was_damaged_changes_nothing(TaskKind kind, AgentTaskStatus ended)
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var wi = await HandMadeAsync(s, null);
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE \"WorkItem\" SET \"Status\" = 'bogus', \"DeveloperTaskId\" = 'run', \"ReviewerTaskId\" = 'run', \"ReviewVerdict\" = 'pass'");

        await s.Svc.OnFinishedAsync(new AgentTask { Id = "run", WorkItemId = wi.Id, Kind = kind, Status = ended, AgentId = "a" }, default);

        var after = (await s.Svc.GetAsync(wi.Id))!;
        Assert.Equal(WorkItemStatus.Unrecognized, after.Status);
        Assert.Empty(after.GetReviews());
        await using (var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            Assert.Equal("bogus", (await db.Database.SqlQueryRaw<string>("SELECT \"Status\" AS \"Value\" FROM \"WorkItem\"").ToListAsync()).Single());
    }

    [Fact]
    public void A_change_never_writes_over_a_status_that_could_not_be_read()
    {
        var damaged = new WorkItem { Status = WorkItemStatus.Unrecognized };
        WorkItemService.Change(damaged, w => { w.Status = WorkItemStatus.ReadyForOwner; w.Note = "n"; });
        Assert.Equal((WorkItemStatus.Unrecognized, "n"), (damaged.Status, damaged.Note));

        var sound = new WorkItem();
        WorkItemService.Change(sound, w => w.Status = WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.Failed, sound.Status);
    }

    [Fact]
    public async Task A_confirmation_waits_while_the_graph_is_being_changed()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var (_, _, pending) = await PendingDependentAsync(s);
        var release = new TaskCompletionSource<bool>();
        var holding = s.H.Get<TaskGraphStore>().WhileUnchangedAsync(() => release.Task);

        var confirming = s.Svc.ConfirmMergedAsync(pending.Id);
        await Task.Delay(1500);
        Assert.False(confirming.IsCompleted);

        release.SetResult(true);
        await holding;
        Assert.NotNull((await confirming).CompletedAt);
    }
}
