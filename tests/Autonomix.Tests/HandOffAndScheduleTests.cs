using Autonomix.Platform.Agents;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Schedules;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

public class HandOffAndScheduleTests
{
    private static TestHost Host(FakeProvider p) => new(null, s => s.AddSingleton<IModelProvider>(p));

    private static async Task<AgentProfile> AddAgent(TestHost h, string name, AgentRole role, Grants? g = null)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var a = new AgentProfile { Name = name, Role = role, Model = "fake", Instructions = "x" };
        a.SetGrants(g ?? Grants.None);
        db.Agents.Add(a); await db.SaveChangesAsync();
        return a;
    }

    [Fact]
    public void Only_general_agents_may_hold_hand_off()
    {
        Assert.True(ToolNames.RoleMayUse(AgentRole.General, ToolNames.HandOff));
        Assert.False(ToolNames.RoleMayUse(AgentRole.Developer, ToolNames.HandOff));
        Assert.False(ToolNames.RoleMayUse(AgentRole.Reviewer, ToolNames.HandOff));
    }

    [Fact]
    public async Task Hand_off_waits_for_owner_approval_even_when_not_listed_then_creates_a_task_for_the_target()
    {
        var p = new FakeProvider().Call("hand_off", new { agent = "helper", message = "summarise X" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var boss = await AddAgent(h, "boss", AgentRole.General, new Grants([ToolNames.HandOff], [], []));
        var helper = await AddAgent(h, "helper", AgentRole.General);
        var (_, ws) = await h.AddAgentAndWorkspaceAsync();

        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(boss.Id, ws.Id, "go"));
        Approval? ap = null;
        for (var i = 0; i < 200 && ap == null; i++, await Task.Delay(25))
            ap = (await h.Get<ApprovalService>().ListAsync(ApprovalStatus.Pending)).FirstOrDefault(x => x.TaskId == t.Id);
        Assert.NotNull(ap);
        await using (var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
            Assert.DoesNotContain(await db.Tasks.ToListAsync(), x => x.AgentId == helper.Id);   // nothing started before approval

        await h.Get<ApprovalService>().DecideAsync(ap!.Id, true, "owner");
        Assert.Equal(AgentTaskStatus.Succeeded, (await h.WaitFinalAsync(t.Id)).Status);
        await using var db2 = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var child = Assert.Single(await db2.Tasks.Where(x => x.AgentId == helper.Id).ToListAsync());
        Assert.Contains("summarise X", child.Prompt);
        Assert.Empty(child.GetWriteRoots());
    }

    [Theory]
    [InlineData("boss")]        // itself
    [InlineData("dev")]         // a Developer agent
    [InlineData("nobody")]      // unknown
    public async Task Hand_off_to_self_developer_or_unknown_agent_fails(string target)
    {
        var p = new FakeProvider().Call("hand_off", new { agent = target, message = "m" }).Say("done");
        using var h = Host(p);
        await h.StartEngineAsync();
        var boss = await AddAgent(h, "boss", AgentRole.General, new Grants([ToolNames.HandOff], [], []));
        await AddAgent(h, "dev", AgentRole.Developer);
        var (_, ws) = await h.AddAgentAndWorkspaceAsync();
        var t = await h.Get<TaskService>().CreateAsync(new CreateTaskRequest(boss.Id, ws.Id, "go"));
        Approval? ap = null;
        for (var i = 0; i < 200 && ap == null; i++, await Task.Delay(25))
            ap = (await h.Get<ApprovalService>().ListAsync(ApprovalStatus.Pending)).FirstOrDefault(x => x.TaskId == t.Id);
        await h.Get<ApprovalService>().DecideAsync(ap!.Id, true, "owner");
        await h.WaitFinalAsync(t.Id);
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.Single(await db.Tasks.ToListAsync(), x => x.Id == t.Id);
        Assert.Equal(1, await db.Tasks.CountAsync(x => x.AgentId == boss.Id || x.Id == t.Id));
        Assert.DoesNotContain(await db.Tasks.ToListAsync(), x => x.Prompt.StartsWith("[Handed off"));
    }

    [Fact]
    public async Task Schedules_validate_agent_role_and_interval()
    {
        using var h = Host(new FakeProvider().Say("ok"));
        var svc = h.Get<ScheduleService>();
        var gen = await AddAgent(h, "g", AgentRole.General);
        var dev = await AddAgent(h, "d", AgentRole.Developer);
        await Assert.ThrowsAsync<ScheduleException>(() => svc.CreateAsync(new ScheduleInput("s", dev.Id, "p", 60, true)));
        await Assert.ThrowsAsync<ScheduleException>(() => svc.CreateAsync(new ScheduleInput("s", gen.Id, "p", 4, true)));
        await Assert.ThrowsAsync<ScheduleException>(() => svc.CreateAsync(new ScheduleInput("s", "nope", "p", 60, true)));
        Assert.NotNull(await svc.CreateAsync(new ScheduleInput("s", gen.Id, "p", 60, true)));
    }

    [Fact]
    public async Task Due_schedule_fires_once_and_is_skipped_while_its_task_is_unfinished()
    {
        var p = new FakeProvider().Block();
        using var h = Host(p);
        await h.StartEngineAsync();
        var svc = h.Get<ScheduleService>();
        var gen = await AddAgent(h, "g", AgentRole.General);
        var s = await svc.CreateAsync(new ScheduleInput("s", gen.Id, "report", 5, true));

        Assert.Equal(0, await svc.TickAsync(DateTime.UtcNow, default));                    // not due yet
        var later = DateTime.UtcNow.AddMinutes(6);
        Assert.Equal(1, await svc.TickAsync(later, default));                              // due: fires
        Assert.Equal(0, await svc.TickAsync(later.AddMinutes(6), default));                // due again, but the first task is still running
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.Equal(1, await db.Tasks.CountAsync(t => t.AgentId == gen.Id));

        await svc.UpdateAsync(s.Id, new ScheduleInput("s", gen.Id, "report", 5, false));
        Assert.Equal(0, await svc.TickAsync(later.AddHours(1), default));                  // paused schedules never fire
    }
}
