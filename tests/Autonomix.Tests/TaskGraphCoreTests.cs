using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Mcp;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>NEXORA-DIM-01: the five levels, strict reading of stored records, verified-only unlock and failed counts.</summary>
public class TaskGraphCoreTests
{
    private const string P = "p1";

    private static DevelopmentNode N(string id, NodeType type, string? parent = null, bool deferred = false) =>
        new() { Id = id, ProjectId = P, Name = id, NodeType = type, ParentNodeId = parent, Deferred = deferred };

    private static NodeDependency Link(string successor, string predecessor) =>
        new() { ProjectId = P, PredecessorNodeId = predecessor, SuccessorNodeId = successor };

    /// <summary>module / capability / feature / subfeature / task.</summary>
    private static List<DevelopmentNode> Chain() =>
    [
        N("module", NodeType.Module), N("capability", NodeType.Feature, "module"), N("feature", NodeType.SubFeature, "capability"),
        N("sub", NodeType.SubFeatureItem, "feature"), N("task", NodeType.Task, "sub"),
    ];

    private static Graph G(IEnumerable<DevelopmentNode> nodes, IEnumerable<NodeDependency>? links = null,
        Dictionary<string, WorkState>? work = null, Dictionary<string, CompletionMethod>? done = null, IEnumerable<Blocker>? blockers = null)
    {
        work ??= [];
        foreach (var id in done?.Keys ?? Enumerable.Empty<string>()) work[id] = WorkState.Completed;
        return new Graph(P, nodes, links ?? [], blockers ?? [], work, done);
    }

    // ---------- hierarchy ----------

    [Fact]
    public void The_rank_order_is_module_capability_feature_subfeature_task()
    {
        NodeType[] order = [NodeType.Module, NodeType.Feature, NodeType.SubFeature, NodeType.SubFeatureItem, NodeType.Task];
        Assert.Equal([1, 2, 3, 4, 5], order.Select(t => t.Rank()));
        Assert.Equal(0, NodeType.Unrecognized.Rank());
        // Appended, so what was stored or sent as a number before still means the same.
        Assert.Equal([0, 1, 2, 3, 4], new[] { NodeType.Module, NodeType.Feature, NodeType.SubFeature, NodeType.Task, NodeType.SubFeatureItem }.Select(t => (int)t));
    }

    [Fact]
    public void Five_levels_nest_any_level_may_be_skipped_and_nothing_goes_upwards()
    {
        var g = G(Chain());
        Assert.True(g.Complete);
        Assert.Equal(["capability", "feature", "sub", "task"], g.Subtree("module"));
        NodeType[] order = [NodeType.Module, NodeType.Feature, NodeType.SubFeature, NodeType.SubFeatureItem, NodeType.Task];
        foreach (var parent in Chain())
            foreach (var type in order)
            {
                var child = new DevelopmentNode { ProjectId = P, Name = "new", NodeType = type, ParentNodeId = parent.Id };
                if (type.Rank() > parent.NodeType.Rank()) g.CheckNewNode(child);
                else Assert.Throws<TaskGraphException>(() => g.CheckNewNode(child));
            }
        var unknown = new DevelopmentNode { ProjectId = P, Name = "x", NodeType = NodeType.Unrecognized };
        Assert.Contains("unknown node type", Assert.Throws<TaskGraphException>(() => g.CheckNewNode(unknown)).Message);
    }

    [Fact]
    public void Cycles_through_the_five_levels_are_refused()
    {
        var nodes = Chain();
        nodes.Add(N("other", NodeType.Task));
        var g = G(nodes, [Link("other", "module")]);
        Assert.Contains("cycle", Assert.Throws<TaskGraphException>(() => g.CheckNewDependency("other", "task")).Message);
    }

    [Fact]
    public void A_parent_loop_in_stored_data_neither_hangs_nor_counts()
    {
        var g = G([N("a", NodeType.Unrecognized, "b"), N("b", NodeType.Unrecognized, "a"), N("ok", NodeType.Task)]);
        Assert.False(g.Complete);
        Assert.True(g.CanStart("ok", out _));
        g.State("a");
        g.State("b");
        g.ImpactOf("a");
        g.UnlockedBy("b");
    }

    // ---------- completion and unlocking ----------

