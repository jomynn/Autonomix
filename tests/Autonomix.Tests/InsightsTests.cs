using System.Text.Json;
using Autonomix.Api;
using Autonomix.Developer;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Config;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

[Collection("docker")]
public class InsightsTests
{
    private static TestHost Host(FakeProvider p, Action<AutonomixOptions>? configure = null) => new(o =>
    {
        o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
        o.RunProfiles.Add(new RunProfile { Id = "py", Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 256,
            Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"] });
        configure?.Invoke(o);
    }, s =>
    {
        s.AddSingleton<IModelProvider>(p);
        s.AddAutonomixDeveloper();
        s.AddSingleton<ApiProbe>();
        s.AddSingleton<InsightsService>();
    }, DeveloperServices.Assembly);

    private static async Task<JsonElement> SnapshotAsync(TestHost h, int hours = 24) =>
        JsonSerializer.SerializeToElement(await h.Get<InsightsService>().BuildAsync(hours), JsonOpts.Default);

    private static IEnumerable<string> AlertIds(JsonElement s) => s.GetProperty("alerts").EnumerateArray().Select(a => a.GetProperty("id").GetString()!);

    [Fact]
    public async Task Counts_come_from_real_tasks_and_refused_calls()
    {
        var p = new FakeProvider()
            .Say("fine")                                                                      // task 1 succeeds
            .Step((_, _) => throw new ProviderException("Ollama is not reachable"))          // task 2 fails
            .Call("write_file", new { path = "x.txt", content = "hi" }).Say("could not write"); // task 3: the call is refused, task still succeeds
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants([ToolNames.ReadFile], [], []));
        foreach (var prompt in new[] { "one", "two", "three" })
            await h.WaitFinalAsync((await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, prompt))).Id);

        var s = await SnapshotAsync(h);
        var t = s.GetProperty("totals");
        Assert.Equal(3, t.GetProperty("tasks").GetInt32());
        Assert.Equal(2, t.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, t.GetProperty("failed").GetInt32());
        Assert.Equal(2.0 / 3, t.GetProperty("successRate").GetDouble(), 3);
        Assert.Equal(1, t.GetProperty("deniedCalls").GetInt32());
        var denied = s.GetProperty("policy").GetProperty("topDenied").EnumerateArray().Single();
        Assert.Equal("write_file", denied.GetProperty("tool").GetString());

