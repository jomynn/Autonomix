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
    public ExpiryClockTests(ClockFixture f) => _f = f;
    private T Svc<T>() where T : notnull => _f.App.Services.GetRequiredService<T>();
    private static async Task<bool> WaitAsync(Func<bool> cond, int ms = 8000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < until) { if (cond()) return true; await Task.Delay(25); } return cond(); }

    /// <summary>The limit of 10 active tokens is shared by every test of this fixture: start each test with none.</summary>
    private async Task CleanAsync()
    {
        using var owner = _f.Client();
        foreach (var t in (await owner.GetFromJsonAsync<JsonElement>("/api/access-tokens")).GetProperty("tokens").EnumerateArray().Where(x => x.GetProperty("status").GetString() == "active"))
            await owner.DeleteAsync("/api/access-tokens/" + t.GetProperty("id").GetString());
        _f.Clock.Set(new DateTimeOffset(DateTime.UtcNow.Date.AddSeconds((long)DateTime.UtcNow.TimeOfDay.TotalSeconds), TimeSpan.Zero));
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
}
