using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// N-3: a decision and its evidence are saved together. For each operation the evidence insert is made to fail (a SQLite trigger): nothing
/// of the operation may be stored, the checkpoint must not move, no live event or release may follow, and the same operation must succeed
/// once the cause is removed.
/// </summary>
[Collection("docker")]
public class AtomicDecisionTests
{
    private const string Verify = "py-unittest";

    private sealed class Events : IEventPublisher
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        public Task PublishAsync(string name, object payload) { Seen.Enqueue(name + " " + JsonSerializer.Serialize(payload)); return Task.CompletedTask; }
    }

    private sealed record Ctx(TestHost H, WorkItemService Svc, Project Project, Events Events) : IDisposable
    {
        public void Dispose() => H.Dispose();
    }

    private static async Task<Ctx> SetupAsync(FakeProvider? p = null)
    {
        var events = new Events();
        var h = new TestHost(o =>
        {
            o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
            o.Audit.Required = false;
            o.RunProfiles.Add(new RunProfile
            {
                Id = Verify, Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 256,
                Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"],
            });
        }, s => { s.AddSingleton<IModelProvider>(p ?? new FakeProvider()); s.AddSingleton<IEventPublisher>(events); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);
        await h.Get<Autonomix.Platform.Agents.AgentService>().SeedDefaultsAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        return new Ctx(h, svc, await svc.CreateProjectAsync("calc", repo, "main", Verify), events);
    }

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    private static async Task Sql(TestHost h, string sql) { await using var db = await Db(h); await db.Database.ExecuteSqlRawAsync(sql); }

    private static Task Break(TestHost h, params string[] types) =>
        Sql(h, $"CREATE TRIGGER no_evidence BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" IN ({string.Join(",", types.Select(t => $"'{t}'"))}) BEGIN SELECT RAISE(ABORT, 'no'); END");

    private static Task Repair(TestHost h) => Sql(h, "DROP TRIGGER no_evidence");

    private sealed record Mark(long Records, long LastId, long CheckpointId, string CheckpointHash);

    private static async Task<Mark> MarkAsync(TestHost h)
    {
        await using var db = await Db(h);
        var cp = h.Get<EvidenceCheckpointStore>().Read().Data!;
        return new Mark(await db.Evidence.LongCountAsync(), await db.Evidence.Select(e => (long?)e.Id).MaxAsync() ?? 0, cp.Id, cp.Hash);
    }

    /// <summary>Nothing was added to the log and the checkpoint stayed where it was.</summary>
    private static async Task AssertUnmovedAsync(TestHost h, Mark before) => Assert.Equal(before, await MarkAsync(h));

    /// <summary>The checkpoint never leads the log: it names the newest stored record.</summary>
    private static async Task AssertCheckpointFollowsLogAsync(TestHost h)
    {
        var m = await MarkAsync(h);
        Assert.Equal(m.LastId, m.CheckpointId);
    }

    private static async Task<WorkItem> NewItemAsync(Ctx c, Action<WorkItem>? change = null)
    {
        var wi = await c.Svc.CreateWorkItemAsync(c.Project.Id, "Fix add", "do it", ["src"]);
        if (change != null)
        {
            await using var db = await Db(c.H);
            var w = await db.Set<WorkItem>().SingleAsync(x => x.Id == wi.Id);
            change(w);
            await db.SaveChangesAsync();
        }
        return (await c.Svc.GetAsync(wi.Id))!;
    }

    private static Task<long> CountAsync(TestHost h, string type) => Db(h).ContinueWith(async t => { await using var db = await t; return await db.Evidence.LongCountAsync(e => e.Type == type); }).Unwrap();

    // ---------- the rule itself ----------

    [Fact]
    public async Task Saving_with_evidence_refuses_to_run_inside_an_open_transaction()
    {
        using var c = await SetupAsync();
        var before = await MarkAsync(c.H);
        await using var db = await Db(c.H);
        db.Set<Project>().Add(new Project { Name = "x", RepoPath = "/x", BaseRef = "main", VerifyProfile = Verify });
        await using (await db.Database.BeginTransactionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.H.Get<EvidenceService>().SaveWithEvidenceAsync(db, EvidenceKind.Observed, "x", null, new { }));
        await AssertUnmovedAsync(c.H, before);
        await using var check = await Db(c.H);
        Assert.Equal(1, await check.Set<Project>().CountAsync());   // only the project of the setup
    }

    // ---------- work items ----------

    [Fact]
    public async Task A_project_is_not_stored_without_its_record()
    {
        using var c = await SetupAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(c.H.DataDir, "repos"), "other");
        await Break(c.H, "project_created");
        var before = await MarkAsync(c.H);
        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.CreateProjectAsync("two", repo, "main", Verify));
        await AssertUnmovedAsync(c.H, before);
        Assert.Equal(["calc"], (await c.Svc.ListProjectsAsync()).Select(p => p.Name));

        await Repair(c.H);
        Assert.Equal("two", (await c.Svc.CreateProjectAsync("two", repo, "main", Verify)).Name);
        Assert.Equal(2, await CountAsync(c.H, "project_created"));
    }

    [Fact]
    public async Task A_work_item_is_not_stored_without_its_record()
    {
        using var c = await SetupAsync();
        await Break(c.H, "work_item_created");
        var before = await MarkAsync(c.H);
        // Workspace registrations are saved by WorkspaceService before this point, so they add their own records. Measure around the item.
        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.CreateWorkItemAsync(c.Project.Id, "Fix add", "do it", ["src"]));
        Assert.Empty(await c.Svc.ListAsync());
        Assert.Equal(0, await CountAsync(c.H, "work_item_created"));
        await AssertCheckpointFollowsLogAsync(c.H);
        Assert.True((await MarkAsync(c.H)).LastId >= before.LastId);

        await Repair(c.H);
        var wi = await c.Svc.CreateWorkItemAsync(c.Project.Id, "Fix add", "do it", ["src"]);
        Assert.Single(await c.Svc.ListAsync());
        Assert.Equal(1, await CountAsync(c.H, "work_item_created"));
        Assert.True(Directory.Exists(wi.WorktreePath));
    }

    [Theory]
    [InlineData(true, "owner_accepted_work_item")]
    [InlineData(false, "owner_rejected_work_item")]
    public async Task An_Owner_decision_is_not_stored_without_its_record(bool accept, string type)
    {
        using var c = await SetupAsync();
        var wi = await NewItemAsync(c, w => w.Status = WorkItemStatus.ReadyForOwner);
        await Break(c.H, type);
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.RecordOwnerDecisionAsync(wi.Id, accept, "note", "owner"));

        var stored = (await c.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null, null), (stored.OwnerDecision, stored.OwnerNote, stored.AcceptedDiffSha));
        await AssertUnmovedAsync(c.H, before);
        Assert.DoesNotContain(c.Events.Seen, e => e.StartsWith("workitem"));

        await Repair(c.H);
        var done = await c.Svc.RecordOwnerDecisionAsync(wi.Id, accept, "note", "owner");
        Assert.Equal(accept ? "accepted" : "rejected", done.OwnerDecision);
        Assert.Equal(1, await CountAsync(c.H, type));
    }

    [DockerFact]
    public async Task A_verification_result_is_not_stored_without_its_record()
    {
        using var c = await SetupAsync();
        var wi = await NewItemAsync(c);
        await File.WriteAllTextAsync(Path.Combine(wi.WorktreePath, "src", "calc.py"), RepoFixture.FixedCalc);
        await Break(c.H, "verification_passed", "verification_failed");

        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.VerifyAsync(wi.Id));

        var stored = (await c.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null, null), (stored.VerificationJson, stored.VerificationPassed, stored.VerifiedDiffSha));
        Assert.Equal(0, await CountAsync(c.H, "verification_passed") + await CountAsync(c.H, "verification_failed"));
        await AssertCheckpointFollowsLogAsync(c.H);   // the container run's own record is stored; nothing leads the log

        await Repair(c.H);
        var report = await c.Svc.VerifyAsync(wi.Id);
        Assert.True(report.Passed_);
        Assert.Equal(true, (await c.Svc.GetAsync(wi.Id))!.VerificationPassed);
        Assert.Equal(1, await CountAsync(c.H, "verification_passed"));
    }

    /// <summary>The old order wrote the record first, so a failing record left nothing; the other way round it left a record of a result never stored.</summary>
    [DockerFact]
    public async Task A_verification_record_is_not_stored_when_the_result_cannot_be_saved()
    {
        using var c = await SetupAsync();
        var wi = await NewItemAsync(c);
        await File.WriteAllTextAsync(Path.Combine(wi.WorktreePath, "src", "calc.py"), RepoFixture.FixedCalc);
        await Sql(c.H, "CREATE TRIGGER no_result BEFORE UPDATE ON \"WorkItem\" WHEN NEW.\"VerificationJson\" IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no'); END");

        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.VerifyAsync(wi.Id));

        Assert.Null((await c.Svc.GetAsync(wi.Id))!.VerificationJson);
        Assert.Equal(0, await CountAsync(c.H, "verification_passed") + await CountAsync(c.H, "verification_failed"));
        await AssertCheckpointFollowsLogAsync(c.H);

        await Sql(c.H, "DROP TRIGGER no_result");
        Assert.True((await c.Svc.VerifyAsync(wi.Id)).Passed_);
        Assert.Equal(1, await CountAsync(c.H, "verification_passed"));
    }

    [Fact]
    public async Task An_audit_record_is_not_stored_when_the_result_cannot_be_saved()
    {
        using var c = await SetupAsync(new FakeProvider().Say("{\"verdict\":\"pass\",\"findings\":[]}"));
        var wi = await NewItemAsync(c);
        var sha = (await c.Svc.DiffAsync(wi, default)).Sha;
        wi = await NewItemAsync(c, w => { w.Status = WorkItemStatus.ReadyForOwner; w.VerificationPassed = true; w.VerifiedDiffSha = sha; });
        await Sql(c.H, "CREATE TRIGGER no_result BEFORE UPDATE ON \"WorkItem\" WHEN NEW.\"AuditJson\" IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no'); END");
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => c.H.Get<AuditService>().AuditAsync(wi.Id));

        Assert.Null((await c.Svc.GetAsync(wi.Id))!.AuditJson);
        await AssertUnmovedAsync(c.H, before);

        await Sql(c.H, "DROP TRIGGER no_result");
        await c.H.Get<AuditService>().AuditAsync(wi.Id);
        Assert.NotNull((await c.Svc.GetAsync(wi.Id))!.AuditJson);
        Assert.Equal(1, await CountAsync(c.H, "audit_passed") + await CountAsync(c.H, "audit_failed"));
    }

    [Fact]
    public async Task A_submitted_review_is_not_stored_without_its_record()
    {
        using var c = await SetupAsync();
        var wi = await NewItemAsync(c, w => { w.Status = WorkItemStatus.Reviewing; w.ReviewerTaskId = "rt1"; });
        await Break(c.H, "review_submitted");
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => c.Svc.RecordReviewAsync(wi.Id, "rt1", "pass", "fine", "", default));

        var stored = (await c.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null, null, null), (stored.ReviewVerdict, stored.ReviewSummary, stored.ReviewFindings, stored.ReviewedDiffSha));
        await AssertUnmovedAsync(c.H, before);

        await Repair(c.H);
        await c.Svc.RecordReviewAsync(wi.Id, "rt1", "pass", "fine", "", default);
        Assert.Equal("pass", (await c.Svc.GetAsync(wi.Id))!.ReviewVerdict);
        Assert.Equal(1, await CountAsync(c.H, "review_submitted"));
    }

    [Theory]
    [InlineData(true, "work_item_ready_for_owner")]
    [InlineData(false, "work_item_needs_work")]
    public async Task Ready_or_needs_work_is_not_stored_without_its_record(bool ready, string type)
    {
        using var c = await SetupAsync();
        var wi = await NewItemAsync(c);
        var sha = (await c.Svc.DiffAsync(wi, default)).Sha;
        var reviewer = (await c.H.Get<Autonomix.Platform.Agents.AgentService>().GetByNameAsync(Autonomix.Platform.Agents.AgentService.ReviewerName))!;
        wi = await NewItemAsync(c, w =>
        {
            w.Status = WorkItemStatus.Reviewing; w.VerificationPassed = true; w.VerifiedDiffSha = sha;
            w.SetReviews([new ReviewRecord(reviewer.Id, "r", "m", "rt1", ready ? "pass" : "fail", "s", "", sha)]);
        });
        var finalise = typeof(WorkItemService).GetMethod("FinaliseAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task Run() => (Task)finalise.Invoke(c.Svc, [wi.Id, CancellationToken.None])!;
        await Break(c.H, type);
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(Run);

        var stored = (await c.Svc.GetAsync(wi.Id))!;
        Assert.Equal((WorkItemStatus.Reviewing, null), (stored.Status, stored.Note));
        await AssertUnmovedAsync(c.H, before);

        await Repair(c.H);
        await Run();
        Assert.Equal(ready ? WorkItemStatus.ReadyForOwner : WorkItemStatus.NeedsWork, (await c.Svc.GetAsync(wi.Id))!.Status);
        Assert.Equal(1, await CountAsync(c.H, type));
    }

    [Fact]
    public async Task An_audit_result_is_not_stored_without_its_record()
    {
        using var c = await SetupAsync(new FakeProvider().Say("{\"verdict\":\"pass\",\"findings\":[]}"));
        var wi = await NewItemAsync(c);
        var sha = (await c.Svc.DiffAsync(wi, default)).Sha;
        wi = await NewItemAsync(c, w => { w.Status = WorkItemStatus.ReadyForOwner; w.VerificationPassed = true; w.VerifiedDiffSha = sha; });
        var audit = c.H.Get<AuditService>();
        await Break(c.H, "audit_passed", "audit_failed");
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => audit.AuditAsync(wi.Id));

        var stored = (await c.Svc.GetAsync(wi.Id))!;
        Assert.Equal((null, null, null), (stored.AuditJson, stored.AuditPassed, stored.AuditedDiffSha));
        await AssertUnmovedAsync(c.H, before);

        await Repair(c.H);
        await audit.AuditAsync(wi.Id);
        Assert.NotNull((await c.Svc.GetAsync(wi.Id))!.AuditJson);
        Assert.Equal(1, await CountAsync(c.H, "audit_passed") + await CountAsync(c.H, "audit_failed"));
    }

    // ---------- approvals ----------

    private static async Task<(Task<(ApprovalResult Result, string? ApprovalId, string Hash)> Request, string Id)> RequestApprovalAsync(Ctx c, TimeSpan timeout)
    {
        var request = c.H.Get<ApprovalService>().RequestAsync("t1", "w1", "write_file", JsonDocument.Parse("{\"path\":\"a\"}").RootElement,
            new TaskBudget(TimeSpan.FromMinutes(5)), timeout, CancellationToken.None);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            var pending = await c.H.Get<ApprovalService>().ListAsync(ApprovalStatus.Pending);
            if (pending.Count > 0) return (request, pending[0].Id);
            await Task.Delay(20);
        }
        throw new TimeoutException("no approval was requested");
    }

    [Theory]
    [InlineData(true, "approval_granted")]
    [InlineData(false, "approval_rejected")]
    public async Task An_approval_decision_is_not_stored_or_released_without_its_record(bool approve, string type)
    {
        using var c = await SetupAsync();
        var approvals = c.H.Get<ApprovalService>();
        var (request, id) = await RequestApprovalAsync(c, TimeSpan.FromMinutes(2));
        await Break(c.H, type);
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => approvals.DecideAsync(id, approve, "owner"));

        var stored = (await approvals.ListAsync(null)).Single(a => a.Id == id);
        Assert.Equal((ApprovalStatus.Pending, null, null), (stored.Status, stored.DecidedAt, stored.DecidedBy));
        await AssertUnmovedAsync(c.H, before);
        await Task.Delay(200);
        Assert.False(request.IsCompleted, "the waiting agent was released although the decision was not stored");
        Assert.DoesNotContain(c.Events.Seen, e => e.StartsWith("approval") && e.Contains(approve ? "Approved" : "Rejected"));

        await Repair(c.H);
        Assert.True(await approvals.DecideAsync(id, approve, "owner"));
        var result = (await request.WaitAsync(TimeSpan.FromSeconds(10))).Result;
        Assert.Equal(approve, result.Approved);
        Assert.Equal(1, await CountAsync(c.H, type));
        Assert.Contains(c.Events.Seen, e => e.StartsWith("approval") && e.Contains(approve ? "Approved" : "Rejected"));
    }

    [Fact]
    public async Task An_approval_is_decided_once_also_when_requests_arrive_together()
    {
        using var c = await SetupAsync();
        var approvals = c.H.Get<ApprovalService>();
        var (request, id) = await RequestApprovalAsync(c, TimeSpan.FromMinutes(2));

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => approvals.DecideAsync(id, i % 2 == 0, "owner" + i))));

        Assert.Single(results, r => r);
        Assert.Equal(1, await CountAsync(c.H, "approval_granted") + await CountAsync(c.H, "approval_rejected"));
        var winner = (await approvals.ListAsync(null)).Single(a => a.Id == id);
        Assert.Equal(winner.Status == ApprovalStatus.Approved, (await request.WaitAsync(TimeSpan.FromSeconds(10))).Result.Approved);
    }

    [Fact]
    public async Task An_expired_approval_cannot_be_decided()
    {
        using var c = await SetupAsync();
        var approvals = c.H.Get<ApprovalService>();
        var (request, id) = await RequestApprovalAsync(c, TimeSpan.FromMilliseconds(400));
        await request.WaitAsync(TimeSpan.FromSeconds(10));
        var before = await MarkAsync(c.H);

        Assert.False(await approvals.DecideAsync(id, true, "owner"));

        Assert.Equal(ApprovalStatus.Expired, (await approvals.ListAsync(null)).Single(a => a.Id == id).Status);
        await AssertUnmovedAsync(c.H, before);
    }
}
