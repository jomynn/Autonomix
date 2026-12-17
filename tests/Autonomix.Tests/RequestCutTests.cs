using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>The real program, started once, with the MCP gateway on.</summary>
public sealed class CutFixture : IAsyncLifetime
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "autonomix-cut-" + Guid.NewGuid().ToString("N"));
    public Microsoft.AspNetCore.Builder.WebApplication App { get; private set; } = null!;
    public string Base { get; private set; } = "";
    public int Port { get; private set; }
    public string Token { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        App = ApiApp.Build(["--urls", $"http://127.0.0.1:{Port}", "--Autonomix:DataDir", DataDir, "--environment", "Production",
            "--Autonomix:McpGateway:Enabled", "true", "--Autonomix:McpGateway:CallsPerMinutePerToken", "1000"]);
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
/// R5-01 and R5-02: a revoked (or expired) access token loses everything at once, over real HTTP with the real program. Open connections are cut,
/// a request that passed the gate before the revoke saves nothing after it, and an Owner connection or another token is not touched.
/// </summary>
public class RequestCutTests : IClassFixture<CutFixture>
{
    private readonly CutFixture _f;
    public RequestCutTests(CutFixture f) => _f = f;

    private T Svc<T>() where T : notnull => _f.App.Services.GetRequiredService<T>();

    private async Task<(string Id, string Secret)> NewTokenAsync(string name, params string[] scopes)
    {
        using var owner = _f.Client();
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes = scopes.Length == 0 ? new[] { "read" } : scopes, expiresInDays = 3 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    private async Task<HttpStatusCode> RevokeAsync(string id) { using var owner = _f.Client(); return (await owner.DeleteAsync("/api/access-tokens/" + id)).StatusCode; }

    private static async Task<bool> WaitAsync(Func<bool> cond, int ms = 8000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < until) { if (cond()) return true; await Task.Delay(25); } return cond(); }

    private sealed class Live : IAsyncDisposable
    {
        public HubConnection Conn = null!;
        public int Got; public string? Err;
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask DisposeAsync() { try { await Conn.DisposeAsync(); } catch { } }
    }

    private async Task<Live> ConnectAsync(string bearer, HttpTransportType transport)
    {
        var l = new Live();
        l.Conn = new HubConnectionBuilder().WithUrl(_f.Base + "/hub", o => { o.Transports = transport; o.AccessTokenProvider = () => Task.FromResult<string?>(bearer); }).Build();
        l.Conn.On<JsonElement>("probe", _ => Interlocked.Increment(ref l.Got));
        l.Conn.Closed += e => { l.Err = e?.ToString(); l.Closed.TrySetResult(); return Task.CompletedTask; };
        await l.Conn.StartAsync();
        return l;
    }

    private Task PublishAsync(string m) => Svc<IEventPublisher>().PublishAsync("probe", new { m });

    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task No_event_arrives_after_the_revoke_is_acknowledged_on_any_transport_and_other_connections_stay_open(HttpTransportType transport)
    {
        var (id, secret) = await NewTokenAsync("cut-" + transport);
        var (otherId, otherSecret) = await NewTokenAsync("cut-other-" + transport);
        await using var victim = await ConnectAsync(secret, transport);
        await using var other = await ConnectAsync(otherSecret, transport);
        await using var owner = await ConnectAsync(_f.Token, transport);
        await Task.Delay(500); await PublishAsync("before");
        Assert.True(await WaitAsync(() => victim.Got == 1 && other.Got == 1 && owner.Got == 1), $"victim {victim.Got} other {other.Got} owner {owner.Got} ownerId {owner.Conn.ConnectionId} deliverable {string.Join(",", Svc<HubConnections>().Deliverable())} state {owner.Conn.State} err {owner.Err}");

        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));
        for (var i = 0; i < 3; i++) await PublishAsync("after" + i);                  // straight after the acknowledgement
        Assert.True(await WaitAsync(() => other.Got == 4 && owner.Got == 4));
        await Task.Delay(300);
        Assert.Equal(1, victim.Got);                                                  // nothing arrived after the revoke
        Assert.True(await Task.WhenAny(victim.Closed.Task, Task.Delay(8000)) == victim.Closed.Task, "the revoked connection was not closed");
        Assert.Equal(HubConnectionState.Connected, other.Conn.State);
        Assert.Equal(HubConnectionState.Connected, owner.Conn.State);
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0));
        if (transport != HttpTransportType.LongPolling)                               // (a long poll is between two requests now and then)
            Assert.True(Svc<LiveRequests>().CountFor(otherId) >= 1);                  // the other token's connection is still registered
    }

    // ---- a request held between the gate and its change -------------------------------------------------------------------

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

    private async Task<(int Tasks, int Records)> CountsAsync()
    {
        await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return (await db.Tasks.CountAsync(), await db.Evidence.CountAsync(e => e.Type == "task_created"));
    }

    private async Task<(string Agent, string Workspace)> SandboxAsync()
    {
        using var owner = _f.Client();
        var ws = JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/workspaces", new { name = "cut " + Guid.NewGuid().ToString("N")[..6] })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        return ((await Svc<AgentService>().GetByNameAsync("Assistant"))!.Id, ws);
    }

    private static async Task<string> RawAsync(int port, string head, string firstBody, Func<Task> between, string restBody)
    {
        using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(head)); await s.WriteAsync(Encoding.UTF8.GetBytes(firstBody)); await s.FlushAsync();
        await between();
        try { await s.WriteAsync(Encoding.UTF8.GetBytes(restBody)); await s.FlushAsync(); } catch (IOException) { return "closed"; } catch (SocketException) { return "closed"; }
        var buf = new byte[4096];
        try
        {
            using var cts = new CancellationTokenSource(8000);
            var n = await s.ReadAsync(buf, cts.Token);
            return n == 0 ? "closed" : Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0];
        }
        catch (IOException) { return "closed"; } catch (SocketException) { return "closed"; } catch (OperationCanceledException) { return "timeout"; }
    }

    private static string Head(string path, string secret, int len) =>
        $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {secret}\r\nContent-Type: application/json\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";

    [Fact]
    public async Task A_task_request_with_headers_and_part_of_the_body_sent_creates_nothing_when_the_token_is_revoked_before_the_rest_arrives()
    {
        var (agent, ws) = await SandboxAsync();
        var (id, secret) = await NewTokenAsync("held-task", "tasks:create");
        var body = JsonSerializer.Serialize(new { agentId = agent, workspaceId = ws, prompt = "held request" });
        var split = body.Length / 2;
        // control: the same split request with no revoke works, so the refusal below is the revoke's doing
        var (_, okSecret) = await NewTokenAsync("held-task-control", "tasks:create");
        var control = await CountsAsync();
        Assert.Contains("200", await RawAsync(_f.Port, Head("/api/tasks", okSecret, Encoding.UTF8.GetByteCount(body)), body[..split], () => Task.Delay(300), body[split..]));
        Assert.Equal(control.Tasks + 1, (await CountsAsync()).Tasks);
        var before = await CountsAsync();
        var result = await RawAsync(_f.Port, Head("/api/tasks", secret, Encoding.UTF8.GetByteCount(body)), body[..split],
            async () => { Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id)); await Task.Delay(300); }, body[split..]);
        Assert.DoesNotContain("200", result);                                         // no success reaches the client
        await Task.Delay(300);
        Assert.Equal(before, await CountsAsync());                                    // and no task was created
        Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0));
    }

    [Theory]
    [InlineData(0)]   // held in the gate (its own record of the use)
    [InlineData(1)]   // held right before the task and its record are saved
    public async Task A_request_held_right_before_its_change_is_refused_when_the_token_is_revoked_and_nothing_is_stored(int skip)
    {
        var (agent, ws) = await SandboxAsync();
        var (id, secret) = await NewTokenAsync("held-save-" + skip, "tasks:create");
        var before = await CountsAsync();
        using var hold = new Hold(Svc<EvidenceCheckpointStore>(), skip);
        using var http = _f.Client(secret);
        var call = http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "held at save" });
        Assert.True(await Task.Run(() => hold.Reached.Wait(10000)), "the request never reached its save");
        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));
        hold.Release.Set();
        var failed = false; HttpStatusCode? code = null;
        try { code = (await call).StatusCode; } catch (HttpRequestException) { failed = true; }
        Assert.True(failed || code != HttpStatusCode.OK, "the client was told it worked");
        Assert.Equal(before, await CountsAsync());
        Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
    }

    [Fact]
    public async Task A_revoke_that_races_a_state_change_leaves_the_change_and_its_evidence_both_stored_or_both_absent()
    {
        var (agent, ws) = await SandboxAsync();
        var stored = 0; var refused = 0;
        for (var i = 0; i < 8; i++)
        {
            var (id, secret) = await NewTokenAsync("race-" + i, "tasks:create");
            var before = await CountsAsync();
            using var hold = new Hold(Svc<EvidenceCheckpointStore>(), 1);
            using var http = _f.Client(secret);
            var call = http.PostAsJsonAsync("/api/tasks", new { agentId = agent, workspaceId = ws, prompt = "race " + i });
            Assert.True(await Task.Run(() => hold.Reached.Wait(10000)));
            var revoke = Task.Run(() => RevokeAsync(id));
            if (i % 2 == 0) await Task.Delay(i * 5);
            hold.Release.Set();                                                       // the change and the revoke now race
            Assert.Equal(HttpStatusCode.OK, await revoke);
            HttpStatusCode? code = null; try { code = (await call).StatusCode; } catch (HttpRequestException) { }
            var after = await CountsAsync();
            Assert.Equal(after.Tasks - before.Tasks, after.Records - before.Records);  // both or neither
            if (after.Tasks > before.Tasks) stored++; else refused++;
            if (code == HttpStatusCode.OK) Assert.Equal(1, after.Tasks - before.Tasks);  // success only when it was stored
            Assert.True((await Svc<EvidenceService>().VerifyChainAsync()).Ok);
        }
        Assert.Equal(8, stored + refused);
    }

    [Fact]
    public async Task A_work_item_start_held_in_the_gate_is_refused_after_the_revoke_and_changes_nothing()
    {
        var (id, secret) = await NewTokenAsync("held-start", "work-items:run");
        var before = await CountsAsync();
        using var hold = new Hold(Svc<EvidenceCheckpointStore>(), 0);
        using var http = _f.Client(secret);
        var call = http.PostAsync("/api/work-items/doesnotmatter/start", null);
        Assert.True(await Task.Run(() => hold.Reached.Wait(10000)));
        Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id));
        hold.Release.Set();
        var failed = false; HttpStatusCode? code = null;
        try { code = (await call).StatusCode; } catch (HttpRequestException) { failed = true; }
        Assert.True(failed || code == HttpStatusCode.Unauthorized || code == HttpStatusCode.InternalServerError, $"unexpected {code}");
        Assert.Equal(before, await CountsAsync());
        await using var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.DoesNotContain(await db.Evidence.Select(e => e.DataJson).ToListAsync(), d => d.Contains(id) && d.Contains("held-start") && d.Contains("/start"));
    }

    [Fact]
    public async Task An_MCP_gateway_request_with_part_of_the_body_sent_gets_no_success_after_the_revoke_and_creates_no_task()
    {
        var (id, secret) = await NewTokenAsync("held-mcp", "mcp:invoke");
        var before = await CountsAsync();
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "ping" });
        var split = body.Length / 2;
        var (_, okSecret) = await NewTokenAsync("held-mcp-control", "mcp:invoke");     // control: the same split request without a revoke succeeds
        Assert.Contains("200", await RawAsync(_f.Port, Head("/mcp", okSecret, body.Length), body[..split], () => Task.Delay(300), body[split..]));
        var result = await RawAsync(_f.Port, Head("/mcp", secret, body.Length), body[..split],
            async () => { Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id)); await Task.Delay(300); }, body[split..]);
        Assert.False(result.Contains("200"), "got: " + result);
        Assert.Equal(before, await CountsAsync());
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0));
    }

    // ---- expiry ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_connection_open_when_its_token_expires_is_closed_and_an_Owner_connection_is_not()
    {
        var (id, secret) = await NewTokenAsync("expiring");
        await using (var db = await Svc<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())      // the token has a few seconds left when it connects
        {
            var t = await db.Set<AccessToken>().SingleAsync(x => x.Id == id);
            t.ExpiresAt = DateTime.UtcNow.AddSeconds(4);
            await db.SaveChangesAsync();
        }
        await using var live = await ConnectAsync(secret, HttpTransportType.WebSockets);
        await using var owner = await ConnectAsync(_f.Token, HttpTransportType.WebSockets);
        Assert.Equal(HubConnectionState.Connected, live.Conn.State);
        Assert.True(await Task.WhenAny(live.Closed.Task, Task.Delay(10000)) == live.Closed.Task, "the connection outlived its token");
        Assert.Equal(HubConnectionState.Connected, owner.Conn.State);
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(secret, HttpTransportType.WebSockets));
    }

    // ---- the registry ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Repeated_connect_revoke_and_disconnect_leaves_the_registry_empty()
    {
        for (var i = 0; i < 12; i++)
        {
            var (id, secret) = await NewTokenAsync("loop-" + i);
            var c = await ConnectAsync(secret, i % 3 == 0 ? HttpTransportType.LongPolling : HttpTransportType.WebSockets);
            if (i % 2 == 0) { Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id)); await c.DisposeAsync(); }
            else { await c.DisposeAsync(); Assert.Equal(HttpStatusCode.OK, await RevokeAsync(id)); }
            Assert.True(await WaitAsync(() => Svc<LiveRequests>().CountFor(id) == 0), $"round {i} left a request behind");
        }
        Assert.True(await WaitAsync(() => Svc<LiveRequests>().Count == 0), "the registry is not empty");
    }
}