        var model = s.GetProperty("models").EnumerateArray().Single();
        Assert.Equal("fake", model.GetProperty("model").GetString());
        Assert.Equal(3, model.GetProperty("tasks").GetInt32());
        Assert.Equal(1, model.GetProperty("deniedCalls").GetInt32());
        var today = s.GetProperty("daily").EnumerateArray().Last();
        Assert.Equal((2, 1), (today.GetProperty("succeeded").GetInt32(), today.GetProperty("failed").GetInt32()));
        Assert.Contains("failed-recent", AlertIds(s));
    }

    [Fact]
    public async Task Nothing_is_invented_when_there_is_no_data_and_the_window_is_bounded()
    {
        using var h = Host(new FakeProvider());
        var s = await SnapshotAsync(h, 99999);
        Assert.Equal(720, s.GetProperty("windowHours").GetInt32());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("totals").GetProperty("successRate").ValueKind);   // no finished task: no rate, not 0% or 100%
        Assert.Equal(JsonValueKind.Null, s.GetProperty("totals").GetProperty("avgSeconds").ValueKind);
        Assert.Empty(s.GetProperty("models").EnumerateArray());
        Assert.Empty(s.GetProperty("timelines").EnumerateArray());
        Assert.Equal(1, (await SnapshotAsync(h, 0)).GetProperty("windowHours").GetInt32());
        Assert.DoesNotContain("chain-broken", AlertIds(s));
        Assert.DoesNotContain("ollama-down", AlertIds(s));
    }

    [Fact]
    public async Task Alerts_flag_a_waiting_approval_an_unpinned_image_and_a_stuck_work_item()
    {
        var p = new FakeProvider().Call("write_file", new { path = "n.txt", content = "x" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        await h.Get<AgentService>().SeedDefaultsAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants([ToolNames.WriteFile], [], [ToolNames.WriteFile]));
        var task = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "write it", WriteRoots: ["."]));
        await h.WaitStatusAsync(task.Id, AgentTaskStatus.WaitingApproval);

        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("x", repo, "main", "py");
        var wi = await svc.CreateWorkItemAsync(project.Id, "stuck one", "p", ["src"]);
        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await factory.CreateDbContextAsync())
        {   // pretend it has been "Reviewing" for 30 minutes with nothing running
            var row = await db.Set<WorkItem>().FirstAsync(x => x.Id == wi.Id);
            row.Status = WorkItemStatus.Reviewing; row.UpdatedAt = DateTime.UtcNow.AddMinutes(-30);
            await db.SaveChangesAsync();
        }

        var s = await SnapshotAsync(h);
        var ids = AlertIds(s).ToList();
        Assert.Contains(ids, i => i.StartsWith("approval-"));
        Assert.Contains("unpinned-py", ids);
        Assert.Contains(ids, i => i == $"stuck-{wi.Id}");
        var approval = s.GetProperty("alerts").EnumerateArray().First(x => x.GetProperty("id").GetString()!.StartsWith("approval-"));
        Assert.Contains("paused", approval.GetProperty("detail").GetString());
        Assert.Equal(1, s.GetProperty("queue").GetArrayLength());
        Assert.Equal("WaitingApproval", s.GetProperty("queue")[0].GetProperty("status").GetString());
        Assert.Equal(1, s.GetProperty("totals").GetProperty("pendingApprovals").GetInt32());
        // most severe first
        var sev = s.GetProperty("alerts").EnumerateArray().Select(x => x.GetProperty("severity").GetString()).ToList();
        Assert.Equal(sev.OrderBy(x => Array.IndexOf(new[] { "critical", "warning", "info" }, x)), sev);

        await h.Get<TaskService>().CancelAsync(task.Id);
    }

    [Fact]
    public async Task A_tampered_evidence_chain_raises_a_critical_alert()
    {
        using var h = Host(new FakeProvider());
        await h.Get<AgentService>().SeedDefaultsAsync();
        await using (var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Evidence\" SET \"DataJson\" = {0} WHERE \"Id\" = 1", "{\"edited\":true}");
        var s = await SnapshotAsync(h);
        var alert = s.GetProperty("alerts").EnumerateArray().First(a => a.GetProperty("id").GetString() == "chain-broken");
        Assert.Equal("critical", alert.GetProperty("severity").GetString());
        Assert.False(s.GetProperty("health").GetProperty("chain").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task A_team_whose_reviewer_shares_the_developers_model_is_flagged()
    {
        using var h = Host(new FakeProvider());
        var agents = h.Get<AgentService>(); await agents.SeedDefaultsAsync();
        var dev = (await agents.GetByNameAsync(AgentService.DeveloperName))!; var rev = (await agents.GetByNameAsync(AgentService.ReviewerName))!;
        var other = await agents.CreateAsync(new AgentInput("Rev-Other", AgentRole.Reviewer, "qwen2.5:14b", "x", rev.GetGrants()));
        await h.Get<TeamService>().CreateAsync(new TeamInput("Same", "", dev.Id, [rev.Id]));
        await h.Get<TeamService>().CreateAsync(new TeamInput("Different", "", dev.Id, [other.Id]));
        var alerts = (await SnapshotAsync(h)).GetProperty("alerts").EnumerateArray().Where(a => a.GetProperty("id").GetString()!.StartsWith("team-model-")).ToList();
        Assert.Single(alerts);
        Assert.Contains("Same", alerts[0].GetProperty("title").GetString());
    }

    [DockerFact]
    public async Task Timeline_and_model_table_reflect_a_real_pipeline_run()
    {
        var p = new FakeProvider()
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a + b" })
            .Call("run_profile", new { profile = "py" }).Say("fixed")
            .Call("submit_review", new { verdict = "pass", summary = "ok", findings = "" }).Say("reviewed");
        using var h = Host(p, o => o.Audit.Required = false);   // the audit gate has its own tests
        await h.StartEngineAsync();
        await h.Get<AgentService>().SeedDefaultsAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("calc", repo, "main", "py");
        var wi = await svc.CreateWorkItemAsync(project.Id, "Fix add", "Fix add() in src/calc.py", ["src"]);
        await svc.StartDeveloperAsync(wi.Id);
        var until = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < until && (await svc.GetAsync(wi.Id))!.Status != WorkItemStatus.ReadyForOwner) await Task.Delay(200);
        Assert.Equal(WorkItemStatus.ReadyForOwner, (await svc.GetAsync(wi.Id))!.Status);

        var s = await SnapshotAsync(h);
        var row = s.GetProperty("timelines").EnumerateArray().Single();
        Assert.Equal(new[] { "develop", "verify", "review" }, row.GetProperty("segments").EnumerateArray().Select(x => x.GetProperty("stage").GetString()));
        Assert.All(row.GetProperty("segments").EnumerateArray(), x => Assert.False(x.GetProperty("running").GetBoolean()));
        Assert.Equal("passed", row.GetProperty("segments")[1].GetProperty("status").GetString());
        Assert.Equal("pass", row.GetProperty("segments")[2].GetProperty("status").GetString());
        Assert.True(row.GetProperty("machineSeconds").GetDouble() > 0);
        Assert.True(row.GetProperty("owner").GetProperty("waiting").GetBoolean());                  // waiting for the Owner, outside the machine time

        var m = s.GetProperty("models").EnumerateArray().Single();
        Assert.Equal((1, 1, 1), (m.GetProperty("devItems").GetInt32(), m.GetProperty("devVerified").GetInt32(), m.GetProperty("devReady").GetInt32()));
        Assert.Equal((1, 1, 0), (m.GetProperty("reviews").GetInt32(), m.GetProperty("reviewPass").GetInt32(), m.GetProperty("reviewRevise").GetInt32()));

        await svc.RecordOwnerDecisionAsync(wi.Id, true, "ok", "owner");
        var owner = (await SnapshotAsync(h)).GetProperty("timelines")[0].GetProperty("owner");
        Assert.False(owner.GetProperty("waiting").GetBoolean());
        Assert.Equal("accepted", owner.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task Review_segments_do_not_leak_between_work_items()
    {
        using var h = Host(new FakeProvider());
        await h.StartEngineAsync();
        await h.Get<AgentService>().SeedDefaultsAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants([ToolNames.WriteFile], [], [ToolNames.WriteFile]));
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("x", repo, "main", "py");
        var one = await svc.CreateWorkItemAsync(project.Id, "one", "p", ["src"]);
        var two = await svc.CreateWorkItemAsync(project.Id, "two", "p", ["src"]);
        var tasks = h.Get<TaskService>();
        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        foreach (var wi in new[] { one, two })
        {
            var dev = await tasks.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "d", Kind: TaskKind.Developer, WorkItemId: wi.Id));
            await h.WaitFinalAsync(dev.Id);
            await using var db = await factory.CreateDbContextAsync();
            (await db.Set<WorkItem>().FirstAsync(x => x.Id == wi.Id)).DeveloperTaskId = dev.Id;
            await db.SaveChangesAsync();
        }
        // only the first item gets a review
        await h.WaitFinalAsync((await tasks.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "r", Kind: TaskKind.Review, WorkItemId: one.Id))).Id);
        var s = await SnapshotAsync(h);
        var rowTwo = s.GetProperty("timelines").EnumerateArray().Single(r => r.GetProperty("id").GetString() == two.Id);
        Assert.DoesNotContain(rowTwo.GetProperty("segments").EnumerateArray(), x => x.GetProperty("stage").GetString() == "review");
    }

    [Fact]
    public async Task An_owner_decision_stops_counting_once_the_item_changes_again()
    {
        using var h = Host(new FakeProvider());
        await h.Get<AgentService>().SeedDefaultsAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("x", repo, "main", "py");
        var wi = await svc.CreateWorkItemAsync(project.Id, "one", "p", ["src"]);
        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            var row = await db.Set<WorkItem>().FirstAsync(x => x.Id == wi.Id);
            row.DeveloperTaskId = "dev-1"; row.Status = WorkItemStatus.ReadyForOwner; row.UpdatedAt = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }
        var ev = h.Get<Autonomix.Platform.Evidence.EvidenceService>();
        await ev.AppendAsync(EvidenceKind.Observed, "work_item_ready_for_owner", "dev-1", new { });
        await ev.AppendAsync(EvidenceKind.Observed, "owner_rejected_work_item", "dev-1", new { });

        string? Decision(JsonElement s)
        {
            var owner = s.GetProperty("timelines").EnumerateArray().Single(r => r.GetProperty("id").GetString() == wi.Id).GetProperty("owner");
            return owner.ValueKind == JsonValueKind.Null || owner.GetProperty("decision").ValueKind == JsonValueKind.Null ? null : owner.GetProperty("decision").GetString();
        }
        Assert.Equal("rejected", Decision(await SnapshotAsync(h)));

        // The Owner starts a new review after rejecting: the item changes, so the old rejection no longer describes it.
        await using (var db = await factory.CreateDbContextAsync())
        {
            var row = await db.Set<WorkItem>().FirstAsync(x => x.Id == wi.Id);
            row.Status = WorkItemStatus.Reviewing; row.UpdatedAt = DateTime.UtcNow.AddSeconds(1);
            await db.SaveChangesAsync();
        }
        Assert.Null(Decision(await SnapshotAsync(h)));
    }
}
