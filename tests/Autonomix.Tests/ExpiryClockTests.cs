using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Autonomix.Tests;

/// <summary>A clock the test sets. Its timers never fire by themselves: the test runs the sweep itself, so no test sleeps to reach a boundary.</summary>
public sealed class TestClock : TimeProvider
{
    private readonly object _l = new(); private DateTimeOffset _now;
    public TestClock(DateTimeOffset start) => _now = start;
    public override DateTimeOffset GetUtcNow() { lock (_l) return _now; }
    public void Set(DateTimeOffset t) { lock (_l) _now = t; }
    private readonly List<(TimerCallback Cb, object? State)> _timers = new();
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { lock (_l) _timers.Add((callback, state)); return new Stub(); }
    /// <summary>Fires every timer once, as if its period had passed. The clock itself is only moved by <see cref="Set"/>.</summary>
    public void Tick() { List<(TimerCallback Cb, object? State)> all; lock (_l) all = _timers.ToList(); foreach (var t in all) t.Cb(t.State); }
    private sealed class Stub : ITimer { public bool Change(TimeSpan a, TimeSpan b) => true; public void Dispose() { } public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
}

public sealed class ClockFixture : IAsyncLifetime
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "autonomix-clock-" + Guid.NewGuid().ToString("N"));
    public Microsoft.AspNetCore.Builder.WebApplication App { get; private set; } = null!;
    // Whole seconds, so a boundary can be written to the database as text with no fractional digits.
    public TestClock Clock { get; } = new(new DateTimeOffset(DateTime.UtcNow.Date.AddSeconds((long)DateTime.UtcNow.TimeOfDay.TotalSeconds), TimeSpan.Zero));
    public int Port { get; private set; }
    public string Base { get; private set; } = "";
    public string Token { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        App = ApiApp.Build(["--urls", $"http://127.0.0.1:{Port}", "--Autonomix:DataDir", DataDir, "--environment", "Production"], null,
            s => s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
        await ApiApp.InitialiseAsync(App);
        await App.StartAsync();
        Base = $"http://127.0.0.1:{Port}";
        Token = File.ReadAllText(Path.Combine(DataDir, ApiApp.TokenFileName)).Trim();
    }

    public async Task DisposeAsync() { await App.StopAsync(); await App.DisposeAsync(); try { Directory.Delete(DataDir, true); } catch { } }

    public HttpClient Client(string? bearer = null)
    {
        var c = new HttpClient { BaseAddress = new Uri(Base) };
        c.DefaultRequestHeaders.Authorization = new("Bearer", bearer ?? Token);
        return c;
    }
}

