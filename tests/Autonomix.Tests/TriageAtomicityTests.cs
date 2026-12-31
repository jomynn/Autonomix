using Autonomix.Developer;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Kickoff;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Schedules;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Wiki;
using Autonomix.Platform.Workspaces;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// Work order 4, item 1, triage: the services listed there that carry an execution result, a standing permission or an Owner decision are saved
/// with their record. Each test makes the record's insert fail (a SQLite trigger) and checks that the state did not change, then that the same
/// call works once the cause is gone. The services that stay as they were are listed, with reasons, in docs/20.
/// </summary>
public class TriageAtomicityTests
{
    private static TestHost Host(Action<Autonomix.Platform.Config.AutonomixOptions>? more = null) =>
        new(o => { o.Wiki.Enabled = true; more?.Invoke(o); }, s => { s.AddSingleton<IModelProvider>(new FakeProvider().Say("done")); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
    private static async Task Sql(TestHost h, string sql) { await using var db = await Db(h); await db.Database.ExecuteSqlRawAsync(sql); }
    private static Task Break(TestHost h, params string[] types) =>
        Sql(h, $"CREATE TRIGGER no_rec BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" IN ({string.Join(",", types.Select(t => $"'{t}'"))}) BEGIN SELECT RAISE(ABORT, 'no'); END");
    private static Task Repair(TestHost h) => Sql(h, "DROP TRIGGER no_rec");
    private static async Task<long> CountAsync(TestHost h, string type) { await using var db = await Db(h); return await db.Evidence.LongCountAsync(e => e.Type == type); }

    private static async Task<AgentTask> TaskAsync(TestHost h, string id) { await using var db = await Db(h); return await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == id); }

    private static async Task<AgentTask> QueuedTaskAsync(TestHost h)
    {
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        return await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
    }

    // ---------- TaskService, TaskEngine ----------

    [Fact]
    public async Task A_task_is_not_stored_without_its_record_so_it_cannot_be_queued_again_at_the_next_start_and_run_unrecorded()
    {
        using var h = Host();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        await Break(h, "task_created");

        await Assert.ThrowsAnyAsync<Exception>(() => h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go")));

        await using (var db = await Db(h)) { Assert.Equal(0, await db.Tasks.CountAsync()); Assert.Equal(0, await db.Sessions.CountAsync()); Assert.Equal(0, await db.Messages.CountAsync()); }
        await Repair(h);
        await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
        Assert.Equal(1, await CountAsync(h, "task_created"));
    }

    [Fact]
    public async Task A_task_that_cannot_record_its_start_stays_queued_and_does_not_run()
    {
        using var h = Host();
        var t = await QueuedTaskAsync(h);
        var engine = h.Get<TaskEngine>();
        await Break(h, "task_started");

        await Assert.ThrowsAnyAsync<Exception>(() => engine.ProcessAsync(t.Id, CancellationToken.None));

        var stored = await TaskAsync(h, t.Id);
        Assert.Equal((AgentTaskStatus.Queued, null), (stored.Status, stored.StartedAt));
        await Repair(h);
        await engine.ProcessAsync(t.Id, CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Succeeded, (await TaskAsync(h, t.Id)).Status);
        Assert.Equal(1, await CountAsync(h, "task_started"));
        Assert.Equal(1, await CountAsync(h, "task_finished"));
    }

    [Fact]
    public async Task A_task_whose_result_cannot_be_recorded_is_never_stored_as_a_success_and_is_interrupted_at_the_next_start()
    {
        using var h = Host();
        var t = await QueuedTaskAsync(h);
        var engine = h.Get<TaskEngine>();
        await Break(h, "task_finished");

        await Assert.ThrowsAnyAsync<Exception>(() => engine.ProcessAsync(t.Id, CancellationToken.None));

        var stored = await TaskAsync(h, t.Id);
        Assert.Equal(AgentTaskStatus.Running, stored.Status);        // not Succeeded
        Assert.Null(stored.Result);
        Assert.Equal(0, await CountAsync(h, "task_finished"));
        await Repair(h);
        await engine.RecoverAsync(CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Interrupted, (await TaskAsync(h, t.Id)).Status);
    }

    [Fact]
    public async Task A_cancel_before_start_is_not_stored_without_its_record()
    {
        using var h = Host();
        var t = await QueuedTaskAsync(h);
        await Break(h, "task_cancelled_before_start");

        await Assert.ThrowsAnyAsync<Exception>(() => h.Get<TaskService>().CancelAsync(t.Id));

        Assert.Equal(AgentTaskStatus.Queued, (await TaskAsync(h, t.Id)).Status);   // the call failed and the task is as it was
        await Repair(h);
        Assert.True(await h.Get<TaskService>().CancelAsync(t.Id));
        Assert.Equal(AgentTaskStatus.Cancelled, (await TaskAsync(h, t.Id)).Status);
    }

    // ---------- WorkspaceService ----------

    [Fact]
    public async Task A_workspace_is_not_stored_without_its_record_and_its_empty_folder_is_removed()
    {
        using var h = Host();
        var svc = h.Get<WorkspaceService>();
        await Break(h, "workspace_created");

        await Assert.ThrowsAnyAsync<Exception>(() => svc.CreateSandboxAsync("lost"));

        await using (var db = await Db(h)) Assert.Equal(0, await db.Workspaces.CountAsync(w => w.Name == "lost"));
        Assert.Empty(Directory.Exists(svc.SandboxesRoot) ? Directory.GetDirectories(svc.SandboxesRoot) : []);
        await Repair(h);
        await svc.CreateSandboxAsync("found");
        Assert.Equal(1, await CountAsync(h, "workspace_created"));
    }

    // ---------- ScheduleService ----------

    [Fact]
    public async Task A_schedule_is_stored_changed_and_deleted_only_with_its_record()
    {
        using var h = Host();
        var (a, _) = await h.AddAgentAndWorkspaceAsync();
        var svc = h.Get<ScheduleService>();

        await Break(h, "schedule_created");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.CreateAsync(new("nightly", a.Id, "check", 60, true)));
        Assert.Empty(await svc.ListAsync());
        await Repair(h);
        var s = await svc.CreateAsync(new("nightly", a.Id, "check", 60, true));

        await Break(h, "schedule_updated");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.UpdateAsync(s.Id, new("nightly", a.Id, "something else", 60, true)));
        Assert.Equal("check", (await svc.ListAsync()).Single().Prompt);
        await Repair(h);

        await Break(h, "schedule_deleted");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.DeleteAsync(s.Id));
        Assert.Single(await svc.ListAsync());
        await Repair(h);
        Assert.True(await svc.DeleteAsync(s.Id));
        Assert.Empty(await svc.ListAsync());
        Assert.Equal(1, await CountAsync(h, "schedule_deleted"));
    }

