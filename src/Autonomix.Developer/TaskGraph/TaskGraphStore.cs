using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer.TaskGraph;

/// <summary>Everything stored for one project's graph.</summary>
public sealed record GraphRows(IReadOnlyList<DevelopmentNode> Nodes, IReadOnlyList<NodeDependency> Dependencies,
    IReadOnlyList<Blocker> Blockers, IReadOnlyDictionary<string, WorkState> Work, IReadOnlyDictionary<string, CompletionMethod> Completions);

/// <summary>A node this one waits for, and where that node stands.</summary>
public sealed record Prerequisite(string Id, string Name, NodeStatus Status);

/// <summary>A node with its computed status and the reason for it.</summary>
/// <param name="CanStart">Whether the graph allows a developer run. The one-open-work-item and commit checks come on top.</param>
/// <param name="Reason">Why it cannot start; empty when it can.</param>
/// <param name="Completion">How a finished task's merge was confirmed. <c>OwnerAttested</c> means the platform did not check the content.</param>
public sealed record NodeView(DevelopmentNode Node, NodeStatus Status, IReadOnlyList<Prerequisite> WaitingOn,
    IReadOnlyList<string> BlockerIds, bool CanStart, string Reason, CompletionMethod? Completion);

public sealed record GraphView(IReadOnlyList<NodeView> Nodes, IReadOnlyList<NodeDependency> Dependencies);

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
        var graph = Build(projectId, rows);
        var states = rows.Nodes.ToDictionary(n => n.Id, n => graph.State(n.Id));
        var names = rows.Nodes.ToDictionary(n => n.Id, n => n.Name);
        var nodes = rows.Nodes.Select(n =>
        {
            var s = states[n.Id];
            var canStart = graph.CanStart(n.Id, out var reason);
            return new NodeView(n, s.Status, s.WaitingOn.Select(id => new Prerequisite(id, names[id], states[id].Status)).ToList(),
                s.BlockerIds, canStart, reason, rows.Completions.TryGetValue(n.Id, out var method) ? method : null);
        }).ToList();
        return new GraphView(nodes, rows.Dependencies);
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

    private static Graph Build(string projectId, GraphRows r) => new(projectId, r.Nodes, r.Dependencies, r.Blockers, r.Work);

    private static async Task<GraphRows> RowsAsync(AutonomixDb db, string projectId, CancellationToken ct)
    {
        var nodes = await db.Set<DevelopmentNode>().AsNoTracking().Where(n => n.ProjectId == projectId)
            .OrderByDescending(n => n.Priority).ThenBy(n => n.CreatedAt).ThenBy(n => n.Id).ToListAsync(ct);
        var links = await db.Set<NodeDependency>().AsNoTracking().Where(d => d.ProjectId == projectId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync(ct);
        var blockers = await db.Set<Blocker>().AsNoTracking().Where(b => b.ProjectId == projectId).OrderBy(b => b.CreatedAt).ThenBy(b => b.Id).ToListAsync(ct);
        var items = await db.Set<WorkItem>().AsNoTracking().Where(w => w.ProjectId == projectId && w.NodeId != null).ToListAsync(ct);
        // A confirmed completion wins; otherwise the open work item decides (there is at most one).
        var work = items.GroupBy(w => w.NodeId!).ToDictionary(g => g.Key, g =>
            g.Any(w => w.CompletedAt != null) ? WorkState.Completed
                : g.FirstOrDefault(w => !WorkStates.IsClosed(w)) is { } open ? WorkStates.Of(open, completed: false) : WorkState.None);
        var completions = items.Where(w => w.CompletedAt != null && w.CompletionMethod != null)
            .GroupBy(w => w.NodeId!).ToDictionary(g => g.Key, g => g.First().CompletionMethod!.Value);
        return new GraphRows(nodes, links, blockers, work, completions);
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
        if (!Enum.IsDefined(category) || !Enum.IsDefined(severity)) throw new TaskGraphException("unknown blocker category or severity");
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
