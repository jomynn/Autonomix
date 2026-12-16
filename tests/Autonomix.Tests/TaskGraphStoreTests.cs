using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

public class TaskGraphStoreTests
{
    private static readonly string[] Tables = ["DevelopmentNode", "NodeDependency", "Blocker", "BlockerEvidence"];
    private static readonly string[] Columns = ["NodeId", "AcceptedDiffSha", "CompletedCommit", "CompletedAt", "CompletionMethod"];

    private static TestHost Host() => new(extra: s => s.AddSingleton<TaskGraphStore>(), moduleAssemblies: DeveloperServices.Assembly);

    private static async Task<AutonomixDb> Db(TestHost h) => await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();

    private static async Task<Project> ProjectAsync(TestHost h)
    {
        await using var db = await Db(h);
        var p = new Project { Name = "p", RepoPath = "/nowhere", VerifyProfile = "x" };
        db.Add(p);
        await db.SaveChangesAsync();
        return p;
    }

    private static async Task<List<string>> NamesAsync(string dbFile, string sql)
    {
        await using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbFile};Pooling=False");
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<string>();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    private static Task<List<string>> TablesAsync(string file) => NamesAsync(file, "SELECT name FROM sqlite_master WHERE type='table'");
    private static Task<List<string>> IndexesAsync(string file) => NamesAsync(file, "SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL");
    private static Task<List<string>> WorkItemColumnsAsync(string file) => NamesAsync(file, "SELECT name FROM pragma_table_info('WorkItem')");

    // ---------- schema ----------