    [Theory]
    [InlineData("VerifiedMerge", CompletionMethod.VerifiedMerge)]
    [InlineData("OwnerAttested", CompletionMethod.OwnerAttested)]
    [InlineData("", CompletionMethod.Unresolved)]
    [InlineData("0", CompletionMethod.Unresolved)]
    [InlineData("1", CompletionMethod.Unresolved)]
    [InlineData("7", CompletionMethod.Unresolved)]
    [InlineData("verifiedmerge", CompletionMethod.Unresolved)]
    [InlineData(" VerifiedMerge ", CompletionMethod.Unresolved)]
    [InlineData("VerifiedMerge,OwnerAttested", CompletionMethod.Unresolved)]
    [InlineData("Unresolved", CompletionMethod.Unresolved)]
    [InlineData(null, CompletionMethod.Unresolved)]
    public void Only_the_exact_names_are_a_completion_method(string? stored, CompletionMethod read) =>
        Assert.Equal(read, CompletionRecords.Read(stored, completed: true, commit: "abc1234"));

    [Fact]
    public void A_completion_without_its_commit_is_unresolved_and_no_completion_reads_as_none()
    {
        Assert.Equal(CompletionMethod.Unresolved, CompletionRecords.Read("VerifiedMerge", completed: true, commit: null));
        Assert.Null(CompletionRecords.Read(null, completed: false, commit: null));
    }

    [Theory]
    [InlineData(CompletionMethod.VerifiedMerge, true)]
    [InlineData(CompletionMethod.OwnerAttested, false)]
    [InlineData(CompletionMethod.Unresolved, false)]
    public void Only_a_verified_completion_unlocks(CompletionMethod method, bool unlocks)
    {
        var g = G([N("a", NodeType.Task), N("b", NodeType.Task)], [Link("b", "a")], done: new() { ["a"] = method });
        Assert.Equal(NodeStatus.Done, g.State("a").Status);
        Assert.Equal(method, g.CompletionOf("a"));
        Assert.Equal(unlocks, g.IsEligible("a"));
        Assert.Equal(unlocks ? NodeStatus.Available : NodeStatus.Locked, g.State("b").Status);
        Assert.Equal(unlocks, g.CanStart("b", out var reason));
        if (!unlocks) Assert.Equal("waiting for verification of: a", reason);
    }

    [Theory]
    [InlineData(WorkState.None)]
    [InlineData(WorkState.Failed)]
    [InlineData(WorkState.AwaitingMerge)]
    public void Unfinished_work_does_not_unlock_whatever_its_state(WorkState state)
    {
        var g = G([N("a", NodeType.Task), N("b", NodeType.Task)], [Link("b", "a")], work: new() { ["a"] = state });
        Assert.False(g.IsEligible("a"));
        Assert.Equal(NodeStatus.Locked, g.State("b").Status);
    }

    [Fact]
    public void Deferred_or_blocked_prerequisites_do_not_unlock_even_when_verified()
    {
        var verified = new Dictionary<string, CompletionMethod> { ["a"] = CompletionMethod.VerifiedMerge };
        var deferred = G([N("a", NodeType.Task, deferred: true), N("b", NodeType.Task)], [Link("b", "a")], done: new(verified));
        Assert.False(deferred.IsEligible("a"));
        var blocked = G([N("a", NodeType.Task), N("b", NodeType.Task)], [Link("b", "a")], done: new(verified),
            blockers: [new Blocker { ProjectId = P, NodeId = "a" }]);
        Assert.False(blocked.IsEligible("a"));
        Assert.Equal(NodeStatus.Locked, blocked.State("b").Status);
    }

    [Fact]
    public void A_parent_is_only_as_verified_as_its_weakest_counted_task()
    {
        List<DevelopmentNode> nodes =
        [
            N("m", NodeType.Module), N("a", NodeType.Task, "m"), N("b", NodeType.Task, "m"), N("later", NodeType.Task, "m", deferred: true),
            N("next", NodeType.Task),
        ];
        var links = new[] { Link("next", "m") };
        var mixed = G(nodes, links, done: new() { ["a"] = CompletionMethod.VerifiedMerge, ["b"] = CompletionMethod.OwnerAttested });
        Assert.Equal((NodeStatus.Done, CompletionMethod.OwnerAttested, false), (mixed.State("m").Status, mixed.CompletionOf("m")!.Value, mixed.IsEligible("m")));
        Assert.Equal(NodeStatus.Locked, mixed.State("next").Status);
        var all = G(nodes, links, done: new() { ["a"] = CompletionMethod.VerifiedMerge, ["b"] = CompletionMethod.VerifiedMerge });
        Assert.True(all.IsEligible("m"));
        Assert.Equal(NodeStatus.Available, all.State("next").Status);
        var broken = G(nodes, links, done: new() { ["a"] = CompletionMethod.Unresolved, ["b"] = CompletionMethod.OwnerAttested });
        Assert.Equal(CompletionMethod.Unresolved, broken.CompletionOf("m"));
    }

