namespace Autonomix.Developer.TaskGraph;

public sealed class TaskGraphException(string message) : Exception(message);

/// <summary>A node's computed status and why.</summary>
/// <param name="WaitingOn">
/// Ids of prerequisites (the node's own or an ancestor's) that do not unlock it: not done, or done without verification.
/// </param>
/// <param name="BlockerIds">Open blockers on the node or an ancestor.</param>
public sealed record NodeState(NodeStatus Status, IReadOnlyList<string> WaitingOn, IReadOnlyList<string> BlockerIds);

/// <param name="Direct">The node and everything under it that is not done.</param>
/// <param name="Downstream">Other nodes that cannot proceed because of it, through dependencies.</param>
/// <param name="CannotFinish">
/// Parents that cannot be finished because something under them is in one of the other two lists. They are not blocked: their other work
/// can go on. No node is in more than one list.
/// </param>
public sealed record Impact(IReadOnlyList<string> Direct, IReadOnlyList<string> Downstream, IReadOnlyList<string> CannotFinish);

/// <summary>The tasks under a node. Deferred ones are counted in <see cref="Deferred"/> and nowhere else.</summary>
/// <param name="Running">Being developed or verified.</param>
/// <param name="Failed">The task's open work item failed or needs work.</param>
/// <param name="Complete">False when something under the node cannot be read: every number is then only a lower bound.</param>
public sealed record TaskCounts(int Total, int Verified, int Attested, int Unresolved, int Running, int Failed, int Deferred, bool Complete);

/// <summary>
/// One project's graph as an in-memory snapshot, with the rules of AR-TG-01. It reads nothing and writes nothing: callers load the
/// rows, ask questions, and check a change here before saving it.
/// </summary>
public sealed class Graph
{
    public const int MaxNameChars = 120, MaxDescriptionChars = 4000;

    private readonly string _projectId;
    private readonly Dictionary<string, DevelopmentNode> _nodes;
    // Only the parent links that fit the hierarchy. Everything walks these, never ParentNodeId, so bad rows cannot make a loop.
    private readonly Dictionary<string, string> _parents = new();
    private readonly Dictionary<string, List<DevelopmentNode>> _children = new();
    private readonly ILookup<string, string> _predecessors, _successors, _openBlockers;
    private readonly IReadOnlyDictionary<string, WorkState> _work;
    private readonly IReadOnlyDictionary<string, CompletionMethod> _completions;
    private readonly Dictionary<string, List<string>> _faults = new();
    // Nodes with a fault, the parents that claim one, and everything above those. None of them is ever done.
    private readonly HashSet<string> _unsound = new();
    // Something stored could not be tied to any node, so it could belong under any of them.
    private readonly bool _lost;

    /// <summary>Whether everything stored for the project could be read and placed. If not, counts are lower bounds.</summary>
    public bool Complete => !_lost && _faults.Count == 0;

