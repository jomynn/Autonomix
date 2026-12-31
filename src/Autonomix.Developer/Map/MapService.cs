using Autonomix.Platform.Agents;
using System.Text.Json;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer.Map;

/// <summary>
/// The read side of the NEXORA Map. It has no rules of its own: status, counts and eligibility come from <see cref="Graph"/>. It never
/// writes.
/// </summary>
public sealed class MapService(IDbContextFactory<AutonomixDb> factory, TaskGraphStore store)
{
    public const int DefaultWorkItems = 50, MaxWorkItems = 100, DefaultEvidence = 50, MaxEvidence = 200;

    public async Task<MapView> ViewAsync(string projectId, CancellationToken ct = default) =>
        await store.ReadAsync(projectId, async (db, rows) =>
        {
            var project = await db.Set<Project>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new TaskGraphException("unknown project");
            var lastEvidence = await db.Evidence.OrderByDescending(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct);
            var graph = TaskGraphStore.Build(projectId, rows);
            var view = TaskGraphStore.View(graph, rows);
            var items = rows.Items.ToLookup(w => w.NodeId!);
            var blockers = rows.Blockers.ToLookup(b => b.NodeId);

            var nodes = view.Nodes.Select(v =>
            {
                var n = v.Node;
                var isTask = n.NodeType == NodeType.Task;
                var open = isTask ? items[n.Id].FirstOrDefault(w => !WorkStates.IsClosed(w)) : null;
                var completed = isTask ? items[n.Id].Where(w => w.CompletedAt != null).OrderByDescending(w => w.CompletedAt).FirstOrDefault() : null;
                return new MapNode(n.Id, graph.ParentOf(n.Id), n.NodeType, n.Name, n.Priority, n.Deferred, v.Status, v.CanStart, v.Reason,
                    v.WaitingOn, blockers[n.Id].Count(), blockers[n.Id].Count(b => b.Status == BlockerStatus.Open), v.Completion,
                    Completion(completed), v.UnlockEligible, isTask ? v.Failed : null, v.Tasks,
                    open == null ? null : new MapOpenWorkItem(open.Id, open.Title, open.Status, open.OwnerDecision, open.VerificationPassed),
                    v.Problems);
            }).ToList();

            return new MapView(new MapAsOf(DateTime.UtcNow, lastEvidence), new MapProject(project.Id, project.Name, project.BaseRef), graph.Complete,
                nodes, rows.Dependencies.Select(d => new MapDependency(d.Id, d.PredecessorNodeId, d.SuccessorNodeId)).ToList());
        }, ct);