    [Fact]
    public void What_completing_would_unlock_never_upgrades_work_already_attested()
    {
        var g = G([N("a", NodeType.Task), N("b", NodeType.Task)], [Link("b", "a")], done: new() { ["a"] = CompletionMethod.OwnerAttested });
        Assert.Empty(g.UnlockedBy("a"));
    }

    // ---------- failed counts ----------

    [Fact]
    public void Failed_tasks_are_counted_for_every_ancestor_whatever_its_own_status()
    {
        var nodes = Chain();
        nodes.Add(N("parked", NodeType.Task, "sub", deferred: true));
        nodes.Add(N("shipped", NodeType.Task, "sub"));
        var g = G(nodes, work: new() { ["task"] = WorkState.Failed, ["parked"] = WorkState.Failed },
            done: new() { ["shipped"] = CompletionMethod.VerifiedMerge },
            blockers: [new Blocker { ProjectId = P, NodeId = "capability" }]);
        foreach (var ancestor in new[] { "module", "capability", "feature", "sub" })
        {
            var c = g.CountsUnder(ancestor);
            Assert.Equal((1, 1, 1, 2, true), (c.Failed, c.Verified, c.Deferred, c.Total, c.Complete));
        }
        Assert.Equal(NodeStatus.Blocked, g.State("capability").Status);
        Assert.True(g.HasFailed("task"));
        Assert.False(g.HasFailed("parked"));
    }

    [Fact]
    public void Counts_say_when_they_cannot_be_complete()
    {
        var nodes = new List<DevelopmentNode> { N("m", NodeType.Module), N("t", NodeType.Task, "m"), N("other", NodeType.Module) };
        var one = new Graph(P, nodes, [], [], faults: [("t", "unreadable")]);
        Assert.False(one.CountsUnder("m").Complete);
        Assert.True(one.CountsUnder("other").Complete);
        var lost = new Graph(P, nodes, [], [], faults: [(null, "a work item points nowhere")]);
        Assert.False(lost.CountsUnder("m").Complete);
        Assert.False(lost.CountsUnder("other").Complete);
    }

    // ---------- stored records ----------

    private static TestHost Host() => new(extra: s => s.AddAutonomixDeveloper(), moduleAssemblies: DeveloperServices.Assembly);

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    // Table and column names cannot be parameters. Both come from this file, and every value is a parameter.
#pragma warning disable EF1002
    private static async Task OverwriteAsync<T>(TestHost h, string column, string value)
    {
        await using var db = await Db(h);
        var table = db.Model.FindEntityType(typeof(T))!.GetTableName();
        Assert.True(await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{column}\" = {{0}}", value) > 0);
    }

    private static async Task<string> StoredAsync<T>(TestHost h, string column)
    {
        await using var db = await Db(h);
        var table = db.Model.FindEntityType(typeof(T))!.GetTableName();
        return await db.Database.SqlQueryRaw<string>($"SELECT \"{column}\" AS \"Value\" FROM \"{table}\"").FirstAsync();
    }

