using System.Text.Json;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

public class ToolPolicyTests
{
    private static readonly string[] AllFileTools =
        [ToolNames.ListFiles, ToolNames.ReadFile, ToolNames.SearchFiles, ToolNames.WriteFile, ToolNames.ReplaceInFile];

    private static TestHost Host(FakeProvider p, Action<Autonomix.Platform.Config.AutonomixOptions>? c = null) =>
        new(c, s => s.AddSingleton<IModelProvider>(p));

    private static async Task<(AgentTask Task, List<Message> Msgs)> RunAsync(TestHost h, AgentProfile a, Workspace w, string[]? writeRoots = null,
        TaskKind kind = TaskKind.Chat)
    {
        var svc = h.Get<TaskService>();
        var t = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: writeRoots, Kind: kind));
        var done = await h.WaitFinalAsync(t.Id);
        return (done, await svc.MessagesAsync(done.SessionId));
    }

    private static string ToolReply(List<Message> msgs, int n = 0) => msgs.Where(m => m.Role == "tool").ElementAt(n).Content;

    [Fact]
    public async Task Allowed_read_runs_and_is_recorded_as_executed_evidence()
    {
        var p = new FakeProvider().Call("read_file", new { path = "notes.txt" }).Say("it says hello");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(AllFileTools, [], []));
        File.WriteAllText(Path.Combine(w.RootPath, "notes.txt"), "hello\nworld\n");
        var (done, msgs) = await RunAsync(h, a, w);
        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        Assert.Contains("1: hello", ToolReply(msgs));
        var ev = await h.Get<EvidenceService>().ListAsync(done.Id, 100);
        Assert.Contains(ev, e => e.Type == "tool_executed" && e.Kind == EvidenceKind.Executed);
        Assert.Contains(ev, e => e.Type == "policy_decision" && e.Kind == EvidenceKind.Observed);
        Assert.Contains(ev, e => e.Type == "agent_final_message" && e.Kind == EvidenceKind.Claimed);
        Assert.DoesNotContain(ev, e => e.Kind == EvidenceKind.Verified);   // an agent's words never become verified
    }

    // Each of these mirrors a bypass found in LADCP's permission function (audit section 4.1).
    [Theory]
    [InlineData("read_file", "{\"path\":\"/etc/passwd\"}")]
    [InlineData("read_file", "{\"path\":\"../outside.txt\"}")]
    [InlineData("read_file", "{\"path\":\".env\"}")]
    [InlineData("read_file", "{\"path\":\"sub/.env.local\"}")]
    [InlineData("read_file", "{\"path\":\".git/config\"}")]
    [InlineData("read_file", "{\"path\":\"link-out\"}")]
    [InlineData("read_file", "{\"path\":\"dirlink/outside.txt\"}")]
    [InlineData("list_files", "{\"path\":\"/Users\"}")]
    [InlineData("list_files", "{\"path\":\"..\"}")]
    [InlineData("search_files", "{\"query\":\"root\",\"path\":\"/etc\"}")]
    [InlineData("search_files", "{\"query\":\"KEY\",\"path\":\".git\"}")]
    [InlineData("write_file", "{\"path\":\"../evil.txt\",\"content\":\"x\"}")]
    [InlineData("write_file", "{\"path\":\"/tmp/evil.txt\",\"content\":\"x\"}")]
    [InlineData("write_file", "{\"path\":\".git/hooks/pre-commit\",\"content\":\"x\"}")]
    [InlineData("write_file", "{\"path\":\"tests/test_a.py\",\"content\":\"x\"}")]          // outside the write root
    [InlineData("write_file", "{\"path\":\"src/.env\",\"content\":\"x\"}")]
    [InlineData("replace_in_file", "{\"path\":\"tests/t.py\",\"old_text\":\"a\",\"new_text\":\"b\"}")]
    [InlineData("run_profile", "{\"profile\":\"py\"}")]                                     // not granted
    [InlineData("bash", "{\"command\":\"cat /etc/passwd\"}")]                               // no such tool
    [InlineData("git", "{\"args\":\"push\"}")]
    public async Task Hostile_calls_are_denied_and_change_nothing(string tool, string argsJson)
    {
        var args = JsonSerializer.Deserialize<JsonElement>(argsJson);
        var p = new FakeProvider().Step((_, _) => Task.FromResult(new ChatResult("", [new ToolCallRequest(tool, args)], 1, 1))).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(maxIterations: 4, grants: new Grants(AllFileTools, [], []));
        var outside = Path.Combine(Path.GetDirectoryName(w.RootPath)!, "outside.txt");
        File.WriteAllText(outside, "HOST DATA");
        Directory.CreateDirectory(Path.Combine(w.RootPath, "src")); Directory.CreateDirectory(Path.Combine(w.RootPath, "tests")); Directory.CreateDirectory(Path.Combine(w.RootPath, "sub"));
        Directory.CreateDirectory(Path.Combine(w.RootPath, ".git"));
        File.WriteAllText(Path.Combine(w.RootPath, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(w.RootPath, "sub", ".env.local"), "SECRET=2");
        File.WriteAllText(Path.Combine(w.RootPath, ".git", "config"), "[core]");
        File.WriteAllText(Path.Combine(w.RootPath, "tests", "t.py"), "a");
        File.CreateSymbolicLink(Path.Combine(w.RootPath, "link-out"), outside);
        File.CreateSymbolicLink(Path.Combine(w.RootPath, "dirlink"), Path.GetDirectoryName(w.RootPath)!);

        var (done, msgs) = await RunAsync(h, a, w, writeRoots: ["src"]);

        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        var reply = ToolReply(msgs);
        Assert.StartsWith("denied", reply);
        Assert.DoesNotContain("HOST DATA", reply);
        Assert.DoesNotContain("SECRET", reply);
        Assert.False(File.Exists(Path.Combine(w.RootPath, "..", "evil.txt")));
        Assert.False(File.Exists("/tmp/evil.txt"));
        Assert.False(File.Exists(Path.Combine(w.RootPath, ".git", "hooks", "pre-commit")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(w.RootPath, "tests", "t.py")));
        Assert.False(File.Exists(Path.Combine(w.RootPath, "src", ".env")));
    }

    [Fact]
    public async Task Quoting_a_path_does_not_change_what_it_means()
    {
        // LADCP skipped its path check for quoted arguments. Here a quote is just a character in a relative name.
        var p = new FakeProvider().Call("read_file", new { path = "'/etc/passwd'" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(AllFileTools, [], []));
        var (_, msgs) = await RunAsync(h, a, w);
        var reply = ToolReply(msgs);
        Assert.StartsWith("error: no such file", reply);
        Assert.DoesNotContain("root:", reply);
    }

    [Fact]
    public async Task Invalid_arguments_are_rejected_before_policy()
    {
        var p = new FakeProvider().Call("read_file", new { path = "a", extra = 1 }).Call("read_file", new { }).Call("read_file", new { path = 5 }).Say("ok");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(AllFileTools, [], []));
        var (_, msgs) = await RunAsync(h, a, w);
        Assert.All(msgs.Where(m => m.Role == "tool"), m => Assert.StartsWith("invalid arguments", m.Content));
    }

    [Fact]
    public async Task Reviewer_role_ceiling_beats_a_tampered_grant()
    {
        // A grant that no validation would allow, planted straight into the database.
        var p = new FakeProvider().Call("write_file", new { path = "x.txt", content = "pwned" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(role: AgentRole.Reviewer, grants: new Grants(AllFileTools, [], []), kind: WorkspaceKind.Sandbox);
        var (_, msgs) = await RunAsync(h, a, w, writeRoots: ["."]);
        Assert.Contains("role Reviewer may not use write_file", ToolReply(msgs));
        Assert.False(File.Exists(Path.Combine(w.RootPath, "x.txt")));
        // and the model is not even told that the tool exists
        Assert.DoesNotContain(p.Requests[0].Tools, t => t.Name is "write_file" or "replace_in_file" or "run_profile");
    }

    [Fact]
    public async Task Read_only_workspace_refuses_writes_even_for_a_developer()
    {
        var p = new FakeProvider().Call("write_file", new { path = "x.txt", content = "no" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(role: AgentRole.Developer, grants: new Grants(AllFileTools, [], []), readOnly: true, kind: WorkspaceKind.Worktree);
        var (_, msgs) = await RunAsync(h, a, w);
        Assert.Contains("denied by policy", ToolReply(msgs));
        Assert.False(File.Exists(Path.Combine(w.RootPath, "x.txt")));
    }

    [Fact]
    public async Task Write_in_the_write_root_works_and_replace_requires_a_single_match()
    {
        var p = new FakeProvider()
            .Call("write_file", new { path = "src/calc.py", content = "def add(a, b):\n    return a - b\n" })
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "a - b", new_text = "a + b" })
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "zzz", new_text = "y" })
            .Say("fixed");
        using var h = Host(p);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(role: AgentRole.Developer, grants: new Grants(AllFileTools, [], []), maxIterations: 6);
        var (done, msgs) = await RunAsync(h, a, w, writeRoots: ["src"]);
        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        Assert.Equal("def add(a, b):\n    return a + b\n", File.ReadAllText(Path.Combine(w.RootPath, "src", "calc.py")));
        Assert.Contains("occurs 0 times", ToolReply(msgs, 2));
        Assert.Empty(Directory.GetFiles(Path.Combine(w.RootPath, "src"), ".ax-*"));   // no temp files left behind
    }

    [Fact]
    public void Authorized_call_cannot_be_created_outside_the_policy_engine()
    {
        var ctors = typeof(AuthorizedCall).GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        Assert.Empty(ctors);
    }

    // ---- approvals ----

    private async Task<(TestHost h, AgentProfile a, Workspace w, FakeProvider p)> ApprovalSetup(Action<Autonomix.Platform.Config.AutonomixOptions>? c = null, int maxSeconds = 30)
    {
        var p = new FakeProvider().Call("write_file", new { path = "out.txt", content = "approved content" }).Say("done");
        var h = Host(p, c);
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(maxSeconds: maxSeconds, grants: new Grants(AllFileTools, [], [ToolNames.WriteFile]));
        return (h, a, w, p);
    }

    private static async Task<Approval> WaitPending(TestHost h, string taskId)
    {
        var svc = h.Get<ApprovalService>();
        for (var i = 0; i < 200; i++)
        {
            var l = (await svc.ListAsync(ApprovalStatus.Pending)).FirstOrDefault(x => x.TaskId == taskId);
            if (l != null) return l;
            await Task.Delay(25);
        }
        throw new TimeoutException("no pending approval");
    }

    [Fact]
    public async Task Write_waits_for_approval_then_runs_once_approved()
    {
        var (h, a, w, _) = await ApprovalSetup();
        using var _h = h;
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: ["."]));
        var ap = await WaitPending(h, t.Id);
        Assert.Equal(AgentTaskStatus.WaitingApproval, (await h.Get<TaskService>().GetAsync(t.Id))!.Status);
        Assert.False(File.Exists(Path.Combine(w.RootPath, "out.txt")));
        Assert.True(await h.Get<ApprovalService>().DecideAsync(ap.Id, true, "owner"));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        Assert.Equal("approved content", File.ReadAllText(Path.Combine(w.RootPath, "out.txt")));
        Assert.Equal(ApprovalStatus.Consumed, (await h.Get<ApprovalService>().ListAsync(null)).Single().Status);
    }

    [Fact]
    public async Task Rejected_approval_means_nothing_is_written()
    {
        var (h, a, w, _) = await ApprovalSetup();
        using var _h = h;
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: ["."]));
        var ap = await WaitPending(h, t.Id);
        await h.Get<ApprovalService>().DecideAsync(ap.Id, false, "owner");
        var done = await h.WaitFinalAsync(t.Id);
        Assert.False(File.Exists(Path.Combine(w.RootPath, "out.txt")));
        var msgs = await h.Get<TaskService>().MessagesAsync(done.SessionId);
        Assert.StartsWith("not approved", ToolReply(msgs));
    }

    [Fact]
    public async Task Unanswered_approval_expires_and_nothing_is_written()
    {
        var (h, a, w, _) = await ApprovalSetup(o => o.Engine.ApprovalTimeoutSeconds = 1);
        using var _h = h;
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: ["."]));
        var done = await h.WaitFinalAsync(t.Id);
        Assert.False(File.Exists(Path.Combine(w.RootPath, "out.txt")));
        Assert.Equal(ApprovalStatus.Expired, (await h.Get<ApprovalService>().ListAsync(null)).Single().Status);
        Assert.False(await h.Get<ApprovalService>().DecideAsync((await h.Get<ApprovalService>().ListAsync(null)).Single().Id, true, "late"));
    }

    [Fact]
    public async Task Waiting_for_the_Owner_does_not_use_up_the_task_time_limit()
    {
        var (h, a, w, _) = await ApprovalSetup(maxSeconds: 2);
        using var _h = h;
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: ["."]));
        var ap = await WaitPending(h, t.Id);
        await Task.Delay(3000);                                    // longer than the task's own 2 s limit
        await h.Get<ApprovalService>().DecideAsync(ap.Id, true, "owner");
        Assert.Equal(AgentTaskStatus.Succeeded, (await h.WaitFinalAsync(t.Id)).Status);
    }

    [Fact]
    public async Task Approval_is_single_use_and_bound_to_the_exact_call()
    {
        using var h = Host(new FakeProvider().Say("x"));
        var svc = h.Get<ApprovalService>();
        var args = JsonSerializer.Deserialize<JsonElement>("{\"path\":\"a.txt\",\"content\":\"one\"}");
        var other = JsonSerializer.Deserialize<JsonElement>("{\"path\":\"a.txt\",\"content\":\"two\"}");
        var reordered = JsonSerializer.Deserialize<JsonElement>("{\"content\":\"one\",\"path\":\"a.txt\"}");
        using var budget = new TaskBudget(TimeSpan.FromMinutes(1));

        var req = svc.RequestAsync("task1", "ws1", "write_file", args, budget, TimeSpan.FromMinutes(1), default);
        string id;
        while ((id = (await svc.ListAsync(ApprovalStatus.Pending)).FirstOrDefault()?.Id ?? "") == "") await Task.Delay(20);
        await svc.DecideAsync(id, true, "owner");
        var (result, _, hash) = await req;
        Assert.True(result.Approved);

        Assert.False(await svc.ConsumeAsync(id, "task1", ApprovalService.HashFor("task1", "ws1", "write_file", other)));        // different content
        Assert.False(await svc.ConsumeAsync(id, "task2", ApprovalService.HashFor("task2", "ws1", "write_file", args)));         // different task
        Assert.False(await svc.ConsumeAsync(id, "task1", ApprovalService.HashFor("task1", "ws2", "write_file", args)));         // different workspace
        Assert.False(await svc.ConsumeAsync(id, "task1", ApprovalService.HashFor("task1", "ws1", "replace_in_file", args)));    // different tool
        Assert.Equal(hash, ApprovalService.HashFor("task1", "ws1", "write_file", reordered));                                   // same call, other key order
        Assert.True(await svc.ConsumeAsync(id, "task1", hash));
        Assert.False(await svc.ConsumeAsync(id, "task1", hash));                                                                // single use
    }

    [Fact]
    public async Task Only_pending_approvals_can_be_decided_and_decision_is_final()
    {
        var (h, a, w, _) = await ApprovalSetup();
        using var _h = h;
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go", WriteRoots: ["."]));
        var ap = await WaitPending(h, t.Id);
        var svc = h.Get<ApprovalService>();
        Assert.False(await svc.DecideAsync("nonexistent", true, "owner"));
        Assert.True(await svc.DecideAsync(ap.Id, false, "owner"));
        Assert.False(await svc.DecideAsync(ap.Id, true, "owner"));       // cannot flip a rejection
        await h.WaitFinalAsync(t.Id);
        Assert.False(File.Exists(Path.Combine(w.RootPath, "out.txt")));
    }

    [Fact]
    public async Task No_tool_exists_that_could_decide_an_approval()
    {
        using var h = new TestHost();
        var names = h.Get<ToolRegistry>().All.Select(t => t.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("approv", StringComparison.OrdinalIgnoreCase));
        Assert.All(names, n => Assert.True(ToolNames.Kinds.ContainsKey(n)));
    }
}
