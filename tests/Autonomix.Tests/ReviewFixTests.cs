using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Gateway;
using Autonomix.Platform.Mcp;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Holds the evidence lock, as a slow save of someone else does, until it is disposed.</summary>
internal sealed class EvidenceBusy : IDisposable
{
    private readonly ManualResetEventSlim _release = new(false);
    private readonly Task _writer;
    private readonly EvidenceCheckpointStore _store;

    public EvidenceBusy(TestHost h)
    {
        _store = h.Get<EvidenceCheckpointStore>();
        using var held = new ManualResetEventSlim(false);
        var first = 1;
        _store.Fault = s => { if (s == "before-commit" && Interlocked.Exchange(ref first, 0) == 1) { held.Set(); _release.Wait(TimeSpan.FromSeconds(30)); } };
        _writer = Task.Run(() => h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "busy", null, new { }));
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
    }

    public void Dispose() { _release.Set(); _writer.GetAwaiter().GetResult(); _store.Fault = null; }
}

/// <summary>An event publisher that runs a test's step at an exact point of the program.</summary>
internal sealed class StepPublisher : IEventPublisher
{
    public Func<string, JsonElement, Task>? OnEvent;
    public Task PublishAsync(string name, object payload) => OnEvent?.Invoke(name, JsonSerializer.SerializeToElement(payload, JsonOpts.Default)) ?? Task.CompletedTask;
}

/// <summary>
/// "Refused in memory first, stored after": once the program has started to refuse something, a closed browser tab must not stop it from being stored,
/// or it works again after a restart. A new service or host on the same data stands in for the restart: it knows only what is stored.
/// </summary>
public class StoredAfterBlockTests
{
    private const string Tool = "mcp__docs__search";

