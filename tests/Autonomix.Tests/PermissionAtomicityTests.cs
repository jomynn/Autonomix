using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Gateway;
using Autonomix.Platform.Mcp;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Tools;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// Work order 4, item 1: a change of permission is stored together with its record or not at all. Reproduced at 37ab089 through the API: with
/// evidence writes failing, token creation, token revocation and an agent update (removing write_file from the tools that need approval) each
/// answered 500 and the change stayed stored. Here the record's insert is made to fail (a SQLite trigger) and nothing may be stored.
/// </summary>
public class PermissionApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public PermissionApiTests(ApiFixture f) => _f = f;

    private Task Sql(string sql) => Task.Run(async () =>
    {
        await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    });

    private Task Break(string name, params string[] types) =>
        Sql($"CREATE TRIGGER {name} BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" IN ({string.Join(",", types.Select(t => $"'{t}'"))}) BEGIN SELECT RAISE(ABORT, 'no'); END");

    private Task Repair(string name) => Sql($"DROP TRIGGER {name}");

    private async Task<long> RecordsAsync(string type)
    {
        await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.LongCountAsync(e => e.Type == type);
    }

    private async Task<List<AccessToken>> TokensAsync() => await _f.App.Services.GetRequiredService<AccessTokenService>().ListAsync();

    [Fact]
    public async Task A_token_is_not_created_when_its_record_cannot_be_written_and_no_secret_is_returned()
    {
        var owner = _f.Client();
        var before = (await TokensAsync()).Count;
        await Break("no_tok_create", "access_token.created");
        try
        {
            var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name = "atomic", scopes = new[] { "read" }, expiresInDays = 3 });
            Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
            Assert.DoesNotContain("amx_pat_", await res.Content.ReadAsStringAsync());
            Assert.Equal(before, (await TokensAsync()).Count);
        }
        finally { await Repair("no_tok_create"); }
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/access-tokens", new { name = "atomic", scopes = new[] { "read" }, expiresInDays = 3 })).StatusCode);
    }

    [Fact]
    public async Task A_revocation_whose_evidence_record_fails_is_still_stored_and_reported_as_partial_then_the_record_is_written_once()
    {
        var owner = _f.Client();
        var created = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/access-tokens", new { name = "to revoke", scopes = new[] { "read" }, expiresInDays = 3 })).Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("token").GetProperty("id").GetString()!;
        var secret = created.GetProperty("secret").GetString()!;
        var pat = _f.Client(auth: false); pat.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/agents")).StatusCode);
        var records = await RecordsAsync("access_token.revoked");

        await Break("no_tok_revoke", "access_token.revoked");
        try
        {
            var res = await owner.DeleteAsync("/api/access-tokens/" + id);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);                          // the revocation itself does not depend on evidence
            Assert.Contains("\"evidenceRecorded\":false", body);
            Assert.DoesNotContain(secret, body);
            Assert.NotNull((await TokensAsync()).Single(t => t.Id == id).RevokedAt);  // durable state is stored
            Assert.Equal(records, await RecordsAsync("access_token.revoked"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);
        }
        finally { await Repair("no_tok_revoke"); }

        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);   // repeated: writes the missing record
        Assert.Equal(records + 1, await RecordsAsync("access_token.revoked"));
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);   // and only once
        Assert.Equal(records + 1, await RecordsAsync("access_token.revoked"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);
    }

    private static object AgentBody(string name, string[] approval) => new
    {
        name, role = "General", model = "qwen2.5:7b", instructions = "x",
        grants = new { tools = new[] { "read_file", "write_file" }, runProfiles = Array.Empty<string>(), approvalRequired = approval },
    };

    [Fact]
    public async Task An_agent_update_that_removes_an_approval_rule_is_not_stored_without_its_record()
    {
        var owner = _f.Client();
        var created = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/agents", AgentBody("atomic-agent", ["write_file"]))).Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("id").GetString()!;
        var updates = await RecordsAsync("agent_updated");

        await Break("no_agent_upd", "agent_updated");
        try
        {
            var res = await owner.PutAsJsonAsync("/api/agents/" + id, AgentBody("atomic-agent", []));
            Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        }
        finally { await Repair("no_agent_upd"); }

        var stored = await _f.App.Services.GetRequiredService<AgentService>().GetAsync(id);
        Assert.Equal(["write_file"], stored!.GetGrants().ApprovalRequired);      // still needs approval
        Assert.Equal(updates, await RecordsAsync("agent_updated"));

        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync("/api/agents/" + id, AgentBody("atomic-agent", []))).StatusCode);
        Assert.Empty((await _f.App.Services.GetRequiredService<AgentService>().GetAsync(id))!.GetGrants().ApprovalRequired);
        Assert.Equal(updates + 1, await RecordsAsync("agent_updated"));
    }

    [Fact]
    public async Task An_agent_is_not_created_without_its_record()
    {
        var owner = _f.Client();
        await Break("no_agent_new", "agent_created");
        try { Assert.Equal(HttpStatusCode.InternalServerError, (await owner.PostAsJsonAsync("/api/agents", AgentBody("never-stored", []))).StatusCode); }
        finally { await Repair("no_agent_new"); }
        Assert.Null(await _f.App.Services.GetRequiredService<AgentService>().GetByNameAsync("never-stored"));
    }
}

