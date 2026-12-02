using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

public class TaskEngineTests
{
    private static TestHost Host(FakeProvider p, Action<Autonomix.Platform.Config.AutonomixOptions>? c = null) =>
        new(c, s => s.AddSingleton<IModelProvider>(p));

    [Fact]
    public async Task Chat_task_succeeds_and_is_persisted()
    {
        var p = new FakeProvider().Say("hello there");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "hi"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        Assert.Equal("hello there", done.Result);
        var msgs = await h.Get<TaskService>().MessagesAsync(done.SessionId);
        Assert.Equal(new[] { "user", "assistant" }, msgs.Select(m => m.Role).ToArray());
        Assert.True((await h.Get<Autonomix.Platform.Evidence.EvidenceService>().VerifyChainAsync()).Ok);
    }

    [Fact]
    public async Task Session_history_reaches_the_next_task()
    {
        var p = new FakeProvider().Say("first answer").Say("second answer");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var svc = h.Get<TaskService>();
        var t1 = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "remember: blue"));
        await h.WaitFinalAsync(t1.Id);
        var t2 = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "what colour?", t1.SessionId));
        await h.WaitFinalAsync(t2.Id);
        var second = p.Requests[1].Messages.Select(m => m.Content).ToList();
        Assert.Contains("remember: blue", second);
        Assert.Contains("first answer", second);
    }

    [Fact]
    public async Task Running_task_can_be_cancelled()
    {
        var p = new FakeProvider().Block();
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var svc = h.Get<TaskService>();
        var t = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
        await h.WaitStatusAsync(t.Id, AgentTaskStatus.Running);
        Assert.True(await svc.CancelAsync(t.Id));
        Assert.Equal(AgentTaskStatus.Cancelled, (await h.WaitFinalAsync(t.Id)).Status);
    }

    [Fact]
    public async Task Time_limit_stops_a_stuck_task()
    {
        var p = new FakeProvider().Block();
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(maxSeconds: 1);
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.TimedOut, done.Status);
    }

    [Fact]
    public async Task Iteration_limit_fails_the_task()
    {
        var p = new FakeProvider().Call("read_file", new { path = "x" });
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(maxIterations: 3, maxToolCalls: 50);
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "loop"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.Failed, done.Status);
        Assert.Contains("iteration limit", done.Error);
        Assert.Equal(3, done.Iterations);
    }

    [Fact]
    public async Task Tool_call_limit_fails_the_task()
    {
        var p = new FakeProvider().Call("read_file", new { path = "x" });
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(maxIterations: 20, maxToolCalls: 2);
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "loop"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.Failed, done.Status);
        Assert.Contains("tool call limit", done.Error);
        Assert.Equal(2, done.ToolCalls);
    }

    [Fact]
    public async Task Empty_model_answer_is_a_failure_not_a_success()
    {
        var p = new FakeProvider().Say("  ");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "x"));
        Assert.Equal(AgentTaskStatus.Failed, (await h.WaitFinalAsync(t.Id)).Status);
    }

    [Fact]
    public async Task Provider_error_is_reported_as_failure()
    {
        var p = new FakeProvider().Step((_, _) => throw new ProviderException("Ollama is not reachable"));
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "x"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.Failed, done.Status);
        Assert.Contains("not reachable", done.Error);
    }

    [Fact]
    public async Task Queued_task_can_be_cancelled_before_it_starts()
    {
        var p = new FakeProvider().Say("never");
        using var h = Host(p);       // engine not started: the task stays queued
        var (a, w) = await h.AddAgentAndWorkspaceAsync();
        var svc = h.Get<TaskService>();
        var t = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "x"));
        Assert.True(await svc.CancelAsync(t.Id));
        await h.StartEngineAsync();
        await Task.Delay(300);
        Assert.Equal(AgentTaskStatus.Cancelled, (await svc.GetAsync(t.Id))!.Status);
        Assert.Empty(p.Requests);
    }

    [Fact]
    public async Task Restart_interrupts_running_tasks_and_resumes_the_queue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-rec-" + Guid.NewGuid().ToString("N"));
        string agentId, wsId, runningId, queuedId;
        try
        {
            using (var h1 = new TestHost(o => o.DataDir = dir))
            {
                var (a, w) = await h1.AddAgentAndWorkspaceAsync();
                agentId = a.Id; wsId = w.Id;
                var f = h1.Get<IDbContextFactory<AutonomixDb>>();
                await using var db = await f.CreateDbContextAsync();
                var s = new Session { AgentId = a.Id, Title = "s" };
                var running = new AgentTask { SessionId = s.Id, AgentId = a.Id, WorkspaceId = w.Id, Prompt = "r", Status = AgentTaskStatus.Running };
                var waiting = new AgentTask { SessionId = s.Id, AgentId = a.Id, WorkspaceId = w.Id, Prompt = "w", Status = AgentTaskStatus.WaitingApproval };
                var queued = new AgentTask { SessionId = s.Id, AgentId = a.Id, WorkspaceId = w.Id, Prompt = "q", Status = AgentTaskStatus.Queued };
                db.Sessions.Add(s); db.Tasks.AddRange(running, waiting, queued);
                db.Messages.Add(new Message { SessionId = s.Id, TaskId = queued.Id, Role = "user", Content = "q" });
                db.Approvals.Add(new Approval { TaskId = waiting.Id, Tool = "write_file", Status = ApprovalStatus.Pending, ExpiresAt = DateTime.UtcNow.AddHours(1) });
                await db.SaveChangesAsync();
                runningId = running.Id; queuedId = queued.Id;
            }
            var p = new FakeProvider().Say("done after restart");
            using var h2 = new TestHost(o => o.DataDir = dir, s => s.AddSingleton<IModelProvider>(p));
            await h2.StartEngineAsync();
            var svc = h2.Get<TaskService>();
            Assert.Equal(AgentTaskStatus.Interrupted, (await h2.WaitFinalAsync(runningId)).Status);
            Assert.Equal(AgentTaskStatus.Succeeded, (await h2.WaitFinalAsync(queuedId)).Status);
            await using var db2 = await h2.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
            Assert.All(await db2.Tasks.Where(t => t.Prompt == "w").ToListAsync(), t => Assert.Equal(AgentTaskStatus.Interrupted, t.Status));
            Assert.All(await db2.Approvals.ToListAsync(), a => Assert.Equal(ApprovalStatus.Expired, a.Status));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