    /// <param name="work">Work state per task node id; a task that is missing has <see cref="WorkState.None"/>.</param>
    /// <param name="completions">
    /// How each completed task's merge was confirmed. A completed task that is missing here is unresolved: it unlocks nothing.
    /// </param>
    /// <param name="faults">Problems found while reading, per node; a null node stands for one that no node can be named for.</param>
    public Graph(string projectId, IEnumerable<DevelopmentNode> nodes, IEnumerable<NodeDependency> dependencies,
        IEnumerable<Blocker> blockers, IReadOnlyDictionary<string, WorkState>? work = null,
        IReadOnlyDictionary<string, CompletionMethod>? completions = null, IEnumerable<(string? NodeId, string Problem)>? faults = null)
    {
        _projectId = projectId;
        _nodes = nodes.ToDictionary(n => n.Id);
        _work = work ?? new Dictionary<string, WorkState>();
        _completions = completions ?? new Dictionary<string, CompletionMethod>();

        // A bad row is set aside and marked, not thrown on: the rest of the project stays readable, and nothing builds on the bad part.
        var claimed = new List<string>();
        foreach (var n in _nodes.Values)
        {
            if (n.ProjectId != projectId) throw new TaskGraphException($"node {n.Id} belongs to another project");
            if (n.NodeType.Rank() == 0) Fault(n.Id, "its type is not recognised");
            if (n.ParentNodeId == null) continue;
            if (!_nodes.TryGetValue(n.ParentNodeId, out var parent))
            {
                Fault(n.Id, "its parent does not exist");
                _lost = true;
                continue;
            }
            var ranked = n.NodeType.Rank() > 0 && parent.NodeType.Rank() > 0;
            var problem = ranked && parent.NodeType.Rank() >= n.NodeType.Rank() ? "it is not below its parent's type"
                : parent.Id == n.Id || Ancestors(parent.Id).Any(a => a.Id == n.Id) ? "its parents form a loop"
                : null;
            if (problem != null)
            {
                Fault(n.Id, problem);
                claimed.Add(parent.Id);
                continue;
            }
            _parents[n.Id] = parent.Id;
            if (!_children.TryGetValue(parent.Id, out var list)) _children[parent.Id] = list = [];
            list.Add(n);
        }
        var links = new List<NodeDependency>();
        foreach (var d in dependencies)
        {
            var from = _nodes.ContainsKey(d.PredecessorNodeId);
            var to = _nodes.ContainsKey(d.SuccessorNodeId);
            if (d.ProjectId == projectId && from && to && d.DependencyType == DependencyType.FinishToStart) { links.Add(d); continue; }
            var problem = $"dependency {d.Id} cannot be read";
            if (to) Fault(d.SuccessorNodeId, problem);
            else if (from) Fault(d.PredecessorNodeId, problem);
            if (!from || !to) _lost = true;
        }
        foreach (var (nodeId, problem) in faults ?? [])
        {
            if (nodeId != null && _nodes.ContainsKey(nodeId)) Fault(nodeId, problem);
            else _lost = true;
        }

        _predecessors = links.ToLookup(d => d.SuccessorNodeId, d => d.PredecessorNodeId);
        _successors = links.ToLookup(d => d.PredecessorNodeId, d => d.SuccessorNodeId);
        _openBlockers = blockers.Where(b => b.Status == BlockerStatus.Open).ToLookup(b => b.NodeId, b => b.Id);
        foreach (var id in _faults.Keys.Concat(claimed))
            foreach (var at in Ancestors(id).Select(a => a.Id).Prepend(id)) _unsound.Add(at);
    }

    private Graph(Graph from, IReadOnlyDictionary<string, WorkState> work, IReadOnlyDictionary<string, CompletionMethod> completions)
    {
        (_projectId, _nodes, _parents, _children) = (from._projectId, from._nodes, from._parents, from._children);
        (_predecessors, _successors, _openBlockers) = (from._predecessors, from._successors, from._openBlockers);
        (_faults, _unsound, _lost) = (from._faults, from._unsound, from._lost);
        (_work, _completions) = (work, completions);
    }

    private void Fault(string nodeId, string problem)
    {
        if (!_faults.TryGetValue(nodeId, out var list)) _faults[nodeId] = list = [];
        list.Add(problem);
    }

    /// <summary>What is wrong with what is stored for this node; empty for a sound one.</summary>
    public IReadOnlyList<string> Problems(string nodeId) => _faults.TryGetValue(Get(nodeId).Id, out var list) ? list : [];

    /// <summary>
    /// Whether everything stored for the node and the nodes above it could be read. If not, what it waits for may not all be known.
    /// </summary>
    public bool IsReadable(string nodeId) => Ancestors(Get(nodeId).Id).Select(a => a.Id).Prepend(nodeId).All(id => !_faults.ContainsKey(id));

    /// <summary>The id of the node this one hangs under; null for a top node and for one whose parent link does not fit.</summary>
    public string? ParentOf(string nodeId) => _parents.GetValueOrDefault(Get(nodeId).Id);

    /// <summary>Every node under this one, at any depth, parents before their children.</summary>
    public IReadOnlyList<string> Subtree(string nodeId) => Descendants(Get(nodeId).Id).Select(n => n.Id).ToList();

    // ---------- changes ----------

    /// <summary>Checks a node that is about to be added. Adding a node never changes another one, and cannot create a cycle.</summary>
    public void CheckNewNode(DevelopmentNode node)
    {
        if (node.ProjectId != _projectId) throw new TaskGraphException("the node belongs to another project");
        if (_nodes.ContainsKey(node.Id)) throw new TaskGraphException("a node with this id already exists");
        if (node.NodeType.Rank() == 0) throw new TaskGraphException("unknown node type");
        CheckText(node.Name, node.Description);
        if (node.ParentNodeId != null)
        {
            var parent = Get(node.ParentNodeId);
            if (parent.NodeType == NodeType.Task) throw new TaskGraphException("a task cannot have children");
            if (_faults.ContainsKey(parent.Id)) throw new TaskGraphException("the parent has unreadable data; nothing can be added under it");
            if (node.NodeType.Rank() <= parent.NodeType.Rank()) throw new TaskGraphException($"a {node.NodeType} cannot be placed under a {parent.NodeType}");
        }
        CheckSiblingName(node.ParentNodeId, node.Name, null);
    }

