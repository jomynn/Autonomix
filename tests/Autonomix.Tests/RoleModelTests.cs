using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

/// <summary>ENH-017: the Reviewer and the Auditor stay on local models, and every run records which model answered.</summary>
public class RoleModelTests
{
    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> f) : IHttpClientFactory
    {
        public readonly List<string> Hosts = [];
        private sealed class H(Factory o, Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { o.Hosts.Add(r.RequestUri!.Authority); return Task.FromResult(f(r)); }
        }
        public HttpClient CreateClient(string name) => new(new H(this, f));
    }

    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    { Content = new StringContent($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Down() => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") };
    private static HttpResponseMessage Ollama(string line) => new(HttpStatusCode.OK) { Content = new StringContent(line + "\n") };

    /// <summary>Two local providers and a cloud one the Owner has allowed.</summary>
    private static void Providers(AutonomixOptions o, string localFallback = "")
    {
        Environment.SetEnvironmentVariable("AX_ROLE_KEY", "k-role-test");
        o.AllowCloud = true;
        o.Providers.Add(new ProviderConfig { Name = "lan", BaseUrl = "http://127.0.0.1:1/v1", Fallback = localFallback });
        o.Providers.Add(new ProviderConfig { Name = "lan2", BaseUrl = "http://127.0.0.1:2/v1" });
        o.Providers.Add(new ProviderConfig { Name = "cloudy", BaseUrl = "https://api.example.com/v1", Cloud = true, ApiKeyEnv = "AX_ROLE_KEY" });
    }

    private static ProviderRouter Router(TestHost h, Factory f) =>
        new(new OllamaProvider(f.CreateClient("ollama"), Options.Create(h.Options)), f, Options.Create(h.Options), h.Get<EvidenceService>());

    private static ChatRequest Ask(string model, bool local) => new(model, [new("user", "hi")], [], LocalOnly: local);

    // ---------- the router ----------

    [Theory]
    [InlineData("@cloudy/gpt")]
    [InlineData("@lan/m")]                 // local, but it falls back to the cloud
    [InlineData("glm-5.2:cloud")]
    public async Task A_local_only_call_that_could_reach_the_cloud_is_refused_before_anything_is_sent(string model)
    {
        using var h = new TestHost(o => Providers(o, "@cloudy/gpt"));
        var f = new Factory(_ => Down());
        var e = await Assert.ThrowsAsync<ProviderException>(() => Router(h, f).ChatAsync(Ask(model, true), null, default));
        Assert.Contains("local", e.Message);
        Assert.Empty(f.Hosts);
        Assert.DoesNotContain(await h.Get<EvidenceService>().ListAsync(null, 100), r => r.Type.StartsWith("provider."));
    }

    [Fact]
    public async Task The_answer_names_the_provider_and_model_that_gave_it_also_after_a_failover()
    {
        using var h = new TestHost(o => Providers(o, "@lan2/other"));
        var f = new Factory(r => r.RequestUri!.Port switch { 1 => Down(), 2 => Sse("ok"), _ => Ollama("""{"message":{"content":"ok"},"done":true}""") });
        var router = Router(h, f);

        var direct = await router.ChatAsync(Ask("@lan2/m", true), null, default);
        Assert.Equal(("lan2", "@lan2/m"), (direct.Provider, direct.Model));
        var failedOver = await router.ChatAsync(Ask("@lan/m", true), null, default);          // from one local provider to another
        Assert.Equal(("lan2", "@lan2/other"), (failedOver.Provider, failedOver.Model));
        var ollama = await router.ChatAsync(Ask("qwen2.5:7b", true), null, default);
        Assert.Equal(("ollama", "qwen2.5:7b"), (ollama.Provider, ollama.Model));
    }

    [Fact]
    public async Task An_unreachable_local_model_fails_with_a_plain_message_and_nothing_else_is_tried()
    {
        using var h = new TestHost(o => Providers(o));
        var f = new Factory(_ => throw new HttpRequestException("connection refused"));
        var e = await Assert.ThrowsAsync<ProviderException>(() => Router(h, f).ChatAsync(Ask("qwen2.5:7b", true), null, default));
        Assert.Contains("Ollama is not reachable", e.Message);
        Assert.Single(f.Hosts);
        Assert.DoesNotContain(f.Hosts, x => x.Contains("example.com"));
    }

    [Fact]
    public async Task An_ollama_answer_that_came_from_a_remote_host_is_not_taken_as_local()
    {
        using var h = new TestHost();
        var f = new Factory(_ => Ollama("""{"remote_host":"https://ollama.example","remote_model":"big","message":{"content":"ok"},"done":true}"""));
        var e = await Assert.ThrowsAsync<ProviderException>(() => Router(h, f).ChatAsync(Ask("innocent-name", false), null, default));
        Assert.Contains("remote", e.Message);
    }

    // ---------- agents ----------

    private static AgentInput Input(AgentRole role, string model) => new("n" + Guid.NewGuid().ToString("N")[..6], role, model, "x", Grants.None);

    [Fact]
    public async Task A_reviewer_cannot_be_saved_with_a_model_that_is_not_local_unless_the_owner_lifts_it()
    {
        using var h = new TestHost(o => Providers(o, "@cloudy/gpt"));
        var agents = h.Get<AgentService>();
        foreach (var model in new[] { "@cloudy/gpt", "@lan/m" })
            Assert.Contains("local", (await Assert.ThrowsAsync<AgentValidationException>(() => agents.CreateAsync(Input(AgentRole.Reviewer, model)))).Message);
        await agents.CreateAsync(Input(AgentRole.Reviewer, "@lan2/m"));
        await agents.CreateAsync(Input(AgentRole.Developer, "@cloudy/gpt"));          // the other roles keep the existing cloud rule

        h.Options.Review.RequireLocalModel = false;
        await agents.CreateAsync(Input(AgentRole.Reviewer, "@cloudy/gpt"));
        h.Options.AllowCloud = false;                                                 // lifting it does not open the cloud
        Assert.Contains("AllowCloud", (await Assert.ThrowsAsync<AgentValidationException>(() => agents.CreateAsync(Input(AgentRole.Reviewer, "@cloudy/gpt")))).Message);
    }

    [Fact]
    public async Task The_program_still_starts_when_the_default_model_is_in_the_cloud_and_the_reviewer_is_then_refused_at_run_time()
    {
        var p = new FakeProvider().Say("hello");
        using var h = new TestHost(o => { Providers(o); o.Ollama.DefaultModel = "@cloudy/gpt"; }, s => s.AddSingleton<IModelProvider>(p));
        await h.Get<AgentService>().SeedDefaultsAsync();
        var reviewer = (await h.Get<AgentService>().GetByNameAsync(AgentService.ReviewerName))!;

        var (_, ws) = await h.AddAgentAndWorkspaceAsync();
        await h.StartEngineAsync();
        var run = await h.WaitFinalAsync((await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(reviewer.Id, ws.Id, "review"))).Id);

        Assert.Equal(AgentTaskStatus.Failed, run.Status);
        Assert.Contains("local", run.Error);
        Assert.Empty(p.Requests);
    }

    [Theory]
    [InlineData(AgentRole.Reviewer, true)]
    [InlineData(AgentRole.General, false)]
    public async Task Every_turn_records_what_was_asked_and_who_answered(AgentRole role, bool localOnly)
    {
        var p = new FakeProvider().Step((_, _) => Task.FromResult(new ChatResult("done", [], 1, 1, "lan2", "@lan2/other")));
        using var h = new TestHost(null, s => s.AddSingleton<IModelProvider>(p));
        var (agent, ws) = await h.AddAgentAndWorkspaceAsync(role);
        await h.StartEngineAsync();
        var run = await h.WaitFinalAsync((await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(agent.Id, ws.Id, "go"))).Id);

        Assert.Equal(localOnly, p.Requests.Single().LocalOnly);
        var turn = JsonDocument.Parse((await h.Get<EvidenceService>().ListAsync(run.Id, 50)).Single(e => e.Type == "model_turn").DataJson).RootElement;
        Assert.Equal(("lan2", "@lan2/other", "fake"), (turn.GetProperty("provider").GetString(), turn.GetProperty("model").GetString(), turn.GetProperty("askedModel").GetString()));
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var m = (await RunModels.ReadAsync(db, [run.Id]))[run.Id];
        Assert.Equal(new ModelUse("lan2", "@lan2/other"), Assert.Single(m.Used));
        Assert.Equal(("fake", true), (m.Asked, m.Recorded));
    }

    [Fact]
    public async Task Older_and_damaged_records_are_not_recorded_and_never_filled_in_from_the_agent()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        await ev.AppendAsync(EvidenceKind.Observed, "task_started", "old", new { agent = "a", model = "qwen" });
        await ev.AppendAsync(EvidenceKind.Observed, "model_turn", "old", new { iteration = 1, model = "qwen" });
        await ev.AppendAsync(EvidenceKind.Observed, "task_started", "silent", new { agent = "a", model = "qwen" });
        await ev.AppendAsync(EvidenceKind.Observed, "model_turn", "odd", new[] { 1 });
        foreach (var (prov, model) in new[] { ("a", "m1"), ("a", "m1"), ("b", "m2") })
            await ev.AppendAsync(EvidenceKind.Observed, "model_turn", "two", new { provider = prov, model });
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var all = await RunModels.ReadAsync(db, ["old", "silent", "odd", "two", "unknown"]);
        Assert.Equal((0, "qwen", false), (all["old"].Used.Count, all["old"].Asked, all["old"].Recorded));
        Assert.Equal((0, "qwen", true), (all["silent"].Used.Count, all["silent"].Asked, all["silent"].Recorded));     // no answer at all: nothing is missing
        Assert.Equal((0, null, false), (all["odd"].Used.Count, all["odd"].Asked, all["odd"].Recorded));
        Assert.Equal(new[] { new ModelUse("a", "m1"), new ModelUse("b", "m2") }, all["two"].Used);
        Assert.Equal((0, null, true), (all["unknown"].Used.Count, all["unknown"].Asked, all["unknown"].Recorded));
    }

    // ---------- the audit, the Map ----------

    [Fact]
    public async Task The_audit_asks_for_a_local_model_and_the_map_shows_the_recorded_one_not_the_agents_present_one()
    {
        var f = new ApiFixture();
        await f.InitializeAsync();
        try
        {
            using var c = f.Client();
            async Task<JsonElement> Ok(Task<HttpResponseMessage> call) { var r = await call; var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t).RootElement.Clone(); }
            static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
            var profile = (await Ok(c.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
            var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(f.DataDir, "repos"), "role-" + Guid.NewGuid().ToString("N")[..6]);
            var project = Id(await Ok(c.PostAsJsonAsync("/api/projects", new { name = "role", repoPath = repo, baseRef = "main", verifyProfile = profile })));
            var node = Id(await Ok(c.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Module", name = "m" })));
            node = Id(await Ok(c.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name = "t", parentNodeId = node })));
            var item = Id(await Ok(c.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "t", prompt = "p", writeRoots = new[] { "src" }, nodeId = node })));
            var agent = (await f.App.Services.GetRequiredService<AgentService>().GetByNameAsync(AgentService.DeveloperName))!;
            await using (var db = await f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            {
                db.Tasks.Add(new AgentTask { Id = "run-new", WorkItemId = item, AgentId = agent.Id, Kind = TaskKind.Developer, CreatedAt = DateTime.UtcNow });
                db.Tasks.Add(new AgentTask { Id = "run-old", WorkItemId = item, AgentId = agent.Id, Kind = TaskKind.Developer, CreatedAt = DateTime.UtcNow.AddDays(-1) });
                (await db.Set<WorkItem>().SingleAsync(w => w.Id == item)).Status = WorkItemStatus.ReadyForOwner;
                await db.SaveChangesAsync();
            }
            var ev = f.App.Services.GetRequiredService<EvidenceService>();
            await ev.AppendAsync(EvidenceKind.Observed, "model_turn", "run-new", new { provider = "lan2", model = "@lan2/x" });
            await ev.AppendAsync(EvidenceKind.Observed, "model_turn", "run-old", new { model = "was-asked" });

            var runs = (await Ok(c.GetAsync($"/api/nodes/{node}"))).GetProperty("workItems")[0].GetProperty("agentTasks").EnumerateArray().ToDictionary(Id);
            Assert.Equal("""[{"provider":"lan2","model":"@lan2/x"}]""", runs["run-new"].GetProperty("models").GetRawText());
            Assert.Equal((0, false), (runs["run-old"].GetProperty("models").GetArrayLength(), runs["run-old"].GetProperty("modelRecorded").GetBoolean()));
            foreach (var r in runs.Values) Assert.DoesNotContain(agent.Model, r.GetRawText());

            // No local model answers here: the audit fails and says that none did.
            var audit = await Ok(c.PostAsync($"/api/work-items/{item}/audit", null));
            Assert.Equal((false, "none"), (audit.GetProperty("passed").GetBoolean(), audit.GetProperty("provider").GetString()));
            var row = await Ok(c.GetAsync($"/api/audits/{item}"));
            Assert.Equal(("none", "none"), (row.GetProperty("provider").GetString(), row.GetProperty("history")[0].GetProperty("provider").GetString()));
        }
        finally { await f.DisposeAsync(); }
    }

    [Fact]
    public async Task The_audit_reports_the_provider_and_model_that_answered()
    {
        var p = new FakeProvider().Step((_, _) => Task.FromResult(new ChatResult("""{"verdict":"pass","findings":[]}""", [], 1, 1, "lan2", "@lan2/other")));
        var s = new AuditService(null!, p, Options.Create(new AutonomixOptions()));
        var r = await s.AskAsync(new WorkItem { Title = "t" }, new DiffResult("diff --git a/x b/x\n", "sha", [], false), default);
        Assert.Equal(("pass", "lan2", "@lan2/other"), (r.Check.Status, r.Provider, r.Model));
        Assert.True(p.Requests.Single().LocalOnly);
    }
}
