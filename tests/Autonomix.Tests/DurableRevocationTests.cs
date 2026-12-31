using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// Work order M1-R4-OWNER-REMEDIATION, decision 2 (`durable`): a revoked access token stays revoked after a restart, a revocation is not reported
/// as done until its state is stored, and it does not depend on the evidence record. The durable state is the existing RevokedAt column.
/// The tests that restart use the real program as a child process and read the stored state straight from the database file.
/// </summary>
public class DurableRevocationProcessTests
{
    private static string NewDir() { var d = Path.Combine(Path.GetTempPath(), "autonomix-revoke-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static void Cleanup(string d) { SqliteConnection.ClearAllPools(); try { Directory.Delete(d, true); } catch { } }

    private static HttpClient Http(ChildHost h, string bearer) { var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{h.Port}") }; c.DefaultRequestHeaders.Authorization = new("Bearer", bearer); return c; }
    private static string OwnerToken(string dir) => File.ReadAllText(Path.Combine(dir, "owner-token")).Trim();

    private static async Task<(string Id, string Secret)> CreateAsync(HttpClient owner, string name, string[] scopes)
    {
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes, expiresInDays = 3 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    /// <summary>Reads a column of a token straight from the file, with no program running on it (or read-only beside one).</summary>
    private static string? Stored(string dir, string id, string column)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var t = c.CreateCommand(); t.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'AccessToken%'";
        var table = (string)t.ExecuteScalar()!;
        using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT \"{column}\" FROM \"{table}\" WHERE \"Id\" = $id"; cmd.Parameters.AddWithValue("$id", id);
        var v = cmd.ExecuteScalar(); return v is null or DBNull ? null : Convert.ToString(v);
    }

    private static void Exec(string dir, string sql)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False;Default Timeout=30");
        c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    private static string TableOf(string dir)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open(); using var t = c.CreateCommand(); t.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'AccessToken%'";
        return (string)t.ExecuteScalar()!;
    }

    [Fact]
    public async Task A_revoked_token_is_refused_at_once_stays_refused_after_the_program_is_killed_and_restarted_and_other_tokens_still_work()
    {
        var dir = NewDir();
        try
        {
            string idRevoked, secretRevoked, idKept, secretKept;
            using (var h = await ChildHost.StartAsync(dir))
            {
                Assert.False(h.Process.HasExited, h.Output);
                using var owner = Http(h, OwnerToken(dir));
                (idRevoked, secretRevoked) = await CreateAsync(owner, "to revoke", ["read"]);
                (idKept, secretKept) = await CreateAsync(owner, "kept", ["read"]);
                using var pat = Http(h, secretRevoked);
                Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/agents")).StatusCode);

                var del = await owner.DeleteAsync("/api/access-tokens/" + idRevoked);
                Assert.Equal(HttpStatusCode.OK, del.StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);          // test 1
                Assert.NotNull(Stored(dir, idRevoked, "RevokedAt"));                                              // stored, read from the file
                Assert.Null(Stored(dir, idKept, "RevokedAt"));
                h.Kill();                                                                                         // no clean shutdown
            }
            using (var again = await ChildHost.StartAsync(dir))                                                   // test 11: startup recovery
            {
                Assert.False(again.Process.HasExited, again.Output);
                using var revoked = Http(again, secretRevoked);
                Assert.Equal(HttpStatusCode.Unauthorized, (await revoked.GetAsync("/api/agents")).StatusCode);    // test 2
                using var kept = Http(again, secretKept);
                Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/agents")).StatusCode);                 // test 3
                using var owner = Http(again, OwnerToken(dir));
                Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + idRevoked)).StatusCode);   // test 10 across a restart
                Assert.Equal(HttpStatusCode.Unauthorized, (await revoked.GetAsync("/api/agents")).StatusCode);
            }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task An_expired_token_is_refused_and_scopes_are_enforced_in_the_real_program_after_a_restart()
    {
        var dir = NewDir();
        try
        {
            string idOld, secretOld, secretRead;
            using (var h = await ChildHost.StartAsync(dir))
            {
                Assert.False(h.Process.HasExited, h.Output);
                using var owner = Http(h, OwnerToken(dir));
                (idOld, secretOld) = await CreateAsync(owner, "old", ["read"]);
                (_, secretRead) = await CreateAsync(owner, "read only", ["read"]);
                h.Kill();
            }
            Exec(dir, $"UPDATE \"{TableOf(dir)}\" SET \"ExpiresAt\" = '2000-01-01 00:00:00' WHERE \"Id\" = '{idOld}'");
            using (var again = await ChildHost.StartAsync(dir))
            {
                Assert.False(again.Process.HasExited, again.Output);
                using var old = Http(again, secretOld);
                Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/agents")).StatusCode);        // test 4
                using var read = Http(again, secretRead);
                Assert.Equal(HttpStatusCode.OK, (await read.GetAsync("/api/agents")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await read.PostAsJsonAsync("/api/tasks", new { })).StatusCode);   // test 5: no tasks:create scope
                Assert.Equal(HttpStatusCode.Forbidden, (await read.DeleteAsync("/api/access-tokens/" + idOld)).StatusCode);   // an access token cannot revoke
            }
        }
        finally { Cleanup(dir); }
    }
}

public class DurableRevocationApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public DurableRevocationApiTests(ApiFixture f) => _f = f;