public class PermissionServiceTests
{
    private const string Tool = "mcp__docs__search";

    private static TestHost Host(FakeMcpServer server) => new(o => { o.Mcp.Enabled = true; o.McpGateway.Enabled = true; }, s =>
    {
        s.AddSingleton<Autonomix.Platform.Providers.IModelProvider>(new FakeProvider().Say("ok"));
        s.AddSingleton<IMcpSessionFactory>(new FakeMcpFactory(server));
    });

    private static McpServerInput Docs() => new("docs", "doc search", "local/docs-mcp:1", ["node", "server.js"], new() { ["LOG_LEVEL"] = "warn" });

    private static async Task Sql(TestHost h, string sql)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }

    private static Task Break(TestHost h, params string[] types) =>
        Sql(h, $"CREATE TRIGGER no_rec BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" IN ({string.Join(",", types.Select(t => $"'{t}'"))}) BEGIN SELECT RAISE(ABORT, 'no'); END");

    private static Task Repair(TestHost h) => Sql(h, "DROP TRIGGER no_rec");

    private static async Task<long> CountAsync(TestHost h, string type)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.LongCountAsync(e => e.Type == type);
    }

    private static async Task<McpServer> StoredAsync(TestHost h, string id)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Set<McpServer>().AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private static async Task<McpServerView> ApprovedAsync(TestHost h)
    {
        var mcp = h.Get<McpService>();
        var s = await mcp.CreateAsync(Docs());
        var probe = await mcp.ProbeAsync(s.Id);
        return await mcp.ApproveAsync(s.Id, probe.Manifest.Sha, probe.ImageId);
    }

    [Fact]
    public async Task Registering_a_server_is_not_stored_without_its_record()
    {
        using var h = Host(new FakeMcpServer());
        await Break(h, "mcp_server_registered");
        await Assert.ThrowsAnyAsync<Exception>(() => h.Get<McpService>().CreateAsync(Docs()));
        Assert.Empty(await h.Get<McpService>().ListAsync());
        await Repair(h);
        await h.Get<McpService>().CreateAsync(Docs());
        Assert.Equal(1, await CountAsync(h, "mcp_server_registered"));
    }

    [Fact]
    public async Task An_approval_is_not_stored_without_its_record_and_pins_nothing()
    {
        using var h = Host(new FakeMcpServer());
        var mcp = h.Get<McpService>();
        var s = await mcp.CreateAsync(Docs());
        var probe = await mcp.ProbeAsync(s.Id);
        await Break(h, "mcp_server_approved");

        await Assert.ThrowsAnyAsync<Exception>(() => mcp.ApproveAsync(s.Id, probe.Manifest.Sha, probe.ImageId));

        Assert.Equal(McpServerStatus.Pending, (await StoredAsync(h, s.Id)).Status);
        Assert.Empty(mcp.Catalog);
        await Repair(h);
        await mcp.ApproveAsync(s.Id, probe.Manifest.Sha, probe.ImageId);
        Assert.Single(mcp.Catalog);
        Assert.Equal(1, await CountAsync(h, "mcp_server_approved"));
    }

    [Fact]
    public async Task A_tool_update_is_not_stored_without_its_record()
    {
        using var h = Host(new FakeMcpServer());
        var v = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        await Break(h, "mcp_tool_updated");

        await Assert.ThrowsAnyAsync<Exception>(() => mcp.UpdateToolAsync(v.Tools.Single().Id, McpRisk.Read, true));

        Assert.False(mcp.Catalog[Tool].Pin.AutoAllow);
        await using (var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            Assert.False((await db.Set<McpToolPin>().AsNoTracking().SingleAsync()).AutoAllow);
    }

    [Fact]
    public async Task A_disable_that_cannot_be_recorded_blocks_the_server_here_is_not_stored_and_is_reported_as_not_done()
    {
        using var h = Host(new FakeMcpServer());
        var v = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        await Break(h, "mcp_server_disabled");

        var e = await Assert.ThrowsAsync<ChangeNotStoredException>(() => mcp.DisableAsync(v.Server.Id));

        Assert.Contains("NOT disabled", e.Message);
        Assert.Equal(McpServerStatus.Approved, (await StoredAsync(h, v.Server.Id)).Status);        // nothing stored
        Assert.Equal(McpServerStatus.Disabled, mcp.Catalog[Tool].Server.Status);                  // but blocked in memory
        Assert.NotNull(h.Get<ToolRegistry>().Find(Tool) is IExternalTool x ? x.BlockedReason : "blocked");
        await Repair(h);
        await mcp.DisableAsync(v.Server.Id);
        Assert.Equal(McpServerStatus.Disabled, (await StoredAsync(h, v.Server.Id)).Status);
        Assert.Equal(1, await CountAsync(h, "mcp_server_disabled"));
    }

    [Fact]
    public async Task A_delete_that_cannot_be_recorded_keeps_the_row_blocks_the_server_and_says_it_was_not_deleted()
    {
        using var h = Host(new FakeMcpServer());
        var v = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        await Break(h, "mcp_server_deleted");

        var e = await Assert.ThrowsAsync<ChangeNotStoredException>(() => mcp.DeleteAsync(v.Server.Id));

        Assert.Contains("NOT deleted", e.Message);
        Assert.NotNull(await mcp.GetAsync(v.Server.Id));
        Assert.Equal(McpServerStatus.Disabled, mcp.Catalog[Tool].Server.Status);
        await Repair(h);
        Assert.True(await mcp.DeleteAsync(v.Server.Id));
        Assert.Null(await mcp.GetAsync(v.Server.Id));
        Assert.Empty(mcp.Catalog);
    }

    [Fact]
    public async Task A_drifted_server_stays_blocked_in_memory_even_when_the_drift_cannot_be_recorded()
    {
        var server = new FakeMcpServer();
        using var h = Host(server);
        var v = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        server.Tools.Add(new("extra", "A new tool.", System.Text.Json.Nodes.JsonNode.Parse("""{"type":"object"}""")!.AsObject()));
        await Break(h, "mcp_drift");

        var startsBefore = server.Starts;
        var entry = mcp.Catalog[Tool];
        var e = await Assert.ThrowsAsync<McpException>(() => mcp.CallAsync(entry, JsonDocument.Parse("{\"query\":\"q\"}").RootElement, TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Contains("off", e.Message);
        Assert.Contains("could not be recorded", e.Message);
        Assert.Equal(McpServerStatus.Drifted, mcp.Catalog[Tool].Server.Status);                   // blocked in memory
        Assert.Equal(McpServerStatus.Approved, (await StoredAsync(h, v.Server.Id)).Status);       // not stored without its record
        Assert.Equal(0, await CountAsync(h, "mcp_drift"));
        var again = await Assert.ThrowsAsync<McpException>(() => mcp.CallAsync(entry, JsonDocument.Parse("{\"query\":\"q\"}").RootElement, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Contains("changed or turned off", again.Message);                                  // later calls are refused before the server is started
        Assert.Equal(startsBefore + 1, server.Starts);                                            // the drifted server was started once, not again
    }

    [Fact]
    public async Task A_drift_that_can_be_recorded_is_stored_with_its_record()
    {
        var server = new FakeMcpServer();
        using var h = Host(server);
        var v = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        server.ImageId = "sha256:bbb";
        await Assert.ThrowsAsync<McpException>(() => mcp.CallAsync(mcp.Catalog[Tool], JsonDocument.Parse("{\"query\":\"q\"}").RootElement, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(McpServerStatus.Drifted, (await StoredAsync(h, v.Server.Id)).Status);
        Assert.Equal(1, await CountAsync(h, "mcp_drift"));
    }

    // ---------- the gateway ----------

    private static async Task<AgentProfile> AgentAsync(TestHost h)
    {
        var (a, _) = await h.AddAgentAndWorkspaceAsync();
        return a;
    }

    [Fact]
    public async Task Publishing_updating_and_unpublishing_are_each_stored_with_their_record_or_not_at_all()
    {
        using var h = Host(new FakeMcpServer());
        var a = await AgentAsync(h);
        var gw = h.Get<McpGatewayService>();

        await Break(h, "mcp_gateway.published");
        await Assert.ThrowsAnyAsync<Exception>(() => gw.PublishAsync(new("keeper", "NPC", a.Id)));
        Assert.Empty(await gw.ListAsync());
        await Repair(h);
        var p = await gw.PublishAsync(new("keeper", "NPC", a.Id));

        await Break(h, "mcp_gateway.updated");
        await Assert.ThrowsAnyAsync<Exception>(() => gw.UpdateAsync(p.Id, new("keeper", "changed", a.Id)));
        Assert.Equal("NPC", (await gw.ListAsync()).Single().Description);
        await Repair(h);

        await Break(h, "mcp_gateway.unpublished");
        var e = await Assert.ThrowsAsync<ChangeNotStoredException>(() => gw.DeleteAsync(p.Id));
        Assert.Contains("NOT unpublished", e.Message);
        Assert.Single(await gw.ListAsync());                      // the row is still stored
        Assert.Empty(await gw.VisibleToolsAsync());                // but it is hidden and refused here
        await Assert.ThrowsAnyAsync<FileNotFoundException>(() => gw.CallAsync("keeper", "hi", new("tok", "client")));
        await Repair(h);

        await gw.DeleteAsync(p.Id);
        Assert.Empty(await gw.ListAsync());
        Assert.Equal(1, await CountAsync(h, "mcp_gateway.unpublished"));
    }
}