    public void CheckRename(string nodeId, string name, string description)
    {
        var node = Get(nodeId);
        CheckText(name, description);
        CheckSiblingName(node.ParentNodeId, name, nodeId);
    }

    /// <summary>Checks a link that is about to be added. Cycles are looked for in the dependencies and the hierarchy together.</summary>
    public void CheckNewDependency(string predecessorId, string successorId)
    {
        Get(predecessorId);
        Get(successorId);
        if (predecessorId == successorId) throw new TaskGraphException("a node cannot depend on itself");
        if (Ancestors(successorId).Any(a => a.Id == predecessorId) || Ancestors(predecessorId).Any(a => a.Id == successorId))
            throw new TaskGraphException("a node cannot depend on its own parent or child, at any depth");
        if (_predecessors[successorId].Contains(predecessorId)) throw new TaskGraphException("this dependency already exists");
        // The new link says "successor starts after predecessor finishes"; a cycle means that is already true the other way round.
        if (Reaches((successorId, false), (predecessorId, true)))
            throw new TaskGraphException("this dependency would create a cycle");
    }

    // Each node is two points, start and finish. Edges read "happens before".
    private bool Reaches((string Id, bool Finish) from, (string Id, bool Finish) to)
    {
        var seen = new HashSet<(string, bool)> { from };
        var todo = new Stack<(string Id, bool Finish)>();
        todo.Push(from);
        while (todo.TryPop(out var at))
        {
            if (at == to) return true;
            foreach (var next in After(at))
                if (seen.Add(next)) todo.Push(next);
        }
        return false;
    }

    private IEnumerable<(string, bool)> After((string Id, bool Finish) point)
    {
        if (!point.Finish)
        {
            yield return (point.Id, true);                                     // a node starts before it finishes
            foreach (var c in Children(point.Id)) yield return (c.Id, false);  // a parent starts before its children
        }
        else
        {
            if (_parents.TryGetValue(point.Id, out var p)) yield return (p, true); // children finish before their parent
            foreach (var s in _successors[point.Id]) yield return (s, false);      // a predecessor finishes before its successor starts
        }
    }

    // ---------- status ----------

    public NodeState State(string nodeId)
    {
        var node = Get(nodeId);
        var lineage = Ancestors(nodeId).Prepend(node).ToList();
        var waiting = lineage.SelectMany(n => _predecessors[n.Id]).Distinct().Where(p => !IsEligible(p)).ToList();
        var blockers = lineage.SelectMany(n => _openBlockers[n.Id]).ToList();
        var status = node.NodeType == NodeType.Task ? TaskStatusOf(node, waiting.Count > 0) : ParentStatusOf(node, waiting.Count > 0);
        return new NodeState(status, waiting, blockers);
    }

    /// <summary>
    /// Whether a developer run may be started for this task, as far as the graph is concerned. The caller still has to allow only one open
    /// work item per task, and to check that the work item starts from a commit containing every prerequisite.
    /// </summary>
    public bool CanStart(string nodeId, out string reason)
    {
        var node = Get(nodeId);
        var state = State(nodeId);
        var unfinished = state.WaitingOn.Where(id => !IsDone(id)).ToList();
        reason = node.NodeType != NodeType.Task ? "only a task can be started"
            : !IsReadable(nodeId) ? "the task or a parent of it has unreadable data"
            : IsDeferred(nodeId) ? "the task or a parent of it is deferred"
            : state.BlockerIds.Count > 0 ? "the task or a parent of it has an open blocker"
            : IsDone(nodeId) ? "the task is already done"
            : unfinished.Count > 0 ? "waiting for: " + Names(unfinished)
            : state.WaitingOn.Count > 0 ? "waiting for verification of: " + Names(state.WaitingOn)
            : "";
        return reason.Length == 0;
    }

    /// <summary>
    /// The tasks whose completed work the node builds on: every task under each prerequisite declared on the node or above it, leaving
    /// out deferred ones.
    /// </summary>
    public IReadOnlyList<string> PrerequisiteTasks(string nodeId)
    {
        var node = Get(nodeId);
        return Ancestors(nodeId).Prepend(node).SelectMany(n => _predecessors[n.Id]).Distinct()
            .SelectMany(p => Descendants(p).Prepend(_nodes[p]))
            .Where(n => n.NodeType == NodeType.Task && !IsDeferred(n.Id)).Select(n => n.Id).Distinct().ToList();
    }

    public string Names(IEnumerable<string> ids) => string.Join(", ", ids.Select(id => _nodes[id].Name));

    private bool IsDeferred(string nodeId) => _nodes[nodeId].Deferred || Ancestors(nodeId).Any(a => a.Deferred);

