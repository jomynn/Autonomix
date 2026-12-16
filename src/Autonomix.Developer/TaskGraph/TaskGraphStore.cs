using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer.TaskGraph;

/// <summary>Everything stored for one project's graph.</summary>
public sealed record GraphRows(IReadOnlyList<DevelopmentNode> Nodes, IReadOnlyList<NodeDependency> Dependencies,
    IReadOnlyList<Blocker> Blockers, IReadOnlyDictionary<string, WorkState> Work, IReadOnlyDictionary<string, CompletionMethod> Completions,
    IReadOnlyList<(string? NodeId, string Problem)> Faults, IReadOnlyList<WorkItem> Items);

/// <summary>A node this one waits for, and where that node stands.</summary>
public sealed record Prerequisite(string Id, string Name, NodeStatus Status, CompletionMethod? Completion);

/// <summary>A node with its computed status and the reason for it.</summary>
/// <param name="CanStart">Whether the graph allows a developer run. The one-open-work-item and commit checks come on top.</param>
/// <param name="Reason">Why it cannot start; empty when it can.</param>
/// <param name="Completion">
/// How a finished node was confirmed, the weakest of its tasks. <c>OwnerAttested</c> means the platform did not check the content.
/// </param>
/// <param name="UnlockEligible">Whether what depends on this node may go on: done and verified.</param>
/// <param name="Failed">For a task, whether its open work item failed; otherwise false.</param>
/// <param name="Tasks">The tasks under a parent; null for a task.</param>
/// <param name="Problems">What is wrong with what is stored for this node.</param>
public sealed record NodeView(DevelopmentNode Node, NodeStatus Status, IReadOnlyList<Prerequisite> WaitingOn,
    IReadOnlyList<string> BlockerIds, bool CanStart, string Reason, CompletionMethod? Completion,
    bool UnlockEligible, bool Failed, TaskCounts? Tasks, IReadOnlyList<string> Problems);

/// <param name="Complete">False when something stored could not be read: counts are then lower bounds.</param>
public sealed record GraphView(IReadOnlyList<NodeView> Nodes, IReadOnlyList<NodeDependency> Dependencies, bool Complete);

/// <summary>One blocker with what is attached to it.</summary>
/// <param name="Evidence">Oldest record first. When each was attached tells what backed a resolution from what was added later.</param>
public sealed record BlockerView(Blocker Blocker, string NodeName, IReadOnlyList<BlockerEvidence> Evidence);

/// <summary>
/// The only writer of the graph tables. Every change is checked against the current graph, saved, and recorded as evidence.
/// Writes are serialised, so two changes that are each valid alone cannot together break the graph (for example a cycle).
/// Who may call this is the API's concern; agents have no tool that reaches it.
/// </summary>
public sealed class TaskGraphStore(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence)
{
    public const int MaxEvidencePerResolve = 100;
    private readonly SemaphoreSlim _writing = new(1, 1);

    // ---------- reading ----------

    public async Task<GraphRows> RowsAsync(string projectId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var snapshot = await SnapshotAsync(db, ct);
        return await RowsAsync(db, projectId, ct);
    }

    /// <summary>Answers from the graph's rows and whatever else is read, all from one view of the database. It must not write.</summary>
    public async Task<T> ReadAsync<T>(string projectId, Func<AutonomixDb, GraphRows, Task<T>> read, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var snapshot = await SnapshotAsync(db, ct);
        return await read(db, await RowsAsync(db, projectId, ct));
    }

    // What is read with several queries needs one view of the database, so that a write in between cannot, for example,
    // produce a link to a node that was not read. Deferred: it takes no write lock.
    private static async Task<SqliteTransaction> SnapshotAsync(AutonomixDb db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(snapshot, ct);
        return snapshot;
    }

    public async Task<Graph> LoadAsync(string projectId, CancellationToken ct = default) =>
        Build(projectId, await RowsAsync(projectId, ct));

