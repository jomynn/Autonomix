namespace Autonomix.Developer.TaskGraph;

public sealed class TaskGraphException(string message) : Exception(message);

/// <summary>A node's computed status and why.</summary>
/// <param name="WaitingOn">Ids of prerequisites (the node's own or an ancestor's) that are not done.</param>
/// <param name="BlockerIds">Open blockers on the node or an ancestor.</param>
public sealed record NodeState(NodeStatus Status, IReadOnlyList<string> WaitingOn, IReadOnlyList<string> BlockerIds);

/// <param name="Direct">The node and everything under it that is not done.</param>
/// <param name="Downstream">Other nodes that cannot proceed because of it, through dependencies.</param>
/// <param name="CannotFinish">
/// Parents that cannot be finished because something under them is in one of the other two lists. They are not blocked: their other work
/// can go on. No node is in more than one list.
/// </param>
public sealed record Impact(IReadOnlyList<string> Direct, IReadOnlyList<string> Downstream, IReadOnlyList<string> CannotFinish);

/// <summary>
/// One project's graph as an in-memory snapshot, with the rules of AR-TG-01. It reads nothing and writes nothing: callers load the
/// rows, ask questions, and check a change here before saving it.
/// </summary>
public sealed class Graph
{
    public const int MaxNameChars = 120, MaxDescriptionChars = 4000;

    private readonly string _projectId;
    private readonly Dictionary<string, DevelopmentNode> _nodes;
    private readonly Dictionary<string, List<DevelopmentNode>> _children = new();
    private readonly List<NodeDependency> _dependencies;
    private readonly ILookup<string, string> _predecessors, _successors, _openBlockers;
    private readonly IReadOnlyDictionary<string, WorkState> _work;

    /// <param name="work">Work state per task node id; a task that is missing has <see cref="WorkState.None"/>.</param>
    public Graph(string projectId, IEnumerable<DevelopmentNode> nodes, IEnumerable<NodeDependency> dependencies,
        IEnumerable<Blocker> blockers, IReadOnlyDictionary<string, WorkState>? work = null)
    {
        _projectId = projectId;
        _nodes = nodes.ToDictionary(n => n.Id);
        _dependencies = dependencies.ToList();
        _work = work ?? new Dictionary<string, WorkState>();

        foreach (var n in _nodes.Values)
        {
            if (n.ProjectId != projectId) throw new TaskGraphException($"node {n.Id} belongs to another project");
            if (n.ParentNodeId == null) continue;
            if (!_nodes.TryGetValue(n.ParentNodeId, out var parent)) throw new TaskGraphException($"node {n.Id} has a parent that does not exist");
            // Types strictly descend, so a parent chain cannot loop.
            if (parent.NodeType >= n.NodeType) throw new TaskGraphException($"node {n.Id} is not below its parent's type");
            if (!_children.TryGetValue(parent.Id, out var list)) _children[parent.Id] = list = [];
            list.Add(n);
        }
        foreach (var d in _dependencies)
            if (d.ProjectId != projectId || !_nodes.ContainsKey(d.PredecessorNodeId) || !_nodes.ContainsKey(d.SuccessorNodeId))
                throw new TaskGraphException($"dependency {d.Id} points outside this project's graph");

        _predecessors = _dependencies.ToLookup(d => d.SuccessorNodeId, d => d.PredecessorNodeId);
        _successors = _dependencies.ToLookup(d => d.PredecessorNodeId, d => d.SuccessorNodeId);
        _openBlockers = blockers.Where(b => b.Status == BlockerStatus.Open).ToLookup(b => b.NodeId, b => b.Id);
    }

    private Graph(Graph from, IReadOnlyDictionary<string, WorkState> work)
    {
        (_projectId, _nodes, _children, _dependencies) = (from._projectId, from._nodes, from._children, from._dependencies);
        (_predecessors, _successors, _openBlockers) = (from._predecessors, from._successors, from._openBlockers);
        _work = work;
    }

    // ---------- changes ----------

    /// <summary>Checks a node that is about to be added. Adding a node never changes another one, and cannot create a cycle.</summary>
    public void CheckNewNode(DevelopmentNode node)
    {
        if (node.ProjectId != _projectId) throw new TaskGraphException("the node belongs to another project");
        if (_nodes.ContainsKey(node.Id)) throw new TaskGraphException("a node with this id already exists");
        if (!Enum.IsDefined(node.NodeType)) throw new TaskGraphException("unknown node type");
        CheckText(node.Name, node.Description);
        if (node.ParentNodeId != null)
        {
            var parent = Get(node.ParentNodeId);
            if (parent.NodeType == NodeType.Task) throw new TaskGraphException("a task cannot have children");
            if (node.NodeType <= parent.NodeType) throw new TaskGraphException($"a {node.NodeType} cannot be placed under a {parent.NodeType}");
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
            if (_nodes[point.Id].ParentNodeId is { } p) yield return (p, true); // children finish before their parent
            foreach (var s in _successors[point.Id]) yield return (s, false);   // a predecessor finishes before its successor starts
        }
    }

    // ---------- status ----------

    public NodeState State(string nodeId)
    {
        var node = Get(nodeId);
        var lineage = Ancestors(nodeId).Prepend(node).ToList();
        var waiting = lineage.SelectMany(n => _predecessors[n.Id]).Distinct().Where(p => !IsDone(p)).ToList();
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
        reason = node.NodeType != NodeType.Task ? "only a task can be started"
            : IsDeferred(nodeId) ? "the task or a parent of it is deferred"
            : state.BlockerIds.Count > 0 ? "the task or a parent of it has an open blocker"
            : IsDone(nodeId) ? "the task is already done"
            : state.WaitingOn.Count > 0 ? "waiting for: " + string.Join(", ", state.WaitingOn.Select(id => _nodes[id].Name))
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

    private bool IsDeferred(string nodeId) => _nodes[nodeId].Deferred || Ancestors(nodeId).Any(a => a.Deferred);

    // Done depends only on the node and what is under it, never on dependencies, so this cannot recurse through a link.
    private bool IsDone(string nodeId)
    {
        var node = _nodes[nodeId];
        if (IsDeferred(nodeId) || _openBlockers.Contains(nodeId)) return false;
        if (node.NodeType == NodeType.Task) return Work(nodeId) == WorkState.Completed;
        var live = Children(nodeId).Where(c => !c.Deferred).ToList();
        return live.Count > 0 && live.All(c => IsDone(c.Id));
    }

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
            _ => waiting ? NodeStatus.Locked : NodeStatus.Available,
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
    /// that is not deferred) were completed. Nothing changes: it is a question about the snapshot. Blockers and deferrals stay in force: a
    /// node carrying an open blocker, or deferred, is never done, so links from it stay unsatisfied. Links from unblocked tasks under a
    /// blocked parent are satisfied by completing them, even though the blocker stops that work being started today.
    /// </summary>
    public IReadOnlyList<string> UnlockedBy(string nodeId)
    {
        var node = Get(nodeId);
        var work = _work.ToDictionary(w => w.Key, w => w.Value);
        foreach (var t in Descendants(nodeId).Prepend(node))
            if (t.NodeType == NodeType.Task && !IsDeferred(t.Id)) work[t.Id] = WorkState.Completed;
        var after = new Graph(this, work);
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
            if (!n.Deferred && n.ParentNodeId is { } p && visited.Add(p))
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
        for (var p = _nodes[id].ParentNodeId; p != null; p = _nodes[p].ParentNodeId) yield return _nodes[p];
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
