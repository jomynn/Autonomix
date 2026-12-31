using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// R5-01: a revoked access token cannot keep using a live SignalR connection. These tests use the real SignalR server (Kestrel) and the real
/// client; events go through the real <see cref="HubEventPublisher"/>, the only way the program sends to the hub.
/// </summary>
public class HubRevocationTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public HubRevocationTests(ApiFixture f) => _f = f;

    private sealed class Live : IAsyncDisposable
    {
        public HubConnection Conn = null!;
        public readonly List<string> Got = new();
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get { lock (Got) return Got.Count; } }
        public async ValueTask DisposeAsync() { try { await Conn.DisposeAsync(); } catch { } }
    }

    private async Task<Live> ConnectAsync(string bearer)
    {
        var l = new Live();
        l.Conn = new HubConnectionBuilder().WithUrl(_f.Base + "/hub", o => o.AccessTokenProvider = () => Task.FromResult<string?>(bearer)).Build();
        l.Conn.On<JsonElement>("probe", e => { lock (l.Got) l.Got.Add(e.GetRawText()); });
        l.Conn.Closed += _ => { l.Closed.TrySetResult(); return Task.CompletedTask; };
        await l.Conn.StartAsync();
        return l;
    }

    private Task PublishAsync(string marker) => _f.App.Services.GetRequiredService<IEventPublisher>().PublishAsync("probe", new { marker });

    private static async Task<bool> WaitAsync(Func<bool> cond, int ms = 5000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < until) { if (cond()) return true; await Task.Delay(25); } return cond(); }

    private async Task<(string Id, string Secret)> NewTokenAsync(string name)
    {
        using var owner = _f.Client();
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes = new[] { "read" }, expiresInDays = 3 });
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    private async Task<HttpStatusCode> RevokeAsync(string id) { using var owner = _f.Client(); return (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode; }

    [Fact]
    public async Task A_revoked_token_loses_every_live_connection_and_new_ones_are_refused_while_other_tokens_and_the_Owner_keep_working()
    {
        var (id, secret) = await NewTokenAsync("hub-a");
        var (_, otherSecret) = await NewTokenAsync("hub-b");
        await using var c1 = await ConnectAsync(secret);
        await using var c2 = await ConnectAsync(secret);
        await using var c3 = await ConnectAsync(secret);                               // several connections of one token
        await using var other = await ConnectAsync(otherSecret);
        await using var owner = await ConnectAsync(_f.Token);
        var connections = _f.App.Services.GetRequiredService<HubConnections>();
        Assert.Equal(3, connections.CountFor(id));

        await PublishAsync("before");                                                  // an authorised event arrives before the revoke
        Assert.True(await WaitAsync(() => c1.Count == 1 && c2.Count == 1 && c3.Count == 1 && other.Count == 1 && owner.Count == 1));

        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));

        foreach (var c in new[] { c1, c2, c3 })
        {
            Assert.True(await Task.WhenAny(c.Closed.Task, Task.Delay(5000)) == c.Closed.Task, "the live connection was not closed");
            Assert.Equal(HubConnectionState.Disconnected, c.Conn.State);
        }
        await PublishAsync("after");
        Assert.True(await WaitAsync(() => other.Count == 2 && owner.Count == 2));      // the others still get events
        await Task.Delay(200);
        Assert.Equal(1, c1.Count); Assert.Equal(1, c2.Count); Assert.Equal(1, c3.Count);   // the revoked token got nothing after the revoke
        Assert.Equal(HubConnectionState.Connected, other.Conn.State);
        Assert.Equal(HubConnectionState.Connected, owner.Conn.State);

        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret));            // a new connection is refused
        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));                        // repeated revoke: idempotent
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret));
        Assert.True(await WaitAsync(() => connections.CountFor(id) == 0));
    }

    [Fact]
    public async Task A_connection_is_closed_even_when_the_revocation_cannot_be_stored_and_nothing_leaks_into_evidence_or_connection_ids()
    {
        var (id, secret) = await NewTokenAsync("hub-fail");
        var hash = AccessTokenService.HashOf(secret);
        await using var c = await ConnectAsync(secret);
        Assert.DoesNotContain(secret, c.Conn.ConnectionId ?? ""); Assert.DoesNotContain(hash, c.Conn.ConnectionId ?? "");
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        string table; await using (var db = await factory.CreateDbContextAsync()) table = db.Model.FindEntityType(typeof(AccessToken))!.GetTableName()!;
#pragma warning disable EF1002
        await using (var db = await factory.CreateDbContextAsync()) await db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER hub_no_store BEFORE UPDATE OF \"RevokedAt\" ON \"{table}\" WHEN NEW.\"RevokedAt\" IS NOT NULL BEGIN SELECT RAISE(ABORT, 'no'); END");
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, await RevokeAsync(id));    // REVOCATION_FAILED, not reported as done
            Assert.True(await Task.WhenAny(c.Closed.Task, Task.Delay(5000)) == c.Closed.Task, "fail closed: the connection must still be closed");
        }
        finally { await using var db = await factory.CreateDbContextAsync(); await db.Database.ExecuteSqlRawAsync("DROP TRIGGER hub_no_store"); }
#pragma warning restore EF1002
        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));
        await using var db2 = await factory.CreateDbContextAsync();
        foreach (var e in await db2.Evidence.Select(e => e.DataJson).ToListAsync()) { Assert.DoesNotContain(secret, e); Assert.DoesNotContain(hash, e); }
    }
}

public class HubRevocationRestartTests
{
    [Fact]
    public async Task After_a_kill_and_restart_a_revoked_token_cannot_open_a_hub_connection_and_a_live_one_is_closed_by_the_revoke()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-hubrevoke-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            string secret, otherSecret;
            using (var h = await ChildHost.StartAsync(dir))
            {
                Assert.False(h.Process.HasExited, h.Output);
                var ownerToken = File.ReadAllText(Path.Combine(dir, "owner-token")).Trim();
                using var owner = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{h.Port}") }; owner.DefaultRequestHeaders.Authorization = new("Bearer", ownerToken);
                async Task<(string, string)> Make(string n) { var j = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/access-tokens", new { name = n, scopes = new[] { "read" }, expiresInDays = 3 })).Content.ReadAsStringAsync()).RootElement; return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!); }
                var (id, s1) = await Make("restart-a"); var (_, s2) = await Make("restart-b"); secret = s1; otherSecret = s2;
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var conn = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{h.Port}/hub", o => o.AccessTokenProvider = () => Task.FromResult<string?>(secret)).Build();
                conn.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
                await conn.StartAsync();
                Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);
                Assert.True(await Task.WhenAny(closed.Task, Task.Delay(5000)) == closed.Task, "the live connection was not closed in the real program");
                await conn.DisposeAsync();
                h.Kill();
            }
            using var again = await ChildHost.StartAsync(dir);
            Assert.False(again.Process.HasExited, again.Output);
            var url = $"http://127.0.0.1:{again.Port}/hub";
            var revoked = new HubConnectionBuilder().WithUrl(url, o => o.AccessTokenProvider = () => Task.FromResult<string?>(secret)).Build();
            await Assert.ThrowsAnyAsync<Exception>(() => revoked.StartAsync());
            var fine = new HubConnectionBuilder().WithUrl(url, o => o.AccessTokenProvider = () => Task.FromResult<string?>(otherSecret)).Build();
            await fine.StartAsync(); Assert.Equal(HubConnectionState.Connected, fine.State); await fine.DisposeAsync();
        }
        finally { SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }
    }
}
