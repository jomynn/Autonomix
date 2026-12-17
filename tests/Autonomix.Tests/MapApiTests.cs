using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>NEXORA-DIM-01: the NEXORA Map's read routes.</summary>
[TestCaseOrderer("Autonomix.Tests.Support.DamagingTestsFirst", "Autonomix.Tests")]
public class MapApiTests : IClassFixture<ApiFixture>
{
    private ApiFixture _f;
    public MapApiTests(ApiFixture f) => _f = f;

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static string? Str(JsonElement e, string name) => e.GetProperty(name).GetString();

    private Task<AutonomixDb> Db() => _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    private sealed record Built(string Project, string Module, string Capability, string Feature, string Sub, string Task, string Next,
        string Item, string Blocker);

    private async Task<Built> BuildAsync(HttpClient owner)
    {
        var profile = (await OkAsync(owner.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(_f.DataDir, "repos"), "map-" + Guid.NewGuid().ToString("N")[..6]);
        var project = Id(await OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "map", repoPath = repo, baseRef = "main", verifyProfile = profile })));
        async Task<string> Node(string type, string name, string? parent = null) =>
            Id(await OkAsync(owner.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = type, name, parentNodeId = parent })));
        var module = await Node("Module", "module");
        var capability = await Node("Feature", "capability", module);
        var feature = await Node("SubFeature", "feature", capability);
        var sub = await Node("SubFeatureItem", "subfeature", feature);
        var task = await Node("Task", "task", sub);
        var next = await Node("Task", "next", module);
        await OkAsync(owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = task, successorNodeId = next }));
        var item = Id(await OkAsync(owner.PostAsJsonAsync("/api/work-items",
            new { projectId = project, title = "do it", prompt = "secret prompt text", writeRoots = new[] { "src" }, nodeId = task })));
        var blocker = Id(await OkAsync(owner.PostAsJsonAsync($"/api/nodes/{capability}/blockers",
            new { category = "MissingRequirement", severity = "High", description = "what?", resolutionCriteria = "answered" })));
        return new Built(project, module, capability, feature, sub, task, next, item, blocker);
    }

    private static Dictionary<string, JsonElement> Nodes(JsonElement map) => map.GetProperty("nodes").EnumerateArray().ToDictionary(Id);

    [Fact]
    public async Task The_map_reads_five_levels_with_server_derived_status_counts_and_dependencies()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        await using (var db = await Db())
        {
            (await db.Set<WorkItem>().SingleAsync(w => w.Id == b.Item)).Status = WorkItemStatus.Failed;
            await db.SaveChangesAsync();
        }

        var map = await OkAsync(owner.GetAsync($"/api/projects/{b.Project}/map"));

        var nodes = Nodes(map);
        Assert.Equal(6, nodes.Count);
        Assert.True(map.GetProperty("countsComplete").GetBoolean());
        Assert.Equal((b.Sub, "Task"), (Str(nodes[b.Task], "parentId"), Str(nodes[b.Task], "type")));
        Assert.Equal("SubFeatureItem", Str(nodes[b.Sub], "type"));
        foreach (var ancestor in new[] { b.Module, b.Capability, b.Feature, b.Sub })
            Assert.Equal(1, nodes[ancestor].GetProperty("taskCounts").GetProperty("failed").GetInt32());
        Assert.Equal("Blocked", Str(nodes[b.Capability], "status"));
        Assert.True(nodes[b.Task].GetProperty("failed").GetBoolean());
        Assert.Equal("Locked", Str(nodes[b.Next], "status"));
        Assert.Equal("task", Str(nodes[b.Next].GetProperty("waitingOn")[0], "name"));
        Assert.Equal("Failed", Str(nodes[b.Task].GetProperty("openWorkItem"), "status"));
        Assert.Equal(b.Task, Str(map.GetProperty("dependencies")[0], "predecessorId"));
        Assert.Equal("main", Str(map.GetProperty("project"), "currentBaseBranch"));
        var text = map.GetRawText();
        Assert.DoesNotContain("secret prompt text", text);
        Assert.DoesNotContain("repoPath", text);
    }

    [Fact]
    public async Task A_completion_is_shown_as_what_its_record_says_and_never_upgraded()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        await OkAsync(owner.PostAsJsonAsync($"/api/blockers/{b.Blocker}/resolve", new { note = "done" }));
        foreach (var (stored, expected, unlocks) in new[]
                 { ("OwnerAttested", "OwnerAttested", false), ("ownerattested", "Unresolved", false), ("VerifiedMerge", "VerifiedMerge", true) })
        {
            await using (var db = await Db())
            {
                var w = await db.Set<WorkItem>().SingleAsync(x => x.Id == b.Item);
                (w.CompletedAt, w.CompletedCommit, w.CompletionRecord) = (DateTime.UtcNow, "abc1234", stored);
                await db.SaveChangesAsync();
            }
            var nodes = Nodes(await OkAsync(owner.GetAsync($"/api/projects/{b.Project}/map")));
            Assert.Equal(expected, Str(nodes[b.Task], "completionState"));
            Assert.Equal(expected, Str(nodes[b.Task].GetProperty("completion"), "method"));
            Assert.Equal(unlocks ? 1 : 0, nodes[b.Module].GetProperty("taskCounts").GetProperty("verified").GetInt32());
            Assert.Equal(unlocks, nodes[b.Task].GetProperty("unlockEligible").GetBoolean());
            Assert.Equal(unlocks ? "Available" : "Locked", Str(nodes[b.Next], "status"));
        }
        var item = await OkAsync(owner.GetAsync($"/api/work-items/{b.Item}"));
        Assert.Equal("VerifiedMerge", Str(item, "completionMethod"));
        Assert.False(item.TryGetProperty("completionRecord", out _));
    }

    [Fact]
    public async Task Damaged_rows_leave_the_map_readable_and_name_the_work_item_that_cannot_be_read()
    {
        // Its own host and database: it writes unreadable values, which must not reach the tests that share the class fixture.
        var shared = _f;
        _f = new ApiFixture();
        await _f.InitializeAsync();
        try { await DamagedRowsAsync(); }
        finally { await _f.DisposeAsync(); _f = shared; }
    }

    private async Task DamagedRowsAsync()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        await using (var db = await Db())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE \"DevelopmentNode\" SET \"CreatedAt\" = 'garbage' WHERE \"Id\" = {b.Feature}");
            await db.Database.ExecuteSqlAsync($"UPDATE \"Blocker\" SET \"CreatedAt\" = 'garbage' WHERE \"Id\" = {b.Blocker}");
            await db.Database.ExecuteSqlAsync($"UPDATE \"WorkItem\" SET \"CreatedAt\" = 'garbage' WHERE \"Id\" = {b.Item}");
        }

        var nodes = Nodes(await OkAsync(owner.GetAsync($"/api/projects/{b.Project}/map")));
        Assert.Equal(6, nodes.Count);
        Assert.NotEmpty(nodes[b.Feature].GetProperty("problems").EnumerateArray());
        var detail = await OkAsync(owner.GetAsync($"/api/nodes/{b.Task}"));
        Assert.Empty(detail.GetProperty("workItems").EnumerateArray());
        Assert.Equal(b.Item, detail.GetProperty("unreadableWorkItems")[0].GetString());
        var evidence = await OkAsync(owner.GetAsync($"/api/nodes/{b.Task}/evidence"));
        Assert.Contains(evidence.GetProperty("records").EnumerateArray(), r => Str(r, "type") == "work_item_created");
    }

    [Fact]
    public async Task Node_detail_shows_inherited_blockers_and_work_with_its_agent_tasks()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        await using (var db = await Db())
        {
            db.Tasks.Add(new AgentTask { WorkItemId = b.Item, AgentId = "gone", Kind = TaskKind.Developer, Prompt = "secret prompt text" });
            await db.SaveChangesAsync();
        }

        var detail = await OkAsync(owner.GetAsync($"/api/nodes/{b.Task}"));

        Assert.Equal("task", Str(detail.GetProperty("node"), "name"));
        Assert.Equal(b.Capability, Str(detail.GetProperty("blockers")[0], "nodeId"));
        var work = detail.GetProperty("workItems")[0];
        Assert.Equal(b.Item, Id(work));
        Assert.Equal("Developer", Str(work.GetProperty("agentTasks")[0], "kind"));
        Assert.DoesNotContain("secret prompt text", detail.GetRawText());
    }

    [Fact]
    public async Task Evidence_is_tied_to_a_node_by_ids_and_stored_links_only_and_pages()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        var other = await BuildAsync(owner);
        await using (var db = await Db())
        {
            db.Add(new BlockerEvidence { BlockerId = b.Blocker, EvidenceId = 999_999 });
            await db.SaveChangesAsync();
        }

        var own = await OkAsync(owner.GetAsync($"/api/nodes/{b.Task}/evidence"));
        var records = own.GetProperty("records").EnumerateArray().ToList();
        var types = records.Select(r => Str(r, "type")!).Order().ToList();
        Assert.Equal(["graph.dependency_added", "graph.node_added", "work_item_created"], types);
        Assert.All(records, r => Assert.Equal((b.Task, "Chain"), (Str(r, "nodeId"), Str(r, "anchor"))));

        var deep = await OkAsync(owner.GetAsync($"/api/nodes/{b.Module}/evidence?includeChildren=true&take=200"));
        var all = deep.GetProperty("records").EnumerateArray().ToList();
        Assert.Contains(all, r => Str(r, "type") == "graph.blocker_opened" && Str(r, "nodeId") == b.Capability);
        Assert.DoesNotContain(all, r => Str(r, "nodeId") == other.Task);
        Assert.Equal(all.Count, all.Select(r => r.GetProperty("id").GetInt64()).Distinct().Count());

        // The same records, two at a time.
        var paged = new List<long>();
        long? before = null;
        do
        {
            var page = await OkAsync(owner.GetAsync($"/api/nodes/{b.Module}/evidence?includeChildren=true&take=2" + (before == null ? "" : $"&before={before}")));
            paged.AddRange(page.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()));
            before = page.GetProperty("next").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next").GetInt64();
        } while (before != null);
        Assert.Equal(all.Select(r => r.GetProperty("id").GetInt64()), paged);

        var cited = await OkAsync(owner.GetAsync($"/api/nodes/{b.Capability}/evidence"));
        var missing = Assert.Single(cited.GetProperty("unresolved").EnumerateArray());
        Assert.Equal(("missing", 999_999), (Str(missing, "reason"), missing.GetProperty("subjectId").GetInt64()));
    }

    [Fact]
    public async Task A_record_and_a_stored_link_that_disagree_are_reported_and_not_attributed()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        await using (var db = await Db())
        {
            (await db.Set<WorkItem>().SingleAsync(w => w.Id == b.Item)).NodeId = b.Next;   // the record says b.Task
            await db.SaveChangesAsync();
        }

        foreach (var node in new[] { b.Next, b.Task })
        {
            var page = await OkAsync(owner.GetAsync($"/api/nodes/{node}/evidence"));
            Assert.DoesNotContain(page.GetProperty("records").EnumerateArray(), r => Str(r, "type") == "work_item_created");
            Assert.Equal("conflict", Str(Assert.Single(page.GetProperty("unresolved").EnumerateArray()), "reason"));
        }
    }

    [Fact]
    public async Task A_read_token_may_read_the_map_reading_changes_nothing_and_no_sign_in_is_refused()
    {
        using var owner = _f.Client();
        var b = await BuildAsync(owner);
        var secret = Str(await OkAsync(owner.PostAsJsonAsync("/api/access-tokens", new { name = "m" + Guid.NewGuid().ToString("N")[..6], scopes = new[] { "read" }, expiresInDays = 1 })), "secret");
        using var reader = _f.Client(auth: false);
        reader.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        using var nobody = _f.Client(auth: false);

        async Task<string> StoredAsync()
        {
            await using var db = await Db();
            return JsonSerializer.Serialize(new
            {
                nodes = await db.Set<DevelopmentNode>().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                items = await db.Set<WorkItem>().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                blockers = await db.Set<Blocker>().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                graph = await db.Evidence.AsNoTracking().Where(e => !e.Type.StartsWith("access_token.")).CountAsync(),
            });
        }
        var before = await StoredAsync();
        foreach (var url in new[] { $"/api/projects/{b.Project}/map", $"/api/nodes/{b.Task}", $"/api/nodes/{b.Module}/evidence?includeChildren=true", $"/api/nodes/{b.Task}/impact" })
        {
            Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync(url)).StatusCode);
            var written = await reader.PostAsJsonAsync(url.Split('?')[0], new { });
            Assert.False(written.IsSuccessStatusCode);
        }
        Assert.Equal(before, await StoredAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/api/projects/nothing/map")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/api/nodes/nothing")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/api/nodes/nothing/evidence")).StatusCode);
    }
}