    private IDbContextFactory<AutonomixDb> Factory => _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
    private async Task SqlAsync(string sql) { await using var db = await Factory.CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }
    private async Task<string> TableAsync() { await using var db = await Factory.CreateDbContextAsync(); return db.Model.FindEntityType(typeof(AccessToken))!.GetTableName()!; }

    private async Task<(string Id, string Secret)> NewTokenAsync(HttpClient owner, string name = "t")
    {
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes = new[] { "read" }, expiresInDays = 3 });
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    private HttpClient Pat(string secret) { var c = _f.Client(auth: false); c.DefaultRequestHeaders.Authorization = new("Bearer", secret); return c; }

    private async Task<DateTime?> StoredRevokedAtAsync(string id)
    {
        await using var db = await Factory.CreateDbContextAsync();
        return await db.Set<AccessToken>().Where(t => t.Id == id).Select(t => t.RevokedAt).SingleAsync();
    }

    private async Task<List<string>> AllEvidenceAsync() { await using var db = await Factory.CreateDbContextAsync(); return await db.Evidence.Select(e => e.DataJson).ToListAsync(); }

    [Fact]
    public async Task When_the_revocation_cannot_be_stored_it_is_reported_as_failed_the_running_program_refuses_the_token_and_nothing_claims_it_survives_a_restart()
    {
        using var owner = _f.Client();
        var (id, secret) = await NewTokenAsync(owner, "cannot store");
        using var pat = Pat(secret);
        Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/agents")).StatusCode);
        var table = await TableAsync();
        await SqlAsync($"CREATE TRIGGER no_store_revoke BEFORE UPDATE OF \"RevokedAt\" ON \"{table}\" WHEN NEW.\"RevokedAt\" IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no'); END");
        try
        {
            var res = await owner.DeleteAsync("/api/access-tokens/" + id);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);                  // not reported as done
            Assert.Contains("REVOCATION_FAILED", body);
            Assert.Contains("NOT completed", body);
            Assert.DoesNotContain(secret, body);
            Assert.Null(await StoredRevokedAtAsync(id));                                       // test 6: the stored state really is unchanged
            Assert.Equal(HttpStatusCode.Unauthorized, (await pat.GetAsync("/api/agents")).StatusCode);   // fails closed in this process
            // A new service instance stands in for a restart: it has no in-memory block, so it reads only the stored state. Honest result: the token works again.
            var fresh = new AccessTokenService(Factory, _f.App.Services.GetRequiredService<EvidenceService>());
            Assert.Equal(TokenAuthState.Valid, (await fresh.AuthenticateAsync(secret)).State);
        }
        finally { await SqlAsync("DROP TRIGGER no_store_revoke"); }
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);   // the Owner can repeat it
        Assert.NotNull(await StoredRevokedAtAsync(id));
        var after = new AccessTokenService(Factory, _f.App.Services.GetRequiredService<EvidenceService>());
        Assert.Equal(TokenAuthState.Revoked, (await after.AuthenticateAsync(secret)).State);
    }

    [Fact]
    public async Task A_revocation_stays_stored_when_its_evidence_record_fails_and_a_new_service_still_refuses_the_token()
    {
        using var owner = _f.Client();
        var (id, secret) = await NewTokenAsync(owner, "evidence fails");
        await SqlAsync("CREATE TRIGGER no_rev_record BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" = 'access_token.revoked' BEGIN SELECT RAISE(ABORT, 'no'); END");
        try
        {
            var res = await owner.DeleteAsync("/api/access-tokens/" + id);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);                                   // test 7
            Assert.Contains("\"evidenceRecorded\":false", body);
            Assert.DoesNotContain(secret, body);
            Assert.NotNull(await StoredRevokedAtAsync(id));
            var fresh = new AccessTokenService(Factory, _f.App.Services.GetRequiredService<EvidenceService>());
            Assert.Equal(TokenAuthState.Revoked, (await fresh.AuthenticateAsync(secret)).State);
        }
        finally { await SqlAsync("DROP TRIGGER no_rev_record"); }
    }

    [Theory]
    [InlineData("ScopesJson", "X'00ff'")]
    [InlineData("ScopesJson", "'not json'")]
    [InlineData("RevokedAt", "'garbage'")]
    [InlineData("RevokedAt", "X'00ff'")]
    [InlineData("ExpiresAt", "X'00ff'")]
    public async Task A_token_whose_stored_state_cannot_be_read_is_refused_as_unavailable_and_other_tokens_still_work(string column, string value)
    {
        using var owner = _f.Client();
        var (id, secret) = await NewTokenAsync(owner, "unreadable");
        var (_, otherSecret) = await NewTokenAsync(owner, "unaffected");
        var table = await TableAsync();
        await SqlAsync($"UPDATE \"{table}\" SET \"{column}\" = {value} WHERE \"Id\" = '{id}'");                // test 8
        try
        {
            using var pat = Pat(secret);
            var res = await pat.GetAsync("/api/agents");
            Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);                                // never "not revoked"
            var body = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secret, body);
            Assert.DoesNotContain("InvalidCast", body);                                        // no internals either
            using var other = Pat(otherSecret);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/agents")).StatusCode);
            var state = await _f.App.Services.GetRequiredService<AccessTokenService>().AuthenticateAsync(secret);
            Assert.Equal(TokenAuthState.StateUnavailable, state.State);
        }
        finally { await SqlAsync($"DELETE FROM \"{table}\" WHERE \"Id\" = '{id}'"); }
    }

    [Fact]
    public async Task No_validation_that_starts_after_a_revocation_was_acknowledged_succeeds_even_with_validations_running_during_it()
    {
        using var owner = _f.Client();
        var svc = _f.App.Services.GetRequiredService<AccessTokenService>();
        for (var round = 0; round < 8; round++)
        {
            var (id, secret) = await NewTokenAsync(owner, "race" + round);
            var acked = false; var stop = false; var violations = 0; var valid = 0;
            var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    var startedAfterAck = Volatile.Read(ref acked);
                    var r = await svc.AuthenticateAsync(secret);
                    if (r.State == TokenAuthState.Valid) { Interlocked.Increment(ref valid); if (startedAfterAck) Interlocked.Increment(ref violations); }
                }
            })).ToArray();
            var until = DateTime.UtcNow.AddSeconds(15);                                        // revoke only once validators are really running (a loaded machine may be slow)
            while (Volatile.Read(ref valid) < 20 && DateTime.UtcNow < until) await Task.Delay(5);
            var result = await svc.RevokeAsync(id);                                            // test 9
            Volatile.Write(ref acked, true);
            await Task.Delay(60);
            Volatile.Write(ref stop, true);
            await Task.WhenAll(workers);
            Assert.Equal(0, violations);
            Assert.True(valid > 0, "the validators never saw the token valid before the revoke, so the race was not exercised");
            Assert.NotNull(await StoredRevokedAtAsync(id));
            Assert.True(result.RecordWritten);
        }
    }

    [Fact]
    public async Task Revoking_twice_stores_one_revocation_and_one_record_and_never_moves_the_revocation_time()
    {
        using var owner = _f.Client();
        var (id, secret) = await NewTokenAsync(owner, "twice");
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);
        var first = await StoredRevokedAtAsync(id);
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);   // test 10
        Assert.Equal(first, await StoredRevokedAtAsync(id));
        await using var db = await Factory.CreateDbContextAsync();
        Assert.Equal(1, await db.Evidence.CountAsync(e => e.Type == "access_token.revoked" && e.DataJson.Contains(id)));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync("/api/access-tokens/does-not-exist")).StatusCode);
    }

    [Fact]
    public async Task No_token_secret_or_hash_appears_in_the_revocation_evidence_or_in_any_error()
    {
        using var owner = _f.Client();
        var (id, secret) = await NewTokenAsync(owner, "private");
        var table = await TableAsync();
        var hash = AccessTokenService.HashOf(secret);
        var bodies = new List<string>();
        await SqlAsync($"CREATE TRIGGER no_store_priv BEFORE UPDATE OF \"RevokedAt\" ON \"{table}\" WHEN NEW.\"RevokedAt\" IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no'); END");
        try { bodies.Add(await (await owner.DeleteAsync("/api/access-tokens/" + id)).Content.ReadAsStringAsync()); }
        finally { await SqlAsync("DROP TRIGGER no_store_priv"); }
        bodies.Add(await (await owner.DeleteAsync("/api/access-tokens/" + id)).Content.ReadAsStringAsync());
        using var pat = Pat(secret);
        bodies.Add(await (await pat.GetAsync("/api/agents")).Content.ReadAsStringAsync());     // test 12
        foreach (var b in bodies) { Assert.DoesNotContain(secret, b); Assert.DoesNotContain(hash, b); }
        foreach (var e in await AllEvidenceAsync()) { Assert.DoesNotContain(secret, e); Assert.DoesNotContain(hash, e); }
    }
}