    // Done depends only on the node and what is under it, never on dependencies, so this cannot recurse through a link.
    private bool IsDone(string nodeId)
    {
        var node = _nodes[nodeId];
        if (_unsound.Contains(nodeId) || IsDeferred(nodeId) || _openBlockers.Contains(nodeId)) return false;
        if (node.NodeType == NodeType.Task) return Work(nodeId) == WorkState.Completed;
        var live = Children(nodeId).Where(c => !c.Deferred).ToList();
        return live.Count > 0 && live.All(c => IsDone(c.Id));
    }

    /// <summary>
    /// Whether what waits for this node may go on: it is done, and every task counted in it was confirmed by the platform's own git
    /// checks. A completion taken on the Owner's word, or one whose record cannot be read, is done but unlocks nothing.
    /// </summary>
    public bool IsEligible(string nodeId) => IsDone(Get(nodeId).Id) && Counted(nodeId).All(t => MethodOf(t.Id) == CompletionMethod.VerifiedMerge);

    /// <summary>
    /// How a finished node was confirmed, the weakest of its tasks: unresolved before attested before verified. Null unless done.
    /// </summary>
    public CompletionMethod? CompletionOf(string nodeId)
    {
        if (!IsDone(Get(nodeId).Id)) return null;
        var methods = Counted(nodeId).Select(t => MethodOf(t.Id)).ToList();
        return methods.Contains(CompletionMethod.Unresolved) ? CompletionMethod.Unresolved
            : methods.Contains(CompletionMethod.OwnerAttested) ? CompletionMethod.OwnerAttested
            : CompletionMethod.VerifiedMerge;
    }

    /// <summary>Whether the node is a task, not deferred, whose open work item failed. A completed task has not failed.</summary>
    public bool HasFailed(string nodeId) => Get(nodeId).NodeType == NodeType.Task && !IsDeferred(nodeId) && Work(nodeId) == WorkState.Failed;

    /// <summary>The tasks under a node (not the node itself), whatever the node's own status is.</summary>
    public TaskCounts CountsUnder(string nodeId)
    {
        var tasks = Descendants(Get(nodeId).Id).Where(n => n.NodeType == NodeType.Task).ToList();
        var live = tasks.Where(t => !IsDeferred(t.Id)).ToList();
        int Completed(CompletionMethod m) => live.Count(t => Work(t.Id) == WorkState.Completed && MethodOf(t.Id) == m);
        return new TaskCounts(live.Count, Completed(CompletionMethod.VerifiedMerge), Completed(CompletionMethod.OwnerAttested),
            Completed(CompletionMethod.Unresolved), live.Count(t => Work(t.Id) is WorkState.InProgress or WorkState.Verifying),
            live.Count(t => Work(t.Id) == WorkState.Failed), tasks.Count - live.Count, !_lost && !_unsound.Contains(nodeId));
    }

    // The tasks a done node stands on: itself, or the live tasks under it.
    private IEnumerable<DevelopmentNode> Counted(string nodeId) =>
        Descendants(nodeId).Prepend(_nodes[nodeId]).Where(n => n.NodeType == NodeType.Task && !IsDeferred(n.Id));

    private CompletionMethod MethodOf(string taskId) => _completions.TryGetValue(taskId, out var m) ? m : CompletionMethod.Unresolved;

    private NodeStatus TaskStatusOf(DevelopmentNode task, bool waiting)
    {
        if (IsDeferred(task.Id)) return NodeStatus.Deferred;
        if (_openBlockers.Contains(task.Id)) return NodeStatus.Blocked;
        if (IsDone(task.Id)) return NodeStatus.Done;
        if (Ancestors(task.Id).Any(a => _openBlockers.Contains(a.Id))) return NodeStatus.Blocked;
        return Work(task.Id) switch
        {
            WorkState.InProgress => NodeStatus.InProgress,
            WorkState.Verifying => NodeStatus.Verifying,
            WorkState.AwaitingOwner => NodeStatus.AwaitingOwner,
            WorkState.AwaitingMerge => NodeStatus.AwaitingMerge,
            WorkState.Failed => NodeStatus.Failed,
            _ => waiting || !IsReadable(task.Id) ? NodeStatus.Locked : NodeStatus.Available,
        };
    }