    public async Task<MapNodeDetail> NodeAsync(string nodeId, int? take = null, string? before = null, CancellationToken ct = default)
    {
        var page = Math.Clamp(take ?? DefaultWorkItems, 1, MaxWorkItems);
        return await store.ReadAsync(await ProjectOfAsync(nodeId, ct), async (db, rows) =>
        {
            var node = rows.Nodes.First(n => n.Id == nodeId);
            var graph = TaskGraphStore.Build(node.ProjectId, rows);

            // Blockers on the node and on everything above it apply to it.
            var names = rows.Nodes.ToDictionary(n => n.Id, n => n.Name);
            var lineage = new HashSet<string>();
            for (var id = nodeId; id != null && lineage.Add(id); id = graph.ParentOf(id)) { }
            var mine = rows.Blockers.Where(b => lineage.Contains(b.NodeId)).ToList();
            var ids = mine.Select(b => b.Id).ToList();
            var attached = (await db.Set<BlockerEvidence>().AsNoTracking().Where(e => ids.Contains(e.BlockerId))
                .Select(e => new { e.BlockerId, e.EvidenceId }).ToListAsync(ct)).ToLookup(e => e.BlockerId);
            var blockers = mine.Select(b => new MapBlocker(b.Id, b.NodeId, names[b.NodeId], b.Category, b.Severity, b.Status, b.Description,
                b.ResolutionCriteria, b.ResolutionNote, b.CreatedAt, b.ResolvedAt, attached[b.Id].Select(e => e.EvidenceId).Order().ToList())).ToList();

            var all = rows.Items.Where(w => w.NodeId == nodeId).OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).ToList();
            var from = before == null ? 0 : all.FindIndex(w => w.Id == before) + 1;
            if (before != null && from == 0) throw new TaskGraphException("unknown work item cursor");
            var shown = all.Skip(from).Take(page).ToList();
            var itemIds = shown.Select(w => w.Id).ToList();
            var tasks = await db.Tasks.AsNoTracking().Where(t => t.WorkItemId != null && itemIds.Contains(t.WorkItemId))
                .OrderBy(t => t.CreatedAt).Select(t => new { t.Id, t.WorkItemId, t.Kind, t.Status, t.AgentId, t.CreatedAt, t.FinishedAt }).ToListAsync(ct);
            var agentIds = tasks.Select(t => t.AgentId).Distinct().ToList();
            var agents = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).Select(a => new { a.Id, a.Name })
                .ToDictionaryAsync(a => a.Id, ct);
            var models = await RunModels.ReadAsync(db, tasks.Select(t => t.Id).ToList(), ct);
            var byItem = tasks.ToLookup(t => t.WorkItemId!);
            var work = shown.Select(w => new MapWorkItem(w.Id, w.Title, w.Status, w.OwnerDecision, w.VerificationPassed, Completion(w),
                w.CreatedAt, w.UpdatedAt, byItem[w.Id].Select(t =>
                {
                    var agent = agents.GetValueOrDefault(t.AgentId);
                    var model = models[t.Id];
                    return new MapAgentTask(t.Id, t.Kind.ToString(), t.Status.ToString(), agent?.Name ?? "(deleted agent)", model.Used, model.Asked, model.Recorded,
                        t.CreatedAt, t.FinishedAt);
                }).ToList())).ToList();

            return new MapNodeDetail(new MapNodeInfo(node.Id, node.ProjectId, node.NodeType, node.Name, node.Description, node.Priority,
                node.Deferred, node.CreatedAt, node.UpdatedAt), blockers, work, from + shown.Count < all.Count ? shown[^1].Id : null,
                rows.Unreadable.Where(u => u.NodeId == nodeId).Select(u => u.Id).Order(StringComparer.Ordinal).ToList());
        }, ct);
    }

    /// <summary>
    /// The evidence records tied to a node, newest first. A record is tied only by an id it carries or by a stored link, never by time,
    /// order, name or text.
    /// </summary>
    public async Task<MapEvidencePage> EvidenceAsync(string nodeId, bool includeChildren = false, long? before = null, int? take = null,
        CancellationToken ct = default)
    {
        var page = Math.Clamp(take ?? DefaultEvidence, 1, MaxEvidence);
        return await store.ReadAsync(await ProjectOfAsync(nodeId, ct), async (db, rows) =>
        {
            var graph = TaskGraphStore.Build(rows.Nodes.First(n => n.Id == nodeId).ProjectId, rows);
            var nodes = (includeChildren ? graph.Subtree(nodeId) : []).Append(nodeId).ToHashSet();
            var scope = await ScopeAsync(db, rows, nodes, ct);
            var found = new List<MapEvidence>();
            var unresolved = before == null
                ? (await MissingAsync(db, scope, ct)).Select(id => new MapUnresolved("missing", id)).ToList()
                : [];
            var older = db.Evidence.AsNoTracking().Where(e => before == null || e.Id < before).OrderByDescending(e => e.Id).AsAsyncEnumerable();
            long? next = null;
            await foreach (var r in older.WithCancellation(ct))
            {
                var (tie, conflict) = Attribute(r, scope);
                if (tie is not { } t && !conflict) continue;
                // One past a full page shows there is more.
                if (found.Count == page) { next = found[^1].Id; break; }
                if (conflict) unresolved.Add(new MapUnresolved("conflict", r.Id));
                if (tie is { } tied)
                    found.Add(new MapEvidence(r.Id, r.Kind.ToString(), r.Type, r.At, r.Hash, r.TaskId, tied.NodeId, tied.Via, tied.Anchor));
            }
            return new MapEvidencePage(found, unresolved, next);
        }, ct);
    }

    /// <summary>What ties a record to one of these nodes, read from the same view of the database as <paramref name="rows"/>.</summary>
    internal static async Task<Scope> ScopeAsync(AutonomixDb db, GraphRows rows, IReadOnlySet<string> nodes, CancellationToken ct)
    {
        // A work item that cannot be read is still linked to its node, so its records are still tied to it.
        var links = rows.Items.Select(w => (w.Id, NodeId: w.NodeId!)).Concat(rows.Unreadable).ToDictionary(w => w.Id, w => w.NodeId);
        var items = links.Where(w => nodes.Contains(w.Value)).ToDictionary(w => w.Key, w => w.Value);
        var itemIds = items.Keys.ToList();
        var tasks = await db.Tasks.AsNoTracking().Where(t => t.WorkItemId != null && itemIds.Contains(t.WorkItemId))
            .Select(t => new { t.Id, t.WorkItemId }).ToDictionaryAsync(t => t.Id, t => items[t.WorkItemId!], ct);
        var blockers = rows.Blockers.Where(b => nodes.Contains(b.NodeId)).ToDictionary(b => b.Id, b => b.NodeId);
        var blockerIds = blockers.Keys.ToList();
        var cited = (await db.Set<BlockerEvidence>().AsNoTracking().Where(e => blockerIds.Contains(e.BlockerId))
                .Select(e => new { e.BlockerId, e.EvidenceId }).ToListAsync(ct))
            .GroupBy(e => e.EvidenceId).ToDictionary(g => g.Key, g => blockers[g.First().BlockerId]);
        return new Scope(nodes, items, links, tasks, blockers, cited);
    }

    /// <summary>Records that are attached to a blocker but do not exist.</summary>
    internal static async Task<List<long>> MissingAsync(AutonomixDb db, Scope scope, CancellationToken ct)
    {
        var ids = scope.Cited.Keys.ToList();
        var existing = (await db.Evidence.Where(e => ids.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        return ids.Where(id => !existing.Contains(id)).Order().ToList();
    }

    /// <param name="Items">The work items of the nodes asked about. <paramref name="Links"/> holds every linked one in the project.</param>
    internal sealed record Scope(IReadOnlySet<string> Nodes, IReadOnlyDictionary<string, string> Items, IReadOnlyDictionary<string, string> Links,
        IReadOnlyDictionary<string, string> Tasks, IReadOnlyDictionary<string, string> Blockers, IReadOnlyDictionary<long, string> Cited);

    internal readonly record struct Tie(string NodeId, string Via, Anchor Anchor);

    // Record types whose "id" is a work item's.
    private static bool AboutAWorkItem(string type) =>
        type.StartsWith("work_item_", StringComparison.Ordinal) || type.StartsWith("verification_", StringComparison.Ordinal)
        || type.StartsWith("audit_", StringComparison.Ordinal) || type.StartsWith("owner_", StringComparison.Ordinal)
        || type is "review_submitted" or "graph.work_item_linked" or "graph.confirm_refused";

    internal static (Tie? Tie, bool Conflict) Attribute(EvidenceRecord r, Scope s)
    {
        var graph = r.Type.StartsWith("graph.", StringComparison.Ordinal);
        Tie? tie = null;
        var conflict = false;
        if (graph || AboutAWorkItem(r.Type))
        {
            JsonElement data;
            try { data = JsonSerializer.Deserialize<JsonElement>(r.DataJson); }
            catch (JsonException) { data = default; }

            string? Text(string name) =>
                data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            Tie? Named(string? id, string via) => id != null && s.Nodes.Contains(id) ? new Tie(id, via, Anchor.Chain) : null;

            tie = r.Type switch
            {
                "graph.node_added" or "graph.node_updated" => Named(Text("id"), "node"),
                "graph.dependency_added" or "graph.dependency_removed" => Named(Text("predecessorId"), "dependency") ?? Named(Text("successorId"), "dependency"),
                "graph.blocker_opened" or "graph.blocker_resolved" => Named(Text("nodeId"), "blocker"),
                "graph.blocker_evidence_attached" => Text("blockerId") is { } b && s.Blockers.TryGetValue(b, out var held) ? new Tie(held, "blocker", Anchor.Table) : null,
                "graph.start_refused" => Named(Text("nodeId"), "start refused")
                    ?? (Text("workItemId") is { } w && s.Items.TryGetValue(w, out var of) ? new Tie(of, "work item", Anchor.Table) : null),
                _ => null,
            };
            if (AboutAWorkItem(r.Type))
            {
                var item = Text("id");
                var named = Text("nodeId");
                var linked = item != null && s.Items.TryGetValue(item, out var n) ? n : null;
                var stored = item != null && s.Links.TryGetValue(item, out var at) ? at : null;
                // Seen from whichever of the two nodes is asked about: neither gets the record.
                if (named != null && stored != null && named != stored) (tie, conflict) = (null, s.Nodes.Contains(named) || s.Nodes.Contains(stored));
                else tie = Named(named, "work item") ?? (linked == null ? null : new Tie(linked, "work item", Anchor.Table));
            }
        }
        if (tie == null && !conflict && r.TaskId != null && s.Tasks.TryGetValue(r.TaskId, out var fromTask)) tie = new Tie(fromTask, "agent task", Anchor.Table);
        if (tie == null && s.Cited.TryGetValue(r.Id, out var citedBy)) tie = new Tie(citedBy, "attached to a blocker", Anchor.Cited);
        return (tie, conflict);
    }

    private static MapCompletion? Completion(WorkItem? w) =>
        w?.CompletedAt == null ? null : new MapCompletion(w.CompletionMethod!.Value, w.CompletedCommit, w.CompletedAt, w.Id);

    internal async Task<string> ProjectOfAsync(string nodeId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<DevelopmentNode>().Where(n => n.Id == nodeId).Select(n => n.ProjectId).FirstOrDefaultAsync(ct)
            ?? throw new TaskGraphException("unknown node");
    }
}