    private static async Task<string> TypesAsync(TestHost h, string type)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return string.Join(",", await db.Evidence.Where(e => e.Type == type).Select(e => e.Type).ToListAsync());
    }

    private static async Task Settle(Task t) { try { await t.WaitAsync(TimeSpan.FromSeconds(20)); } catch (OperationCanceledException) { } }

    [Theory]
    [InlineData(false)]      // the request goes away while a save of the token is awaited
    [InlineData(true)]       // while the evidence log is busy: the revocation itself does not wait for it
    public async Task A_revoke_whose_request_goes_away_after_the_token_is_blocked_is_still_stored_and_recorded(bool evidenceBusy)
    {
        using var h = new TestHost();
        using var live = new LiveRequests();
        var s = new AccessTokenService(h.Get<IDbContextFactory<AutonomixDb>>(), h.Get<EvidenceService>(), live);
        var made = await s.CreateAsync("t", ["read"], 1);
        using var running = live.Register(made.Token.Id, made.Token.ExpiresAt, () => { });
        await running.EnterCommitAsync(default);                    // a save of the token is running, so the revoke has to wait for it

        using var tab = new CancellationTokenSource();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Revoking += _ => blocked.TrySetResult();
        var revoke = Task.Run(() => s.RevokeAsync(made.Token.Id, tab.Token));
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (evidenceBusy ? new EvidenceBusy(h) : null)
        {
            tab.Cancel();
            running.ExitCommit();
            if (evidenceBusy) await Task.Delay(300);
        }
        await Settle(revoke);

        var restarted = new AccessTokenService(h.Get<IDbContextFactory<AutonomixDb>>(), h.Get<EvidenceService>());
        Assert.Equal(TokenAuthState.Revoked, (await restarted.AuthenticateAsync(made.Secret)).State);
        Assert.Equal(AccessTokenService.RevokedType, await TypesAsync(h, AccessTokenService.RevokedType));
    }

    private static TestHost McpHost(FakeMcpServer server) => new(o => { o.Mcp.Enabled = true; o.McpGateway.Enabled = true; }, s =>
    {
        s.AddSingleton<IModelProvider>(new FakeProvider().Say("ok"));
        s.AddSingleton<IMcpSessionFactory>(new FakeMcpFactory(server));
    });

    private static async Task<string> ApprovedAsync(TestHost h)
    {
        var mcp = h.Get<McpService>();
        var s = await mcp.CreateAsync(new("docs", "doc search", "local/docs-mcp:1", ["node", "server.js"], new()));
        var probe = await mcp.ProbeAsync(s.Id);
        await mcp.ApproveAsync(s.Id, probe.Manifest.Sha, probe.ImageId);
        return s.Id;
    }

    private static async Task<McpServerStatus?> StoredAsync(TestHost h)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return (await db.Set<McpServer>().AsNoTracking().SingleOrDefaultAsync())?.Status;
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    public async Task An_mcp_server_that_is_turned_off_during_a_long_call_is_stored_as_off_before_the_call_ends_even_if_the_tab_is_closed(string how)
    {
        var inCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new FakeMcpServer { Handler = async (_, _, _) => { inCall.TrySetResult(); await endCall.Task; return new McpCallResult(false, "late"); } };
        using var h = McpHost(server);
        var id = await ApprovedAsync(h);
        var mcp = h.Get<McpService>();
        var call = Task.Run(() => mcp.CallAsync(mcp.Catalog[Tool], JsonDocument.Parse("{\"query\":\"q\"}").RootElement, TimeSpan.FromSeconds(30), default));
        await inCall.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var tab = new CancellationTokenSource();
        var off = Task.Run(async () => { if (how == "disable") await mcp.DisableAsync(id, tab.Token); else await mcp.DeleteAsync(id, tab.Token); });
        var until = DateTime.UtcNow.AddSeconds(5);
        while (mcp.Catalog.TryGetValue(Tool, out var now) && now.Server.Status == McpServerStatus.Approved && DateTime.UtcNow < until) await Task.Delay(10);
        tab.Cancel();
        // The call still runs. If the program ended now, only what is stored would count.
        while (await StoredAsync(h) == McpServerStatus.Approved && DateTime.UtcNow < until) await Task.Delay(20);
        var whileRunning = await StoredAsync(h);
        endCall.SetResult();
        await Settle(off); await Settle(call);

        McpServerStatus? want = how == "disable" ? McpServerStatus.Disabled : null;
        Assert.Equal(want, whileRunning);
        Assert.Equal(want, await StoredAsync(h));
        Assert.Equal("mcp_server_" + how + "d", await TypesAsync(h, "mcp_server_" + how + "d"));
        Assert.True(server.Disposed >= 1, "the container was not stopped");
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("unpublish")]      // the same pattern in the MCP gateway
    public async Task What_the_owner_turns_off_is_stored_even_if_the_tab_is_closed_while_the_evidence_log_is_busy(string how)
    {
        using var h = McpHost(new FakeMcpServer());
        var mcp = h.Get<McpService>(); var gw = h.Get<McpGatewayService>();
        var id = await ApprovedAsync(h);
        var (agent, _) = await h.AddAgentAndWorkspaceAsync();
        var published = await gw.PublishAsync(new("keeper", "NPC", agent.Id));
        using var tab = new CancellationTokenSource();
        Task off;
        using (new EvidenceBusy(h))
        {
            off = Task.Run(async () =>
            {
                if (how == "disable") await mcp.DisableAsync(id, tab.Token);
                else if (how == "delete") await mcp.DeleteAsync(id, tab.Token);
                else await gw.DeleteAsync(published.Id, tab.Token);
            });
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && (how == "unpublish" ? (await gw.VisibleToolsAsync()).Count > 0 : mcp.Catalog[Tool].Server.Status == McpServerStatus.Approved)) await Task.Delay(10);
            await Task.Delay(200);           // it is refused here now, and waits for the log
            tab.Cancel();
            await Task.Delay(100);
        }
        await Settle(off);
        if (how == "unpublish") Assert.Empty(await gw.ListAsync());
        else Assert.Equal(how == "disable" ? McpServerStatus.Disabled : null, await StoredAsync(h));
    }
}

