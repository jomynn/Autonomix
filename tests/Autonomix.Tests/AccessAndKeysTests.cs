using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

/// <summary>Personal access tokens (scoped, hashed, expiring) and provider keys stored encrypted in the data folder.</summary>
public class AccessAndKeysTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public AccessAndKeysTests(ApiFixture f) => _f = f;

    private async Task<(string Id, string Secret)> CreateAsync(HttpClient owner, string name, string[] scopes, int days = 7)
    {
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes, expiresInDays = days });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    private HttpClient As(string secret)
    {
        var c = _f.Client(auth: false);
        c.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        return c;
    }

    private async Task<string> EvidenceTextAsync()
    {
        var rows = await _f.App.Services.GetRequiredService<EvidenceService>().ListAsync(null, 500);
        return string.Join("\n", rows.Select(r => r.Type + " " + r.DataJson));
    }

    // ---------------------------------------------------------------- access tokens

    [Fact]
    public async Task A_read_token_reads_but_cannot_change_anything_or_reach_owner_only_routes()
    {
        using var owner = _f.Client();
        var (_, secret) = await CreateAsync(owner, "reader", [AccessScopes.Read]);
        Assert.StartsWith("amx_pat_", secret);
        using var pat = As(secret);

        foreach (var p in new[] { "/api/agents", "/api/work-items", "/api/evidence", "/api/insights", "/api/approvals" })
            Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync(p)).StatusCode);

        // owner-only, whatever the scopes
        foreach (var p in new[] { "/api/access-tokens", "/api/provider-keys" })
            Assert.Equal(HttpStatusCode.Forbidden, (await pat.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/approvals/x/decide", new { approve = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/work-items/x/owner-decision", new { accept = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/access-tokens", new { name = "escalate", scopes = new[] { "read" }, expiresInDays = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PutAsJsonAsync("/api/provider-keys/x", new { key = "abcdefghijkl" })).StatusCode);

        // in scope list but missing from this token
        var r = await pat.PostAsJsonAsync("/api/tasks", new { agentId = "x", workspaceId = "y", prompt = "z" });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("tasks:create", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_task_token_reaches_task_creation_and_its_use_is_recorded()
    {
        using var owner = _f.Client();
        var (id, secret) = await CreateAsync(owner, "ci-bot", [AccessScopes.TasksCreate]);
        using var pat = As(secret);
        var r = await pat.PostAsJsonAsync("/api/tasks", new { agentId = "nope", workspaceId = "nope", prompt = "hi" });
        Assert.NotEqual(HttpStatusCode.Unauthorized, r.StatusCode);       // passed the gate; the endpoint itself rejects the bad ids
        Assert.NotEqual(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.GetAsync("/api/agents")).StatusCode);   // no read scope
        var ev = await EvidenceTextAsync();
        Assert.Contains("access_token.used", ev);
        Assert.Contains(id, ev);
        Assert.DoesNotContain(secret, ev);
    }

    [Fact]
    public async Task The_secret_is_shown_once_stored_only_as_a_hash_and_revoking_ends_it()
    {
        using var owner = _f.Client();
        var (id, secret) = await CreateAsync(owner, "revoke-me", [AccessScopes.Read]);
        var list = await owner.GetStringAsync("/api/access-tokens");
        Assert.DoesNotContain(secret, list);
        Assert.DoesNotContain(AccessTokenService.HashOf(secret), list);
        Assert.DoesNotContain(secret, await EvidenceTextAsync());

        var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        await using (db)
        {
            var row = await db.Set<AccessToken>().SingleAsync(t => t.Id == id);
            Assert.Equal(AccessTokenService.HashOf(secret), row.Hash);
            Assert.False(row.Prefix.Length >= secret.Length);
        }

        using var pat = As(secret);
        Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);
        Assert.Contains("access_token.revoked", await EvidenceTextAsync());
    }

    [Fact]
    public async Task An_expired_or_altered_token_is_refused()
    {
        using var owner = _f.Client();
        var (id, secret) = await CreateAsync(owner, "short-lived", [AccessScopes.Read]);
        using (var altered = As(secret[..^1] + (secret[^1] == '0' ? '1' : '0')))
            Assert.Equal(HttpStatusCode.Unauthorized, (await altered.GetAsync("/api/agents")).StatusCode);

        await using (var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
        {
            var row = await db.Set<AccessToken>().SingleAsync(t => t.Id == id);
            row.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        using var pat = As(secret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);
    }

    [Theory]
    [InlineData("", new[] { "read" }, 7)]
    [InlineData("x", new string[0], 7)]
    [InlineData("x", new[] { "admin" }, 7)]
    [InlineData("x", new[] { "approvals:decide" }, 7)]
    [InlineData("x", new[] { "read" }, 0)]
    [InlineData("x", new[] { "read" }, 91)]
    public async Task Invalid_requests_are_refused(string name, string[] scopes, int days)
    {
        using var owner = _f.Client();
        var r = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes, expiresInDays = days });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task No_more_than_ten_tokens_are_active()
    {
        using var h = new TestHost();
        var s = h.Get<AccessTokenService>();
        for (var i = 0; i < AccessTokenService.MaxActive; i++) await s.CreateAsync("t" + i, [AccessScopes.Read], 1);
        await Assert.ThrowsAsync<AccessTokenException>(() => s.CreateAsync("one too many", [AccessScopes.Read], 1));
        var first = (await s.ListAsync()).First();
        await s.RevokeAsync(first.Id);
        await s.CreateAsync("after a revoke", [AccessScopes.Read], 1);
    }

    [Theory]
    [InlineData("GET", "/api/agents", "read")]
    [InlineData("HEAD", "/api/evidence", "read")]
    [InlineData("POST", "/hub/negotiate", "read")]
    [InlineData("POST", "/api/tasks", "tasks:create")]
    [InlineData("POST", "/api/tasks/abc123/cancel", "tasks:create")]
    [InlineData("POST", "/api/work-items", "tasks:create")]
    [InlineData("POST", "/api/work-items/abc/start", "work-items:run")]
    [InlineData("POST", "/api/work-items/abc/verify", "work-items:run")]
    [InlineData("POST", "/api/work-items/abc/review", "work-items:run")]
    [InlineData("POST", "/api/work-items/abc/owner-decision", null)]
    [InlineData("POST", "/api/approvals/abc/decide", null)]
    [InlineData("POST", "/api/agents", null)]
    [InlineData("PUT", "/api/agents/abc", null)]
    [InlineData("DELETE", "/api/teams/abc", null)]
    [InlineData("POST", "/api/models/check", null)]
    [InlineData("POST", "/api/schedules/abc/run", null)]
    [InlineData("GET", "/api/access-tokens", null)]
    [InlineData("GET", "/api/provider-keys", null)]
    [InlineData("GET", "/api/Access-Tokens", null)]
    [InlineData("POST", "/api/work-items/abc/start/../owner-decision", null)]
    public void Scope_map(string method, string path, string? scope) => Assert.Equal(scope, Security.RequiredScope(method, new PathString(path)));

    // ---------------------------------------------------------------- provider keys

    private static ProviderKeyStore Store(string dir) => new(Options.Create(new AutonomixOptions { DataDir = dir }));

    [Fact]
    public void Stored_keys_are_encrypted_private_and_bound_to_their_provider()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string key = "sk-test-PLAINTEXT-should-not-appear-1234";
            var s = Store(dir);
            s.Set("claude", key);
            Assert.Equal(key, s.Get("claude"));
            Assert.Equal(key, Store(dir).Get("claude"));                 // survives a restart
            Assert.Null(s.Get("gemini"));

            var file = Path.Combine(dir, "provider-keys.json");
            Assert.DoesNotContain("PLAINTEXT", File.ReadAllText(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "secrets.key")));
            Assert.Equal("…1234", s.List().Single().Hint);

            // an entry copied under another provider's name does not decrypt
            File.WriteAllText(file, File.ReadAllText(file).Replace("\"claude\"", "\"gemini\""));
            Assert.Contains("enter the key again", Assert.Throws<ProviderException>(() => s.Get("gemini")).Message);
            Assert.True(s.Remove("gemini"));

            // without the master key nothing is readable
            s.Set("claude", key);
            File.Delete(Path.Combine(dir, "secrets.key"));
            Assert.Null(s.Get("claude"));
            Assert.True(s.Remove("claude"));
            Assert.Empty(s.List());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private sealed class Capture : IHttpClientFactory
    {
        public readonly List<HttpRequestMessage> Requests = new();
        private sealed class H(Capture o) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            {
                o.Requests.Add(r);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") });
            }
        }
        public HttpClient CreateClient(string name) => new(new H(this));
    }

    [Fact]
    public async Task The_router_uses_a_stored_key_when_no_environment_variable_is_set_and_the_variable_wins_when_it_is()
    {
        using var h = new TestHost();
        var env = "AMX_TEST_STORED_KEY_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var o = new AutonomixOptions { DataDir = h.DataDir, AllowCloud = true, Providers = [new() { Name = "oa", BaseUrl = "https://api.example.com/v1", Cloud = true, ApiKeyEnv = env }] };
        var store = Store(h.DataDir);
        var cap = new Capture();
        var router = new ProviderRouter(null!, cap, Options.Create(o), h.Get<EvidenceService>(), store);
        var req = new ChatRequest("@oa/m", [new("user", "hi")], []);

        var e = await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(req, null, default));
        Assert.Contains("Access & keys", e.Message);
        Assert.Empty(cap.Requests);

        store.Set("oa", "stored-key-abcdef123456");
        await router.ChatAsync(req, null, default);
        Assert.Equal("stored-key-abcdef123456", cap.Requests[^1].Headers.Authorization!.Parameter);

        Environment.SetEnvironmentVariable(env, "env-key-zzzzzzzz9999");
        try
        {
            await router.ChatAsync(req, null, default);
            Assert.Equal("env-key-zzzzzzzz9999", cap.Requests[^1].Headers.Authorization!.Parameter);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }

        // a stored key does not open the cloud gate
        o.AllowCloud = false;
        var n = cap.Requests.Count;
        await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(req, null, default));
        Assert.Equal(n, cap.Requests.Count);
    }

    [Fact]
    public async Task Provider_key_API_is_write_only()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        await using var app = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", Path.Combine(_f.DataDir, "keys-app"), "--environment", "Production",
            "--Autonomix:Providers:9:Name", "keytest", "--Autonomix:Providers:9:Kind", "anthropic", "--Autonomix:Providers:9:Cloud", "true",
            "--Autonomix:Providers:9:ApiKeyEnv", "AMX_TEST_UNSET_ANTHROPIC_KEY"]);
        await ApiApp.InitialiseAsync(app);
        await app.StartAsync();
        try
        {
            var addr = $"http://127.0.0.1:{port}";
            var token = File.ReadAllText(Path.Combine(_f.DataDir, "keys-app", ApiApp.TokenFileName)).Trim();
            using var c = new HttpClient { BaseAddress = new Uri(addr) };
            c.DefaultRequestHeaders.Authorization = new("Bearer", token);
            const string key = "sk-ant-SECRETVALUE-0000-wxyz";

            Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync("/api/provider-keys/nope", new { key })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PutAsJsonAsync("/api/provider-keys/keytest", new { key = "has space in it" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await c.PutAsJsonAsync("/api/provider-keys/keytest", new { key })).StatusCode);

            var list = await c.GetStringAsync("/api/provider-keys");
            Assert.DoesNotContain("SECRETVALUE", list);
            // other providers from appsettings.json may be listed too; this test owns "keytest"
            var row = JsonDocument.Parse(list).RootElement.EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "keytest");
            Assert.Equal("stored", row.GetProperty("source").GetString());
            Assert.Equal("…wxyz", row.GetProperty("hint").GetString());
            Assert.Equal(key, app.Services.GetRequiredService<IProviderKeyStore>().Get("keytest"));

            var ev = string.Join("\n", (await app.Services.GetRequiredService<EvidenceService>().ListAsync(null, 100)).Select(r => r.Type + r.DataJson));
            Assert.Contains("provider_key.set", ev);
            Assert.DoesNotContain("SECRETVALUE", ev);
            Assert.DoesNotContain("SECRETVALUE", await c.GetStringAsync("/api/settings"));

            Assert.Equal(HttpStatusCode.OK, (await c.DeleteAsync("/api/provider-keys/keytest")).StatusCode);
            Assert.Equal("none", JsonDocument.Parse(await c.GetStringAsync("/api/provider-keys")).RootElement.EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "keytest").GetProperty("source").GetString());
        }
        finally { await app.StopAsync(); }
    }
}
