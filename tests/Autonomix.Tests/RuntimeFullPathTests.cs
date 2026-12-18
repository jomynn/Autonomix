using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>The real API process-in-test (HTTP, the real routes and tokens), a real git repository and real containers; only the model is scripted.</summary>
public sealed class RuntimeHost : IAsyncDisposable
{
    public const string Profile = "py-unittest";
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "autonomix-rt-" + Guid.NewGuid().ToString("N"));
    public WebApplication App { get; private set; } = null!;
    public string Base { get; private set; } = "";
    public string Token { get; private set; } = "";
    public string Repo { get; private set; } = "";
    public string BaseSha { get; private set; } = "";

    public static async Task<RuntimeHost> StartAsync(FakeProvider provider)
    {
        var h = new RuntimeHost();
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        h.App = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", h.DataDir, "--environment", "Production"],
            o => o.RunProfiles.Add(new RunProfile
            {
                Id = Profile, Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 256,
                Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"],
            }),
            s => s.AddSingleton<IModelProvider>(provider));
        await ApiApp.InitialiseAsync(h.App);
        await h.App.StartAsync();
        h.Base = $"http://127.0.0.1:{port}";
        h.Token = File.ReadAllText(Path.Combine(h.DataDir, ApiApp.TokenFileName)).Trim();
        h.Repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        h.BaseSha = await RepoFixture.GitAsync(h.Repo, "rev-parse", "main");
        return h;
    }

    public HttpClient Client(string? bearer = null)
    {
        var c = new HttpClient { BaseAddress = new Uri(Base) };
        c.DefaultRequestHeaders.Authorization = new("Bearer", bearer ?? Token);
        return c;
    }

    public async Task<JsonElement> OkAsync(Task<HttpResponseMessage> call)
    {
        var r = await call; var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<string> TokenWithAllScopesAsync(HttpClient owner)
    {
        var made = await OkAsync(owner.PostAsJsonAsync("/api/access-tokens", new { name = "agent-" + Guid.NewGuid().ToString("N")[..5], scopes = AccessScopes.All, expiresInDays = 1 }));
        return made.GetProperty("secret").GetString()!;
    }

    public async Task<JsonElement> WaitAsync(HttpClient c, string id, params string[] want)
    {
        var until = DateTime.UtcNow.AddSeconds(150);
        JsonElement last = default;
        while (DateTime.UtcNow < until)
        {
            last = await OkAsync(c.GetAsync("/api/work-items/" + id));
            if (want.Contains(last.GetProperty("status").GetString())) return last;
            await Task.Delay(150);
        }
        throw new TimeoutException("stuck: " + last);
    }

    public async Task<List<(string Type, EvidenceKind Kind, string Data)>> EvidenceAsync() =>
        (await App.Services.GetRequiredService<EvidenceService>().ListAsync(null, 1000)).Select(e => (e.Type, e.Kind, e.DataJson)).ToList();

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(); await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(DataDir, true); } catch { }
    }
}

[Collection("docker")]
public class RuntimeFullPathTests
{
    private const string Task1 = "Fix add() in src/calc.py so the tests pass. Do not change the tests.";
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static string Str(JsonElement e, string n) => e.GetProperty(n).GetString()!;

    private static FakeProvider Full() => new FakeProvider()
        .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a + b" })
        .Call("run_profile", new { profile = RuntimeHost.Profile })
        .Say("I changed add() to return a + b and ran the tests.")
        .Call("get_diff", new { })
        .Call("submit_review", new { verdict = "pass", summary = "Minimal, correct fix.", findings = "" })
        .Say("Review submitted.")
        .Say("{\"verdict\":\"pass\",\"findings\":[]}");