/// <summary>A cancel and the start of the same task meet. Whatever the order, "cancelled" is only said of a task that does not go on running.</summary>
public class CancelRaceTests
{
    private sealed class Race : IDisposable
    {
        public readonly StepPublisher Events = new();
        public readonly TestHost H;
        public readonly TaskCompletionSource<CancellationToken> Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentTask Task = null!;
        public Race()
        {
            var p = new FakeProvider().Step(async (_, ct) => { Asked.TrySetResult(ct); await System.Threading.Tasks.Task.Delay(1500, ct); return new ChatResult("done", [], 1, 1); });
            H = new TestHost(null, s => { s.AddSingleton<IModelProvider>(p); s.AddSingleton<IEventPublisher>(Events); });
        }
        public async Task<Race> CreateAsync()
        {
            var (a, w) = await H.AddAgentAndWorkspaceAsync();
            Task = await H.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
            return this;
        }
        public Task<bool> CancelAsync(CancellationToken ct = default) => System.Threading.Tasks.Task.Run(() => H.Get<TaskService>().CancelAsync(Task.Id, ct));
        public Task RunAsync() => System.Threading.Tasks.Task.Run(() => H.Get<TaskEngine>().ProcessAsync(Task.Id, default));
        /// <summary>Runs <paramref name="step"/> once inside the next evidence save, while that save holds the log.</summary>
        public void InNextSave(Action step)
        {
            var first = 1;
            H.Get<EvidenceCheckpointStore>().Fault = s => { if (s == "before-commit" && Interlocked.Exchange(ref first, 0) == 1) step(); };
        }
        public async Task<(AgentTaskStatus Status, string[] Records)> EndAsync()
        {
            await using var db = await H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
            return ((await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == Task.Id)).Status, await db.Evidence.Where(e => e.TaskId == Task.Id).OrderBy(e => e.Id).Select(e => e.Type).ToArrayAsync());
        }
        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task A_cancel_that_read_the_task_as_queued_while_it_was_being_started_stops_the_run()
    {
        using var r = await new Race().CreateAsync();
        Task<bool>? cancel = null;
        r.InNextSave(() => { cancel = r.CancelAsync(); Thread.Sleep(400); });       // the start holds the log; the cancel reads Queued and waits
        await r.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(await cancel!);
        var (status, records) = await r.EndAsync();
        Assert.Equal(AgentTaskStatus.Cancelled, status);
        Assert.Equal(["task_created", "task_started"], records[..2]);
        Assert.Contains("cancel_requested", records);
        Assert.Contains("task_finished", records);
        Assert.DoesNotContain("task_cancelled_before_start", records);
    }

    [Fact]
    public async Task A_start_that_read_the_task_as_queued_while_it_was_being_cancelled_does_not_run_it()
    {
        using var r = await new Race().CreateAsync();
        Task? run = null;
        r.InNextSave(() => { run = r.RunAsync(); Thread.Sleep(400); });
        Assert.True(await r.CancelAsync());
        await run!.WaitAsync(TimeSpan.FromSeconds(20));
        var (status, records) = await r.EndAsync();
        Assert.False(r.Asked.Task.IsCompleted, "the model was asked for a cancelled task");
        Assert.Equal(AgentTaskStatus.Cancelled, status);
        Assert.Equal(["task_created", "task_cancelled_before_start"], records);
    }

    [Fact]
    public async Task A_cancel_right_after_the_task_is_shown_as_running_is_not_lost()
    {
        using var r = await new Race().CreateAsync();
        bool? answered = null;
        r.Events.OnEvent = async (name, e) =>
        {
            if (name == "task" && e.GetProperty("status").GetString() == "Running" && answered == null) answered = await r.CancelAsync();
        };
        await r.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(answered);
        Assert.Equal(AgentTaskStatus.Cancelled, (await r.EndAsync()).Status);
    }

    [Fact]
    public async Task A_task_that_is_taken_from_the_queue_twice_can_still_be_cancelled()
    {
        using var r = await new Race().CreateAsync();
        var run = r.RunAsync();
        await r.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await r.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));                       // queued again at a start, say: nothing to do
        Assert.True(await r.CancelAsync());
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(AgentTaskStatus.Cancelled, (await r.EndAsync()).Status);
    }

    [Fact]
    public async Task A_cancel_that_stopped_the_run_is_recorded_even_if_the_tab_is_closed()
    {
        using var r = await new Race().CreateAsync();
        var run = r.RunAsync();
        var runToken = await r.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var tab = new CancellationTokenSource();
        Task<bool> cancel;
        using (new EvidenceBusy(r.H))
        {
            cancel = r.CancelAsync(tab.Token);
            Assert.True(SpinWait.SpinUntil(() => runToken.IsCancellationRequested, 5000));
            await Task.Delay(100);
            tab.Cancel();
            await Task.Delay(100);
        }
        try { await cancel; } catch (OperationCanceledException) { }
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("cancel_requested", (await r.EndAsync()).Records);
    }
}

/// <summary>An access token is revoked while a run it asked for has begun. The request stores nothing new, but what it had begun is closed.</summary>
[Collection("docker")]
public class CutDuringRunTests
{
    private const string Verify = "py-unittest";

