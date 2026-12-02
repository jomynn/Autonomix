using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

public class AgentTests
{
    private static void Profiles(AutonomixOptions o) =>
        o.RunProfiles.Add(new RunProfile { Id = "py", Image = "python:3.13-alpine", Command = ["python", "-V"] });

    [Fact]
    public async Task Defaults_are_seeded_once_and_reviewer_has_no_write_or_run()
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        await svc.SeedDefaultsAsync();
        await svc.SeedDefaultsAsync();
        var all = await svc.ListAsync();
        Assert.Equal(3, all.Count);
        var reviewer = all.Single(a => a.Role == AgentRole.Reviewer).GetGrants();
        Assert.DoesNotContain(ToolNames.WriteFile, reviewer.Tools);
        Assert.DoesNotContain(ToolNames.ReplaceInFile, reviewer.Tools);
        Assert.DoesNotContain(ToolNames.RunProfile, reviewer.Tools);
        Assert.Empty(reviewer.RunProfiles);
    }

    [Theory]
    [InlineData(ToolNames.WriteFile)]
    [InlineData(ToolNames.ReplaceInFile)]
    [InlineData(ToolNames.RunProfile)]
    public async Task Reviewer_cannot_be_given_write_or_execute_tools(string tool)
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        var ex = await Assert.ThrowsAsync<AgentValidationException>(() => svc.CreateAsync(
            new AgentInput("r2", AgentRole.Reviewer, "qwen2.5:7b", "x", new Grants([tool], tool == ToolNames.RunProfile ? ["py"] : [], []))));
        Assert.Contains("may not hold", ex.Message);
    }

    [Fact]
    public async Task Only_developer_and_general_roles_cannot_submit_reviews()
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        await Assert.ThrowsAsync<AgentValidationException>(() => svc.CreateAsync(
            new AgentInput("d2", AgentRole.Developer, "qwen2.5:7b", "x", new Grants([ToolNames.SubmitReview], [], []))));
    }

    [Theory]
    [InlineData("glm-5.2:cloud")]
    [InlineData("something-cloud")]
    public async Task Cloud_models_are_refused(string model)
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        await Assert.ThrowsAsync<AgentValidationException>(() => svc.CreateAsync(
            new AgentInput("c", AgentRole.General, model, "x", Grants.None)));
    }

    [Fact]
    public async Task Unknown_run_profile_and_dangling_approval_rule_are_refused()
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        await Assert.ThrowsAsync<AgentValidationException>(() => svc.CreateAsync(
            new AgentInput("a", AgentRole.Developer, "m", "x", new Grants([ToolNames.RunProfile], ["nope"], []))));
        await Assert.ThrowsAsync<AgentValidationException>(() => svc.CreateAsync(
            new AgentInput("b", AgentRole.Developer, "m", "x", new Grants([ToolNames.ReadFile], [], [ToolNames.WriteFile]))));
    }

    [Fact]
    public async Task Role_cannot_change_on_update()
    {
        using var h = new TestHost(Profiles);
        var svc = h.Get<AgentService>();
        var a = await svc.CreateAsync(new AgentInput("g", AgentRole.General, "m", "x", Grants.None));
        await Assert.ThrowsAsync<AgentValidationException>(() => svc.UpdateAsync(a.Id,
            new AgentInput("g", AgentRole.Developer, "m", "x", Grants.None)));
    }

    [Fact]
    public async Task Agents_survive_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var h1 = new TestHost(o => { Profiles(o); o.DataDir = dir; }))
                await h1.Get<AgentService>().SeedDefaultsAsync();
            using var h2 = new TestHost(o => { Profiles(o); o.DataDir = dir; });
            Assert.Equal(3, (await h2.Get<AgentService>().ListAsync()).Count);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
