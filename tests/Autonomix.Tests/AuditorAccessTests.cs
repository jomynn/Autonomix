using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autonomix.Api;
using Autonomix.Developer;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>ENH-004: what an audit:read token reaches, and what an audit records about itself.</summary>
public class AuditorAccessTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public AuditorAccessTests(ApiFixture f) => _f = f;

    private static readonly string[] AuditRoutes = ["GET /api/audits", "GET /api/audits/{workItemId}", "GET /api/nodes/{id}/export"];

    private async Task<HttpClient> TokenAsync(params string[] scopes)
    {
        var made = await _f.App.Services.GetRequiredService<AccessTokenService>().CreateAsync("t" + Guid.NewGuid().ToString("N")[..6], scopes, 1);
        _made.Add(made.Token.Id);
        var c = _f.Client(auth: false);
        c.DefaultRequestHeaders.Authorization = new("Bearer", made.Secret);
        return c;
    }

    private readonly List<string> _made = [];
    private async Task RevokeAllAsync() { foreach (var id in _made) await _f.App.Services.GetRequiredService<AccessTokenService>().RevokeAsync(id); }

    /// <summary>Every method and path the running application really serves, from its own route table.</summary>
    private List<(string Name, string Method, string Path)> Routes() =>
        _f.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Raw: "/" + e.RoutePattern.RawText!.Trim('/'), Methods: e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET", "POST"]))
            .Where(e => Regex.IsMatch(e.Raw, "^/(api|hub|mcp)(/|$)"))
            .SelectMany(e => (e.Methods.Count == 0 ? ["GET", "POST"] : e.Methods).Select(m => ($"{m} {e.Raw}", m, Regex.Replace(e.Raw, @"\{[^}:]+:int\}", "1") is var p ? Regex.Replace(p, @"\{[^}]+\}", "x") : "")))
            .ToList();

    [Fact]
    public async Task An_audit_token_reaches_the_audit_routes_and_gets_403_on_every_other_route_the_app_has()
    {
        try
        {
            using var auditor = await TokenAsync("audit:read");
            using var reader = await TokenAsync("read");
            var routes = Routes();
            Assert.True(routes.Count > 80, $"only {routes.Count} routes were found");
            Assert.All(AuditRoutes, a => Assert.Contains(routes, r => r.Name == a));
            foreach (var (name, method, path) in routes.Where(r => r.Path != "/api/health"))      // health needs no sign-in at all
            {
                var status = (await auditor.SendAsync(new HttpRequestMessage(new(method), path) { Content = method == "GET" ? null : JsonContent.Create(new { }) })).StatusCode;
                if (AuditRoutes.Contains(name)) Assert.True(status is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized), $"{name} -> {(int)status}");
                else Assert.True(status == HttpStatusCode.Forbidden, $"{name} -> {(int)status}");
                if (AuditRoutes.Contains(name)) Assert.True((await reader.GetAsync(path)).StatusCode == HttpStatusCode.Forbidden, name + " with a read token");
            }
            // a route nobody has written yet, and the audit paths with another method or more behind them
            foreach (var (m, p) in new[] { ("GET", "/api/some/future/route"), ("POST", "/api/audits"), ("DELETE", "/api/audits/x"), ("PUT", "/api/nodes/x/export"), ("HEAD", "/api/audits"),
                         ("GET", "/api/audits/x/more"), ("GET", "/api/auditsx"), ("GET", "/api/nodes/x"), ("GET", "/hub?id=1"), ("POST", "/hub/negotiate"), ("POST", "/mcp"), ("GET", "/mcp/x") })
                Assert.True((await auditor.SendAsync(new HttpRequestMessage(new(m), p))).StatusCode == HttpStatusCode.Forbidden, $"{m} {p}");
            // other spellings of the audit paths are not open to a read token
            foreach (var p in new[] { "/api/Audits", "/api/audits/", "/API/AUDITS/x", "/api/%61udits", "/api/audits/x/", "/api/audits/x/more" })
                Assert.True((await reader.GetAsync(p)).StatusCode == HttpStatusCode.Forbidden, p + " with a read token");
        }
        finally { await RevokeAllAsync(); }
    }

    [Theory]
    [InlineData("GET", "/api/audits", "audit:read")]
    [InlineData("GET", "/api/audits/abc", "audit:read")]
    [InlineData("GET", "/api/nodes/abc/export", "audit:read")]
    [InlineData("GET", "/api/Audits/abc/", "audit:read")]
    [InlineData("HEAD", "/api/audits", null)]
    [InlineData("POST", "/api/audits", null)]
    [InlineData("GET", "/api/audits/abc/more", null)]
    [InlineData("POST", "/api/nodes/abc/export", null)]
    [InlineData("GET", "/api/nodes/abc", "read")]
    [InlineData("GET", "/api/nodes/abc/evidence", "read")]
    public void Scope_map_of_the_audit_routes(string method, string path, string? scope) => Assert.Equal(scope, Security.RequiredScope(method, new PathString(path)));

    [Fact]
    public async Task The_audit_scope_is_refused_together_with_any_other()
    {
        using var owner = _f.Client();
        foreach (var other in AccessScopes.All)
        {
            var r = await owner.PostAsJsonAsync("/api/access-tokens", new { name = "both", scopes = new[] { "audit:read", other }, expiresInDays = 1 });
            Assert.True(r.StatusCode == HttpStatusCode.BadRequest, other);
            Assert.Contains("audit:read", await r.Content.ReadAsStringAsync());
        }
        var listed = await owner.GetFromJsonAsync<JsonElement>("/api/access-tokens");
        Assert.Contains("audit:read", listed.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain(listed.GetProperty("tokens").EnumerateArray(), t => t.GetProperty("name").GetString() == "both");
    }

    [Fact]
    public async Task A_stored_token_that_mixes_the_audit_scope_with_others_can_do_nothing()
    {
        try
        {
            using var c = await TokenAsync("read");
            var id = _made[^1];
            await using (var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            {
                (await db.Set<AccessToken>().SingleAsync(t => t.Id == id)).ScopesJson = "[\"read\",\"audit:read\"]";
                await db.SaveChangesAsync();
            }
            foreach (var p in new[] { "/api/audits", "/api/work-items" }) Assert.True((await c.GetAsync(p)).StatusCode == HttpStatusCode.Forbidden, p);
        }
        finally { await RevokeAllAsync(); }
    }

    private async Task<string> ItemAsync(HttpClient owner, string title)
    {
        async Task<JsonElement> Ok(Task<HttpResponseMessage> call) { var r = await call; var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t).RootElement.Clone(); }
        var profile = (await Ok(owner.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(_f.DataDir, "repos"), "aud-" + Guid.NewGuid().ToString("N")[..6]);
        var project = (await Ok(owner.PostAsJsonAsync("/api/projects", new { name = "aud", repoPath = repo, baseRef = "main", verifyProfile = profile }))).GetProperty("id").GetString();
        return (await Ok(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title, prompt = "secret prompt", writeRoots = new[] { "src" } }))).GetProperty("id").GetString()!;
    }

    private WorkItemService Work => _f.App.Services.GetRequiredService<WorkItemService>();

    private async Task ChangeAsync(string id, Action<WorkItem> change)
    {
        await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        change(await db.Set<WorkItem>().SingleAsync(w => w.Id == id));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_audit_records_who_asked_for_it_and_the_model_in_the_work_item_and_the_evidence()
    {
        try
        {
            using var owner = _f.Client();
            using var runner = await TokenAsync("work-items:run");
            var tokenId = _made[^1];
            using var auditor = await TokenAsync("audit:read");
            var item = await ItemAsync(owner, "who asked");
            await ChangeAsync(item, w => w.Status = WorkItemStatus.ReadyForOwner);

            // The audit fails here (nothing was verified, no local model): it is recorded all the same.
            Assert.True((await owner.PostAsync($"/api/work-items/{item}/audit", null)).IsSuccessStatusCode);
            Assert.True((await runner.PostAsync($"/api/work-items/{item}/audit", null)).IsSuccessStatusCode);

            var one = await auditor.GetFromJsonAsync<JsonElement>($"/api/audits/{item}");
            Assert.StartsWith("access-token ", one.GetProperty("requestedBy").GetString());
            Assert.Contains(tokenId, one.GetProperty("requestedBy").GetString());
            Assert.False(string.IsNullOrEmpty(one.GetProperty("model").GetString()));
            var history = one.GetProperty("history").EnumerateArray().ToList();
            Assert.Equal(2, history.Count);                  // newest first, each from its own evidence record
            Assert.Equal("owner", history[1].GetProperty("requestedBy").GetString());
            Assert.All(history, h => Assert.True(h.GetProperty("evidenceId").GetInt64() > 0 && h.GetProperty("model").GetString()!.Length > 0));
            var stored = JsonSerializer.Deserialize<AuditReport>((await Work.GetAsync(item))!.AuditJson!, JsonOpts.Default)!;
            Assert.Contains(tokenId, stored.RequestedBy);
        }
        finally { await RevokeAllAsync(); }
    }

    [Fact]
    public async Task A_token_name_that_looks_like_a_credential_is_masked_the_same_in_both_places()
    {
        using var owner = _f.Client();
        var made = await _f.App.Services.GetRequiredService<AccessTokenService>().CreateAsync("ci token=abcdef123456", ["work-items:run"], 1);
        _made.Add(made.Token.Id);
        try
        {
            using var runner = _f.Client(auth: false);
            runner.DefaultRequestHeaders.Authorization = new("Bearer", made.Secret);
            var item = await ItemAsync(owner, "masked name");
            await ChangeAsync(item, w => w.Status = WorkItemStatus.ReadyForOwner);
            Assert.True((await runner.PostAsync($"/api/work-items/{item}/audit", null)).IsSuccessStatusCode);
            var stored = JsonSerializer.Deserialize<AuditReport>((await Work.GetAsync(item))!.AuditJson!, JsonOpts.Default)!;
            var one = await owner.GetFromJsonAsync<JsonElement>($"/api/audits/{item}");
            // A difference would make every export of the node fail its own check.
            Assert.Equal(one.GetProperty("history")[0].GetProperty("requestedBy").GetString(), stored.RequestedBy);
            Assert.DoesNotContain("abcdef123456", stored.RequestedBy);
        }
        finally { await RevokeAllAsync(); }
    }

    [Fact]
    public async Task Audits_from_before_these_fields_are_shown_as_not_recorded_and_no_prompt_or_path_is_given()
    {
        using var owner = _f.Client();
        var item = await ItemAsync(owner, $"old one in {_f.DataDir}/x");
        const string old = """{"diffSha":"abc","passed":true,"checks":[{"name":"tests","status":"pass","summary":"ok","details":[]}],"model":"m1","ms":5,"at":"2026-12-05T10:00:00Z"}""";
        await ChangeAsync(item, w => { w.AuditJson = old; w.AuditPassed = true; w.AuditedDiffSha = "abc"; });
        await _f.App.Services.GetRequiredService<EvidenceService>().AppendAsync(EvidenceKind.Observed, "audit_passed", null, new { id = item, diffSha = "abc", model = "m1", checks = Array.Empty<object>() });

        var text = await owner.GetStringAsync("/api/audits");
        var row = JsonDocument.Parse(text).RootElement.GetProperty("audits").EnumerateArray().Single(a => a.GetProperty("workItemId").GetString() == item);
        Assert.Equal((true, "abc", "m1"), (row.GetProperty("passed").GetBoolean(), row.GetProperty("diffSha").GetString(), row.GetProperty("model").GetString()));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("requestedBy").ValueKind);
        var one = await owner.GetStringAsync($"/api/audits/{item}");
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(one).RootElement.GetProperty("history")[0].GetProperty("requestedBy").ValueKind);
        foreach (var t in new[] { text, one }) { Assert.DoesNotContain(_f.DataDir, t); Assert.DoesNotContain("secret prompt", t); }
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/api/audits/nothing")).StatusCode);
    }

    [Fact]
    public async Task An_audit_that_cannot_be_read_is_listed_as_unreadable_and_does_not_hide_the_others()
    {
        using var owner = _f.Client();
        var bad = await ItemAsync(owner, "damaged");
        var good = await ItemAsync(owner, "healthy");
        await ChangeAsync(bad, w => { w.AuditJson = "{broken"; w.AuditPassed = true; });
        await ChangeAsync(good, w => w.AuditJson = JsonSerializer.Serialize(new AuditReport("d", false, [], "m", 1, DateTime.UtcNow), JsonOpts.Default));
        try
        {
            var rows = (await owner.GetFromJsonAsync<JsonElement>("/api/audits")).GetProperty("audits").EnumerateArray().ToDictionary(a => a.GetProperty("workItemId").GetString()!);
            Assert.True(rows[bad].GetProperty("unreadable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, rows[bad].GetProperty("passed").ValueKind);      // never shown as passed
            Assert.False(rows[good].GetProperty("unreadable").GetBoolean());
        }
        finally { await ChangeAsync(bad, w => w.AuditJson = null); }
    }
}
