using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>NEXORA-DIM-01 verification: stored completion values, failed counts, provenance and read-only access, through the API.</summary>
public class NexoraVerificationApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public NexoraVerificationApiTests(ApiFixture f) => _f = f;

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private Task<AutonomixDb> Db() => _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    private async Task<string> ProjectAsync(HttpClient owner)
    {
        var profile = (await OkAsync(owner.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(_f.DataDir, "repos"), "v-" + Guid.NewGuid().ToString("N")[..8]);
        return Id(await OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "v", repoPath = repo, baseRef = "main", verifyProfile = profile })));
    }

    private static async Task<string> NodeAsync(HttpClient owner, string project, string type, string name, string? parent = null) =>
        Id(await OkAsync(owner.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = type, name, parentNodeId = parent })));

    private static async Task<string> ItemAsync(HttpClient owner, string project, string node) =>
        Id(await OkAsync(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "t", prompt = "p", writeRoots = new[] { "src" }, nodeId = node })));

    private async Task<Dictionary<string, JsonElement>> MapAsync(HttpClient owner, string project) =>
        (await OkAsync(owner.GetAsync($"/api/projects/{project}/map"))).GetProperty("nodes").EnumerateArray().ToDictionary(Id);

    // The values are SQL literals from this file. The column has TEXT affinity, so SQLite stores a number written to it as text: 0 and '0'
    // reach it as the same value, and no INTEGER or REAL is ever stored there. NULL and blobs do reach it as such. A BLOB holding exactly
    // the bytes of a valid name is not that name: only the storage type text counts (see BlobStorageTests).
    [Theory]
    [InlineData("'VerifiedMerge'", "VerifiedMerge")]
    [InlineData("'OwnerAttested'", "OwnerAttested")]
    [InlineData("NULL", "Unresolved")]
    [InlineData("''", "Unresolved")]
    [InlineData("'   '", "Unresolved")]
    [InlineData("0", "Unresolved")]
    [InlineData("1", "Unresolved")]
    [InlineData("2.5", "Unresolved")]
    [InlineData("'0'", "Unresolved")]
    [InlineData("'verifiedmerge'", "Unresolved")]
    [InlineData("'VERIFIEDMERGE'", "Unresolved")]
    [InlineData("'VerifiedMerge '", "Unresolved")]
    [InlineData("'Verified'", "Unresolved")]
    [InlineData("'Unresolved'", "Unresolved")]
    [InlineData("'{\"method\":\"VerifiedMerge\"}'", "Unresolved")]
    [InlineData("CAST('VerifiedMerge' AS BLOB)", "Unresolved")]
    [InlineData("CAST('OwnerAttested' AS BLOB)", "Unresolved")]
    [InlineData("X'00'", "Unresolved")]
    [InlineData("X'FFFE'", "Unresolved")]
    public async Task A_stored_completion_value_is_read_strictly_and_only_verified_unlocks(string literal, string expected)
    {
        using var owner = _f.Client();
        var project = await ProjectAsync(owner);
        var module = await NodeAsync(owner, project, "Module", "m");
        var first = await NodeAsync(owner, project, "Task", "first", module);
        var next = await NodeAsync(owner, project, "Task", "next");
        await OkAsync(owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = module, successorNodeId = next }));
        var item = await ItemAsync(owner, project, first);
        async Task<string> StoredAsync()
        {
            await using var db = await Db();
            return (await db.Database.SqlQuery<string>($"SELECT typeof(\"CompletionMethod\") || ':' || ifnull(hex(\"CompletionMethod\"), '') AS \"Value\" FROM \"WorkItem\" WHERE \"Id\" = {item}").ToListAsync()).Single();
        }
        await using (var db = await Db())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE \"WorkItem\" SET \"CompletedAt\" = {DateTime.UtcNow}, \"CompletedCommit\" = 'abc1234' WHERE \"Id\" = {item}");
#pragma warning disable EF1002 // the literal is one of this test's own constants
            await db.Database.ExecuteSqlRawAsync($"UPDATE \"WorkItem\" SET \"CompletionMethod\" = {literal.Replace("{", "{{").Replace("}", "}}")} WHERE \"Id\" = '{item}'");