    private sealed class Setup : IDisposable
    {
        public readonly StepPublisher Events = new();
        public readonly LiveRequests Live = new();
        public TestHost H = null!; public WorkItemService Svc = null!; public WorkItem Item = null!;
        public static async Task<Setup> CreateAsync(string image = DockerFactAttribute.Image)
        {
            var s = new Setup();
            s.H = new TestHost(o =>
            {
                o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
                o.RunProfiles.Add(new RunProfile { Id = Verify, Image = image, TimeoutSeconds = 60, MemoryMb = 256, Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"] });
            }, x => { x.AddSingleton<IModelProvider>(new FakeProvider().Say("ok")); x.AddSingleton<IEventPublisher>(s.Events); x.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);
            await s.H.Get<AgentService>().SeedDefaultsAsync();
            var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(s.H.DataDir, "repos"));
            s.Svc = s.H.Get<WorkItemService>();
            var project = await s.Svc.CreateProjectAsync("calc", repo, "main", Verify);
            s.Item = await s.Svc.CreateWorkItemAsync(project.Id, "Fix add", "Fix add()", ["src"]);
            await File.WriteAllTextAsync(Path.Combine(s.Item.WorktreePath, "src", "calc.py"), RepoFixture.FixedCalc);
            return s;
        }

        /// <summary>Runs the work as a request of an access token that is cut (as by a revoke) at the first event that matches.</summary>
        public async Task<Exception?> CutAtAsync(Func<string, JsonElement, bool> at, Func<CancellationToken, Task> work)
        {
            using var aborted = new CancellationTokenSource();
            using var request = Live.Register("tok", DateTime.UtcNow.AddHours(1), aborted.Cancel);
            var cut = false;
            Events.OnEvent = async (n, e) => { if (!cut && at(n, e)) { cut = true; await request.CutAsync(); } };
            LiveRequests.Current = request;
            try { await work(aborted.Token); return null; }
            catch (Exception e) { return e; }
            finally { LiveRequests.Current = null; Events.OnEvent = null; Assert.True(cut, "the request was never cut"); }
        }
        public async Task<string[]> RecordsAsync()
        {
            await using var db = await H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
            return await db.Evidence.OrderBy(e => e.Id).Select(e => e.Type).ToArrayAsync();
        }
        public void Dispose() { Live.Dispose(); H.Dispose(); }
    }

    private static Func<string, JsonElement, bool> Status(string status) => (n, e) => n == "workitem" && e.GetProperty("status").GetString() == status;

    [Fact]
    public async Task A_developer_run_that_never_started_does_not_leave_the_item_developing()
    {
        using var s = await Setup.CreateAsync();
        var before = s.Item.Status;
        Assert.IsAssignableFrom<OperationCanceledException>(await s.CutAtAsync(Status("Developing"), ct => s.Svc.StartDeveloperAsync(s.Item.Id, ct, RunBy.Token)));
        var after = (await s.Svc.GetAsync(s.Item.Id))!;
        Assert.Equal((before, null), (after.Status, after.DeveloperTaskId));
        Assert.DoesNotContain("task_created", await s.RecordsAsync());               // the request's own change is still refused
    }

    [Fact]
    public async Task A_verification_that_never_ran_does_not_leave_the_item_verifying_and_says_so()
    {
        using var s = await Setup.CreateAsync("autonomix/no-such-image:0");
        Assert.NotNull(await s.CutAtAsync(Status("Verifying"), ct => s.Svc.VerifyAsync(s.Item.Id, ct, RunBy.Token)));
        var after = (await s.Svc.GetAsync(s.Item.Id))!;
        Assert.NotEqual(WorkItemStatus.Verifying, after.Status);
        Assert.Null(after.VerificationPassed);
        Assert.Contains("verification_unavailable", await s.RecordsAsync());
    }

    [DockerFact]
    public async Task A_result_that_comes_after_the_cut_is_not_stored_as_verified_but_the_run_is_recorded_and_the_item_is_free_again()
    {
        using var s = await Setup.CreateAsync();
        Assert.IsAssignableFrom<OperationCanceledException>(await s.CutAtAsync((n, e) => n == "evidence" && e.GetProperty("type").GetString() == "container_run", ct => s.Svc.VerifyAsync(s.Item.Id, ct, RunBy.Token)));
        var after = (await s.Svc.GetAsync(s.Item.Id))!;
        Assert.Equal((s.Item.Status, null, null), (after.Status, after.VerificationPassed, after.VerifiedDiffSha));
        var records = await s.RecordsAsync();
        Assert.Contains("container_run", records);
        Assert.DoesNotContain("verification_passed", records);
        Assert.Contains("verification_unavailable", records);
        Assert.True((await s.Svc.VerifyAsync(s.Item.Id)).Passed_);                    // the Owner can verify it at once
    }

    [DockerFact]
    public async Task A_verification_of_a_file_that_cannot_be_opened_fails_and_names_the_file()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var s = await Setup.CreateAsync();
        WholeSnapshotTests.Ws.WriteUnopenable(s.Item.WorktreePath, "tests");
        var e = await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.VerifyAsync(s.Item.Id));
        Assert.Contains("tests/test_", e.Message);
        var after = (await s.Svc.GetAsync(s.Item.Id))!;
        Assert.Equal((WorkItemStatus.Failed, null), (after.Status, after.VerificationPassed));
        Assert.DoesNotContain("container_run", await s.RecordsAsync());
    }

