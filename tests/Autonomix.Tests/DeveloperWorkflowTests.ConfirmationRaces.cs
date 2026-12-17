using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Tests;

/// <summary>NEXORA-DIM-01 verification: confirmation while other changes arrive at the same time.</summary>
public partial class DeveloperWorkflowTests
{
    [Theory]
    [InlineData("blocker")]
    [InlineData("deferred")]
    [InlineData("new task")]
    public async Task A_confirmation_racing_a_change_to_its_prerequisite_is_ordered_before_it_or_refused(string change)
    {
        var confirmedFirst = 0;
        var refused = 0;
        // Each delay gives the change a different head start over, or behind, the confirmation's git work. The long ones are there so
        // that the confirmation wins at least once on a slow machine too; the assertions at the end fail if either order never happens.
        var delays = new[] { -20, 0, 5, 20, 60, 200, 600, 1500 };
        foreach (var delay in delays)
        {
            var s = await SetupAsync(new FakeProvider());
            using var _ = s.H;
            var graph = s.H.Get<TaskGraphStore>();
            var module = await graph.AddNodeAsync(s.Project.Id, null, NodeType.Module, "m");
            var first = await graph.AddNodeAsync(s.Project.Id, module.Id, NodeType.Task, "first");
            var second = await NodeAsync(s, "second");
            await graph.AddDependencyAsync(module.Id, second.Id);
            var one = await MergedAsync(s, first.Id, RepoFixture.FixedCalc);
            await s.Svc.ConfirmMergedAsync(one.Id);
            var pending = await MergedAsync(s, second.Id, RepoFixture.FixedCalc + "\n# second\n");

            async Task Change()
            {
                if (delay > 0) await Task.Delay(delay);
                if (change == "blocker") await graph.OpenBlockerAsync(first.Id, BlockerCategory.VerificationFailure, BlockerSeverity.High, "regressed", "fixed");
                else if (change == "deferred") await graph.UpdateNodeAsync(first.Id, deferred: true);
                else await graph.AddNodeAsync(s.Project.Id, module.Id, NodeType.Task, "more");
            }
            async Task<bool> Confirm()
            {
                if (delay < 0) await Task.Delay(-delay);
                try { await s.Svc.ConfirmMergedAsync(pending.Id); return true; }
                catch (WorkItemException e) { Assert.Contains("not all done and verified", e.Message); return false; }
            }
            var changing = Change();
            var confirming = Confirm();
            await Task.WhenAll(changing, confirming);

            await using var db = await s.H.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
            var records = await db.Evidence.OrderBy(e => e.Id).Select(e => new { e.Id, e.Type, e.DataJson }).ToListAsync();
            var completion = records.SingleOrDefault(r => r.Type == "work_item_completed" && r.DataJson.Contains(pending.Id));
            var changed = records.Last(r => r.Type == (change == "blocker" ? "graph.blocker_opened" : change == "deferred" ? "graph.node_updated" : "graph.node_added"));
            if (await confirming)
            {
                confirmedFirst++;
                Assert.True(completion!.Id < changed.Id, "a confirmation was recorded after the change that should have refused it");
            }
            else
            {
                refused++;
                Assert.Null(completion);
                Assert.Null((await s.Svc.GetAsync(pending.Id))!.CompletedAt);
            }
        }
        Assert.Equal(delays.Length, confirmedFirst + refused);
        Assert.True(confirmedFirst > 0, "the confirmation never ran first, so the ordering check on its record was never made");
        Assert.True(refused > 0, "the change never landed first, so the refusal was never exercised");
    }

    [Fact]
    public async Task Two_confirmations_of_one_item_at_once_record_one_completion()
    {
        var s = await SetupAsync(new FakeProvider());
        using var _ = s.H;
        var node = await NodeAsync(s, "only");
        var pending = await MergedAsync(s, node.Id, RepoFixture.FixedCalc);

        async Task<string?> Confirm()
        {
            try { await s.Svc.ConfirmMergedAsync(pending.Id); return null; }
            catch (WorkItemException e) { return e.Message; }
        }
        var both = await Task.WhenAll(Task.Run(Confirm), Task.Run(Confirm));

        Assert.Single(both, x => x == null);
        Assert.Contains("already confirmed", both.Single(x => x != null)!);
        Assert.Single(await RecordedAsync(s), t => t == "work_item_completed");
    }
}