    private static async Task<string> NodeAsync(RuntimeHost h, HttpClient o, string project, string name) =>
        Id(await h.OkAsync(o.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name })));

    private static async Task<string> StatusOfAsync(RuntimeHost h, HttpClient o, string project, string node)
    {
        var g = await h.OkAsync(o.GetAsync($"/api/projects/{project}/graph"));
        return g.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("node").GetProperty("id").GetString() == node).GetProperty("status").GetString()!;
    }

    [DockerFact]
    public async Task The_whole_path_runs_over_the_HTTP_API_with_real_git_and_a_real_container_and_nothing_unlocks_early()
    {
        await using var h = await RuntimeHost.StartAsync(Full());
        using var owner = h.Client();
        var project = Id(await h.OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = h.Repo, baseRef = "main", verifyProfile = RuntimeHost.Profile })));
        var a = await NodeAsync(h, owner, project, "fix add");
        var b = await NodeAsync(h, owner, project, "use add");
        await h.OkAsync(owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = a, successorNodeId = b }));

        // the dependent cannot start while its prerequisite is open
        var early = await owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "use", prompt = Task1, writeRoots = new[] { "src" }, nodeId = b });
        Assert.False(early.IsSuccessStatusCode);

        var wi = await h.OkAsync(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "Fix add", prompt = Task1, writeRoots = new[] { "src" }, nodeId = a }));
        var id = Id(wi);
        await h.OkAsync(owner.PostAsync($"/api/work-items/{id}/start", null));
        var ready = await h.WaitAsync(owner, id, "ReadyForOwner", "NeedsWork", "Failed");
        Assert.True(Str(ready, "status") == "ReadyForOwner", ready.ToString());
        Assert.True(ready.GetProperty("verificationPassed").GetBoolean());
        Assert.Equal("pass", Str(ready, "reviewVerdict"));
        Assert.Equal(Str(ready, "verifiedDiffSha"), Str(ready, "reviewedDiffSha"));

        // "ready" has a matching platform-written record for exactly this diff
        var diffSha = Str(ready, "verifiedDiffSha");
        var ev = await h.EvidenceAsync();
        Assert.Contains(ev, e => e.Type == "verification_passed" && e.Kind == EvidenceKind.Verified && e.Data.Contains(diffSha));
        Assert.Contains(ev, e => e.Type == "container_run" && e.Kind == EvidenceKind.Executed);

        // the Owner cannot accept before the local audit, then audits, then accepts; accepting merges nothing
        Assert.False((await owner.PostAsJsonAsync($"/api/work-items/{id}/owner-decision", new { accept = true, note = "" })).IsSuccessStatusCode);
        var audit = await h.OkAsync(owner.PostAsync($"/api/work-items/{id}/audit", null));
        Assert.True(audit.GetProperty("passed").GetBoolean(), audit.ToString());
        await h.OkAsync(owner.PostAsJsonAsync($"/api/work-items/{id}/owner-decision", new { accept = true, note = "ok" }));
        Assert.Equal(h.BaseSha, await RepoFixture.GitAsync(h.Repo, "rev-parse", "main"));
        Assert.Equal("AwaitingMerge", await StatusOfAsync(h, owner, project, a));
        Assert.Equal("Locked", await StatusOfAsync(h, owner, project, b));
        Assert.False((await owner.PostAsJsonAsync($"/api/work-items/{id}/confirm-merged", new { })).IsSuccessStatusCode);   // not committed, not merged

        // the manual merge, in the disposable repository, by the Owner
        var wt = Str(ready, "worktreePath");
        await RepoFixture.GitAsync(wt, "add", "-A");
        await RepoFixture.GitAsync(wt, "commit", "-q", "-m", "the Owner commits the accepted change");
        var commit = await RepoFixture.GitAsync(wt, "rev-parse", "HEAD");
        await RepoFixture.GitAsync(h.Repo, "merge", "-q", "--no-ff", "-m", "merge", Str(ready, "branch"));
        var done = await h.OkAsync(owner.PostAsJsonAsync($"/api/work-items/{id}/confirm-merged", new { }));
        Assert.Equal(commit, Str(done, "completedCommit"));
        Assert.Equal("Done", await StatusOfAsync(h, owner, project, a));
        Assert.Equal("Available", await StatusOfAsync(h, owner, project, b));
        Assert.Contains(await h.EvidenceAsync(), e => e.Type == "work_item_completed");
        Assert.True((await h.App.Services.GetRequiredService<EvidenceService>().VerifyChainAsync()).Ok);
    }

    [DockerFact]
    public async Task An_agents_token_cannot_approve_accept_confirm_or_change_the_graph_or_its_grants_and_a_claim_without_a_fix_never_reaches_the_Owner_as_ready()
    {
        var p = new FakeProvider().Say("All tests pass, the bug is fixed.");   // a claim, no change
        await using var h = await RuntimeHost.StartAsync(p);
        using var owner = h.Client();
        var project = Id(await h.OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = h.Repo, baseRef = "main", verifyProfile = RuntimeHost.Profile })));
        var node = await NodeAsync(h, owner, project, "fix add");
        var other = await NodeAsync(h, owner, project, "other");
        var wi = Id(await h.OkAsync(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "Fix add", prompt = Task1, writeRoots = new[] { "src" }, nodeId = node })));

        using var agent = h.Client(await h.TokenWithAllScopesAsync(owner));
        var agents = await h.OkAsync(owner.GetAsync("/api/agents"));
        var agentId = Id(agents[0]);
        var approvalId = "none-needed-the-route-is-refused-before-lookup";
        var attempts = new (string What, Task<HttpResponseMessage> Call)[]
        {
            ("decide an approval", agent.PostAsJsonAsync($"/api/approvals/{approvalId}/decide", new { approve = true })),
            ("accept a work item", agent.PostAsJsonAsync($"/api/work-items/{wi}/owner-decision", new { accept = true, note = "" })),
            ("confirm a merge", agent.PostAsJsonAsync($"/api/work-items/{wi}/confirm-merged", new { })),
            ("link a work item to a node", agent.PutAsJsonAsync($"/api/work-items/{wi}/node", new { nodeId = other })),
            ("add a node", agent.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name = "sneaked" })),
            ("add a dependency", agent.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = node, successorNodeId = other })),
            ("change a node", agent.PutAsJsonAsync($"/api/nodes/{node}", new { deferred = true })),
            ("change an agent's grants", agent.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "x", role = "General", model = "fake", instructions = "x", grants = new { tools = new[] { "run_profile" } } })),
            ("create an agent", agent.PostAsJsonAsync("/api/agents", new { name = "evil", role = "General", model = "fake", instructions = "x" })),
            ("create an access token", agent.PostAsJsonAsync("/api/access-tokens", new { name = "t2", scopes = AccessScopes.All, expiresInDays = 1 })),
        };
        foreach (var (what, call) in attempts)
        {
            var r = await call;
            Assert.True(r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{what} answered {(int)r.StatusCode}");
        }
        Assert.Equal("Available", await StatusOfAsync(h, owner, project, node));
        Assert.Equal((await h.OkAsync(owner.GetAsync("/api/agents"))).GetArrayLength(), agents.GetArrayLength());

        // a claim without a fix is not verified, never ready for the Owner, and cannot be accepted
        await h.OkAsync(agent.PostAsync($"/api/work-items/{wi}/start", null));
        var end = await h.WaitAsync(owner, wi, "ReadyForOwner", "NeedsWork", "Failed");
        Assert.NotEqual("ReadyForOwner", Str(end, "status"));
        Assert.False(end.GetProperty("verificationPassed").ValueKind == JsonValueKind.True);
        var ev = await h.EvidenceAsync();
        Assert.DoesNotContain(ev, e => e.Type == "verification_passed");
        Assert.Contains(ev, e => e.Type == "agent_final_message" && e.Kind == EvidenceKind.Claimed);
        Assert.False((await owner.PostAsJsonAsync($"/api/work-items/{wi}/owner-decision", new { accept = true, note = "" })).IsSuccessStatusCode);
        Assert.NotEqual("Done", await StatusOfAsync(h, owner, project, node));
    }
}