    [DockerFact]
    public async Task A_container_that_was_running_when_the_token_was_cut_is_recorded()
    {
        using var s = await Setup.CreateAsync();
        using var aborted = new CancellationTokenSource();
        using var request = s.Live.Register("tok", DateTime.UtcNow.AddHours(1), aborted.Cancel);
        var profile = new RunProfile { Id = "slow", Image = DockerFactAttribute.Image, TimeoutSeconds = 30, MemoryMb = 128, Command = ["python", "-c", "import time; time.sleep(20)"] };
        LiveRequests.Current = request;
        try
        {
            var run = s.H.Get<ContainerRunner>().RunAsync(profile, s.Item.WorktreePath, null, aborted.Token);
            await Task.Delay(1500);
            await request.CutAsync();
            try { await run; } catch (OperationCanceledException) { }
        }
        finally { LiveRequests.Current = null; }
        Assert.Contains("container_run", await s.RecordsAsync());
    }

    [Fact]
    public async Task A_gateway_call_that_ran_is_recorded_although_its_token_was_cut_meanwhile()
    {
        using var live = new LiveRequests();
        using var request = live.Register("tok", DateTime.UtcNow.AddHours(1), () => { });
        using var h = new TestHost(o => o.McpGateway.Enabled = true, x => x.AddSingleton<IModelProvider>(new FakeProvider().Step(async (_, _) => { await request.CutAsync(); return new ChatResult("hello", [], 1, 1); })));
        var (agent, _) = await h.AddAgentAndWorkspaceAsync();
        await h.Get<McpGatewayService>().PublishAsync(new("keeper", "NPC", agent.Id));
        LiveRequests.Current = request;
        try { await h.Get<McpGatewayService>().CallAsync("keeper", "hi", new("tok", "client")); }
        catch (OperationCanceledException) { }
        finally { LiveRequests.Current = null; }
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.Equal(1, await db.Evidence.CountAsync(e => e.Type == "mcp_gateway.call"));
    }
}

