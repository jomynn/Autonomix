using Autonomix.Platform.Agents;
using Autonomix.Developer.TaskGraph;

namespace Autonomix.Developer.Map;

// What the NEXORA Map reads. Descriptions, prompts, paths and verification output are left out of the whole-project view.

public sealed record MapAsOf(DateTime ServerTime, long LastEvidenceId);
public sealed record MapProject(string Id, string Name, string CurrentBaseBranch);
public sealed record MapCompletion(CompletionMethod Method, string? Commit, DateTime? At, string WorkItemId);
public sealed record MapOpenWorkItem(string Id, string Title, WorkItemStatus Status, string? Decision, bool? TestsPassed);

/// <param name="ParentId">Null for a top node, and for one whose stored parent does not fit (see <see cref="Problems"/>).</param>
/// <param name="CompletionState">How a finished node was confirmed; null unless it is done.</param>
/// <param name="Completion">A task's own completion record, also when the task is not counted as done.</param>
/// <param name="Failed">For a task, whether its open work item failed; null for a parent.</param>
public sealed record MapNode(string Id, string? ParentId, NodeType Type, string Name, int Priority, bool Deferred, NodeStatus Status,
    bool CanStart, string Reason, IReadOnlyList<Prerequisite> WaitingOn, int BlockerCount, int OpenBlockers,
    CompletionMethod? CompletionState, MapCompletion? Completion, bool UnlockEligible, bool? Failed, TaskCounts? TaskCounts,
    MapOpenWorkItem? OpenWorkItem, IReadOnlyList<string> Problems);

public sealed record MapDependency(string Id, string PredecessorId, string SuccessorId);

public sealed record MapView(MapAsOf AsOf, MapProject Project, bool CountsComplete, IReadOnlyList<MapNode> Nodes,
    IReadOnlyList<MapDependency> Dependencies);

public sealed record MapNodeInfo(string Id, string ProjectId, NodeType Type, string Name, string Description, int Priority, bool Deferred,
    DateTime CreatedAt, DateTime UpdatedAt);

public sealed record MapBlocker(string Id, string NodeId, string NodeName, BlockerCategory Category, BlockerSeverity Severity,
    BlockerStatus Status, string Description, string ResolutionCriteria, string? ResolutionNote, DateTime CreatedAt, DateTime? ResolvedAt,
    IReadOnlyList<long> EvidenceIds);

/// <param name="Models">The models that answered in this run, from its evidence records.</param>
/// <param name="AskedModel">The agent's model when the run started, from its start record. Null if there is none.</param>
/// <param name="ModelRecorded">False when the run has answers whose records do not say which model gave them (runs from before that was stored).</param>
public sealed record MapAgentTask(string Id, string Kind, string Status, string AgentName, IReadOnlyList<ModelUse> Models, string? AskedModel, bool ModelRecorded,
    DateTime CreatedAt, DateTime? FinishedAt);

public sealed record MapWorkItem(string Id, string Title, WorkItemStatus Status, string? Decision, bool? TestsPassed, MapCompletion? Completion,
    DateTime CreatedAt, DateTime UpdatedAt, IReadOnlyList<MapAgentTask> AgentTasks);

public sealed record MapNodeDetail(MapNodeInfo Node, IReadOnlyList<MapBlocker> Blockers, IReadOnlyList<MapWorkItem> WorkItems, string? Next,
    IReadOnlyList<string> UnreadableWorkItems);

/// <summary>How a record is tied to the node. Ordered from strongest to weakest.</summary>
public enum Anchor
{
    /// <summary>The node's id is inside the hashed record.</summary>
    Chain,
    /// <summary>The record names a work item or agent task, and an ordinary database column ties that to the node.</summary>
    Table,
    /// <summary>Someone attached the record to one of the node's blockers.</summary>
    Cited,
}

public sealed record MapEvidence(long Id, string Kind, string Type, DateTime At, string Hash, string? TaskId, string NodeId, string Via, Anchor Anchor);

/// <param name="Reason">"missing": a cited record does not exist. "conflict": a record and the database name different nodes.</param>
public sealed record MapUnresolved(string Reason, long SubjectId);

public sealed record MapEvidencePage(IReadOnlyList<MapEvidence> Records, IReadOnlyList<MapUnresolved> Unresolved, long? Next);