    // ---------- TeamService ----------

    [Fact]
    public async Task A_team_is_stored_changed_and_deleted_only_with_its_record()
    {
        using var h = Host();
        var (dev, _) = await h.AddAgentAndWorkspaceAsync(role: AgentRole.Developer);
        var (rev, _) = await h.AddAgentAndWorkspaceAsync(role: AgentRole.Reviewer);
        var svc = h.Get<TeamService>();

        await Break(h, "team_created");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.CreateAsync(new("crew", "", dev.Id, [rev.Id])));
        Assert.Empty(await svc.ListAsync());
        await Repair(h);
        var t = await svc.CreateAsync(new("crew", "", dev.Id, [rev.Id]));

        await Break(h, "team_updated");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.UpdateAsync(t.Id, new("renamed", "", dev.Id, [rev.Id])));
        Assert.Equal("crew", (await svc.ListAsync()).Single().Name);
        await Repair(h);

        await Break(h, "team_deleted");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.DeleteAsync(t.Id));
        Assert.Single(await svc.ListAsync());
        await Repair(h);
        Assert.True(await svc.DeleteAsync(t.Id));
    }

    // ---------- DocReviewService ----------

    [Fact]
    public async Task A_kickoff_review_is_not_created_or_approved_without_its_record()
    {
        using var h = Host();
        var svc = h.Get<DocReviewService>();
        await Break(h, "docreview.created");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.CreateAsync(new("Kickoff", "A short brief.", null)));
        Assert.Empty(await svc.ListAsync());
        await Repair(h);

        string id;
        await using (var db = await Db(h)) { var r = new DocReview { Title = "Ready one", Status = DocReviewStatus.Ready }; db.Add(r); await db.SaveChangesAsync(); id = r.Id; }
        await Break(h, "docreview.approved");
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ApproveAsync(id));
        Assert.Equal(DocReviewStatus.Ready, (await svc.GetAsync(id))!.Status);
        Assert.Null((await svc.GetAsync(id))!.ApprovedAt);
        await Repair(h);
        Assert.Equal(DocReviewStatus.Approved, (await svc.ApproveAsync(id)).Status);
        Assert.Equal(1, await CountAsync(h, "docreview.approved"));
    }

    // ---------- WikiService ----------

    [Fact]
    public async Task A_wiki_page_is_not_stored_or_deleted_without_its_record()
    {
        using var h = Host();
        var (a, _) = await h.AddAgentAndWorkspaceAsync();
        var wiki = h.Get<WikiService>();

        await Break(h, "wiki_page_written");
        await Assert.ThrowsAnyAsync<Exception>(() => wiki.WriteAsync(a.Id, new("notes/one", "One", "first", "body"), null, "owner", null));
        await using (var db = await Db(h)) Assert.Equal(0, await db.Set<WikiPage>().CountAsync());
        await Repair(h);
        var r = await wiki.WriteAsync(a.Id, new("notes/one", "One", "first", "body"), null, "owner", null);

        await Break(h, "wiki_page_deleted");
        await Assert.ThrowsAnyAsync<Exception>(() => wiki.DeleteAsync(r.Page.Id, "owner"));
        await using (var db = await Db(h)) Assert.Equal(1, await db.Set<WikiPage>().CountAsync());
        await Repair(h);
        Assert.True(await wiki.DeleteAsync(r.Page.Id, "owner"));
    }
}