/// <summary>What a run is given must be all of the workspace, or the run must not happen. Links are still never followed.</summary>
public class WholeSnapshotTests
{
    [DllImport("libc", SetLastError = true)] private static extern int open(byte[] path, int flags, int mode);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);

    internal sealed class Ws : IDisposable
    {
        public readonly string Base = Path.Combine(Path.GetTempPath(), "autonomix-whole-" + Guid.NewGuid().ToString("N"));
        public readonly string Root;
        public Ws() { Root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Base, "ws")).FullName); Write("tests/test_ok.py", "ok"); }
        public void Write(string rel, string text) { var f = Path.Combine(Root, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, text); }
        public (string Dest, int Files) Snapshot()
        {
            var dest = Directory.CreateDirectory(Path.Combine(Base, "snap-" + Guid.NewGuid().ToString("N")[..6])).FullName;
            return (dest, ContainerRunner.Snapshot(Root, dest, default).Files);
        }
        /// <summary>A name that is no valid UTF-8 cannot be opened through .NET. Linux only: macOS refuses to make one.</summary>
        public void WriteUnopenable(string folder) => WriteUnopenable(Root, folder);
        public static void WriteUnopenable(string root, string folder)
        {
            var fd = open([.. Encoding.UTF8.GetBytes(Path.Combine(root, folder) + "/test_"), 0xFF, .. ".py\0"u8], 0x41 /* O_WRONLY|O_CREAT */, 0x1A4);
            Assert.True(fd >= 0); close(fd);
        }
        public void Dispose() { try { Directory.Delete(Base, true); } catch { } }
    }

    [Fact]
    public void A_file_that_cannot_be_opened_stops_the_snapshot_and_is_named()
    {
        if (!SafeFs.Supported || !OperatingSystem.IsLinux()) return;
        using var ws = new Ws();
        ws.WriteUnopenable("tests");
        var e = Assert.Throws<IOException>(() => ws.Snapshot());
        Assert.Contains("tests/test_", e.Message);
    }

    [Theory]
    [InlineData("tests/test_no.py", false)]
    [InlineData("closed", true)]
    public void A_file_or_folder_without_the_right_to_read_it_stops_the_snapshot_and_is_named(string rel, bool folder)
    {
        if (!SafeFs.Supported || Environment.IsPrivilegedProcess) return;           // root may read everything
        using var ws = new Ws();
        ws.Write(folder ? rel + "/test_no.py" : rel, "no");
        var full = Path.Combine(ws.Root, rel);
        File.SetUnixFileMode(full, UnixFileMode.None);
        try { Assert.Contains(rel, Assert.Throws<IOException>(() => ws.Snapshot()).Message); }
        finally { File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Theory]
    [InlineData("tests/test\\_odd.py")]
    [InlineData("odd\\folder/test_in.py")]
    [InlineData("~old/test_in.py")]
    public void Names_an_agent_may_not_use_are_still_part_of_what_is_tested(string rel)
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        ws.Write(rel, "odd");
        var (dest, files) = ws.Snapshot();
        Assert.Equal((2, "odd"), (files, File.ReadAllText(Path.Combine(dest, rel))));
    }

    [Fact]
    public void A_deep_folder_does_not_stop_the_snapshot()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        var rel = string.Join('/', Enumerable.Repeat(new string('d', 60), 8)) + "/test_deep.py";
        Assert.True(rel.Length > PathGuard.MaxPathChars);
        ws.Write(rel, "deep");
        var (dest, files) = ws.Snapshot();
        Assert.Equal((2, "deep"), (files, File.ReadAllText(Path.Combine(dest, rel))));
    }

    [Fact]
    public void On_a_file_system_that_does_not_report_types_folders_are_folders_and_links_are_links()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        ws.Write("src/deep/a.py", "a");
        File.WriteAllText(Path.Combine(ws.Base, "outside.txt"), "outside");
        File.CreateSymbolicLink(Path.Combine(ws.Root, "link.txt"), Path.Combine(ws.Base, "outside.txt"));
        Directory.CreateSymbolicLink(Path.Combine(ws.Root, "linked"), ws.Base);
        SafeFs.TypesUnknown = true;
        try
        {
            var list = SafeFs.List(ws.Root, "").ToDictionary(e => e.Name);
            Assert.True(list["src"] is { IsDirectory: true, IsLink: false } && list["tests"].IsDirectory);
            Assert.True(list["link.txt"].IsLink && list["linked"] is { IsLink: true, IsDirectory: false });
            var (dest, files) = ws.Snapshot();
            Assert.Equal(2, files);
            Assert.True(File.Exists(Path.Combine(dest, "src", "deep", "a.py")));
            Assert.False(Path.Exists(Path.Combine(dest, "link.txt")) || Path.Exists(Path.Combine(dest, "linked")));
        }
        finally { SafeFs.TypesUnknown = false; }
    }

    [Fact]
    public void A_link_is_still_left_out_and_never_followed()
    {
        if (!SafeFs.Supported) return;
        using var ws = new Ws();
        File.WriteAllText(Path.Combine(ws.Base, "outside.txt"), "outside");
        File.CreateSymbolicLink(Path.Combine(ws.Root, "tests", "link.txt"), Path.Combine(ws.Base, "outside.txt"));
        File.CreateSymbolicLink(Path.Combine(ws.Root, "tests", "broken.txt"), Path.Combine(ws.Base, "none"));
        var (dest, files) = ws.Snapshot();
        Assert.Equal(1, files);
        Assert.Equal(["test_ok.py"], Directory.GetFileSystemEntries(Path.Combine(dest, "tests")).Select(Path.GetFileName));
        Assert.Throws<IOException>(() => SafeFs.OpenRead(ws.Root, "tests/link.txt"));
    }

    [Fact]
    public async Task An_agent_is_told_of_files_that_cannot_be_read()
    {
        if (!SafeFs.Supported || !OperatingSystem.IsLinux()) return;
        var p = new FakeProvider().Call("list_files", new { path = "." }).Call("search_files", new { query = "needle" }).Say("done");
        using var h = new TestHost(null, s => s.AddSingleton<IModelProvider>(p));
        using var ws = new Ws();
        ws.WriteUnopenable("tests"); ws.WriteUnopenable(".");
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(["list_files", "search_files"], [], []), root: ws.Root);
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
        var done = await h.WaitFinalAsync(t.Id);
        var replies = (await h.Get<TaskService>().MessagesAsync(done.SessionId)).Where(m => m.Role == "tool").Select(m => m.Content).ToList();
        Assert.Contains("not readable", replies[0]);
        Assert.Contains("2 files or folders could not be read", replies[1]);
    }
}