#pragma warning restore EF1002
        }
        var before = await StoredAsync();

        var nodes = await MapAsync(owner, project);

        var verified = expected == "VerifiedMerge";
        Assert.Equal(expected, nodes[first].GetProperty("completionState").GetString());
        Assert.Equal(verified, nodes[first].GetProperty("unlockEligible").GetBoolean());
        Assert.Equal(verified, nodes[module].GetProperty("unlockEligible").GetBoolean());
        Assert.Equal(verified ? "Available" : "Locked", nodes[next].GetProperty("status").GetString());
        Assert.Equal(verified, nodes[next].GetProperty("canStart").GetBoolean());
        var counts = nodes[module].GetProperty("taskCounts");
        Assert.Equal((verified ? 1 : 0, expected == "OwnerAttested" ? 1 : 0, expected == "Unresolved" ? 1 : 0),
            (counts.GetProperty("verified").GetInt32(), counts.GetProperty("attested").GetInt32(), counts.GetProperty("unresolved").GetInt32()));
        Assert.Equal(before, await StoredAsync());
    }

    // A completion says what was merged only if it names a commit: 7 to 64 hexadecimal characters. Anything else, a BLOB included, is
    // Unresolved whatever the method says. The values are SQL literals from this file.
    [Theory]
    [InlineData("'abc1234'", "VerifiedMerge")]
    [InlineData("'ABCDEF1'", "VerifiedMerge")]
    [InlineData("'0123456789abcdef0123456789abcdef01234567'", "VerifiedMerge")]
    [InlineData("'0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'", "VerifiedMerge")]
    [InlineData("CAST('abc1234' AS BLOB)", "Unresolved")]
    [InlineData("'not-a-commit'", "Unresolved")]
    [InlineData("'abc123'", "Unresolved")]
    [InlineData("'abc123g'", "Unresolved")]
    [InlineData("'abc1234 '", "Unresolved")]
    [InlineData("'0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0'", "Unresolved")]
    [InlineData("'HEAD'", "Unresolved")]
    public async Task A_completion_names_a_commit_id_or_it_is_unresolved(string commitLiteral, string expected)
    {
        using var owner = _f.Client();
        var project = await ProjectAsync(owner);
        var module = await NodeAsync(owner, project, "Module", "m");
        var first = await NodeAsync(owner, project, "Task", "first", module);
        var next = await NodeAsync(owner, project, "Task", "next");
        await OkAsync(owner.PostAsJsonAsync("/api/dependencies", new { predecessorNodeId = module, successorNodeId = next }));
        var item = await ItemAsync(owner, project, first);
        async Task<string> StoredAsync()
        {
            await using var db = await Db();
            return (await db.Database.SqlQuery<string>($"SELECT typeof(\"CompletedCommit\") || ':' || ifnull(hex(\"CompletedCommit\"), '') AS \"Value\" FROM \"WorkItem\" WHERE \"Id\" = {item}").ToListAsync()).Single();
        }
        await using (var db = await Db())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE \"WorkItem\" SET \"CompletedAt\" = {DateTime.UtcNow}, \"CompletionMethod\" = 'VerifiedMerge' WHERE \"Id\" = {item}");
#pragma warning disable EF1002 // the literal is one of this test's own constants
            await db.Database.ExecuteSqlRawAsync($"UPDATE \"WorkItem\" SET \"CompletedCommit\" = {commitLiteral} WHERE \"Id\" = '{item}'");
