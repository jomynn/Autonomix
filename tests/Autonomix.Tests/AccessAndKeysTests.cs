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

    [Fact]
    public async Task A_null_scope_is_a_clear_error_and_concurrent_creates_cannot_pass_the_limit()
    {
        using var h = new TestHost();
        var s = h.Get<AccessTokenService>();
        var e = await Assert.ThrowsAsync<AccessTokenException>(() => s.CreateAsync("x", [null!], 1));
        Assert.Contains("empty", e.Message);

        var tries = Enumerable.Range(0, 25).Select(i => Task.Run(async () =>
        {
            try { await s.CreateAsync("c" + i, [AccessScopes.Read], 1); return true; } catch (AccessTokenException) { return false; }
        })).ToList();
        Assert.Equal(AccessTokenService.MaxActive, (await Task.WhenAll(tries)).Count(ok => ok));
        Assert.Equal(AccessTokenService.MaxActive, (await s.ListAsync()).Count);
    }

    [Fact]
    public async Task A_null_scope_over_the_API_is_a_400()
    {
        using var owner = _f.Client();
        var r = await owner.PostAsync("/api/access-tokens", new StringContent("{\"name\":\"ci\",\"scopes\":[null],\"expiresInDays\":7}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public void An_empty_key_file_from_an_interrupted_first_write_is_replaced_and_a_damaged_one_is_a_clear_error()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var keyFile = Path.Combine(dir, "secrets.key");
            File.WriteAllBytes(keyFile, []);                               // what a crash between create and write used to leave
            var s = Store(dir);
            s.Set("p", "first-key-abcdef123456");
            Assert.Equal(32, new FileInfo(keyFile).Length);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
            Assert.Equal("first-key-abcdef123456", Store(dir).Get("p"));
            Assert.False(File.Exists(keyFile + ".tmp"));

            File.WriteAllBytes(keyFile, [1, 2, 3]);                        // damaged with a key stored under it: not silently replaced
            var e = Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Set("q", "second-key-abcdef123456"));
            Assert.Contains("Reset stored keys", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task The_status_check_uses_a_stored_key_like_a_chat_call_does()
    {
        using var h = new TestHost();
        var env = "AMX_TEST_STATUS_KEY_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var o = new AutonomixOptions { DataDir = h.DataDir, Ollama = new() { DefaultModel = "@lab/m" },
            Providers = [new() { Name = "lab", BaseUrl = "http://127.0.0.1:9/v1", ApiKeyEnv = env }] };
        var store = Store(h.DataDir);
        var cap = new Capture();
        var router = new ProviderRouter(null!, cap, Options.Create(o), h.Get<EvidenceService>(), store);

        var none = await router.GetStatusAsync(default);
        Assert.False(none.Reachable);
        Assert.Contains("Governance → Access", none.Error);
        Assert.Empty(cap.Requests);

        store.Set("lab", "stored-key-abcdef123456");
        await router.GetStatusAsync(default);
        Assert.Equal("stored-key-abcdef123456", Assert.Single(cap.Requests).Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task A_damaged_key_file_is_a_provider_error_for_calls_and_the_status_check()
    {
        using var h = new TestHost();
        var o = new AutonomixOptions { DataDir = h.DataDir, Ollama = new() { DefaultModel = "@lab/m" },
            Providers = [new() { Name = "lab", BaseUrl = "http://127.0.0.1:9/v1", ApiKeyEnv = "AMX_TEST_UNSET_" + Guid.NewGuid().ToString("N")[..6] }] };
        var store = Store(h.DataDir);
        store.Set("lab", "stored-key-abcdef123456");
        var cap = new Capture();
        var router = new ProviderRouter(null!, cap, Options.Create(o), h.Get<EvidenceService>(), store);

        File.WriteAllBytes(Path.Combine(h.DataDir, "secrets.key"), [1, 2, 3]);
        var e = await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(new ChatRequest("@lab/m", [new("user", "hi")], []), null, default));
        Assert.Contains("secrets.key", e.Message);
        var status = await router.GetStatusAsync(default);
        Assert.False(status.Reachable);
        Assert.Contains("secrets.key", status.Error);

        File.WriteAllText(Path.Combine(h.DataDir, "provider-keys.json"), "{ not json");
        var e2 = await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(new ChatRequest("@lab/m", [new("user", "hi")], []), null, default));
        Assert.Contains("provider-keys.json", e2.Message);
        Assert.Throws<ProviderKeyStoreException>(() => store.List());            // the key API reports it as a 400
        Assert.Empty(cap.Requests);
    }

    [Fact]
    public void A_stored_key_that_cannot_be_used_is_an_error_never_a_missing_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = Store(dir);
            s.Set("lab", "stored-key-abcdef123456");
            var keysFile = Path.Combine(dir, "provider-keys.json");
            var good = File.ReadAllText(keysFile);

            // secrets.key lost: an error naming it, not null (a call would otherwise go out without its key)
            File.Move(Path.Combine(dir, "secrets.key"), Path.Combine(dir, "secrets.key.away"));
            Assert.Contains("secrets.key is missing", Assert.Throws<ProviderException>(() => Store(dir).Get("lab")).Message);
            Assert.Null(Store(dir).Get("other"));                           // nothing stored for this one: still just null
            File.Move(Path.Combine(dir, "secrets.key.away"), Path.Combine(dir, "secrets.key"));

            foreach (var damaged in new[]
            {
                "{\"Version\":1,\"Keys\":{\"lab\":{}}}",                                   // fields missing
                "{\"Version\":1,\"Keys\":{\"lab\":null}}",                                 // entry null
                good.Replace("\"Nonce\":\"", "\"Nonce\":\"QUJD"),                         // nonce of the wrong length
                good.Replace("\"Tag\":\"", "\"Tag\":\"!!"),                               // not base64
            })
            {
                File.WriteAllText(keysFile, damaged);
                Assert.Throws<ProviderException>(() => Store(dir).Get("lab"));
                Assert.Equal("lab", Assert.Single(Store(dir).List()).Provider);   // still listed, so it can be replaced or removed
            }
            Store(dir).Set("lab", "replacement-key-abcdef1234");
            Assert.Equal("replacement-key-abcdef1234", Store(dir).Get("lab"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Setting_a_key_never_silently_orphans_the_other_stored_keys()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = Store(dir);
            s.Set("a", "key-a-abcdef123456");
            s.Set("b", "key-b-abcdef123456");
            var secret = Path.Combine(dir, "secrets.key");
            File.Move(secret, secret + ".away");

            // a new master key would make b unreadable for good: refused, nothing written
            var e = Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Set("a", "new-key-a-abcdef1234"));
            Assert.Contains("secrets.key is missing", e.Message);
            Assert.False(File.Exists(secret));

            // putting the old key back restores both
            File.Move(secret + ".away", secret);
            Assert.Equal("key-b-abcdef123456", Store(dir).Get("b"));

            // with only its own entry left, replacing that key may start a new master key
            Store(dir).Remove("b");
            File.Delete(secret);
            Store(dir).Set("a", "new-key-a-abcdef1234");
            Assert.Equal("new-key-a-abcdef1234", Store(dir).Get("a"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("{\"Keys\":null}")]
    [InlineData("{\"Keys\":5}")]
    [InlineData("{\"Keys\":{\"good\":{\"Nonce\":5}}}")]                                   // a field of the wrong type
    [InlineData("{\"Keys\":{\"good\":{\"UpdatedAt\":\"garbage\"}}}")]
    [InlineData("{\"Keys\":{\"good\":{},\"good\":{}}}")]                                // a provider listed twice
    [InlineData("")]
    public void A_file_this_store_did_not_write_is_damaged_and_never_written_back(string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Store(dir).Set("good", "good-key-abcdef123456");
            var keysFile = Path.Combine(dir, "provider-keys.json");
            File.WriteAllText(keysFile, content);

            Assert.Contains("damaged", Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List()).Message);
            Assert.Throws<ProviderException>(() => Store(dir).Get("good"));           // never "no key stored"
            Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Set("other", "other-key-abcdef123456"));
            Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Remove("good"));
            Assert.Equal(content, File.ReadAllText(keysFile));                        // what could not be read is kept as it was
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Unreadable_files_are_the_stores_error_and_damaged_entries_do_not_block_a_new_master_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a folder where the key file should be: the store's error (400), not a 500, and not "no keys stored"
            var keysFile = Path.Combine(dir, "provider-keys.json");
            Directory.CreateDirectory(keysFile);
            Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List());
            Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Set("x", "some-key-abcdef123456"));
            Assert.Throws<ProviderException>(() => Store(dir).Get("good"));
            Directory.Delete(keysFile);

            // secrets.key lost; the only other entry is damaged (it could never be decrypted): setting a key is allowed
            Store(dir).Set("a", "key-a-abcdef123456");
            File.Delete(Path.Combine(dir, "secrets.key"));
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(keysFile))!;
            root["Keys"]!["b"] = null;
            File.WriteAllText(keysFile, root.ToJsonString());
            Store(dir).Set("a", "new-key-a-abcdef1234");
            Assert.Equal("new-key-a-abcdef1234", Store(dir).Get("a"));
            Assert.Equal(new[] { "a", "b" }, Store(dir).List().Select(k => k.Provider));   // the damaged entry is kept, not rewritten away
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_stored_key_is_always_used_and_an_unreadable_one_stops_the_call()
    {
        using var h = new TestHost();
        var o = new AutonomixOptions { DataDir = h.DataDir, Ollama = new() { DefaultModel = "@lan/m" },
            Providers = [new() { Name = "lan", BaseUrl = "http://127.0.0.1:9/v1" }, new() { Name = "open", BaseUrl = "http://127.0.0.1:8/v1" }] };
        var store = Store(h.DataDir);
        var cap = new Capture();
        var router = new ProviderRouter(null!, cap, Options.Create(o), h.Get<EvidenceService>(), store);

        // a local server behind a bearer token, with no environment variable named: the stored key is its only key, and it is sent
        store.Set("lan", "lan-key-abcdef123456");
        await router.ChatAsync(new ChatRequest("@lan/m", [new("user", "hi")], []), null, default);
        Assert.Equal("lan-key-abcdef123456", cap.Requests[^1].Headers.Authorization!.Parameter);

        // it cannot be read: the call stops with the reason instead of going out without it (and failing with a 401)
        File.Delete(Path.Combine(h.DataDir, "secrets.key"));
        var n = cap.Requests.Count;
        Assert.Contains("secrets.key is missing", (await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(new ChatRequest("@lan/m", [new("user", "hi")], []), null, default))).Message);
        var status = await router.GetStatusAsync(default);
        Assert.False(status.Reachable);
        Assert.Contains("secrets.key is missing", status.Error);
        Assert.Equal(n, cap.Requests.Count);

        // nothing stored and no variable named: goes out without a key
        await router.ChatAsync(new ChatRequest("@open/m", [new("user", "hi")], []), null, default);
        Assert.Null(cap.Requests[^1].Headers.Authorization);
    }

    [Fact]
    public void A_reset_that_fails_partway_puts_back_what_it_moved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var a = Path.Combine(dir, "provider-keys.json"); var b = Path.Combine(dir, "secrets.key");
            File.WriteAllText(a, "A"); File.WriteAllText(b, "B");
            var calls = 0;
            void Move(string from, string to) { if (++calls == 2) throw new IOException("cannot move the second file"); File.Move(from, to); }
            var e = Assert.Throws<ProviderKeyStoreException>(() => ProviderKeyStore.MoveAllOrNothing([(a, a + ".bak"), (b, b + ".bak")], Move));
            Assert.Contains("nothing was changed", e.Message);              // not a permissions hint: the reset was tried and undone
            Assert.Contains("cannot move the second file", e.Message);
            Assert.Null(e.Code);
            Assert.Equal("A", File.ReadAllText(a));                        // the first move was undone
            Assert.Equal("B", File.ReadAllText(b));
            Assert.False(File.Exists(a + ".bak"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_file_that_cannot_be_put_back_is_named_in_the_error()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var a = Path.Combine(dir, "provider-keys.json"); var b = Path.Combine(dir, "secrets.key");
            File.WriteAllText(a, "A"); File.WriteAllText(b, "B");
            var calls = 0;
            // the second move fails, and so does moving the first one back
            void Move(string from, string to) { if (++calls >= 2) throw new IOException("disk said no"); File.Move(from, to); }
            var e = Assert.Throws<ProviderKeyStoreException>(() => ProviderKeyStore.MoveAllOrNothing([(a, a + ".bak"), (b, b + ".bak")], Move));
            Assert.Contains(a + ".bak → " + a, e.Message);
            Assert.Contains("disk said no", e.Message);
            Assert.Null(e.Code);                                             // not something another reset would fix
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_backup_name_that_is_taken_gets_a_suffix()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "secrets.key");
            Assert.Equal(f + ".reset-S", ProviderKeyStore.BackupName(f, "S"));
            File.WriteAllText(f + ".reset-S", "");
            Directory.CreateDirectory(f + ".reset-S-2");
            Assert.Equal(f + ".reset-S-3", ProviderKeyStore.BackupName(f, "S"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_folder_in_place_of_secrets_key_is_damage_even_with_no_keys_stored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "secrets.key"));
            var e = Assert.Throws<ProviderKeyStoreException>(() => Store(dir).Set("a", "key-a-abcdef123456"));
            Assert.Equal(ProviderKeyStoreException.DamagedCode, e.Code);        // so the Access page offers the reset
            Assert.Contains("secrets.key in the data folder is a folder", e.Message);
            Assert.Contains(Store(dir).Reset(), b => Path.GetFileName(b).StartsWith("secrets.key.reset-"));
            Store(dir).Set("a", "key-a-abcdef123456");
            Assert.Equal("key-a-abcdef123456", Store(dir).Get("a"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Each_key_file_problem_gets_the_code_that_says_what_to_do()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        var keys = Path.Combine(dir, "provider-keys.json");
        try
        {
            Store(dir).Set("a", "key-a-abcdef123456");
            var good = File.ReadAllText(keys);

            File.WriteAllText(keys, "[]");
            Assert.Equal(ProviderKeyStoreException.DamagedCode, Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List()).Code);
            Assert.Equal(ProviderKeyStoreException.DamagedCode, Store(dir).Problem()?.Code);
            File.WriteAllText(keys, good);
            Assert.Null(Store(dir).Problem());

            // keys are stored but secrets.key is gone: the keys are still listed, and the problem says to restore it first
            var secret = Path.Combine(dir, "secrets.key");
            File.Move(secret, Path.Combine(dir, "away"));
            Assert.Single(Store(dir).List());
            var missing = Store(dir).Problem()!;
            Assert.Equal(ProviderKeyStoreException.SecretMissingCode, missing.Code);
            Assert.Contains("put it back", missing.Message);

            // a folder in place of secrets.key is damage, not "missing"
            Directory.CreateDirectory(secret);
            Assert.Equal(ProviderKeyStoreException.DamagedCode, Store(dir).Problem()?.Code);
            Assert.Contains("is a folder", Store(dir).Problem()!.Message);
            Directory.Delete(secret);
            File.Move(Path.Combine(dir, "away"), secret);
            Assert.Null(Store(dir).Problem());

            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                // a file that cannot be read is a permissions problem, not damage: no reset is offered for it
                File.SetUnixFileMode(keys, UnixFileMode.None);
                var denied = Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List());
                Assert.Null(denied.Code);
                Assert.Null(Store(dir).Problem()!.Code);
                Assert.Contains("cannot be read or written", denied.Message);
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && File.Exists(keys)) File.SetUnixFileMode(keys, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Damage_messages_point_to_the_reset_on_the_Access_page()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Store(dir).Set("a", "key-a-abcdef123456");
            File.WriteAllText(Path.Combine(dir, "provider-keys.json"), "[]");
            Assert.Contains("Reset stored keys", Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List()).Message);
            Assert.Contains("Reset stored keys", Assert.Throws<ProviderException>(() => Store(dir).Get("a")).Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Reset_moves_both_files_aside_as_backups_and_starts_empty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amx-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Store(dir).Set("a", "key-a-abcdef123456");
            var keysFile = Path.Combine(dir, "provider-keys.json");
            File.WriteAllText(keysFile, "{\"Keys\":{\"a\":{\"Nonce\":5}}}");   // damaged: nothing works until reset
            var secret = File.ReadAllBytes(Path.Combine(dir, "secrets.key"));
            Assert.Throws<ProviderKeyStoreException>(() => Store(dir).List());

            var backups = Store(dir).Reset();
            Assert.Equal(2, backups.Count);
            Assert.Contains(backups, b => Path.GetFileName(b).StartsWith("provider-keys.json.reset-") && File.ReadAllText(b).Contains("\"Nonce\":5"));
            Assert.Contains(backups, b => Path.GetFileName(b).StartsWith("secrets.key.reset-") && File.ReadAllBytes(b).SequenceEqual(secret));
            Assert.Empty(Store(dir).List());
            Store(dir).Set("a", "new-key-a-abcdef1234");
            Assert.Equal("new-key-a-abcdef1234", Store(dir).Get("a"));
            Assert.Empty(Store(Path.Combine(dir, "empty")).Reset());                 // nothing to move: nothing happens

            // a temporary file left by an interrupted write is moved aside too
            File.WriteAllBytes(Path.Combine(dir, "secrets.key.tmp"), [9, 9, 9]);
            Assert.Contains(Store(dir).Reset(), b => Path.GetFileName(b).StartsWith("secrets.key.tmp.reset-"));
            Assert.False(File.Exists(Path.Combine(dir, "secrets.key.tmp")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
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

            // without the master key nothing is readable, and a stored key says so rather than looking absent
            s.Set("claude", key);
            File.Delete(Path.Combine(dir, "secrets.key"));
            Assert.Contains("secrets.key is missing", Assert.Throws<ProviderException>(() => s.Get("claude")).Message);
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

        var e = await Assert.ThrowsAsync<NoApiKeyException>(() => router.ChatAsync(req, null, default));
        Assert.Contains("Governance → Access", e.Message);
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
            var row = JsonDocument.Parse(list).RootElement.GetProperty("keys").EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "keytest");
            Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(list).RootElement.GetProperty("problem").ValueKind);
            Assert.Equal("stored", row.GetProperty("source").GetString());
            Assert.Equal("…wxyz", row.GetProperty("hint").GetString());
            Assert.Equal(key, app.Services.GetRequiredService<IProviderKeyStore>().Get("keytest"));

            var ev = string.Join("\n", (await app.Services.GetRequiredService<EvidenceService>().ListAsync(null, 100)).Select(r => r.Type + r.DataJson));
            Assert.Contains("provider_key.set", ev);
            Assert.DoesNotContain("SECRETVALUE", ev);
            Assert.DoesNotContain("SECRETVALUE", await c.GetStringAsync("/api/settings"));

            Assert.Equal(HttpStatusCode.OK, (await c.DeleteAsync("/api/provider-keys/keytest")).StatusCode);
            Assert.Equal("none", JsonDocument.Parse(await c.GetStringAsync("/api/provider-keys")).RootElement.GetProperty("keys").EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "keytest").GetProperty("source").GetString());
        }
        finally { await app.StopAsync(); }
    }
}
