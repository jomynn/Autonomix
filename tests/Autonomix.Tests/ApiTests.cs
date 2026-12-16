using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Autonomix.Tests;

public sealed class ApiFixture : IAsyncLifetime
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "autonomix-api-" + Guid.NewGuid().ToString("N"));
    public WebApplication App { get; private set; } = null!;
    public string Base { get; private set; } = "";
    public string Token { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var port = FreePort();
        App = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", DataDir, "--environment", "Production"]);
        await ApiApp.InitialiseAsync(App);
        await App.StartAsync();
        Base = $"http://127.0.0.1:{port}";
        Token = File.ReadAllText(Path.Combine(DataDir, ApiApp.TokenFileName)).Trim();
    }

    public async Task DisposeAsync() { await App.StopAsync(); await App.DisposeAsync(); try { Directory.Delete(DataDir, true); } catch { } }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    public HttpClient Client(bool auth = true)
    {
        var c = new HttpClient { BaseAddress = new Uri(Base) };
        if (auth) c.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        return c;
    }
}

public class ApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public ApiTests(ApiFixture f) => _f = f;

    [Fact]
    public async Task MCP_routes_need_the_Owner_token_and_refuse_while_MCP_is_off()
    {
        using var anon = _f.Client(auth: false);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/mcp/servers")).StatusCode);

        using var c = _f.Client();
        var list = await c.GetAsync("/api/mcp/servers");
        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
        Assert.Contains("turned off", await list.Content.ReadAsStringAsync());
        var create = await c.PostAsJsonAsync("/api/mcp/servers", new { name = "docs", image = "local/docs-mcp:1" });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);

        var tools = await c.GetFromJsonAsync<JsonElement>("/api/tools");
        Assert.DoesNotContain(tools.EnumerateArray(), t => t.GetProperty("name").GetString()!.StartsWith("mcp__"));
    }

    [Fact]
    public async Task Wiki_routes_refuse_while_the_wiki_is_off_and_its_tools_are_not_offered()
    {
        using var c = _f.Client();
        var agents = await c.GetFromJsonAsync<JsonElement>("/api/agents");
        var id = agents[0].GetProperty("id").GetString();
        var list = await c.GetAsync($"/api/agents/{id}/wiki");
        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
        Assert.Contains("turned off", await list.Content.ReadAsStringAsync());
        var write = await c.PutAsJsonAsync($"/api/agents/{id}/wiki", new { path = "a", title = "a", content = "a" });
        Assert.Equal(HttpStatusCode.BadRequest, write.StatusCode);
        var tools = await c.GetFromJsonAsync<JsonElement>("/api/tools");
        Assert.DoesNotContain(tools.EnumerateArray(), t => t.GetProperty("name").GetString()!.StartsWith("wiki_"));
    }

    [Fact]
    public async Task Monitor_lists_agents_without_prompts_or_instructions()
    {
        using var c = _f.Client();
        var res = await c.GetAsync("/api/monitor");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var text = await res.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(text).RootElement;
        Assert.True(doc.GetProperty("agents").GetArrayLength() >= 1);
        Assert.Equal(0, doc.GetProperty("pendingApprovals").GetInt32());
        Assert.DoesNotContain("instructions", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("prompt", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Page_addresses_serve_the_app_and_unknown_api_paths_are_404_json()
    {
        using var c = _f.Client();
        var api = await c.GetAsync("/api/no-such-thing");
        Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        Assert.Contains("no such API endpoint", await api.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.Client(auth: false).GetAsync("/api/no-such-thing")).StatusCode);   // still behind the token
        var web = Path.Combine(_f.App.Environment.ContentRootPath, "wwwroot");
        if (!Directory.Exists(web)) return;                                   // UI not built in this checkout
        using var anon = _f.Client(auth: false);
        foreach (var path in new[] { "/developer/abc123", "/agents/new", "/dashboard?period=24h", "/evidence?task=x" })
        {
            var res = await anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("<div id=\"root\"", await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Token_file_is_private_and_the_API_needs_it()
    {
        var mode = File.GetUnixFileMode(Path.Combine(_f.DataDir, ApiApp.TokenFileName));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);

        using var anon = _f.Client(auth: false);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/health")).StatusCode);
        foreach (var path in new[] { "/api/agents", "/api/approvals", "/api/evidence", "/api/work-items", "/api/settings", "/api/status", "/api/monitor" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);

        using var wrong = _f.Client(auth: false);
        wrong.DefaultRequestHeaders.Authorization = new("Bearer", "not-the-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/agents")).StatusCode);
        // the token is not accepted in the query string for REST calls
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/agents?access_token=" + _f.Token)).StatusCode);

        using var ok = _f.Client();
        Assert.Equal(HttpStatusCode.OK, (await ok.GetAsync("/api/agents")).StatusCode);
    }

    [Fact]
    public async Task Unexpected_host_and_foreign_origin_are_refused_even_with_the_token()
    {
        using var c = _f.Client();
        var r1 = new HttpRequestMessage(HttpMethod.Get, "/api/agents"); r1.Headers.Host = "evil.example";
        Assert.Equal((HttpStatusCode)421, (await c.SendAsync(r1)).StatusCode);

        foreach (var origin in new[] { "http://evil.example", "https://127.0.0.1", "http://127.0.0.1:9", "http://localhost.evil.example" })
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/api/approvals/x/decide") { Content = JsonContent.Create(new { approve = true }) };
            r.Headers.Add("Origin", origin);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(r)).StatusCode);
        }
        var same = new HttpRequestMessage(HttpMethod.Get, "/api/agents"); same.Headers.Add("Origin", _f.Base);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(same)).StatusCode);
    }

    [Fact]
    public void The_API_refuses_to_listen_on_a_non_loopback_address()
    {
        var e = Assert.Throws<InvalidOperationException>(() => ApiApp.Build(["--urls", "http://0.0.0.0:5999", "--Autonomix:DataDir", Path.Combine(Path.GetTempPath(), "ax-x-" + Guid.NewGuid().ToString("N"))]));
        Assert.Contains("loopback", e.Message);
    }

    [Theory]
    [InlineData("Unrecognized")]
    [InlineData(99)]
    public async Task An_agent_cannot_be_saved_with_a_role_that_is_not_one(object role)
    {
        using var c = _f.Client();
        var r = await c.PostAsJsonAsync("/api/agents", new { name = "Odd", role, model = "qwen2.5:7b", instructions = "x", grants = new { tools = Array.Empty<string>(), runProfiles = Array.Empty<string>(), approvalRequired = Array.Empty<string>() } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("unknown role", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Default_agents_are_seeded_and_role_ceilings_are_enforced_on_save()
    {
        using var c = _f.Client();
        var agents = await c.GetFromJsonAsync<JsonElement>("/api/agents");
        var names = agents.EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToHashSet();
        Assert.Superset(new HashSet<string?> { "Assistant", "Developer", "Reviewer" }, names);

        var tools = await c.GetFromJsonAsync<JsonElement>("/api/tools");
        var write = tools.EnumerateArray().First(t => t.GetProperty("name").GetString() == "write_file").GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToList();
        Assert.DoesNotContain("Reviewer", write);
        Assert.Contains("Developer", write);

        var reviewer = agents.EnumerateArray().First(a => a.GetProperty("name").GetString() == "Reviewer");
        var body = new
        {
            name = "Reviewer", role = "Reviewer", model = "qwen2.5:7b", instructions = "x",
            grants = new { tools = new[] { "list_files", "write_file" }, runProfiles = Array.Empty<string>(), approvalRequired = Array.Empty<string>() },
        };
        var r = await c.PutAsJsonAsync("/api/agents/" + reviewer.GetProperty("id").GetString(), body);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("may not hold", await r.Content.ReadAsStringAsync());

        var cloud = await c.PostAsJsonAsync("/api/agents", new { name = "Cloudy", role = "General", model = "gpt-oss:120b-cloud", instructions = "x", grants = new { tools = Array.Empty<string>(), runProfiles = Array.Empty<string>(), approvalRequired = Array.Empty<string>() } });
        Assert.Equal(HttpStatusCode.BadRequest, cloud.StatusCode);
    }

    [Fact]
    public async Task Chat_tasks_cannot_target_repository_worktrees_and_unknown_things_are_clean_errors()
    {
        using var c = _f.Client();
        var agents = await c.GetFromJsonAsync<JsonElement>("/api/agents");
        var dev = agents.EnumerateArray().First(a => a.GetProperty("name").GetString() == "Developer").GetProperty("id").GetString();
        var ws = await (await c.PostAsJsonAsync("/api/workspaces", new { name = "play" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Sandbox", ws.GetProperty("kind").GetString());

        // a task for a missing workspace is a 400 with a message, not a 500
        var bad = await c.PostAsJsonAsync("/api/tasks", new { agentId = dev, workspaceId = "nope", prompt = "hi" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // listing the workspace root (no path) works; agents' own tools still require an explicit path
        var root = await c.GetAsync($"/api/workspaces/{ws.GetProperty("id").GetString()}/files");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/tasks/none")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/workspaces/none/files")).StatusCode);

        // path traversal through the file viewer is refused
        var wid = ws.GetProperty("id").GetString();
        var trav = await c.GetAsync($"/api/workspaces/{wid}/file?path=../../owner-token");
        Assert.Equal(HttpStatusCode.Forbidden, trav.StatusCode);
        Assert.DoesNotContain(_f.Token, await trav.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Settings_are_read_only_and_never_contain_the_token()
    {
        using var c = _f.Client();
        var text = await c.GetStringAsync("/api/settings");
        Assert.DoesNotContain(_f.Token, text);
        Assert.Contains("\"editable\":false", text.Replace(" ", ""));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await c.PutAsJsonAsync("/api/settings", new { })).StatusCode);

        var status = await c.GetFromJsonAsync<JsonElement>("/api/status");
        Assert.True(status.GetProperty("evidenceChain").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Approving_something_that_does_not_exist_decides_nothing()
    {
        using var c = _f.Client();
        var r = await c.PostAsJsonAsync("/api/approvals/nope/decide", new { approve = true });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.False((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("decided").GetBoolean());
    }

    [Fact]
    public async Task Teams_can_be_saved_through_the_API_and_wrong_roles_are_refused()
    {
        using var c = _f.Client();
        var agents = await c.GetFromJsonAsync<JsonElement>("/api/agents");
        string Id(string n) => agents.EnumerateArray().First(a => a.GetProperty("name").GetString() == n).GetProperty("id").GetString()!;

        var bad = await c.PostAsJsonAsync("/api/teams", new { name = "Bad", developerAgentId = Id("Reviewer"), reviewerAgentIds = new[] { Id("Reviewer") } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Developer agent is required", await bad.Content.ReadAsStringAsync());

        var ok = await c.PostAsJsonAsync("/api/teams", new { name = "Solo", description = "d", developerAgentId = Id("Developer"), reviewerAgentIds = new[] { Id("Reviewer") } });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var team = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single((await c.GetFromJsonAsync<JsonElement>("/api/teams")).EnumerateArray().Where(t => t.GetProperty("name").GetString() == "Solo"));

        var del = await c.DeleteAsync("/api/teams/" + team.GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.DeleteAsync("/api/teams/" + team.GetProperty("id").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.Client(false).GetAsync("/api/teams")).StatusCode);
    }

    [Fact]
    public async Task Model_check_refuses_cloud_models_without_calling_anything()
    {
        using var c = _f.Client();
        var r = await c.PostAsJsonAsync("/api/models/check", new { model = "glm-5.2:cloud" });
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(j.GetProperty("ok").GetBoolean());
        Assert.Contains("cloud", j.GetProperty("note").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/models/check", new { model = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.Client(false).PostAsJsonAsync("/api/models/check", new { model = "x" })).StatusCode);
    }

    [Fact]
    public async Task Insights_need_the_token_and_return_every_section()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.Client(false).GetAsync("/api/insights")).StatusCode);
        using var c = _f.Client();
        var m = await c.GetFromJsonAsync<JsonElement>("/api/insights?hours=24");
        foreach (var k in new[] { "totals", "daily", "models", "policy", "timelines", "queue", "alerts", "health" })
            Assert.True(m.TryGetProperty(k, out _), k);
        Assert.Equal(1, m.GetProperty("daily").GetArrayLength());
        // dates leave the API as UTC (with a Z), so a browser in any time zone reads them correctly
        Assert.EndsWith("Z", m.GetProperty("generatedAt").GetString());
    }
}

public class ListenAddressTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5199")]
    [InlineData("http://localhost:5199")]
    public void Loopback_is_always_allowed(string url) => ApiApp.RequireLoopbackUrls(url);

    [Theory]
    [InlineData("http://0.0.0.0:5199")]
    [InlineData("http://+:5199")]
    [InlineData("http://192.168.1.5:5199")]
    [InlineData("http://127.0.0.1:5199;http://0.0.0.0:5199")]
    public void All_interfaces_are_refused_unless_container_listen_is_on(string url) =>
        Assert.Throws<InvalidOperationException>(() => ApiApp.RequireLoopbackUrls(url));

    [Theory]
    [InlineData("http://0.0.0.0:5199")]
    [InlineData("http://+:5199")]
    public void Container_listen_allows_all_interfaces(string url) => ApiApp.RequireLoopbackUrls(url, allowAllInterfaces: true);

    [Fact]
    public void Container_listen_still_refuses_a_specific_public_address() =>
        Assert.Throws<InvalidOperationException>(() => ApiApp.RequireLoopbackUrls("http://192.168.1.5:5199", allowAllInterfaces: true));

}
