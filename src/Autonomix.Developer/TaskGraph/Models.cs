namespace Autonomix.Developer.TaskGraph;

// Task graph domain (AR-TG-01). These classes are deliberately not IEntity yet: every IEntity in this assembly gets a
// table at the next start, and the schema change belongs to the persistence work package.

/// <summary>Listed from the highest level to the lowest: a child's type must come after its parent's. Levels may be skipped.</summary>
public enum NodeType { Module, Feature, SubFeature, Task }

public enum DependencyType { FinishToStart }

public enum BlockerCategory { MissingRequirement, DependencyMissing, RequirementConflict, TechnicalConstraint, VerificationFailure }

/// <summary>Informational only: any open blocker blocks.</summary>
public enum BlockerSeverity { Low, Medium, High, Critical }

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

public sealed class DevelopmentNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string? ParentNodeId { get; set; }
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
public sealed class NodeDependency
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string PredecessorNodeId { get; set; } = "";
    public string SuccessorNodeId { get; set; } = "";
    public DependencyType DependencyType { get; set; } = DependencyType.FinishToStart;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Blocker
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public BlockerCategory Category { get; set; }
    public BlockerSeverity Severity { get; set; }
    public string Description { get; set; } = "";
    public BlockerStatus Status { get; set; } = BlockerStatus.Open;
    public string ResolutionCriteria { get; set; } = "";
    public string? ResolutionNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }
}

/// <summary>Points at an existing evidence record; the evidence service stays the only evidence store.</summary>
public sealed class BlockerEvidence
{
    public string BlockerId { get; set; } = "";
    public long EvidenceId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
