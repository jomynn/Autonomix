using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer.TaskGraph;

// Task graph domain (AR-TG-01). Each IEntity here has its own table. An older database gets missing tables created with
// their indexes, but never gets an index added to a table it already has: a later index change will not reach old data.
// There are no database foreign keys; TaskGraphStore enforces integrity.

/// <summary>
/// The levels below a project. A child's level must be below its parent's (see <see cref="NodeTypes.Rank"/>); levels may be skipped.
/// The level is not the declaration order: <see cref="SubFeatureItem"/> sits above <see cref="Task"/> but was added after it, so that
/// values already stored or sent as numbers keep their meaning. <see cref="Unrecognized"/> is a stored value nothing wrote.
/// </summary>
public enum NodeType { Module, Feature, SubFeature, Task, SubFeatureItem, Unrecognized }

public static class NodeTypes
{
    /// <summary>1 (highest) to 5 (a task); 0 for a type that has no place in the hierarchy.</summary>
    public static int Rank(this NodeType type) => type switch
    {
        NodeType.Module => 1,
        NodeType.Feature => 2,
        NodeType.SubFeature => 3,
        NodeType.SubFeatureItem => 4,
        NodeType.Task => 5,
        _ => 0,
    };
}

public enum DependencyType { FinishToStart, Unrecognized }

public enum BlockerCategory { MissingRequirement, DependencyMissing, RequirementConflict, TechnicalConstraint, VerificationFailure, Unrecognized }

/// <summary>Informational only: any open blocker blocks.</summary>
public enum BlockerSeverity { Low, Medium, High, Critical, Unrecognized }

public enum BlockerStatus { Open, Resolved }

/// <summary>Computed from stored facts, never stored.</summary>
public enum NodeStatus
{
    Deferred, Blocked, Done, InProgress, Verifying, AwaitingOwner, AwaitingMerge, Failed, Locked, Available,
    /// <summary>A parent with nothing that can be started.</summary>
    Planned,
}

/// <summary>Where the work on a task stands, taken from its work item. <see cref="None"/> covers no work item, a not-yet-started one and a rejected one.</summary>
public enum WorkState { None, InProgress, Verifying, AwaitingOwner, AwaitingMerge, Failed, Completed }

/// <summary>How a work item's completion was confirmed: by the platform's git checks, or on the Owner's word.</summary>
/// <summary><see cref="Unresolved"/> is never written: it is how a missing or unrecognised record of a completion reads.</summary>
public enum CompletionMethod { VerifiedMerge, OwnerAttested, Unresolved }

public static class CompletionRecords
{
    /// <summary>A commit id: 7 to 64 hexadecimal characters and nothing else. Nothing is trimmed. A BLOB reads as the guard's value, which is not hex.</summary>
    public static bool IsCommitId(string? commit) =>
        commit is { Length: >= 7 and <= 64 } && commit.All(char.IsAsciiHexDigit);

    /// <summary>
    /// The one reading of a stored completion method. Only the two exact names count; nothing is trimmed, case-folded or read as a
    /// number. Without the commit a completion does not say what was merged, so it is unresolved whatever it claims.
    /// </summary>
    public static CompletionMethod? Read(string? stored, bool completed, string? commit) =>
        !completed && stored == null ? null
        : completed && !IsCommitId(commit) ? CompletionMethod.Unresolved
        : stored switch
        {
            "VerifiedMerge" => CompletionMethod.VerifiedMerge,
            "OwnerAttested" => CompletionMethod.OwnerAttested,
            _ => CompletionMethod.Unresolved,
        };
}

[Index(nameof(ProjectId), nameof(ParentNodeId))]
public sealed class DevelopmentNode : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string? ParentNodeId { get; set; }
    [StrictText(NodeType.Unrecognized)]
    public NodeType NodeType { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Sorting only.</summary>
    public int Priority { get; set; }
    public bool Deferred { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The successor may not start until the predecessor is done.</summary>
[Index(nameof(PredecessorNodeId), nameof(SuccessorNodeId), IsUnique = true)]
[Index(nameof(ProjectId))]
public sealed class NodeDependency : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string PredecessorNodeId { get; set; } = "";
    public string SuccessorNodeId { get; set; } = "";
    [StrictText(DependencyType.Unrecognized)]
    public DependencyType DependencyType { get; set; } = DependencyType.FinishToStart;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

[Index(nameof(ProjectId))]
[Index(nameof(NodeId))]
public sealed class Blocker : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string NodeId { get; set; } = "";
    [StrictText(BlockerCategory.Unrecognized)]
    public BlockerCategory Category { get; set; }
    [StrictText(BlockerSeverity.Unrecognized)]
    public BlockerSeverity Severity { get; set; }
    public string Description { get; set; } = "";
    /// <summary>A stored value nothing wrote reads as open: it keeps blocking until someone resolves it.</summary>
    [StrictText(BlockerStatus.Open)]
    public BlockerStatus Status { get; set; } = BlockerStatus.Open;
    public string ResolutionCriteria { get; set; } = "";
    public string? ResolutionNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }
}

/// <summary>Points at an existing evidence record; the evidence service stays the only evidence store.</summary>
[PrimaryKey(nameof(BlockerId), nameof(EvidenceId))]
public sealed class BlockerEvidence : IEntity
{
    public string BlockerId { get; set; } = "";
    public long EvidenceId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