#pragma warning restore EF1002

    private static async Task<Project> ProjectAsync(TestHost h)
    {
        await using var db = await Db(h);
        var p = new Project { Name = "p", RepoPath = "/nowhere", VerifyProfile = "x" };
        db.Add(p);
        await db.SaveChangesAsync();
        return p;
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("verifiedmerge")]
    [InlineData("nonsense")]
    public async Task A_bad_completion_record_is_read_as_unresolved_left_as_it_is_and_the_graph_still_reads(string stored)
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var b = await store.AddNodeAsync(p.Id, null, NodeType.Task, "b");
        await store.AddDependencyAsync(a.Id, b.Id);
        await using (var db = await Db(h))
        {
            db.Add(new WorkItem { ProjectId = p.Id, NodeId = a.Id, CompletedAt = DateTime.UtcNow, CompletedCommit = "abc1234" });
            await db.SaveChangesAsync();
        }
        await OverwriteAsync<WorkItem>(h, "CompletionMethod", stored);

        var view = await store.ViewAsync(p.Id);

        Assert.Equal(CompletionMethod.Unresolved, view.Nodes.Single(n => n.Node.Id == a.Id).Completion);
        Assert.Equal(NodeStatus.Locked, view.Nodes.Single(n => n.Node.Id == b.Id).Status);
        await using (var db = await Db(h))
        {
            (await db.Set<WorkItem>().SingleAsync()).Note = "saved again";
            await db.SaveChangesAsync();
        }
        Assert.Equal(stored, await StoredAsync<WorkItem>(h, "CompletionMethod"));
    }

    [Theory]
    [InlineData("CompletedAt", "")]
    [InlineData("CompletedAt", "garbage")]
    [InlineData("CreatedAt", "garbage")]
    public async Task A_work_item_row_that_cannot_be_read_marks_its_node_and_the_rest_reads(string column, string stored)
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var fine = await store.AddNodeAsync(p.Id, null, NodeType.Task, "fine");
        await using (var db = await Db(h))
        {
            db.Add(new WorkItem { ProjectId = p.Id, NodeId = a.Id, CompletedAt = DateTime.UtcNow, CompletedCommit = "abc1234", CompletionRecord = "VerifiedMerge" });
            await db.SaveChangesAsync();
        }
        await OverwriteAsync<WorkItem>(h, column, stored);

        var view = await store.ViewAsync(p.Id);

        var bad = view.Nodes.Single(n => n.Node.Id == a.Id);
        Assert.Contains("cannot be read", Assert.Single(bad.Problems));
        Assert.Equal((false, false), (bad.CanStart, bad.UnlockEligible));
        Assert.True(view.Nodes.Single(n => n.Node.Id == fine.Id).CanStart);
        Assert.False(view.Complete);
        Assert.Equal(stored, await StoredAsync<WorkItem>(h, column));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("reviewer")]
    [InlineData("")]
    public async Task An_unreadable_role_task_kind_or_workspace_kind_grants_nothing(string stored)
    {
        using var h = Host();
        await h.AddAgentAndWorkspaceAsync(AgentRole.Reviewer);
        await using (var db = await Db(h))
        {
            db.Tasks.Add(new AgentTask { Kind = TaskKind.Review });
            await db.SaveChangesAsync();
        }
        await OverwriteAsync<AgentProfile>(h, "Role", stored);
        await OverwriteAsync<AgentTask>(h, "Kind", stored);
        await OverwriteAsync<Workspace>(h, "Kind", stored);

        await using (var db = await Db(h))
        {
            var role = (await db.Agents.AsNoTracking().SingleAsync()).Role;
            Assert.Equal(AgentRole.Unrecognized, role);
            foreach (var tool in new[] { ToolNames.WikiRead, ToolNames.WikiWrite, "write_file", "submit_review" })
                Assert.False(ToolNames.RoleMayUse(role, tool));
            Assert.Equal(TaskKind.Chat, (await db.Tasks.AsNoTracking().SingleAsync()).Kind);
            Assert.Equal(WorkspaceKind.Worktree, (await db.Workspaces.AsNoTracking().SingleAsync()).Kind);
        }
    }

    [Theory]
    [InlineData("subfeatureitem")]
    [InlineData("4")]
    [InlineData("")]
    public async Task A_node_of_an_unreadable_type_is_set_aside_and_the_rest_reads(string stored)
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var module = await store.AddNodeAsync(p.Id, null, NodeType.Module, "m");
        var odd = await store.AddNodeAsync(p.Id, module.Id, NodeType.SubFeatureItem, "odd");
        var fine = await store.AddNodeAsync(p.Id, null, NodeType.Task, "fine");
        await using (var db = await Db(h))
            await db.Database.ExecuteSqlRawAsync("UPDATE \"DevelopmentNode\" SET \"NodeType\" = {0} WHERE \"Id\" = {1}", stored, odd.Id);

        var view = await store.ViewAsync(p.Id);

        Assert.False(view.Complete);
        Assert.Equal(NodeType.Unrecognized, view.Nodes.Single(n => n.Node.Id == odd.Id).Node.NodeType);
        Assert.NotEmpty(view.Nodes.Single(n => n.Node.Id == odd.Id).Problems);
        Assert.False(view.Nodes.Single(n => n.Node.Id == module.Id).Tasks!.Complete);
        Assert.True(view.Nodes.Single(n => n.Node.Id == fine.Id).CanStart);
    }

    [Theory]
    [InlineData("DevelopmentNode", "CreatedAt", "garbage")]
    [InlineData("DevelopmentNode", "UpdatedAt", "")]
    [InlineData("DevelopmentNode", "Priority", "99999999999999")]
    [InlineData("NodeDependency", "CreatedAt", "garbage")]
    [InlineData("Blocker", "CreatedAt", "garbage")]
    [InlineData("Blocker", "ResolvedAt", "garbage")]
    public async Task A_value_that_cannot_be_read_marks_its_node_and_drops_nothing(string table, string column, string stored)
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var first = await store.AddNodeAsync(p.Id, null, NodeType.Task, "first");
        var second = await store.AddNodeAsync(p.Id, null, NodeType.Task, "second");
        var held = await store.AddNodeAsync(p.Id, null, NodeType.Task, "held");
        var fine = await store.AddNodeAsync(p.Id, null, NodeType.Task, "fine");
        await store.AddDependencyAsync(first.Id, second.Id);
        await store.OpenBlockerAsync(held.Id, BlockerCategory.TechnicalConstraint, BlockerSeverity.Low, "d", "c");
        await using (var db = await Db(h))
        {
            var sql = $"UPDATE \"{table}\" SET \"{column}\" = {{0}}" + (table == "DevelopmentNode" ? " WHERE \"Id\" = {1}" : "");
#pragma warning disable EF1002 // the table and column names are the test's own constants
            await db.Database.ExecuteSqlRawAsync(sql, stored, first.Id);
#pragma warning restore EF1002
        }

        var view = await store.ViewAsync(p.Id);
        NodeView Of(DevelopmentNode n) => view.Nodes.Single(v => v.Node.Id == n.Id);

        Assert.False(view.Complete);
        var marked = table == "DevelopmentNode" ? first : table == "NodeDependency" ? second : held;
        Assert.NotEmpty(Of(marked).Problems);
        Assert.False(Of(marked).CanStart);
        // Nothing that held something back was left out.
        Assert.Single(view.Dependencies);
        Assert.False(Of(second).CanStart);
        Assert.Equal(NodeStatus.Blocked, Of(held).Status);
        Assert.True(Of(fine).CanStart);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("resolved")]
    public async Task A_blocker_with_an_unreadable_status_keeps_blocking(string stored)
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var blocker = await store.OpenBlockerAsync(a.Id, BlockerCategory.TechnicalConstraint, BlockerSeverity.Low, "d", "c");
        await OverwriteAsync<Blocker>(h, "Status", stored);
        await OverwriteAsync<Blocker>(h, "Category", "0");

        Assert.Equal(NodeStatus.Blocked, (await store.LoadAsync(p.Id)).State(a.Id).Status);
        Assert.Equal(stored, await StoredAsync<Blocker>(h, "Status"));   // reading resolved nothing

        await store.ResolveBlockerAsync(blocker.Id, "done on purpose");
        Assert.Equal("Resolved", await StoredAsync<Blocker>(h, "Status"));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("approved")]
    [InlineData(" Approved")]
    [InlineData("")]
    public async Task An_unreadable_approval_status_approves_nothing(string stored)
    {
        using var h = Host();
        await using (var db = await Db(h))
        {
            db.Approvals.Add(new Approval { Id = "ap", TaskId = "t", ArgsHash = "h", ExpiresAt = DateTime.UtcNow.AddHours(1) });
            await db.SaveChangesAsync();
        }
        await OverwriteAsync<Approval>(h, "Status", stored);

        Assert.False(await h.Get<ApprovalService>().ConsumeAsync("ap", "t", "h"));
        await using (var db = await Db(h))
            Assert.Equal(ApprovalStatus.Unrecognized, (await db.Approvals.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(stored, await StoredAsync<Approval>(h, "Status"));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("approved")]
    [InlineData("")]
    public async Task Unreadable_mcp_records_grant_nothing(string stored)
    {
        using var h = Host();
        await using (var db = await Db(h))
        {
            db.Add(new McpServer { Name = "s" });
            db.Add(new McpToolPin { ToolName = "mcp.s.t" });
            await db.SaveChangesAsync();
        }
        await OverwriteAsync<McpServer>(h, "Status", stored);
        await OverwriteAsync<McpToolPin>(h, "Risk", stored);

        await using (var db = await Db(h))
        {
            Assert.Equal(McpServerStatus.Disabled, (await db.Set<McpServer>().AsNoTracking().SingleAsync()).Status);
            Assert.Equal(McpRisk.External, (await db.Set<McpToolPin>().AsNoTracking().SingleAsync()).Risk);
        }
    }

    [Theory]
    [InlineData("3")]
    [InlineData("observed")]
    [InlineData("")]
    public async Task An_edited_evidence_kind_fails_the_chain_and_an_untouched_chain_still_verifies(string stored)
    {
        using var h = Host();
        var evidence = h.Get<EvidenceService>();
        var record = await evidence.AppendAsync(EvidenceKind.Observed, "x", null, new { a = 1 });
        Assert.True((await evidence.VerifyChainAsync()).Ok);
        Assert.Equal("Observed", await StoredAsync<EvidenceRecord>(h, "Kind"));   // the stored form is unchanged
        Assert.Equal(record.Hash, EvidenceService.ComputeHash(record));

        await OverwriteAsync<EvidenceRecord>(h, "Kind", stored);

        Assert.False((await evidence.VerifyChainAsync()).Ok);
    }
}
