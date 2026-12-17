using System.Collections.Concurrent;
using System.Text.Json;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Autonomix.Tests;

/// <summary>
/// Work order 3, Fix 2: every state change of an approval is saved together with its record. For each step the evidence insert is made to
/// fail (a SQLite trigger): the state must not change, the log and checkpoint must not move, and the step must work once the cause is gone.
/// </summary>
public class ApprovalLifecycleTests
{
    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string c) => new L(Lines);
        public void Dispose() { }
        private sealed class L(ConcurrentQueue<string> q) : ILogger
        {
            public IDisposable? BeginScope<T>(T state) where T : notnull => null;
            public bool IsEnabled(LogLevel l) => true;
            public void Log<T>(LogLevel l, EventId e, T state, Exception? ex, Func<T, Exception?, string> f) => q.Enqueue(l + " " + f(state, ex));
        }
    }

    private static readonly JsonElement Args = JsonDocument.Parse("{\"path\":\"a\"}").RootElement;

    private sealed record Ctx(TestHost H, Capture Logs) : IDisposable
    {
        public ApprovalService Approvals => H.Get<ApprovalService>();
        public void Dispose() => H.Dispose();
    }

    private static Ctx Setup(IEventPublisher? events = null)
    {
        var logs = new Capture();
        return new Ctx(new TestHost(null, s => { s.AddLogging(b => b.AddProvider(logs)); if (events != null) s.AddSingleton(events); }), logs);
    }

    /// <summary>Holds back the event of a decision, as a slow subscriber would: the waiter is released only after the event.</summary>
    private sealed class SlowEvents(TimeSpan delay) : IEventPublisher
    {
        public Task PublishAsync(string name, object payload) =>
            name == "approval" && JsonSerializer.Serialize(payload).Contains("\"status\":\"Approved\"") ? Task.Delay(delay) : Task.CompletedTask;
    }

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
    private static async Task Sql(TestHost h, string sql) { await using var db = await Db(h); await db.Database.ExecuteSqlRawAsync(sql); }

    /// <summary>Fails the insert of records of these types; when <paramref name="like"/> is given only those whose data contains it.</summary>
    private static Task Break(TestHost h, string name, string[] types, string? like = null) =>
        Sql(h, $"CREATE TRIGGER {name} BEFORE INSERT ON \"Evidence\" WHEN NEW.\"Type\" IN ({string.Join(",", types.Select(t => $"'{t}'"))})"
             + (like == null ? "" : $" AND (NEW.\"DataJson\" LIKE '%{like}%' OR NEW.\"TaskId\" = '{like}')") + " BEGIN SELECT RAISE(ABORT, 'no'); END");

    private static Task Repair(TestHost h, string name) => Sql(h, $"DROP TRIGGER {name}");

    private sealed record Mark(long Records, long LastId, long CheckpointId, string CheckpointHash);

    private static async Task<Mark> MarkAsync(TestHost h)
    {
        await using var db = await Db(h);
        var cp = h.Get<EvidenceCheckpointStore>().Read().Data!;
        return new Mark(await db.Evidence.LongCountAsync(), await db.Evidence.Select(e => (long?)e.Id).MaxAsync() ?? 0, cp.Id, cp.Hash);
    }

    private static async Task<long> CountAsync(TestHost h, string type, string? taskId = null)
    {
        await using var db = await Db(h);
        return await db.Evidence.LongCountAsync(e => e.Type == type && (taskId == null || e.TaskId == taskId));
    }

    private static async Task<string> AddTaskAsync(TestHost h, AgentTaskStatus status)
    {
        await using var db = await Db(h);
        var t = new AgentTask { Status = status };
        db.Tasks.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private static async Task<AgentTaskStatus> TaskStatusAsync(TestHost h, string id)
    {
        await using var db = await Db(h);
        return (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == id)).Status;
    }

    private static async Task<Approval[]> AllAsync(Ctx c) => (await c.Approvals.ListAsync(null, 500)).ToArray();

    private static Task<(ApprovalResult Result, string? ApprovalId, string Hash)> Request(Ctx c, string taskId, TimeSpan timeout, CancellationToken ct = default) =>
        c.Approvals.RequestAsync(taskId, "w1", "write_file", Args, new TaskBudget(TimeSpan.FromMinutes(5)), timeout, ct);

    private static async Task<string> WaitPendingAsync(Ctx c, string taskId)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            var p = (await c.Approvals.ListAsync(ApprovalStatus.Pending)).FirstOrDefault(a => a.TaskId == taskId);
            if (p != null) return p.Id;
            await Task.Delay(15);
        }
        throw new TimeoutException("no approval was requested");
    }

    // ---------- RequestAsync ----------

    [Fact]
    public async Task A_request_whose_record_cannot_be_saved_stores_nothing_and_leaves_the_task_running()
    {
        using var c = Setup();
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        await Break(c.H, "no_req", ["approval_requested"]);
        var before = await MarkAsync(c.H);

        await Assert.ThrowsAnyAsync<Exception>(() => Request(c, task, TimeSpan.FromMinutes(2)));

        Assert.Empty(await AllAsync(c));
        Assert.Equal(AgentTaskStatus.Running, await TaskStatusAsync(c.H, task));
        Assert.Equal(before, await MarkAsync(c.H));

        await Repair(c.H, "no_req");
        var request = Request(c, task, TimeSpan.FromMinutes(2));
        var id = await WaitPendingAsync(c, task);
        Assert.Equal(AgentTaskStatus.WaitingApproval, await TaskStatusAsync(c.H, task));
        Assert.True(await c.Approvals.DecideAsync(id, true, "owner"));
        Assert.True((await request.WaitAsync(TimeSpan.FromSeconds(10))).Result.Approved);
        Assert.Equal(1, await CountAsync(c.H, "approval_requested"));
    }

    // ---------- ConsumeAsync ----------

    private static async Task<(string Id, string Task, string Hash)> ApprovedAsync(Ctx c)
    {
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        var request = Request(c, task, TimeSpan.FromMinutes(2));
        var id = await WaitPendingAsync(c, task);
        Assert.True(await c.Approvals.DecideAsync(id, true, "owner"));
        var done = await request.WaitAsync(TimeSpan.FromSeconds(10));
        return (id, task, done.Hash);
    }

    [Fact]
    public async Task Spending_an_approval_is_not_stored_without_its_record_and_the_tool_must_not_run()
    {
        using var c = Setup();
        var (id, task, hash) = await ApprovedAsync(c);
        await Break(c.H, "no_consume", ["approval_consumed"]);
        var before = await MarkAsync(c.H);

        var spent = false;
        try { spent = await c.Approvals.ConsumeAsync(id, task, hash); } catch { /* a failed save is not "spent" */ }

        Assert.False(spent, "the approval was reported as spent although its record could not be saved");
        Assert.Equal(ApprovalStatus.Approved, (await AllAsync(c)).Single(a => a.Id == id).Status);
        Assert.Equal(before, await MarkAsync(c.H));

        await Repair(c.H, "no_consume");
        Assert.True(await c.Approvals.ConsumeAsync(id, task, hash));
        Assert.False(await c.Approvals.ConsumeAsync(id, task, hash), "an approval is valid once");
        Assert.Equal(1, await CountAsync(c.H, "approval_consumed"));
    }

    [Fact]
    public async Task Spending_checks_hash_task_and_expiry_and_only_one_of_many_spends_it()
    {
        using var c = Setup();
        var (id, task, hash) = await ApprovedAsync(c);
        Assert.False(await c.Approvals.ConsumeAsync(id, task, new string('0', 64)));
        Assert.False(await c.Approvals.ConsumeAsync(id, "other", hash));
        Assert.Equal(0, await CountAsync(c.H, "approval_consumed"));

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => c.Approvals.ConsumeAsync(id, task, hash))));
        Assert.Single(results, r => r);
        Assert.Equal(1, await CountAsync(c.H, "approval_consumed"));
    }

    // ---------- expiry and abandonment while waiting ----------

    [Fact]
    public async Task An_expiry_is_not_stored_without_its_record()
    {
        using var c = Setup();
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        await Break(c.H, "no_exp", ["approval_expired"]);

        var request = Request(c, task, TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<Exception>(() => request.WaitAsync(TimeSpan.FromSeconds(10)));

        var a = (await AllAsync(c)).Single();
        Assert.NotEqual(ApprovalStatus.Expired, a.Status);   // not "expired" without a record of it
        Assert.Equal(0, await CountAsync(c.H, "approval_expired"));
        Assert.False(await c.Approvals.DecideAsync(a.Id, true, "owner"), "a past-expiry approval can still not be decided");
        Assert.Equal(AgentTaskStatus.Running, await TaskStatusAsync(c.H, task));   // the waiting state is always left
    }

    [Fact]
    public async Task An_expiry_and_its_record_are_stored_together()
    {
        using var c = Setup();
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        var r = await Request(c, task, TimeSpan.FromMilliseconds(300));
        Assert.False(r.Result.Approved);
        Assert.Equal(ApprovalStatus.Expired, (await AllAsync(c)).Single().Status);
        Assert.Equal(1, await CountAsync(c.H, "approval_expired"));
    }

    [Fact]
    public async Task An_abandoned_request_is_expired_with_its_record_or_not_at_all()
    {
        using var c = Setup();
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        await Break(c.H, "no_aband", ["approval_abandoned"]);
        using var cts = new CancellationTokenSource();
        var request = Request(c, task, TimeSpan.FromMinutes(2), cts.Token);
        await WaitPendingAsync(c, task);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => request.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(ApprovalStatus.Pending, (await AllAsync(c)).Single().Status);
        Assert.Equal(0, await CountAsync(c.H, "approval_abandoned"));

        await Repair(c.H, "no_aband");
        using var cts2 = new CancellationTokenSource();
        var again = Request(c, task, TimeSpan.FromMinutes(2), cts2.Token);
        var id = await WaitPendingAsync(c, task);
        cts2.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ApprovalStatus.Expired, (await AllAsync(c)).Single(a => a.Id == id).Status);
        Assert.Equal(1, await CountAsync(c.H, "approval_abandoned"));
    }

    // ---------- the Owner's decision and the expiry at the same moment ----------

    [Fact]
    public async Task A_decision_and_an_expiry_at_the_same_moment_leave_one_final_state_and_one_matching_record()
    {
        using var c = Setup();
        var rnd = new Random(7);
        for (var i = 0; i < 20; i++)
        {
            var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
            var timeout = TimeSpan.FromMilliseconds(250);
            var request = Request(c, task, timeout);
            var id = await WaitPendingAsync(c, task);
            // fire the decision around the moment of expiry, from just before to just after
            await Task.Delay(timeout - TimeSpan.FromMilliseconds(40) + TimeSpan.FromMilliseconds(rnd.Next(0, 70)));
            var decided = await Task.Run(() => c.Approvals.DecideAsync(id, true, "owner"));
            var result = (await request.WaitAsync(TimeSpan.FromSeconds(10))).Result;

            var stored = (await AllAsync(c)).Single(a => a.Id == id).Status;
            var granted = await CountAsync(c.H, "approval_granted", task);
            var expired = await CountAsync(c.H, "approval_expired", task);
            Assert.Equal(1, granted + expired);
            if (decided) { Assert.Equal(ApprovalStatus.Approved, stored); Assert.Equal(1, granted); Assert.True(result.Approved); }
            else { Assert.Equal(ApprovalStatus.Expired, stored); Assert.Equal(1, expired); Assert.False(result.Approved); }
        }
    }

    [Fact]
    public async Task A_decision_that_is_stored_just_before_the_expiry_is_reported_to_the_agent_as_that_decision()
    {
        // The decision is stored at about 100 ms; its event takes 400 ms, so the waiter is released after the 250 ms expiry has fired.
        using var c = Setup(new SlowEvents(TimeSpan.FromMilliseconds(400)));
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        var request = Request(c, task, TimeSpan.FromMilliseconds(250));
        var id = await WaitPendingAsync(c, task);

        Assert.True(await c.Approvals.DecideAsync(id, true, "owner"));
        var result = (await request.WaitAsync(TimeSpan.FromSeconds(10))).Result;

        Assert.Equal(ApprovalStatus.Approved, (await AllAsync(c)).Single(a => a.Id == id).Status);
        Assert.True(result.Approved, "the Owner's stored decision was reported to the agent as an expiry");
        Assert.Equal(0, await CountAsync(c.H, "approval_expired"));
        Assert.Equal(1, await CountAsync(c.H, "approval_granted"));
    }

    // ---------- startup ----------

    [Fact]
    public async Task At_startup_each_open_approval_expires_with_its_own_record_and_one_failure_does_not_stop_the_rest()
    {
        using var c = Setup();
        var task = await AddTaskAsync(c.H, AgentTaskStatus.Succeeded);
        string[] ids;
        await using (var db = await Db(c.H))
        {
            var rows = new[]
            {
                new Approval { TaskId = task, Tool = "t", ArgsHash = "h1", CreatedAt = DateTime.UtcNow.AddMinutes(-3), ExpiresAt = DateTime.UtcNow.AddMinutes(5) },
                new Approval { TaskId = task, Tool = "t", ArgsHash = "h2", CreatedAt = DateTime.UtcNow.AddMinutes(-2), ExpiresAt = DateTime.UtcNow.AddMinutes(5), Status = ApprovalStatus.Approved },
                new Approval { TaskId = task, Tool = "t", ArgsHash = "h3", CreatedAt = DateTime.UtcNow.AddMinutes(-1), ExpiresAt = DateTime.UtcNow.AddMinutes(5) },
            };
            db.Approvals.AddRange(rows);
            await db.SaveChangesAsync();
            ids = rows.Select(r => r.Id).ToArray();
        }
        await Break(c.H, "no_first", ["approval_expired_by_restart"], ids[0]);
        var engine = c.H.Services.GetServices<IHostedService>().OfType<TaskEngine>().Single();

        await engine.RecoverAsync(CancellationToken.None);

        var now = (await AllAsync(c)).ToDictionary(a => a.Id, a => a.Status);
        Assert.Equal(ApprovalStatus.Pending, now[ids[0]]);   // its record failed: unchanged
        Assert.Equal(ApprovalStatus.Expired, now[ids[1]]);
        Assert.Equal(ApprovalStatus.Expired, now[ids[2]]);
        Assert.Equal(2, await CountAsync(c.H, "approval_expired_by_restart"));
        Assert.Contains(c.Logs.Lines, l => l.StartsWith("Error") && l.Contains(ids[0]));
        Assert.DoesNotContain(c.Logs.Lines, l => l.Contains(ids[1]) || l.Contains(ids[2]));

        await Repair(c.H, "no_first");
        await engine.RecoverAsync(CancellationToken.None);
        Assert.Equal(ApprovalStatus.Expired, (await AllAsync(c)).Single(a => a.Id == ids[0]).Status);
        Assert.Equal(3, await CountAsync(c.H, "approval_expired_by_restart"));
    }

    [Fact]
    public async Task At_startup_an_interrupted_task_is_saved_with_its_record_and_one_failure_does_not_stop_the_rest()
    {
        using var c = Setup();
        var first = await AddTaskAsync(c.H, AgentTaskStatus.Running);
        var second = await AddTaskAsync(c.H, AgentTaskStatus.WaitingApproval);
        await Break(c.H, "no_task", ["task_interrupted_by_restart"], first);
        var engine = c.H.Services.GetServices<IHostedService>().OfType<TaskEngine>().Single();

        await engine.RecoverAsync(CancellationToken.None);

        Assert.Equal(AgentTaskStatus.Running, await TaskStatusAsync(c.H, first));   // no record, no change
        Assert.Equal(AgentTaskStatus.Interrupted, await TaskStatusAsync(c.H, second));
        Assert.Equal(1, await CountAsync(c.H, "task_interrupted_by_restart", second));
        Assert.Equal(0, await CountAsync(c.H, "task_interrupted_by_restart", first));
        Assert.Contains(c.Logs.Lines, l => l.StartsWith("Error") && l.Contains(first));

        await Repair(c.H, "no_task");
        await engine.RecoverAsync(CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Interrupted, await TaskStatusAsync(c.H, first));
        Assert.Equal(1, await CountAsync(c.H, "task_interrupted_by_restart", first));
    }
}
