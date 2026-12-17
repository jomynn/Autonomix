using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Developer.Map;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Autonomix.Tests;

/// <summary>N-2: after a crash a work item must not stay in a running state that has no run behind it.</summary>
public class WorkItemRecoveryTests
{
    private const string Type = "work_item_recovered_after_restart";

    private const string Verify = "py-unittest";

    private sealed class Capture : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string c) => new L(Lines);
        public void Dispose() { }
        private sealed class L(System.Collections.Concurrent.ConcurrentQueue<string> q) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<T>(T state) where T : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel l) => true;
            public void Log<T>(Microsoft.Extensions.Logging.LogLevel l, Microsoft.Extensions.Logging.EventId e, T state, Exception? ex, Func<T, Exception?, string> f) => q.Enqueue(l + " " + f(state, ex));
        }
    }

    private static readonly Capture Logs = new();

    private static TestHost Host() => new(o =>
        {
            o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
            o.RunProfiles.Add(new RunProfile { Id = Verify, Image = "python:3.13-alpine", TimeoutSeconds = 60, MemoryMb = 256, Command = ["python", "-m", "unittest"] });
        },
        s => { s.AddSingleton<IModelProvider>(new FakeProvider()); s.AddLogging(b => b.AddProvider(Logs)); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);

    private sealed record Ctx(TestHost H, WorkItemService Svc, Project Project, AgentProfile Agent, Workspace Ws) : IDisposable
    {
        public void Dispose() => H.Dispose();
    }

    private static async Task<Ctx> SetupAsync()
    {
        var h = Host();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("calc", repo, "main", Verify);
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        return new Ctx(h, svc, project, a, w);
    }

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    /// <summary>A work item in the given status whose recorded task (if any) is in the given task status.</summary>
    private static async Task<WorkItem> ItemAsync(Ctx c, WorkItemStatus status, AgentTaskStatus? taskStatus, bool review = false,
        bool missingTask = false, Action<WorkItem>? change = null)
    {
        var wi = await c.Svc.CreateWorkItemAsync(c.Project.Id, "Fix add", "do it", ["src"]);
        await using var db = await Db(c.H);
        var task = new AgentTask { AgentId = c.Agent.Id, WorkspaceId = c.Ws.Id, Kind = review ? TaskKind.Review : TaskKind.Developer, Prompt = "p", WorkItemId = wi.Id, Status = taskStatus ?? AgentTaskStatus.Queued };
        if (taskStatus != null && !missingTask) db.Tasks.Add(task);
        var w = await db.Set<WorkItem>().SingleAsync(x => x.Id == wi.Id);
        w.Status = status;
        if (review) w.ReviewerTaskId = task.Id; else w.DeveloperTaskId = task.Id;
        change?.Invoke(w);
        await db.SaveChangesAsync();
        return (await c.Svc.GetAsync(wi.Id))!;
    }

    private static async Task<List<EvidenceRecord>> RecoveryRecordsAsync(Ctx c, string id)
    {
        await using var db = await Db(c.H);
        return (await db.Evidence.AsNoTracking().Where(e => e.Type == Type).ToListAsync()).Where(e => e.DataJson.Contains(id)).ToList();
    }

    private static async Task<WorkItem> RecoverAsync(Ctx c, string id)
    {
        await c.Svc.RecoverAfterRestartAsync();
        return (await c.Svc.GetAsync(id))!;
    }

    [Theory]
    [InlineData(WorkItemStatus.Developing, AgentTaskStatus.Running, false)]
    [InlineData(WorkItemStatus.Developing, AgentTaskStatus.WaitingApproval, false)]
    [InlineData(WorkItemStatus.Reviewing, AgentTaskStatus.Running, true)]
    [InlineData(WorkItemStatus.Reviewing, AgentTaskStatus.WaitingApproval, true)]
    public async Task A_run_that_was_in_progress_when_the_platform_stopped_is_stuck(WorkItemStatus status, AgentTaskStatus task, bool review)
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, status, task, review);
        var after = await RecoverAsync(ctx, wi.Id);
        Assert.Equal(WorkItemStatus.Failed, after.Status);
        Assert.Contains("platform stopped", after.Note);
        Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
    }

    [Theory]
    [InlineData(AgentTaskStatus.Succeeded)]
    [InlineData(AgentTaskStatus.Failed)]
    [InlineData(AgentTaskStatus.Cancelled)]
    [InlineData(AgentTaskStatus.TimedOut)]
    [InlineData(AgentTaskStatus.Interrupted)]
    public async Task A_task_that_finished_before_the_pipeline_ran_is_stuck(AgentTaskStatus task)
    {
        using var ctx = await SetupAsync();
        var dev = await ItemAsync(ctx, WorkItemStatus.Developing, task);
        var rev = await ItemAsync(ctx, WorkItemStatus.Reviewing, task, review: true);
        Assert.Equal(WorkItemStatus.Failed, (await RecoverAsync(ctx, dev.Id)).Status);
        Assert.Equal(WorkItemStatus.Failed, (await ctx.Svc.GetAsync(rev.Id))!.Status);
        Assert.Single(await RecoveryRecordsAsync(ctx, dev.Id));
        Assert.Single(await RecoveryRecordsAsync(ctx, rev.Id));
    }

    [Fact]
    public async Task A_queued_task_is_put_back_in_the_queue_so_its_work_item_is_left_alone()
    {
        using var ctx = await SetupAsync();
        var dev = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Queued);
        var rev = await ItemAsync(ctx, WorkItemStatus.Reviewing, AgentTaskStatus.Queued, review: true);
        await ctx.Svc.RecoverAfterRestartAsync();
        Assert.Equal(WorkItemStatus.Developing, (await ctx.Svc.GetAsync(dev.Id))!.Status);
        Assert.Equal(WorkItemStatus.Reviewing, (await ctx.Svc.GetAsync(rev.Id))!.Status);
        Assert.Empty(await RecoveryRecordsAsync(ctx, dev.Id));
        Assert.Empty(await RecoveryRecordsAsync(ctx, rev.Id));
    }

    [Fact]
    public async Task A_verification_that_was_running_is_stuck()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Verifying, AgentTaskStatus.Succeeded, change: w => w.VerificationPassed = null);
        var after = await RecoverAsync(ctx, wi.Id);
        Assert.Equal(WorkItemStatus.Failed, after.Status);
        Assert.Contains("platform stopped", after.Note);
        Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
    }

    [Fact]
    public async Task A_passed_verification_with_no_review_started_is_stuck_and_its_result_is_kept()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Verifying, AgentTaskStatus.Succeeded, change: w =>
        { w.VerificationPassed = true; w.VerificationJson = "{\"passed\":true}"; w.VerifiedDiffSha = "abc123"; });
        var after = await RecoverAsync(ctx, wi.Id);
        Assert.Equal(WorkItemStatus.Failed, after.Status);
        Assert.Equal(true, after.VerificationPassed);
        Assert.Equal("{\"passed\":true}", after.VerificationJson);
        Assert.Equal("abc123", after.VerifiedDiffSha);
        Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recorded_task_id_with_no_task_row_is_stuck(bool review)
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, review ? WorkItemStatus.Reviewing : WorkItemStatus.Developing, AgentTaskStatus.Running, review, missingTask: true);
        Assert.NotNull(review ? wi.ReviewerTaskId : wi.DeveloperTaskId);
        Assert.Equal(WorkItemStatus.Failed, (await RecoverAsync(ctx, wi.Id)).Status);
        Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
    }

    [Fact]
    public async Task No_recorded_task_id_at_all_is_stuck()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Developing, null, change: w => w.DeveloperTaskId = null);
        Assert.Equal(WorkItemStatus.Failed, (await RecoverAsync(ctx, wi.Id)).Status);
    }

    [Fact]
    public async Task The_state_change_and_its_record_are_saved_together_and_say_what_happened()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        await using (var db = await Db(ctx.H))
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_evidence BEFORE INSERT ON \"Evidence\" BEGIN SELECT RAISE(ABORT, 'no'); END");

        Assert.Equal(0, await ctx.Svc.RecoverAfterRestartAsync());   // the item that cannot be saved is skipped, not fatal
        Assert.Equal(WorkItemStatus.Developing, (await ctx.Svc.GetAsync(wi.Id))!.Status);   // nothing stored without its record

        await using (var db = await Db(ctx.H)) await db.Database.ExecuteSqlRawAsync("DROP TRIGGER no_evidence");
        await ctx.Svc.RecoverAfterRestartAsync();
        var rec = Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
        Assert.Equal(EvidenceKind.Observed, rec.Kind);
        Assert.Equal(wi.DeveloperTaskId, rec.TaskId);
        var data = JsonDocument.Parse(rec.DataJson).RootElement;
        Assert.Equal("Developing", data.GetProperty("was").GetString());
        Assert.Equal("Failed", data.GetProperty("now").GetString());
        Assert.Contains("platform stopped", data.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Recovery_twice_changes_nothing_the_second_time()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        Assert.Equal(1, await ctx.Svc.RecoverAfterRestartAsync());
        var once = await ctx.Svc.GetAsync(wi.Id);
        long last;
        await using (var db = await Db(ctx.H)) last = await db.Evidence.MaxAsync(e => e.Id);

        Assert.Equal(0, await ctx.Svc.RecoverAfterRestartAsync());
        var twice = await ctx.Svc.GetAsync(wi.Id);
        await using (var db = await Db(ctx.H)) Assert.Equal(last, await db.Evidence.MaxAsync(e => e.Id));
        Assert.Equal((once!.Status, once.Note, once.UpdatedAt), (twice!.Status, twice.Note, twice.UpdatedAt));
        Assert.Single(await RecoveryRecordsAsync(ctx, wi.Id));
    }

    [Fact]
    public async Task Nothing_resumes_and_no_agent_is_started()
    {
        using var ctx = await SetupAsync();
        var wi = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        await ctx.Svc.RecoverAfterRestartAsync();
        await using var db = await Db(ctx.H);
        Assert.Equal(1, await db.Tasks.CountAsync(t => t.WorkItemId == wi.Id));                       // no new task
        Assert.Equal(AgentTaskStatus.Running, (await db.Tasks.SingleAsync(t => t.WorkItemId == wi.Id)).Status); // the task row is the engine's to settle
        Assert.Empty(await db.Evidence.Where(e => e.Type == "task_started").ToListAsync());
    }

    [Fact]
    public async Task An_unrecognised_status_a_completed_item_and_the_Owners_decision_are_never_changed()
    {
        using var ctx = await SetupAsync();
        var bad = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        await using (var db = await Db(ctx.H))
            await db.Database.ExecuteSqlRawAsync("UPDATE \"WorkItem\" SET \"Status\" = 'Sideways' WHERE \"Id\" = {0}", bad.Id);
        var done = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running, change: w =>
        { w.CompletedAt = DateTime.UtcNow; w.CompletedCommit = "abcdef1"; w.CompletionRecord = "VerifiedMerge"; });
        var decided = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running, change: w =>
        { w.OwnerDecision = "accepted"; w.OwnerNote = "fine"; w.AcceptedDiffSha = "d1ff"; });

        await ctx.Svc.RecoverAfterRestartAsync();

        Assert.Equal(WorkItemStatus.Unrecognized, (await ctx.Svc.GetAsync(bad.Id))!.Status);
        Assert.Equal(WorkItemStatus.Developing, (await ctx.Svc.GetAsync(done.Id))!.Status);
        var d = (await ctx.Svc.GetAsync(decided.Id))!;
        Assert.Equal(("accepted", "fine", "d1ff"), (d.OwnerDecision, d.OwnerNote, d.AcceptedDiffSha));
        Assert.Empty(await RecoveryRecordsAsync(ctx, bad.Id));
        Assert.Empty(await RecoveryRecordsAsync(ctx, done.Id));
    }

    [Fact]
    public async Task After_recovery_the_Map_does_not_show_the_node_as_running()
    {
        using var ctx = await SetupAsync();
        var store = ctx.H.Get<TaskGraphStore>();
        var module = await store.AddNodeAsync(ctx.Project.Id, null, NodeType.Module, "m");
        var node = await store.AddNodeAsync(ctx.Project.Id, module.Id, NodeType.Task, "t");
        var wi = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running, change: w => w.NodeId = node.Id);
        var map = ctx.H.Get<MapService>();

        var before = (await map.ViewAsync(ctx.Project.Id)).Nodes.Single(n => n.Id == node.Id);
        Assert.Equal(WorkItemStatus.Developing, before.OpenWorkItem!.Status);
        Assert.Equal(NodeStatus.InProgress, before.Status);

        await ctx.Svc.RecoverAfterRestartAsync();

        var after = (await map.ViewAsync(ctx.Project.Id)).Nodes.Single(n => n.Id == node.Id);
        Assert.Equal(WorkItemStatus.Failed, after.OpenWorkItem!.Status);
        Assert.NotEqual(NodeStatus.InProgress, after.Status);
        Assert.NotEqual(NodeStatus.Verifying, after.Status);
    }

    [Fact]
    public async Task An_item_that_cannot_be_read_is_logged_and_skipped_and_the_ones_behind_it_are_still_recovered()
    {
        using var ctx = await SetupAsync();
        var bad = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        await Task.Delay(20);   // recovery goes oldest first: the damaged item is first
        var good = await ItemAsync(ctx, WorkItemStatus.Developing, AgentTaskStatus.Running);
        var good2 = await ItemAsync(ctx, WorkItemStatus.Verifying, AgentTaskStatus.Succeeded);
        await using (var db = await Db(ctx.H))
            await db.Database.ExecuteSqlRawAsync("UPDATE \"WorkItem\" SET \"UpdatedAt\" = 'garbage' WHERE \"Id\" = {0}", bad.Id);
        string Raw(string col)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(ctx.H.DataDir, "autonomix.db")};Pooling=False");
            c.Open(); var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT \"{col}\" FROM \"WorkItem\" WHERE \"Id\" = $id"; cmd.Parameters.AddWithValue("$id", bad.Id);
            return Convert.ToString(cmd.ExecuteScalar()) ?? "";
        }
        var rawBefore = (Raw("Status"), Raw("UpdatedAt"), Raw("Note"));

        Assert.Equal(2, await ctx.Svc.RecoverAfterRestartAsync());

        Assert.Equal(WorkItemStatus.Failed, (await ctx.Svc.GetAsync(good.Id))!.Status);
        Assert.Equal(WorkItemStatus.Failed, (await ctx.Svc.GetAsync(good2.Id))!.Status);
        Assert.Single(await RecoveryRecordsAsync(ctx, good.Id));
        Assert.Empty(await RecoveryRecordsAsync(ctx, bad.Id));
        Assert.Equal(rawBefore, (Raw("Status"), Raw("UpdatedAt"), Raw("Note")));   // the damaged row is never written
        Assert.Contains(Logs.Lines, l => l.StartsWith("Error") && l.Contains(bad.Id));
        Assert.DoesNotContain(Logs.Lines, l => l.StartsWith("Error") && (l.Contains(good.Id) || l.Contains(good2.Id)));
    }
}
