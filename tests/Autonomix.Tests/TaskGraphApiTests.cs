using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

public class TaskGraphApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public TaskGraphApiTests(ApiFixture f) => _f = f;

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task RefusedAsync(HttpStatusCode status, string part, Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal(status, r.StatusCode);
        Assert.Contains(part, text);
    }

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private async Task<HttpClient> TokenClientAsync(HttpClient owner, params string[] scopes)
    {
        var made = await OkAsync(owner.PostAsJsonAsync("/api/access-tokens", new { name = "g" + Guid.NewGuid().ToString("N")[..6], scopes, expiresInDays = 1 }));
        var c = _f.Client(auth: false);
        c.DefaultRequestHeaders.Authorization = new("Bearer", made.GetProperty("secret").GetString());
        return c;
    }

    [Fact]
    public async Task The_graph_is_built_and_read_over_the_API_and_only_the_Owner_writes_it()
    {
        using var owner = _f.Client();
        var status = await OkAsync(owner.GetAsync("/api/status"));
        var profile = status.GetProperty("runProfiles")[0].GetString()!;
        var root = Path.Combine(_f.DataDir, "repos");
        var repo = await RepoFixture.CreateDisposableRepoAsync(root, "graph-" + Guid.NewGuid().ToString("N")[..6]);
        var project = Id(await OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "g", repoPath = repo, baseRef = "main", verifyProfile = profile })));

        Task<JsonElement> Node(string type, string name, string? parent = null) =>
            OkAsync(owner.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = type, name, parentNodeId = parent }));
        var module = Id(await Node("Module", "m"));
        var a = Id(await Node("Task", "a", module));
        var b = Id(await Node("Task", "b", module));
        await OkAsync(owner.PutAsJsonAsync($"/api/nodes/{b}", new { name = "b2", description = "d", priority = 1, deferred = false }));
        // an update keeps what it does not name; a create must say what it creates
        await OkAsync(owner.PutAsJsonAsync($"/api/nodes/{b}", new { deferred = true }));
        var renamed = await OkAsync(owner.PutAsJsonAsync($"/api/nodes/{b}", new { name = "b3" }));
        Assert.Equal((true, "b3", "d", 1), (renamed.GetProperty("deferred").GetBoolean(), renamed.GetProperty("name").GetString(),
            renamed.GetProperty("description").GetString(), renamed.GetProperty("priority").GetInt32()));
        await OkAsync(owner.PutAsJsonAsync($"/api/nodes/{b}", new { deferred = false }));
        await RefusedAsync(HttpStatusCode.BadRequest, "nodeType is required", owner.PostAsJsonAsync($"/api/projects/{project}/nodes", new { name = "x" }));
        await RefusedAsync(HttpStatusCode.BadRequest, "category is required", owner.PostAsJsonAsync($"/api/nodes/{a}/blockers",
            new { severity = "Low", description = "d", resolutionCriteria = "c" }));
        await RefusedAsync(HttpStatusCode.BadRequest, "severity is required", owner.PostAsJsonAsync($"/api/nodes/{a}/blockers",
            new { category = "MissingRequirement", description = "d", resolutionCriteria = "c" }));
        await RefusedAsync(HttpStatusCode.BadRequest, "successorNodeId is required", owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = a }));
        await RefusedAsync(HttpStatusCode.BadRequest, "nodeId is required", owner.PutAsJsonAsync("/api/work-items/x/node", new { }));
        var link = Id(await OkAsync(owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = a, successorNodeId = b })));
        await RefusedAsync(HttpStatusCode.BadRequest, "cycle", owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = b, successorNodeId = a }));

        var blocker = Id(await OkAsync(owner.PostAsJsonAsync($"/api/nodes/{a}/blockers",
            new { category = "MissingRequirement", severity = "High", description = "what?", resolutionCriteria = "answered" })));
        var record = (await OkAsync(owner.GetAsync("/api/evidence?take=1")))[0].GetProperty("id").GetInt64();
        await OkAsync(owner.PostAsJsonAsync($"/api/blockers/{blocker}/evidence", new { evidenceId = record }));
        var impact = await OkAsync(owner.GetAsync($"/api/nodes/{a}/impact"));
        Assert.Equal([b], impact.GetProperty("downstream").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([module], impact.GetProperty("cannotFinish").EnumerateArray().Select(x => x.GetString()));

        var graph = await OkAsync(owner.GetAsync($"/api/projects/{project}/graph"));
        var seen = graph.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("node").GetProperty("id").GetString()!);
        Assert.Equal(("Blocked", "Locked"), (seen[a].GetProperty("status").GetString(), seen[b].GetProperty("status").GetString()));
        Assert.Equal("a", seen[b].GetProperty("waitingOn")[0].GetProperty("name").GetString());
        Assert.Single(graph.GetProperty("dependencies").EnumerateArray());
        var history = await OkAsync(owner.GetAsync($"/api/projects/{project}/blockers?nodeId={a}&status=Open"));
        Assert.Equal(record, history[0].GetProperty("evidence")[0].GetProperty("evidenceId").GetInt64());

        // a work item for a task goes through the same gate over the API
        object Item(string node) => new { projectId = project, title = "t", prompt = "p", writeRoots = new[] { "src" }, nodeId = node };
        await RefusedAsync(HttpStatusCode.BadRequest, "open blocker", owner.PostAsJsonAsync("/api/work-items", Item(a)));
        await OkAsync(owner.PostAsJsonAsync($"/api/blockers/{blocker}/resolve", new { note = "answered", evidenceIds = new[] { record } }));
        var loose = Id(await OkAsync(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "l", prompt = "p", writeRoots = new[] { "src" } })));
        await RefusedAsync(HttpStatusCode.BadRequest, "waiting for", owner.PutAsJsonAsync($"/api/work-items/{loose}/node", new { nodeId = b }));
        await OkAsync(owner.PutAsJsonAsync($"/api/work-items/{loose}/node", new { nodeId = a }));
        await RefusedAsync(HttpStatusCode.BadRequest, "only an accepted", owner.PostAsJsonAsync($"/api/work-items/{loose}/confirm-merged", new { }));
        await OkAsync(owner.DeleteAsync($"/api/dependencies/{link}"));
        await RefusedAsync(HttpStatusCode.BadRequest, "unknown node", owner.GetAsync("/api/nodes/nothing/impact"));
        await RefusedAsync(HttpStatusCode.BadRequest, "unknown project", owner.GetAsync("/api/projects/nothing/graph"));

        // access tokens: read may look, nothing but the Owner token may write the graph or place work in it
        using var reader = await TokenClientAsync(owner, "read");
        using var creator = await TokenClientAsync(owner, "tasks:create", "work-items:run");
        await OkAsync(reader.GetAsync($"/api/projects/{project}/graph"));
        await OkAsync(reader.GetAsync($"/api/nodes/{a}/impact"));
        await OkAsync(reader.GetAsync($"/api/projects/{project}/blockers"));
        foreach (var c in new[] { reader, creator })
        {
            HttpResponseMessage[] writes =
            [
                await c.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name = "x" }),
                await c.PutAsJsonAsync($"/api/nodes/{b}", new { name = "x", priority = 0, deferred = true }),
                await c.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = a, successorNodeId = b }),
                await c.DeleteAsync($"/api/dependencies/{link}"),
                await c.PostAsJsonAsync($"/api/nodes/{a}/blockers", new { category = "MissingRequirement", severity = "Low", description = "d", resolutionCriteria = "c" }),
                await c.PostAsJsonAsync($"/api/blockers/{blocker}/resolve", new { note = "n" }),
                await c.PostAsJsonAsync($"/api/blockers/{blocker}/evidence", new { evidenceId = record }),
                await c.PutAsJsonAsync($"/api/work-items/{loose}/node", new { nodeId = b }),
                await c.PostAsJsonAsync($"/api/work-items/{loose}/confirm-merged", new { }),
            ];
            Assert.All(writes, w => Assert.Equal(HttpStatusCode.Forbidden, w.StatusCode));
        }
        await RefusedAsync(HttpStatusCode.Forbidden, "Owner token", creator.PostAsJsonAsync("/api/work-items", Item(b)));

        // a token that may run work items may not overrule the Owner's decision on one
        await OkAsync(owner.PostAsJsonAsync($"/api/work-items/{loose}/owner-decision", new { accept = false, note = "no" }));
        foreach (var run in new[] { "start", "verify", "review" })
            Assert.False((await creator.PostAsync($"/api/work-items/{loose}/{run}", null)).IsSuccessStatusCode);
        await OkAsync(creator.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "plain", prompt = "p", writeRoots = new[] { "src" } }));
    }
}