public class SlowClientAndMissingRecordTests : IClassFixture<CutFixture>
{
    private readonly CutFixture _f;
    public SlowClientAndMissingRecordTests(CutFixture f) => _f = f;

    [Fact]
    public async Task A_client_that_stops_reading_does_not_keep_events_from_the_others_and_is_closed()
    {
        var slow = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_f.Port}/hub?access_token={_f.Token}"), default);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, default);
                slow.Add(ws);                                                        // and never reads
            }
            var got = 0;
            await using var owner = new HubConnectionBuilder().WithUrl(_f.Base + "/hub", o => o.AccessTokenProvider = () => Task.FromResult<string?>(_f.Token)).Build();
            owner.On<JsonElement>("big", _ => Interlocked.Increment(ref got));
            await owner.StartAsync();
            var connections = _f.App.Services.GetRequiredService<Autonomix.Api.HubConnections>();
            Assert.True(SpinWait.SpinUntil(() => connections.Deliverable().Count >= 5, 5000));

            var events = _f.App.Services.GetRequiredService<IEventPublisher>();
            var text = new string('x', 2_000_000);
            var all = Task.Run(async () => { for (var i = 0; i < 20; i++) await events.PublishAsync("big", new { text }); });
            Assert.True(await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15))) == all, $"publishing still waits for a client that does not read (the Owner has {got} of 20)");
            Assert.True(SpinWait.SpinUntil(() => got == 20, 10000), $"the Owner got {got} of 20 events");
            Assert.True(SpinWait.SpinUntil(() => connections.Deliverable().Count == 1, 10000), "a client that does not read is still handed events");
        }
        finally { foreach (var ws in slow) { ws.Abort(); ws.Dispose(); } }
    }

    [Fact]
    public async Task The_list_of_tokens_shows_a_revocation_whose_record_is_missing_until_it_is_written()
    {
        using var owner = _f.Client();
        async Task Sql(string sql)
        {
            await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
        }
        async Task<string> NewAsync(string name) => JsonDocument.Parse(await (await owner.PostAsJsonAsync("/api/access-tokens", new { name, scopes = new[] { "read" }, expiresInDays = 1 })).Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetProperty("id").GetString()!;
        async Task<bool?> MissingAsync(string id)
        {
            var t = (await owner.GetFromJsonAsync<JsonElement>("/api/access-tokens")).GetProperty("tokens").EnumerateArray().Single(t => t.GetProperty("id").GetString() == id);
            return t.TryGetProperty("revocationRecordMissing", out var m) ? m.GetBoolean() : null;
        }
        var (active, whole, partial) = (await NewAsync("active"), await NewAsync("whole"), await NewAsync("partial"));
        await owner.DeleteAsync("/api/access-tokens/" + whole);
        await Sql("CREATE TRIGGER no_rec BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" = 'access_token.revoked' BEGIN SELECT RAISE(ABORT, 'no'); END");
        try { Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync("/api/access-tokens/" + partial)).StatusCode); }
        finally { await Sql("DROP TRIGGER no_rec"); }
        Assert.Equal((false, false, true), (await MissingAsync(active), await MissingAsync(whole), await MissingAsync(partial)));
        await owner.DeleteAsync("/api/access-tokens/" + partial);
        Assert.False(await MissingAsync(partial));
    }
}