    /// <summary>Every node of a project with its readiness, from one view of the stored graph.</summary>
    public async Task<GraphView> ViewAsync(string projectId, CancellationToken ct = default)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
            if (!await db.Set<Project>().AnyAsync(p => p.Id == projectId, ct)) throw new TaskGraphException("unknown project");
        var rows = await RowsAsync(projectId, ct);
        return View(Build(projectId, rows), rows);
    }

    /// <summary>The answers for every node of one snapshot.</summary>
    public static GraphView View(Graph graph, GraphRows rows)
    {
        var states = rows.Nodes.ToDictionary(n => n.Id, n => graph.State(n.Id));
        var names = rows.Nodes.ToDictionary(n => n.Id, n => n.Name);
        var nodes = rows.Nodes.Select(n =>
        {
            var s = states[n.Id];
            var canStart = graph.CanStart(n.Id, out var reason);
            return new NodeView(n, s.Status,
                s.WaitingOn.Select(id => new Prerequisite(id, names[id], states[id].Status, graph.CompletionOf(id))).ToList(),
                s.BlockerIds, canStart, reason, graph.CompletionOf(n.Id), graph.IsEligible(n.Id), graph.HasFailed(n.Id),
                n.NodeType == NodeType.Task ? null : graph.CountsUnder(n.Id), graph.Problems(n.Id));
        }).ToList();
        return new GraphView(nodes, rows.Dependencies, graph.Complete);
    }

    /// <summary>
    /// Runs something while no change to the graph can happen, so that what it checked still holds when it writes. It must not call
    /// a method of this class that writes.
    /// </summary>
    public async Task<T> WhileUnchangedAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
    {
        await _writing.WaitAsync(ct);
        try { return await action(); }
        finally { _writing.Release(); }
    }

    /// <summary>What cannot proceed while this node is blocked.</summary>
    public async Task<Impact> ImpactAsync(string nodeId, CancellationToken ct = default) => (await LoadForAsync(nodeId, ct)).ImpactOf(nodeId);

    /// <summary>What completing this node would unlock.</summary>
    public async Task<IReadOnlyList<string>> UnlockedByAsync(string nodeId, CancellationToken ct = default) =>
        (await LoadForAsync(nodeId, ct)).UnlockedBy(nodeId);

    private async Task<Graph> LoadForAsync(string nodeId, CancellationToken ct)
    {
        string projectId;
        await using (var db = await factory.CreateDbContextAsync(ct))
            projectId = await db.Set<DevelopmentNode>().Where(n => n.Id == nodeId).Select(n => n.ProjectId).FirstOrDefaultAsync(ct)
                ?? throw new TaskGraphException("unknown node");
        return await LoadAsync(projectId, ct);   // nodes are never deleted or moved, so the project cannot change in between
    }

    /// <summary>
    /// Blockers, open and resolved, oldest first. With a node, those that apply to it: its own and those of the nodes above it.
    /// </summary>
    public async Task<IReadOnlyList<BlockerView>> BlockersAsync(string projectId, string? nodeId = null, BlockerStatus? status = null,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var snapshot = await SnapshotAsync(db, ct);
        if (!await db.Set<Project>().AnyAsync(p => p.Id == projectId, ct)) throw new TaskGraphException("unknown project");
        var rows = await RowsAsync(db, projectId, ct);
        var nodes = rows.Nodes.ToDictionary(n => n.Id);
        var blockers = rows.Blockers.Where(b => status == null || b.Status == status);
        if (nodeId != null)
        {
            if (!nodes.ContainsKey(nodeId)) throw new TaskGraphException("unknown node");
            var lineage = new HashSet<string>();
            for (string? id = nodeId; id != null && lineage.Add(id); id = nodes[id].ParentNodeId) { }
            blockers = blockers.Where(b => lineage.Contains(b.NodeId));
        }
        var found = blockers.ToList();
        // Selected through the project, not by a list of ids: blockers are kept for ever and a query takes only so many parameters.
        var attached = (await db.Set<BlockerEvidence>().AsNoTracking()
                .Where(e => db.Set<Blocker>().Any(b => b.Id == e.BlockerId && b.ProjectId == projectId)).ToListAsync(ct))
            .ToLookup(e => e.BlockerId);
        return found.Select(b => new BlockerView(b, nodes[b.NodeId].Name, attached[b.Id].OrderBy(e => e.EvidenceId).ToList())).ToList();
    }

    public static Graph Build(string projectId, GraphRows r) =>
        new(projectId, r.Nodes, r.Dependencies, r.Blockers, r.Work, r.Completions, r.Faults);

    private static async Task<GraphRows> RowsAsync(AutonomixDb db, string projectId, CancellationToken ct)
    {
        var nodes = await db.Set<DevelopmentNode>().AsNoTracking().Where(n => n.ProjectId == projectId)
            .OrderByDescending(n => n.Priority).ThenBy(n => n.CreatedAt).ThenBy(n => n.Id).ToListAsync(ct);
        var links = await db.Set<NodeDependency>().AsNoTracking().Where(d => d.ProjectId == projectId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync(ct);
        var blockers = await db.Set<Blocker>().AsNoTracking().Where(b => b.ProjectId == projectId).OrderBy(b => b.CreatedAt).ThenBy(b => b.Id).ToListAsync(ct);
        var faults = new List<(string?, string)>();
        var items = await WorkItemsAsync(db, projectId, faults, ct);

        var types = nodes.ToDictionary(n => n.Id, n => n.NodeType);
        var work = new Dictionary<string, WorkState>();
        var completions = new Dictionary<string, CompletionMethod>();
        foreach (var g in items.GroupBy(w => w.NodeId!))
        {
            if (!types.TryGetValue(g.Key, out var type)) { faults.Add((null, $"a work item is linked to node {g.Key}, which is not in this project")); continue; }
            if (type is not (NodeType.Task or NodeType.Unrecognized)) faults.Add((g.Key, "a work item is linked to it, but it is not a task"));
            // A confirmed completion wins; otherwise the open work item decides (there is at most one).
            var done = g.Where(w => w.CompletedAt != null).Select(w => w.CompletionMethod!.Value).ToList();
            if (done.Count > 0)
            {
                work[g.Key] = WorkState.Completed;
                // Where there are several records, the weakest one is what is known.
                completions[g.Key] = done.Contains(CompletionMethod.Unresolved) ? CompletionMethod.Unresolved
                    : done.Contains(CompletionMethod.OwnerAttested) ? CompletionMethod.OwnerAttested : CompletionMethod.VerifiedMerge;
            }
            else
            {
                var open = g.FirstOrDefault(w => !WorkStates.IsClosed(w));
                if (open?.Status == WorkItemStatus.Unrecognized) faults.Add((g.Key, $"the status of work item {open.Id} is not recognised"));
                work[g.Key] = open == null || open.Status == WorkItemStatus.Unrecognized ? WorkState.None : WorkStates.Of(open, completed: false);
            }
        }
        return new GraphRows(nodes, links, blockers, work, completions, faults, items);
    }

    // A value the database holds but its column type cannot (a date that is not a date) fails the whole query, so the rows are then
    // read one by one and the bad one is reported against its node.
    private static async Task<List<WorkItem>> WorkItemsAsync(AutonomixDb db, string projectId, List<(string?, string)> faults, CancellationToken ct)
    {
        var linked = db.Set<WorkItem>().AsNoTracking().Where(w => w.ProjectId == projectId && w.NodeId != null);
        try { return await linked.ToListAsync(ct); }
        catch (Exception e) when (e is FormatException or InvalidCastException) { }

        var items = new List<WorkItem>();
        foreach (var row in await linked.Select(w => new { w.Id, w.NodeId }).ToListAsync(ct))
            try { items.Add(await linked.FirstAsync(w => w.Id == row.Id, ct)); }
            catch (Exception e) when (e is FormatException or InvalidCastException) { faults.Add((row.NodeId, $"work item {row.Id} cannot be read")); }
        return items;
    }

    // ---------- nodes ----------

    public Task<DevelopmentNode> AddNodeAsync(string projectId, string? parentId, NodeType type, string name, string description = "",
        int priority = 0, CancellationToken ct = default) => WriteAsync(async db =>
    {
        if (!await db.Set<Project>().AnyAsync(p => p.Id == projectId, ct)) throw new TaskGraphException("unknown project");
        var node = new DevelopmentNode
        {
            ProjectId = projectId, ParentNodeId = parentId, NodeType = type, Name = (name ?? "").Trim(),
            Description = description ?? "", Priority = priority,
        };
        Build(projectId, await RowsAsync(db, projectId, ct)).CheckNewNode(node);
        db.Add(node);
        return (node, "graph.node_added", new { node.Id, projectId, parentId, type = type.ToString(), node.Name });
    }, ct);

    /// <summary>Changes what is given; what is null stays as it is.</summary>
    public Task<DevelopmentNode> UpdateNodeAsync(string nodeId, string? name = null, string? description = null, int? priority = null,
        bool? deferred = null, CancellationToken ct = default) => WriteAsync(async db =>
    {
        var node = await db.Set<DevelopmentNode>().FirstOrDefaultAsync(n => n.Id == nodeId, ct) ?? throw new TaskGraphException("unknown node");
        name ??= node.Name;
        description ??= node.Description;
        Build(node.ProjectId, await RowsAsync(db, node.ProjectId, ct)).CheckRename(nodeId, name, description);
        var was = new { node.Name, node.Description, node.Priority, node.Deferred };
        node.Name = name.Trim(); node.Description = description; node.Priority = priority ?? node.Priority; node.Deferred = deferred ?? node.Deferred; node.UpdatedAt = DateTime.UtcNow;
        return (node, "graph.node_updated", new { node.Id, was, now = new { node.Name, node.Description, node.Priority, node.Deferred } });
    }, ct);

    // ---------- dependencies ----------

    public Task<NodeDependency> AddDependencyAsync(string predecessorId, string successorId, CancellationToken ct = default) => WriteAsync(async db =>
    {
        var from = await db.Set<DevelopmentNode>().AsNoTracking().FirstOrDefaultAsync(n => n.Id == predecessorId, ct)
            ?? throw new TaskGraphException("unknown node");
        Build(from.ProjectId, await RowsAsync(db, from.ProjectId, ct)).CheckNewDependency(predecessorId, successorId);
        var link = new NodeDependency { ProjectId = from.ProjectId, PredecessorNodeId = predecessorId, SuccessorNodeId = successorId };
        db.Add(link);
        return (link, "graph.dependency_added", new { link.Id, predecessorId, successorId });
    }, ct);

    public Task<NodeDependency> RemoveDependencyAsync(string dependencyId, CancellationToken ct = default) => WriteAsync(async db =>
    {
        var link = await db.Set<NodeDependency>().FirstOrDefaultAsync(d => d.Id == dependencyId, ct) ?? throw new TaskGraphException("unknown dependency");
        db.Remove(link);
        return (link, "graph.dependency_removed", new { link.Id, predecessorId = link.PredecessorNodeId, successorId = link.SuccessorNodeId });
    }, ct);

    // ---------- blockers ----------

    public Task<Blocker> OpenBlockerAsync(string nodeId, BlockerCategory category, BlockerSeverity severity, string description,
        string resolutionCriteria, CancellationToken ct = default) => WriteAsync(async db =>
    {
        if (!Enum.IsDefined(category) || !Enum.IsDefined(severity) || category == BlockerCategory.Unrecognized || severity == BlockerSeverity.Unrecognized)
            throw new TaskGraphException("unknown blocker category or severity");
        var node = await db.Set<DevelopmentNode>().AsNoTracking().FirstOrDefaultAsync(n => n.Id == nodeId, ct) ?? throw new TaskGraphException("unknown node");
        var blocker = new Blocker
        {
            ProjectId = node.ProjectId, NodeId = nodeId, Category = category, Severity = severity,
            Description = Required(description, "description"), ResolutionCriteria = Required(resolutionCriteria, "resolution criteria"),
        };
        db.Add(blocker);
        return (blocker, "graph.blocker_opened", new { blocker.Id, nodeId, category = category.ToString(), severity = severity.ToString(), blocker.Description, blocker.ResolutionCriteria });
    }, ct);

    /// <summary>Resolves a blocker. The note says how its criteria were met; evidence records that show it are optional.</summary>
    public Task<Blocker> ResolveBlockerAsync(string blockerId, string note, IReadOnlyList<long>? evidenceIds = null, CancellationToken ct = default) =>
        WriteAsync(async db =>
    {
        var blocker = await db.Set<Blocker>().FirstOrDefaultAsync(b => b.Id == blockerId, ct) ?? throw new TaskGraphException("unknown blocker");
        if (blocker.Status == BlockerStatus.Resolved) throw new TaskGraphException("this blocker is already resolved; a recurrence is a new blocker");
        blocker.ResolutionNote = Required(note, "resolution note");
        blocker.Status = BlockerStatus.Resolved;
        blocker.ResolvedAt = DateTime.UtcNow;
        var given = (evidenceIds ?? []).Distinct().ToList();
        if (given.Count > MaxEvidencePerResolve) throw new TaskGraphException($"at most {MaxEvidencePerResolve} evidence records can be given at once");
        if (await db.Evidence.CountAsync(e => given.Contains(e.Id), ct) != given.Count) throw new TaskGraphException("unknown evidence record");
        var already = await db.Set<BlockerEvidence>().Where(e => e.BlockerId == blockerId).Select(e => e.EvidenceId).ToListAsync(ct);
        db.AddRange(given.Except(already).Select(id => new BlockerEvidence { BlockerId = blockerId, EvidenceId = id }));
        return (blocker, "graph.blocker_resolved", new { blocker.Id, blocker.NodeId, note = blocker.ResolutionNote, evidenceIds = given });
    }, ct);

    public Task<BlockerEvidence> AttachEvidenceAsync(string blockerId, long evidenceId, CancellationToken ct = default) => WriteAsync(async db =>
    {
        if (!await db.Set<Blocker>().AnyAsync(b => b.Id == blockerId, ct)) throw new TaskGraphException("unknown blocker");
        if (!await db.Evidence.AnyAsync(e => e.Id == evidenceId, ct)) throw new TaskGraphException("unknown evidence record");
        if (await db.Set<BlockerEvidence>().AnyAsync(e => e.BlockerId == blockerId && e.EvidenceId == evidenceId, ct))
            throw new TaskGraphException("this evidence is already attached");
        var link = new BlockerEvidence { BlockerId = blockerId, EvidenceId = evidenceId };
        db.Add(link);
        return (link, "graph.blocker_evidence_attached", new { blockerId, evidenceId });
    }, ct);

    // ---------- helpers ----------

    private static string Required(string? text, string what)
    {
        var t = (text ?? "").Trim();
        return t.Length is > 0 and <= Graph.MaxDescriptionChars ? t : throw new TaskGraphException($"{what} must be 1-{Graph.MaxDescriptionChars} characters");
    }

    private async Task<T> WriteAsync<T>(Func<AutonomixDb, Task<(T Result, string Type, object Data)>> change, CancellationToken ct)
    {
        await _writing.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var (result, type, data) = await change(db);
            await evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, type, null, data, ct);
            return result;
        }
        finally { _writing.Release(); }
    }
}