    [Fact]
    public async Task An_older_database_is_upgraded_keeping_its_data_and_the_first_backup_is_the_old_database()
    {
        using var h = Host();
        var file = Path.Combine(h.DataDir, "autonomix.db");
        var freshIndexes = (await IndexesAsync(file)).Order().ToList();
        var project = await ProjectAsync(h);
        await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "before", null, new { });
        await using (var db = await Db(h))
        {
            db.Add(new WorkItem { ProjectId = project.Id, Title = "keep me", OwnerDecision = "accepted" });
            await db.SaveChangesAsync();
            // Turn it into a database from before the task graph.
            foreach (var t in Tables) await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{t}\"");
            foreach (var c in Columns) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"WorkItem\" DROP COLUMN \"{c}\"");
        }

        await DbBootstrap.EnsureCreatedAsync(h.Get<IDbContextFactory<AutonomixDb>>());

        Assert.Subset((await TablesAsync(file)).ToHashSet(), Tables.ToHashSet());
        Assert.Subset((await WorkItemColumnsAsync(file)).ToHashSet(), Columns.ToHashSet());
        Assert.Equal(freshIndexes, (await IndexesAsync(file)).Order());   // the upgraded database has every index a new one has
        await using (var db = await Db(h))
        {
            var wi = await db.Set<WorkItem>().SingleAsync();
            Assert.Equal(("keep me", "accepted", null, null), (wi.Title, wi.OwnerDecision, wi.NodeId, wi.AcceptedDiffSha));
        }
        Assert.True((await h.Get<EvidenceService>().VerifyChainAsync()).Ok);

        // Two copies are made (before the tables, then before the columns). Rollback by restore must use the first.
        var backups = Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, backups.Count);
        Assert.Empty((await TablesAsync(backups[0])).Intersect(Tables));
        Assert.Empty((await WorkItemColumnsAsync(backups[0])).Intersect(Columns));
        Assert.Equal(["keep me"], await NamesAsync(backups[0], "SELECT Title FROM WorkItem"));

        await DbBootstrap.EnsureCreatedAsync(h.Get<IDbContextFactory<AutonomixDb>>());
        Assert.Equal(2, Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*").Length);   // nothing more to do
    }

    [Fact]
    public async Task An_upgrade_that_fails_part_way_leaves_no_table_without_its_indexes()
    {
        using var h = Host();
        var file = Path.Combine(h.DataDir, "autonomix.db");
        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await Db(h))
        {
            foreach (var t in Tables) await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{t}\"");
            // An index of the same name elsewhere makes a late CREATE INDEX fail, after its table was created.
            await db.Database.ExecuteSqlRawAsync("CREATE INDEX \"IX_NodeDependency_ProjectId\" ON \"Project\" (\"Name\")");
        }

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => DbBootstrap.EnsureCreatedAsync(factory));
        Assert.Empty((await TablesAsync(file)).Intersect(Tables));

        await using (var db = await Db(h)) await db.Database.ExecuteSqlRawAsync("DROP INDEX \"IX_NodeDependency_ProjectId\"");
        await DbBootstrap.EnsureCreatedAsync(factory);
        Assert.Contains("IX_NodeDependency_PredecessorNodeId_SuccessorNodeId", await IndexesAsync(file));
    }

    // ---------- store ----------

    [Fact]
    public async Task A_change_that_cannot_be_recorded_is_not_made()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        await using (var db = await Db(h))
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_evidence BEFORE INSERT ON \"Evidence\" BEGIN SELECT RAISE(ABORT, 'no'); END");

        await Assert.ThrowsAsync<DbUpdateException>(() => store.AddNodeAsync(p.Id, null, NodeType.Task, "a"));

        Assert.Empty((await store.RowsAsync(p.Id)).Nodes);
    }

    [Fact]
    public async Task A_graph_survives_storage_and_every_change_is_recorded()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var module = await store.AddNodeAsync(p.Id, null, NodeType.Module, " Equipment ");
        var a = await store.AddNodeAsync(p.Id, module.Id, NodeType.Task, "a");
        var b = await store.AddNodeAsync(p.Id, module.Id, NodeType.Task, "b", priority: 5);
        var link = await store.AddDependencyAsync(a.Id, b.Id);
        var blocker = await store.OpenBlockerAsync(a.Id, BlockerCategory.TechnicalConstraint, BlockerSeverity.High, "no driver", "driver installed");
        var record = await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "seen", null, new { });
        await store.AttachEvidenceAsync(blocker.Id, record.Id);

        var rows = await store.RowsAsync(p.Id);
        Assert.Equal(["b", "Equipment", "a"], rows.Nodes.Select(n => n.Name));   // priority first, then age
        var graph = await store.LoadAsync(p.Id);
        Assert.Equal(NodeStatus.Blocked, graph.State(a.Id).Status);
        Assert.Equal(NodeStatus.Locked, graph.State(b.Id).Status);
        Assert.Equal([record.Id], await store.EvidenceIdsAsync(blocker.Id));

        await store.ResolveBlockerAsync(blocker.Id, "installed");
        await store.RemoveDependencyAsync(link.Id);
        await store.UpdateNodeAsync(a.Id, "a2", "d", 1, deferred: true);
        graph = await store.LoadAsync(p.Id);
        Assert.Equal(NodeStatus.Deferred, graph.State(a.Id).Status);
        Assert.Equal(NodeStatus.Available, graph.State(b.Id).Status);
        var kept = Assert.Single((await store.RowsAsync(p.Id)).Blockers);
        Assert.Equal((BlockerStatus.Resolved, "installed"), (kept.Status, kept.ResolutionNote));

        await using var db = await Db(h);
        var types = await db.Evidence.Where(e => e.Type.StartsWith("graph.")).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync();
        Assert.Equal(["graph.node_added", "graph.node_added", "graph.node_added", "graph.dependency_added", "graph.blocker_opened",
            "graph.blocker_evidence_attached", "graph.blocker_resolved", "graph.dependency_removed", "graph.node_updated"], types);
        Assert.True((await h.Get<EvidenceService>().VerifyChainAsync()).Ok);
        var recorded = string.Join('\n', await db.Evidence.Where(e => e.Type.StartsWith("graph.")).Select(e => e.DataJson).ToListAsync());
        foreach (var text in new[] { "no driver", "driver installed", "installed", "\"d\"" }) Assert.Contains(text, recorded);
    }

    [Fact]
    public async Task A_refused_change_writes_nothing()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var other = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var b = await store.AddNodeAsync(p.Id, null, NodeType.Task, "b");
        var foreign = await store.AddNodeAsync(other.Id, null, NodeType.Task, "f");
        await store.AddDependencyAsync(a.Id, b.Id);
        var blocker = await store.OpenBlockerAsync(a.Id, BlockerCategory.MissingRequirement, BlockerSeverity.Low, "d", "c");
        await store.ResolveBlockerAsync(blocker.Id, "done");

        async Task<(int, int, int, int, int)> Counts()
        {
            await using var db = await Db(h);
            return (await db.Set<DevelopmentNode>().CountAsync(), await db.Set<NodeDependency>().CountAsync(),
                await db.Set<Blocker>().CountAsync(), await db.Set<BlockerEvidence>().CountAsync(), await db.Evidence.CountAsync());
        }
        var before = await Counts();
        Func<Task>[] refused =
        [
            () => store.AddNodeAsync("nowhere", null, NodeType.Task, "x"),
            () => store.AddNodeAsync(p.Id, foreign.Id, NodeType.Task, "x"),
            () => store.AddNodeAsync(p.Id, null, NodeType.Task, "A"),
            () => store.UpdateNodeAsync(b.Id, "a", "", 0, false),
            () => store.AddDependencyAsync(b.Id, a.Id),
            () => store.AddDependencyAsync(a.Id, foreign.Id),
            () => store.RemoveDependencyAsync("nothing"),
            () => store.OpenBlockerAsync(a.Id, BlockerCategory.MissingRequirement, BlockerSeverity.Low, " ", "c"),
            () => store.OpenBlockerAsync(a.Id, BlockerCategory.MissingRequirement, BlockerSeverity.Low, "d", ""),
            () => store.ResolveBlockerAsync(blocker.Id, "again"),
            () => store.AttachEvidenceAsync(blocker.Id, 9999),
        ];
        foreach (var change in refused) await Assert.ThrowsAsync<TaskGraphException>(change);
        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task Changes_made_at_the_same_time_cannot_form_a_cycle()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        for (var i = 0; i < 10; i++)
        {
            var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, $"a{i}");
            var b = await store.AddNodeAsync(p.Id, null, NodeType.Task, $"b{i}");
            var both = new[] { Task.Run(() => store.AddDependencyAsync(a.Id, b.Id)), Task.Run(() => store.AddDependencyAsync(b.Id, a.Id)) };
            await Assert.ThrowsAsync<TaskGraphException>(() => Task.WhenAll(both));
            Assert.Single(both, t => t.IsCompletedSuccessfully);
        }
        Assert.Equal(10, (await store.RowsAsync(p.Id)).Dependencies.Count);
    }

    [Fact]
    public async Task Accepting_alone_unlocks_nothing_a_confirmed_completion_does_and_unrelated_work_is_unaffected()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var b = await store.AddNodeAsync(p.Id, null, NodeType.Task, "b");
        var other = await store.AddNodeAsync(p.Id, null, NodeType.Task, "other");
        await store.AddDependencyAsync(a.Id, b.Id);
        var item = new WorkItem { ProjectId = p.Id, NodeId = a.Id, Status = WorkItemStatus.ReadyForOwner, OwnerDecision = "accepted" };
        await using (var db = await Db(h)) { db.Add(item); await db.SaveChangesAsync(); }

        async Task<NodeView> Of(string id) => (await store.ViewAsync(p.Id)).Nodes.Single(n => n.Node.Id == id);
        var waiting = await Of(b.Id);
        Assert.Equal((NodeStatus.Locked, false, "waiting for: a"), (waiting.Status, waiting.CanStart, waiting.Reason));
        Assert.Equal([new Prerequisite(a.Id, "a", NodeStatus.AwaitingMerge)], waiting.WaitingOn);
        Assert.Equal([b.Id], await store.UnlockedByAsync(a.Id));
        Assert.Equal([b.Id], (await store.ImpactAsync(a.Id)).Downstream);
        Assert.True((await Of(other.Id)).CanStart);

        await using (var db = await Db(h))
        {
            (await db.Set<WorkItem>().SingleAsync()).CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        var ready = await Of(b.Id);
        Assert.Equal((NodeStatus.Available, true, ""), (ready.Status, ready.CanStart, ready.Reason));
        Assert.Empty(ready.WaitingOn);
        Assert.Empty(await store.UnlockedByAsync(a.Id));
        Assert.Single((await store.ViewAsync(p.Id)).Dependencies);
        await Assert.ThrowsAsync<TaskGraphException>(() => store.ViewAsync("nothing"));
        await Assert.ThrowsAsync<TaskGraphException>(() => store.ImpactAsync("nothing"));
        await Assert.ThrowsAsync<TaskGraphException>(() => store.UnlockedByAsync("nothing"));
    }

    [Fact]
    public async Task Adding_a_feature_alters_no_existing_node_or_evidence_and_a_link_removed_unlocks()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var module = await store.AddNodeAsync(p.Id, null, NodeType.Module, "Equipment");
        var first = await store.AddNodeAsync(p.Id, module.Id, NodeType.Task, "Registration");
        var next = await store.AddNodeAsync(p.Id, null, NodeType.Task, "Report");
        var link = await store.AddDependencyAsync(module.Id, next.Id);
        await using (var db = await Db(h))
        {
            db.Add(new WorkItem { ProjectId = p.Id, NodeId = first.Id, Status = WorkItemStatus.ReadyForOwner, OwnerDecision = "accepted", CompletedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        async Task<NodeStatus> Status(string id) => (await store.LoadAsync(p.Id)).State(id).Status;
        Assert.Equal(NodeStatus.Available, await Status(next.Id));

        async Task<(List<string> Nodes, List<string> Evidence)> Snapshot()
        {
            await using var db = await Db(h);
            return ((await db.Set<DevelopmentNode>().AsNoTracking().ToListAsync()).Select(n => System.Text.Json.JsonSerializer.Serialize(n)).ToList(),
                await db.Evidence.OrderBy(e => e.Id).Select(e => e.Hash).ToListAsync());
        }
        var before = await Snapshot();
        await store.AddNodeAsync(p.Id, module.Id, NodeType.Feature, "Maintenance");
        await store.AddNodeAsync(p.Id, module.Id, NodeType.Task, "Schedule");
        var after = await Snapshot();

        Assert.Subset(after.Nodes.ToHashSet(), before.Nodes.ToHashSet());
        Assert.Equal(before.Evidence, after.Evidence.Take(before.Evidence.Count));
        Assert.Equal(NodeStatus.Done, await Status(first.Id));
        Assert.Equal(NodeStatus.Locked, await Status(next.Id));   // the module is open again

        await store.RemoveDependencyAsync(link.Id);
        Assert.Equal(NodeStatus.Available, await Status(next.Id));
    }

    [Fact]
    public async Task A_deferred_prerequisite_holds_its_dependent_until_the_link_is_removed()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var a = await store.AddNodeAsync(p.Id, null, NodeType.Task, "a");
        var b = await store.AddNodeAsync(p.Id, null, NodeType.Task, "b");
        var link = await store.AddDependencyAsync(a.Id, b.Id);
        await store.UpdateNodeAsync(a.Id, "a", "", 0, deferred: true);
        Assert.Equal(NodeStatus.Locked, (await store.LoadAsync(p.Id)).State(b.Id).Status);
        await store.RemoveDependencyAsync(link.Id);
        Assert.Equal(NodeStatus.Available, (await store.LoadAsync(p.Id)).State(b.Id).Status);
    }

    [Fact]
    public async Task Work_state_comes_from_the_linked_work_items()
    {
        using var h = Host();
        var store = h.Get<TaskGraphStore>();
        var p = await ProjectAsync(h);
        var rejectedThenNew = await store.AddNodeAsync(p.Id, null, NodeType.Task, "retry");
        var completed = await store.AddNodeAsync(p.Id, null, NodeType.Task, "completed");
        await using (var db = await Db(h))
        {
            var early = DateTime.UtcNow.AddHours(-1);
            db.AddRange(
                new WorkItem { ProjectId = p.Id, NodeId = rejectedThenNew.Id, Status = WorkItemStatus.Failed, CreatedAt = early },
                new WorkItem { ProjectId = p.Id, NodeId = rejectedThenNew.Id, Status = WorkItemStatus.ReadyForOwner, OwnerDecision = "rejected" },
                new WorkItem { ProjectId = p.Id, NodeId = completed.Id, Status = WorkItemStatus.ReadyForOwner, OwnerDecision = "accepted",
                    CompletedAt = early, CompletionMethod = CompletionMethod.VerifiedMerge, CreatedAt = early },
                new WorkItem { ProjectId = p.Id, NodeId = completed.Id, Status = WorkItemStatus.Failed },
                new WorkItem { ProjectId = p.Id, Status = WorkItemStatus.Developing });   // not linked: the graph ignores it
            await db.SaveChangesAsync();
        }
        var rows = await store.RowsAsync(p.Id);
        Assert.Equal(2, rows.Work.Count);
        Assert.Equal(WorkState.None, rows.Work[rejectedThenNew.Id]);   // the newest was rejected; the older failure is history
        Assert.Equal(WorkState.Completed, rows.Work[completed.Id]);
    }
}