#pragma warning restore EF1002
        }
        var before = await StoredAsync();

        var nodes = await MapAsync(owner, project);

        var verified = expected == "VerifiedMerge";
        Assert.Equal(expected, nodes[first].GetProperty("completionState").GetString());
        Assert.Equal(verified, nodes[first].GetProperty("unlockEligible").GetBoolean());
        Assert.Equal(verified ? "Available" : "Locked", nodes[next].GetProperty("status").GetString());
        Assert.Equal(verified, nodes[next].GetProperty("canStart").GetBoolean());
        Assert.Equal(before, await StoredAsync());   // nothing was rewritten
    }

    [Fact]
    public async Task Failed_descendants_reach_every_ancestor_through_blockers_and_deferred_ones_do_not_count()
    {
        using var owner = _f.Client();
        var project = await ProjectAsync(owner);
        var module = await NodeAsync(owner, project, "Module", "m");
        var capability = await NodeAsync(owner, project, "Feature", "c", module);
        var feature = await NodeAsync(owner, project, "SubFeature", "f", capability);
        var sub = await NodeAsync(owner, project, "SubFeatureItem", "s", feature);
        var parkedSub = await NodeAsync(owner, project, "SubFeatureItem", "parked", feature);
        var live = await NodeAsync(owner, project, "Task", "live", sub);
        var parked = await NodeAsync(owner, project, "Task", "parked task", parkedSub);
        var items = new[] { await ItemAsync(owner, project, live), await ItemAsync(owner, project, parked) };
        await using (var db = await Db())
        {
            foreach (var w in await db.Set<WorkItem>().Where(w => items.Contains(w.Id)).ToListAsync()) w.Status = WorkItemStatus.Failed;
            await db.SaveChangesAsync();
        }
        await OkAsync(owner.PutAsJsonAsync($"/api/nodes/{parkedSub}", new { deferred = true }));
        foreach (var blocked in new[] { module, sub })
            await OkAsync(owner.PostAsJsonAsync($"/api/nodes/{blocked}/blockers",
                new { category = "TechnicalConstraint", severity = "Low", description = "d", resolutionCriteria = "c" }));

        var nodes = await MapAsync(owner, project);

        foreach (var ancestor in new[] { module, capability, feature, sub })
        {
            var counts = nodes[ancestor].GetProperty("taskCounts");
            Assert.Equal(1, counts.GetProperty("failed").GetInt32());
            Assert.Equal("Blocked", nodes[ancestor].GetProperty("status").GetString());
        }
        Assert.Equal(1, nodes[module].GetProperty("taskCounts").GetProperty("deferred").GetInt32());
        Assert.Equal(1, nodes[module].GetProperty("taskCounts").GetProperty("total").GetInt32());
        Assert.Equal(0, nodes[parkedSub].GetProperty("taskCounts").GetProperty("failed").GetInt32());
        Assert.True(nodes[live].GetProperty("failed").GetBoolean());
        Assert.False(nodes[parked].GetProperty("failed").GetBoolean());
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task A_changed_or_removed_graph_record_fails_the_chain(string tamper)
    {
        // Its own server: this test breaks the evidence chain.
        var factory = new ApiFixture();
        await factory.InitializeAsync();
        try
        {
            using var owner = factory.Client();
            var profile = (await OkAsync(owner.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
            var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(factory.DataDir, "repos"), "chain");
            var project = Id(await OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "c", repoPath = repo, baseRef = "main", verifyProfile = profile })));
            var a = await NodeAsync(owner, project, "Task", "a");
            var b = await NodeAsync(owner, project, "Task", "b");
            Assert.True((await OkAsync(owner.GetAsync("/api/evidence/verify"))).GetProperty("ok").GetBoolean());
            var shown = (await OkAsync(owner.GetAsync($"/api/nodes/{a}/evidence"))).GetProperty("records")[0];
            Assert.Equal("Chain", shown.GetProperty("anchor").GetString());
            var id = shown.GetProperty("id").GetInt64();

            await using (var db = await factory.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            {
                var record = await db.Evidence.SingleAsync(r => r.Id == id);
                if (tamper == "edit") record.DataJson = record.DataJson.Replace(a, b);
                else db.Remove(record);
                await db.SaveChangesAsync();
            }

            Assert.False((await OkAsync(owner.GetAsync("/api/evidence/verify"))).GetProperty("ok").GetBoolean());
        }
        finally { await factory.DisposeAsync(); }
    }

    private async Task<string> EveryRowAsync()
    {
        await using var db = await Db();
        await db.Database.OpenConnectionAsync();
        var connection = db.Database.GetDbConnection();
        var tables = await db.Database.SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").ToListAsync();
        var all = new System.Text.StringBuilder();
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid";
            if (table is "BlockerEvidence") command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY 1, 2";
            await using var reader = await command.ExecuteReaderAsync();
            all.AppendLine(table);
            while (await reader.ReadAsync())
                all.AppendLine(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }
        return all.ToString();
    }

    [Fact]
    public async Task The_map_routes_are_get_only_and_reading_them_changes_no_table()
    {
        using var owner = _f.Client();
        var project = await ProjectAsync(owner);
        var task = await NodeAsync(owner, project, "Task", "t");
        await ItemAsync(owner, project, task);

        var routes = _f.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Path: "/" + e.RoutePattern.RawText!.Trim('/'), Methods: e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods))
            .Where(e => e.Path is "/api/projects/{id}/map" or "/api/nodes/{id}" or "/api/nodes/{id}/evidence" or "/api/nodes/{id}/impact" or "/api/evidence/verify").ToList();
        Assert.Equal(6, routes.Count);   // the four read routes the map uses, and the graph's node route with its two methods
        Assert.All(routes.Where(r => r.Path != "/api/nodes/{id}"), r => Assert.Equal(["GET"], r.Methods!));
        // /nodes/{id} also has the graph's own PUT (rename, defer). It is the Owner's write route, not the Map's.
        Assert.Equal(["GET", "PUT"], routes.Where(r => r.Path == "/api/nodes/{id}").SelectMany(r => r.Methods!).Order());

        var secret = (await OkAsync(owner.PostAsJsonAsync("/api/access-tokens", new { name = "r" + Guid.NewGuid().ToString("N")[..6], scopes = new[] { "read" }, expiresInDays = 1 }))).GetProperty("secret").GetString();
        var urls = new[] { $"/api/projects/{project}/map", $"/api/nodes/{task}", $"/api/nodes/{task}/evidence", $"/api/nodes/{task}/impact" };
        // The first read by a token records its use; take the picture after it.
        using var reader = _f.Client(auth: false);
        reader.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        await reader.GetAsync(urls[0]);
        var before = await EveryRowAsync();

        foreach (var url in urls) await OkAsync(owner.GetAsync(url));
        Assert.Equal(before, await EveryRowAsync());

        // This loop is a backstop only: the sign-in layer refuses a write by a read token before routing. The route check above is what
        // would catch a new write method on one of these paths.
        foreach (var url in urls)
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            {
                var response = await reader.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(new { name = "changed" }) });
                Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound,
                    $"{method} {url} -> {(int)response.StatusCode}");
            }
        Assert.Equal("t", (await OkAsync(owner.GetAsync($"/api/nodes/{task}"))).GetProperty("node").GetProperty("name").GetString());
    }
}