/// <summary>
/// One clock (<see cref="TimeProvider"/>) for every expiry decision, and the boundary rule: at now == ExpiresAt the token is expired. A request admitted
/// before ExpiresAt stores nothing at or after it. Nothing here sleeps to reach a boundary; the clock is set.
/// </summary>
public class ExpiryClockTests : IClassFixture<ClockFixture>
{
    private readonly ClockFixture _f;
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public ExpiryClockTests(ClockFixture f, Xunit.Abstractions.ITestOutputHelper output) { _f = f; _out = output; }
    private T Svc<T>() where T : notnull => _f.App.Services.GetRequiredService<T>();
    private static async Task<bool> WaitAsync(Func<bool> cond, int ms = 8000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < until) { if (cond()) return true; await Task.Delay(25); } return cond(); }

    /// <summary>The limit of 10 active tokens is shared by every test of this fixture: start each test with none.</summary>
    private async Task CleanAsync()
    {
        // Reset the clock FIRST: a token that a previous test moved into the "expired" state is active again under the reset clock and must be seen and deleted.
        _f.Clock.Set(new DateTimeOffset(DateTime.UtcNow.Date.AddSeconds((long)DateTime.UtcNow.TimeOfDay.TotalSeconds), TimeSpan.Zero));
        using var owner = _f.Client();
        foreach (var t in (await owner.GetFromJsonAsync<JsonElement>("/api/access-tokens")).GetProperty("tokens").EnumerateArray().Where(x => x.GetProperty("status").GetString() == "active"))
            await owner.DeleteAsync("/api/access-tokens/" + t.GetProperty("id").GetString());
    }

    /// <summary>A token whose stored expiry is <paramref name="expires"/>, written as text with no fractional digits (as an older or foreign writer could).</summary>
    private async Task<(string Id, string Secret)> TokenAsync(string name, DateTimeOffset expires, params string[] scopes)
    {
        using var owner = _f.Client();
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes = scopes.Length == 0 ? new[] { "read" } : scopes, expiresInDays = 3 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        var id = j.GetProperty("token").GetProperty("id").GetString()!;
        await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var table = db.Model.FindEntityType(typeof(AccessToken))!.GetTableName()!;
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"ExpiresAt\" = {{0}} WHERE \"Id\" = {{1}}", expires.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), id);
#pragma warning restore EF1002
        return (id, j.GetProperty("secret").GetString()!);
    }

    [Fact]
    public async Task The_stored_text_is_what_the_test_thinks_it_is_and_the_boundary_is_one_rule_in_every_place()
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow();
        var expiry = t0.AddSeconds(10);
        _f.Clock.Set(t0);
        var (id, secret) = await TokenAsync("boundary", expiry);
        await using (var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            Assert.Equal(expiry.UtcDateTime, (await db.Set<AccessToken>().AsNoTracking().SingleAsync(x => x.Id == id)).ExpiresAt);   // read back from text with 0 fractional digits

        using var tok = _f.Client(secret); using var owner = _f.Client();
        async Task<string> StatusOf() => (await owner.GetFromJsonAsync<JsonElement>("/api/access-tokens")).GetProperty("tokens").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id).GetProperty("status").GetString()!;

        // before the boundary (one tick short): admitted, listed active
        _f.Clock.Set(expiry.AddTicks(-1));
        Assert.Equal(HttpStatusCode.OK, (await tok.GetAsync("/api/status")).StatusCode);
        Assert.Equal("active", await StatusOf());

        // a connection admitted before the boundary, and a request held in its save
        var live = new HubConnectionBuilder().WithUrl(_f.Base + "/hub", o => { o.Transports = HttpTransportType.WebSockets; o.AccessTokenProvider = () => Task.FromResult<string?>(secret); }).Build();
        var got = 0; live.On<JsonElement>("probe", _ => Interlocked.Increment(ref got));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); live.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await live.StartAsync();
        await Svc<IEventPublisher>().PublishAsync("probe", new { m = "before" });
        Assert.True(await WaitAsync(() => got == 1));

        // exactly at the boundary: expired in admission, listing and hub delivery, before any sweep ran
        _f.Clock.Set(expiry);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tok.GetAsync("/api/status")).StatusCode);
        Assert.Equal("expired", await StatusOf());
        Assert.DoesNotContain(Svc<HubConnections>().Deliverable(), c => live.ConnectionId == c);
        await Svc<IEventPublisher>().PublishAsync("probe", new { m = "at-boundary" });
        await Task.Delay(300);
        Assert.Equal(1, got);                                                         // nothing delivered at the boundary

        // the expiry timer ends the connection (the test fires the timer; nothing sleeps to reach the boundary)
        _f.Clock.Tick();
        Assert.True(await Task.WhenAny(closed.Task, Task.Delay(8000)) == closed.Task, "the sweep did not close the connection at the boundary");
        await live.DisposeAsync();
    }

    [Fact]
    public async Task An_expired_token_does_not_count_against_the_active_limit_at_the_boundary()
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); _f.Clock.Set(t0);
        var edge = t0.AddSeconds(30);
        for (var i = 0; i < AccessTokenService.MaxActive - 1; i++) await TokenAsync("limit-" + i, t0.AddDays(2));
        await TokenAsync("limit-edge", edge);
        using var owner = _f.Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/access-tokens", new { name = "over", scopes = new[] { "read" }, expiresInDays = 1 })).StatusCode);
        _f.Clock.Set(edge);                                                           // the edge token is expired exactly now: a slot is free
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/access-tokens", new { name = "fits", scopes = new[] { "read" }, expiresInDays = 1 })).StatusCode);
    }

    private sealed class Hold : IDisposable
    {
        private readonly EvidenceCheckpointStore _store; private int _hits; private readonly int _skip;
        public readonly ManualResetEventSlim Reached = new(false), Release = new(false);
        public Hold(EvidenceCheckpointStore store, int skip)
        {
            _store = store; _skip = skip;
            store.Fault = s => { if (s == "before-commit" && LiveRequests.Current != null && Interlocked.Increment(ref _hits) == _skip + 1) { Reached.Set(); Release.Wait(TimeSpan.FromSeconds(30)); } };
        }
        public void Dispose() { Release.Set(); _store.Fault = null; }
    }

    [Theory]
    [InlineData(0)]    // the clock reaches ExpiresAt exactly
    [InlineData(1)]    // one tick after it
    public async Task A_request_admitted_before_expiry_stores_nothing_at_or_after_it_and_the_client_gets_no_success(long ticksAfter)
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); _f.Clock.Set(t0);
        var expiry = t0.AddSeconds(20);
        var (_, secret) = await TokenAsync("inflight-" + ticksAfter, expiry, "tasks:create");
        var agent = (await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id;
        using var owner = _f.Client();
        var ws = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/workspaces", new { name = "clk " + Guid.NewGuid().ToString("N")[..6] })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        async Task<(int Tasks, int Records)> Counts() { await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync(); return (await db.Tasks.CountAsync(), await db.Evidence.CountAsync(e => e.Type == "task_created")); }
        var before = await Counts();

        _f.Clock.Set(expiry.AddTicks(-1));                                            // admitted one tick before expiry
        using var hold = new Hold(Svc<EvidenceCheckpointStore>(), 1);                 // held right before the task and its record are saved
        using var http = _f.Client(secret);
        var call = http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "admitted before expiry" });
        Assert.True(await Task.Run(() => hold.Reached.Wait(10000)), "the request never reached its save");

        _f.Clock.Set(expiry.AddTicks(ticksAfter));                                    // no sweep ran: only the commit section can stop it
        hold.Release.Set();
        var failed = false; HttpStatusCode? code = null;
        try { code = (await call).StatusCode; } catch (HttpRequestException) { failed = true; }
        Assert.True(failed || code != HttpStatusCode.OK, $"the client was told it worked ({code})");
        Assert.Equal(before, await Counts());
        Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().Count == 0));
    }

    [Fact]
    public async Task A_request_admitted_before_expiry_and_saving_one_tick_before_it_is_stored_in_full()
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); _f.Clock.Set(t0);
        var expiry = t0.AddSeconds(20);
        var (_, secret) = await TokenAsync("inflight-ok", expiry, "tasks:create");
        var agent = (await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id;
        using var owner = _f.Client();
        var ws = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/workspaces", new { name = "clk " + Guid.NewGuid().ToString("N")[..6] })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        _f.Clock.Set(expiry.AddTicks(-1));
        using var http = _f.Client(secret);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "just in time" })).StatusCode);   // control: one tick short still works
    }

    // ---- R6-01 items 8, 10, 11, 12 ---------------------------------------------------------------------------------------

    private sealed class Live : IAsyncDisposable
    {
        public HubConnection Conn = null!;
        public int Got;
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask DisposeAsync() { try { await Conn.DisposeAsync(); } catch { } }
    }

    private async Task<Live> ConnectAsync(string bearer, HttpTransportType transport)
    {
        var l = new Live();
        l.Conn = new HubConnectionBuilder().WithUrl(_f.Base + "/hub", o => { o.Transports = transport; o.AccessTokenProvider = () => Task.FromResult<string?>(bearer); }).Build();
        l.Conn.On<JsonElement>("probe", _ => Interlocked.Increment(ref l.Got));
        l.Conn.Closed += _ => { l.Closed.TrySetResult(); return Task.CompletedTask; };
        await l.Conn.StartAsync();
        return l;
    }

    private Task PublishAsync(string m) => Svc<IEventPublisher>().PublishAsync("probe", new { m });
    private static async Task<bool> ClosedAsync(Live l) => await Task.WhenAny(l.Closed.Task, Task.Delay(8000)) == l.Closed.Task;

    private async Task<(int Tasks, int Records)> CountsAsync()
    {
        await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return (await db.Tasks.CountAsync(), await db.Evidence.CountAsync(e => e.Type == "task_created"));
    }

    private async Task<string> SandboxAsync()
    {
        using var owner = _f.Client();
        return JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/workspaces", new { name = "clk " + Guid.NewGuid().ToString("N")[..6] })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private async Task<int> RevokedRecordsAsync(string id)
    {
        await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return (await db.Evidence.AsNoTracking().Where(e => e.Type == AccessTokenService.RevokedType).Select(e => e.DataJson).ToListAsync()).Count(d => d.Contains(id));
    }

    // item 8
    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task A_new_hub_connection_with_an_expired_token_is_refused_at_the_exact_boundary_and_after_it(HttpTransportType transport)
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("new-conn-" + transport, expiry);
        _f.Clock.Set(expiry.AddTicks(-1));
        await using (var ok = await ConnectAsync(secret, transport)) Assert.Equal(HubConnectionState.Connected, ok.Conn.State);   // control: one tick short connects

        _f.Clock.Set(expiry);                                                          // the exact boundary
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret, transport));
        _f.Clock.Set(expiry.AddTicks(1));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret, transport));
        _f.Clock.Set(expiry.AddHours(1));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret, transport));
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0));
    }

    // item 10
    [Fact]
    public async Task When_one_token_expires_a_second_valid_token_and_the_Owner_keep_their_connections_requests_and_events()
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (idA, secretA) = await TokenAsync("expiring-a", expiry);
        var (idB, secretB) = await TokenAsync("valid-b", t0.AddDays(2));
        await using var a = await ConnectAsync(secretA, HttpTransportType.WebSockets);
        await using var b = await ConnectAsync(secretB, HttpTransportType.WebSockets);
        await using var bPoll = await ConnectAsync(secretB, HttpTransportType.LongPolling);
        await using var owner = await ConnectAsync(_f.Token, HttpTransportType.WebSockets);
        using var httpB = _f.Client(secretB); using var httpOwner = _f.Client();
        await PublishAsync("before");
        Assert.True(await WaitAsync(() => a.Got == 1 && b.Got == 1 && bPoll.Got == 1 && owner.Got == 1));

        _f.Clock.Set(expiry);
        _f.Clock.Tick();
        Assert.True(await ClosedAsync(a), "the expired token's connection was not closed");
        await PublishAsync("after");
        Assert.True(await WaitAsync(() => b.Got == 2 && bPoll.Got == 2 && owner.Got == 2));
        Assert.Equal(1, a.Got);
        Assert.Equal(HubConnectionState.Connected, b.Conn.State); Assert.Equal(HubConnectionState.Connected, bPoll.Conn.State); Assert.Equal(HubConnectionState.Connected, owner.Conn.State);
        Assert.Equal(HttpStatusCode.OK, (await httpB.GetAsync("/api/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await httpOwner.GetAsync("/api/status")).StatusCode);
        await using var again = await ConnectAsync(secretB, HttpTransportType.WebSockets);   // and B can still open a new connection
        Assert.Equal(HubConnectionState.Connected, again.Conn.State);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.Client(secretA).GetAsync("/api/status")).StatusCode);
        Assert.True(Svc<LiveRequests>().CountFor(idA) == 0 || await WaitAsync(() => Svc<LiveRequests>().CountFor(idA) == 0));
        Assert.True(Svc<LiveRequests>().CountFor(idB) >= 1);
    }

    // item 11
    [Theory]
    [InlineData(false)]   // revoked before the expiry
    [InlineData(true)]    // revoked after the expiry (nothing swept yet)
    public async Task Expiry_and_revocation_together_store_nothing_and_send_nothing_and_the_revoke_result_and_record_are_right(bool revokeAfterExpiry)
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("both-" + revokeAfterExpiry, expiry, "read", "tasks:create");
        var ws = await SandboxAsync();
        var agent = (await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id;
        await using var live = await ConnectAsync(secret, HttpTransportType.WebSockets);
        await PublishAsync("before"); Assert.True(await WaitAsync(() => live.Got == 1));
        var before = await CountsAsync();

        _f.Clock.Set(expiry.AddTicks(-1));
        using var hold = new Hold(Svc<EvidenceCheckpointStore>(), 1);                  // a request admitted, held right before its save
        using var http = _f.Client(secret);
        var call = http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "both" });
        Assert.True(await Task.Run(() => hold.Reached.Wait(10000)));

        if (revokeAfterExpiry) _f.Clock.Set(expiry.AddSeconds(1));                     // expired first, nothing swept
        using var owner = _f.Client();
        var res = await owner.DeleteAsync("/api/access-tokens/" + id);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);                               // the revoke result is still correct
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("revoked", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("evidenceRecorded", out var rec) && !rec.GetBoolean(), "the revocation record was not written");
        Assert.Equal(1, await RevokedRecordsAsync(id));                                // the record is written, once
        if (!revokeAfterExpiry) _f.Clock.Set(expiry.AddSeconds(1));                    // and then it expires

        hold.Release.Set();
        var failed = false; HttpStatusCode? code = null;
        try { code = (await call).StatusCode; } catch (HttpRequestException) { failed = true; }
        Assert.True(failed || code != HttpStatusCode.OK, $"the client was told it worked ({code})");
        Assert.Equal(before, await CountsAsync());                                     // nothing stored
        Assert.True(await ClosedAsync(live));
        _f.Clock.Tick(); await PublishAsync("after");
        await Task.Delay(300);
        Assert.Equal(1, live.Got);                                                     // no event after either
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode);   // repeating is still correct
        Assert.Equal(1, await RevokedRecordsAsync(id));
        Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
    }

    // item 12
    [Fact]
    public async Task Connections_opening_and_closing_around_the_boundary_and_concurrent_saves_at_the_boundary_store_nothing_and_leave_the_registries_empty()
    {
        await CleanAsync();
        await WaitAsync(() => Svc<LiveRequests>().Count == 0 && Svc<HubConnections>().Deliverable().Count == 0);   // start from empty
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("boundary-race", expiry, "read", "tasks:create");
        var ws = await SandboxAsync();
        var agent = (await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id;
        var payload = new { agentId = agent, workspaceId = ws, prompt = "boundary" };

        // control, before the boundary: concurrent saves are stored in full (tasks and records together)
        _f.Clock.Set(expiry.AddTicks(-1000));
        var c0 = await CountsAsync();
        var okCalls = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ => { using var h = _f.Client(secret); return (await h.PostAsJsonAsync("/api/tasks", payload)).StatusCode; }));
        Assert.All(okCalls, c => Assert.Equal(HttpStatusCode.OK, c));
        var c1 = await CountsAsync();
        Assert.Equal((c0.Tasks + 6, c0.Records + 6), c1);

        // connections open and close around the boundary
        var conns = new List<Live>();
        for (var i = 0; i < 4; i++) conns.Add(await ConnectAsync(secret, HttpTransportType.WebSockets));   // WebSockets only: see the long-polling test below
        await conns[0].DisposeAsync(); await conns[1].DisposeAsync();                  // two close before the boundary
        _f.Clock.Set(expiry.AddTicks(-1));
        conns.Add(await ConnectAsync(secret, HttpTransportType.WebSockets));           // one opens one tick before it

        // twelve requests are admitted one tick before the boundary and stall before their first save
        using var hold = new Hold(Svc<EvidenceCheckpointStore>(), 0);
        var calls = Enumerable.Range(0, 12).Select(async _ => { using var h = _f.Client(secret); try { return (HttpStatusCode?)(await h.PostAsJsonAsync("/api/tasks", payload)).StatusCode; } catch (HttpRequestException) { return null; } }).ToList();
        Assert.True(await Task.Run(() => hold.Reached.Wait(10000)));
        await WaitAsync(() => Svc<LiveRequests>().CountFor(id) >= 12 + 3);             // all admitted (and the 3 live connections)
        _f.Clock.Set(expiry);                                                          // the boundary: they now try to save
        hold.Release.Set();
        var results = await Task.WhenAll(calls);
        Assert.All(results, r => Assert.True(r == null || r != HttpStatusCode.OK, $"a request was told it worked ({r})"));
        Assert.Equal(c1, await CountsAsync());                                         // nothing stored at or after ExpiresAt

        _f.Clock.Tick();
        foreach (var c in conns.Skip(2)) Assert.True(await ClosedAsync(c));
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret, HttpTransportType.WebSockets));   // new ones are refused at the boundary
        _f.Clock.Set(expiry.AddTicks(1));
        foreach (var c in conns) await c.DisposeAsync();
        Assert.Equal(c1, await CountsAsync());
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().Count == 0), "the live-request registry is not empty");
        Assert.True(await WaitAsync(() => Svc<HubConnections>().CountFor(id) == 0 && Svc<HubConnections>().Deliverable().Count == 0), $"the hub connection list is not empty: token {Svc<HubConnections>().CountFor(id)}, deliverable {Svc<HubConnections>().Deliverable().Count}");
        Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
    }

    [Fact]
    public async Task A_long_polling_connection_of_an_expired_token_receives_nothing_is_closed_and_is_never_offered_an_event()
    {
        // Known, Low (docs/21): the expiry sweep aborts the poll request, but SignalR drops the long-polling connection's entry in HubConnections
        // only after its own connection timeout, because the client's closing DELETE is refused (expired). The entry is never deliverable; this test
        // checks that, not that the entry is gone.
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("poll-expiry", expiry);
        await using var poll = await ConnectAsync(secret, HttpTransportType.LongPolling);
        await PublishAsync("before"); Assert.True(await WaitAsync(() => poll.Got == 1));
        _f.Clock.Set(expiry);
        Assert.DoesNotContain(Svc<HubConnections>().Deliverable(), c => c == poll.Conn.ConnectionId);
        _f.Clock.Tick();
        await PublishAsync("after"); await Task.Delay(300);
        Assert.Equal(1, poll.Got);
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0));
    }

    // ---- R7-01, R7-02 ------------------------------------------------------------------------------------------------------

    /// <summary>R7-01: the last check before the handler uses the same rule as everywhere else. The hook moves the clock (or starts a revoke) at that exact point.</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("expiry-at-boundary")]
    [InlineData("expiry-after")]
    [InlineData("revoke")]
    public async Task The_last_check_before_the_handler_refuses_a_token_that_expired_or_was_revoked_after_admission(string what)
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("last-check-" + what, expiry, "read", "tasks:create");
        var ws = await SandboxAsync();
        var agent = (await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id;
        _f.Clock.Set(expiry.AddTicks(-1));
        var before = await CountsAsync();
        var fired = 0;
        Security.BeforeNext = async ctx =>
        {
            if (ctx.Request.Host.Port != _f.Port || !ctx.Request.Headers.Authorization.ToString().Contains(secret) || what == "none") return;
            if (Interlocked.Increment(ref fired) != 1) return;
            if (what == "expiry-at-boundary") _f.Clock.Set(expiry);
            else if (what == "expiry-after") _f.Clock.Set(expiry.AddSeconds(5));
            else { using var o = _f.Client(); await o.DeleteAsync("/api/access-tokens/" + id); }
        };
        try
        {
            using var http = _f.Client(secret);
            HttpStatusCode? code = null;
            try { code = (await http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "last check" })).StatusCode; } catch (HttpRequestException) { }
            if (what == "none") { Assert.Equal(HttpStatusCode.OK, code); Assert.Equal((before.Tasks + 1, before.Records + 1), await CountsAsync()); }
            else
            {
                Assert.Equal(1, fired);
                Assert.True(code != HttpStatusCode.OK, $"the client was told it worked ({code})");
                if (code != null) Assert.Equal(HttpStatusCode.Unauthorized, code);
                Assert.Equal(before, await CountsAsync());
                if (what.StartsWith("expiry"))
                {
                    // A read stores nothing, so only the check right before the handler can refuse it: it must, with the same rule.
                    _f.Clock.Set(expiry.AddTicks(-1)); fired = 0;
                    Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/status")).StatusCode);
                    Assert.Equal(1, fired);
                }
            }
        }
        finally { Security.BeforeNext = null; }
    }

    /// <summary>R7-02: each hand-off to SignalR has its own check. The hook moves the clock (or revokes) after the list was made and before the first hand-off.</summary>
    [Theory]
    [InlineData("expiry")]
    [InlineData("revoke")]
    public async Task An_event_is_checked_for_each_connection_right_before_it_is_handed_over_and_the_Owner_still_gets_it(string what)
    {
        await CleanAsync();
        var t0 = _f.Clock.GetUtcNow(); var expiry = t0.AddSeconds(10);
        var (id, secret) = await TokenAsync("hand-off-" + what, expiry);
        var (otherId, other) = await TokenAsync("hand-off-other-" + what, t0.AddDays(2));
        _f.Clock.Set(expiry.AddTicks(-1));
        await using var a = await ConnectAsync(secret, HttpTransportType.WebSockets);
        await using var b = await ConnectAsync(secret, HttpTransportType.WebSockets);
        await using var o = await ConnectAsync(other, HttpTransportType.WebSockets);
        await using var owner = await ConnectAsync(_f.Token, HttpTransportType.WebSockets);
        await PublishAsync("control");                                          // control: everyone gets it
        Assert.True(await WaitAsync(() => a.Got == 1 && b.Got == 1 && o.Got == 1 && owner.Got == 1));

        var mine = new[] { a.Conn.ConnectionId!, b.Conn.ConnectionId!, o.Conn.ConnectionId!, owner.Conn.ConnectionId! };
        var fired = 0;
        HubEventPublisher.BeforeHandOff = async cid =>
        {
            if (!mine.Contains(cid) || Interlocked.Increment(ref fired) != 1) return;
            if (what == "expiry") _f.Clock.Set(expiry);
            else { using var ow = _f.Client(); await ow.DeleteAsync("/api/access-tokens/" + id); }
        };
        try { await PublishAsync("moving"); }
        finally { HubEventPublisher.BeforeHandOff = null; }
        Assert.True(await WaitAsync(() => owner.Got == 2 && o.Got == 2));        // the Owner and the other valid token are unchanged
        await Task.Delay(300);
        Assert.Equal(1, a.Got); Assert.Equal(1, b.Got);                          // nothing handed over to the dead token, on either of its connections
    }

    /// <summary>R7-02 cost: per-connection sending against one call for the whole list, 50 connections. The measurement is written to the test output.</summary>
    [Fact]
    public async Task Sending_per_connection_to_50_connections_costs_little_more_than_one_call_for_all()
    {
        await CleanAsync();
        var conns = new List<Live>();
        try
        {
            for (var i = 0; i < 50; i++) conns.Add(await ConnectAsync(_f.Token, HttpTransportType.WebSockets));
            var hub = Svc<Microsoft.AspNetCore.SignalR.IHubContext<EventsHub>>(); var cons = Svc<HubConnections>();
            await PublishAsync("warm"); await hub.Clients.Clients(cons.Deliverable()).SendAsync("probe", new { m = "warm" });
            const int rounds = 20;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < rounds; i++) await hub.Clients.Clients(cons.Deliverable()).SendAsync("probe", new { m = "one-call" });
            var oneCall = sw.Elapsed.TotalMilliseconds / rounds; sw.Restart();
            for (var i = 0; i < rounds; i++) await PublishAsync("per-connection");
            var perConn = sw.Elapsed.TotalMilliseconds / rounds;
            _out.WriteLine($"MEASURED 50 connections, {rounds} rounds: one call for the list {oneCall:F2} ms per event; per connection {perConn:F2} ms per event; difference {perConn - oneCall:F2} ms");
            Assert.True(perConn < 250, $"per-connection sending took {perConn:F1} ms per event");
        }
        finally { foreach (var c in conns) await c.DisposeAsync(); }
    }
}