    private NodeStatus ParentStatusOf(DevelopmentNode parent, bool waiting)
    {
        if (IsDeferred(parent.Id)) return NodeStatus.Deferred;
        if (_openBlockers.Contains(parent.Id)) return NodeStatus.Blocked;
        if (IsDone(parent.Id)) return NodeStatus.Done;
        if (Ancestors(parent.Id).Any(a => _openBlockers.Contains(a.Id))) return NodeStatus.Blocked;
        if (waiting) return NodeStatus.Locked;
        var tasks = Descendants(parent.Id).Where(n => n.NodeType == NodeType.Task && !IsDeferred(n.Id)).ToList();
        if (tasks.Any(t => Work(t.Id) != WorkState.None)) return NodeStatus.InProgress;
        return tasks.Any(t => CanStart(t.Id, out _)) ? NodeStatus.Available : NodeStatus.Planned;
    }

    // ---------- unlocking ----------

    /// <summary>
    /// The tasks that would go from LOCKED to AVAILABLE if the remaining work of this node (the task itself, or every task under a parent
    /// that is not deferred) were completed with verification. Work already completed without it stays as it is. Nothing changes: it is
    /// a question about the snapshot. Blockers and deferrals stay in force: a node carrying an open blocker, or deferred, is never done,
    /// so links from it stay unsatisfied. Links from unblocked tasks under a blocked parent are satisfied by completing them, even though
    /// the blocker stops that work being started today.
    /// </summary>
    public IReadOnlyList<string> UnlockedBy(string nodeId)
    {
        var node = Get(nodeId);
        var work = _work.ToDictionary(w => w.Key, w => w.Value);
        var completions = _completions.ToDictionary(c => c.Key, c => c.Value);
        foreach (var t in Descendants(nodeId).Prepend(node))
            if (t.NodeType == NodeType.Task && !IsDeferred(t.Id) && Work(t.Id) != WorkState.Completed)
                (work[t.Id], completions[t.Id]) = (WorkState.Completed, CompletionMethod.VerifiedMerge);
        var after = new Graph(this, work, completions);
        return _nodes.Values.Where(n => n.NodeType == NodeType.Task && State(n.Id).Status == NodeStatus.Locked && after.State(n.Id).Status == NodeStatus.Available)
            .Select(n => n.Id).ToList();
    }

    // ---------- impact ----------

    /// <summary>Everything that cannot proceed while this node is blocked. Finished work is left out.</summary>
    public Impact ImpactOf(string nodeId)
    {
        var node = Get(nodeId);
        var direct = Descendants(nodeId).Where(n => !IsDone(n.Id) && !IsDeferred(n.Id)).Select(n => n.Id).Prepend(node.Id).ToList();
        var directSet = direct.ToHashSet();
        var downstream = new List<string>();
        var affected = directSet.ToHashSet();
        var unfinishable = new Queue<string>(direct);
        var visited = direct.ToHashSet();
        var parents = new List<string>();
        while (unfinishable.TryDequeue(out var id))
        {
            // A parent cannot finish while a live child cannot, so whatever waits for the parent is held up too.
            var n = _nodes[id];
            if (!n.Deferred && ParentOf(id) is { } p && visited.Add(p))
            {
                unfinishable.Enqueue(p);
                if (!IsDeferred(p)) parents.Add(p);
            }
            foreach (var s in _successors[id])
                foreach (var held in Descendants(s).Prepend(_nodes[s]))
                {
                    if (IsDone(held.Id) || IsDeferred(held.Id) || !affected.Add(held.Id)) continue;
                    downstream.Add(held.Id);
                    if (visited.Add(held.Id)) unfinishable.Enqueue(held.Id);
                }
        }
        return new Impact(direct, downstream, parents.Where(p => !affected.Contains(p)).ToList());
    }

    // ---------- helpers ----------

    private DevelopmentNode Get(string id) => _nodes.TryGetValue(id, out var n) ? n : throw new TaskGraphException($"unknown node {id}");
    private WorkState Work(string id) => _work.GetValueOrDefault(id);
    private IReadOnlyList<DevelopmentNode> Children(string id) => _children.TryGetValue(id, out var c) ? c : [];

    private IEnumerable<DevelopmentNode> Ancestors(string id)
    {
        while (_parents.TryGetValue(id, out var p)) yield return _nodes[id = p];
    }

    private IEnumerable<DevelopmentNode> Descendants(string id) => Children(id).SelectMany(c => Descendants(c.Id).Prepend(c));

    private static void CheckText(string name, string description)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameChars) throw new TaskGraphException($"name must be 1-{MaxNameChars} characters");
        if (description.Length > MaxDescriptionChars) throw new TaskGraphException($"description is limited to {MaxDescriptionChars} characters");
    }

    private void CheckSiblingName(string? parentId, string name, string? except)
    {
        if (_nodes.Values.Any(n => n.ParentNodeId == parentId && n.Id != except && string.Equals(n.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new TaskGraphException($"a node named '{name.Trim()}' already exists here");
    }
}
