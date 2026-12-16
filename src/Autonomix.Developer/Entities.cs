using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;

namespace Autonomix.Developer;

/// <summary><see cref="Unrecognized"/> is a stored value nothing wrote: the item cannot be run or accepted.</summary>
public enum WorkItemStatus { Created, Developing, Verifying, Reviewing, ReadyForOwner, NeedsWork, Failed, Unrecognized }

public sealed class Project : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string RepoPath { get; set; } = "";
    public string BaseRef { get; set; } = "main";
    public string VerifyProfile { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class WorkItem : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string WriteRootsJson { get; set; } = "[]";
    public string Branch { get; set; } = "";
    public string WorktreePath { get; set; } = "";
    public string BaseCommit { get; set; } = "";
    public string DeveloperWorkspaceId { get; set; } = "";
    public string ReviewerWorkspaceId { get; set; } = "";
    /// <summary>Optional: the Developer-role agent chosen for this work item. Null means the agent named "Developer".</summary>
    public string? DeveloperAgentId { get; set; }
    /// <summary>Optional: the Reviewer-role agent chosen for this work item. Null means the agent named "Reviewer".</summary>
    public string? ReviewerAgentId { get; set; }
    /// <summary>The team this work item was created from, if any. The team's members are copied below, so later edits to the team do not change this run.</summary>
    public string? TeamId { get; set; }
    /// <summary>Ordered reviewer agent ids for this work item (JSON). Null means the single reviewer above.</summary>
    public string? ReviewerChainJson { get; set; }
    /// <summary>Reviews finished in the current round (JSON list of ReviewRecord). Reviewers do not see each other's verdicts.</summary>
    public string? ReviewsJson { get; set; }
    public string? DeveloperTaskId { get; set; }
    public string? ReviewerTaskId { get; set; }
    [StrictText(WorkItemStatus.Unrecognized)]
    public WorkItemStatus Status { get; set; } = WorkItemStatus.Created;
    public string? Note { get; set; }

    /// <summary>Platform-run verification of the diff with this hash. Never written by an agent.</summary>
    public string? VerificationJson { get; set; }
    public bool? VerificationPassed { get; set; }
    public string? VerifiedDiffSha { get; set; }

    /// <summary>The reviewer's verdict is advisory and refers to the diff with this hash.</summary>
    public string? ReviewVerdict { get; set; }
    public string? ReviewSummary { get; set; }
    public string? ReviewFindings { get; set; }
    public string? ReviewedDiffSha { get; set; }

    /// <summary>The local audit (<see cref="AuditReport"/>) of the diff with this hash. Accepting needs a passed audit of the current diff.</summary>
    public string? AuditJson { get; set; }
    public bool? AuditPassed { get; set; }
    public string? AuditedDiffSha { get; set; }

    public string? OwnerDecision { get; set; }
    public string? OwnerNote { get; set; }
    /// <summary>Hash of the diff that was in the worktree when the Owner accepted. Null if never accepted, rejected, or accepted before this was recorded.</summary>
    public string? AcceptedDiffSha { get; set; }

    // Task graph (AR-TG-01). All optional: a work item need not belong to a graph.
    /// <summary>The task node this work item carries out.</summary>
    public string? NodeId { get; set; }
    /// <summary>The commit in the base branch that contains the accepted change.</summary>
    public string? CompletedCommit { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>The stored text, exactly as it is in the database. Read <see cref="CompletionMethod"/> instead.</summary>
    [Column("CompletionMethod"), JsonIgnore]
    public string? CompletionRecord { get; set; }
    /// <summary>How the completion was confirmed; unresolved if the record does not say so exactly.</summary>
    public CompletionMethod? CompletionMethod => CompletionRecords.Read(CompletionRecord, CompletedAt != null, CompletedCommit);
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public string[] GetWriteRoots() => JsonSerializer.Deserialize<string[]>(WriteRootsJson, JsonOpts.Default) ?? [];
    public void SetWriteRoots(IEnumerable<string> r) => WriteRootsJson = JsonSerializer.Serialize(r.ToArray(), JsonOpts.Default);

    public string[]? GetReviewerChain() => ReviewerChainJson == null ? null : JsonSerializer.Deserialize<string[]>(ReviewerChainJson, JsonOpts.Default);
    public List<ReviewRecord> GetReviews() => ReviewsJson == null ? [] : JsonSerializer.Deserialize<List<ReviewRecord>>(ReviewsJson, JsonOpts.Default) ?? [];
    public void SetReviews(IEnumerable<ReviewRecord>? r) => ReviewsJson = r == null ? null : JsonSerializer.Serialize(r.ToArray(), JsonOpts.Default);
}

/// <summary>One finished review. The verdict is the reviewer's own statement (a claim) about the diff with DiffSha.</summary>
public sealed record ReviewRecord(string AgentId, string AgentName, string Model, string TaskId, string Verdict, string Summary, string Findings, string DiffSha);

/// <summary>
/// A named set of agents. The pipeline shape is fixed: Develop, then platform Verify (mandatory), then each reviewer in order, then the Owner (mandatory).
/// </summary>
public sealed class Team : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string DeveloperAgentId { get; set; } = "";
    public string ReviewerAgentIdsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public string[] GetReviewerIds() => JsonSerializer.Deserialize<string[]>(ReviewerAgentIdsJson, JsonOpts.Default) ?? [];
    public void SetReviewerIds(IEnumerable<string> ids) => ReviewerAgentIdsJson = JsonSerializer.Serialize(ids.ToArray(), JsonOpts.Default);
}

public sealed record VerificationReport(
    string DiffSha, string[] ChangedFiles, string[] OutOfScope, string[] HiddenFiles,
    int ExitCode, bool TimedOut, int? Passed, int? Failed, int? Skipped, int? Total, string Framework,
    long Ms, string RunId, string SnapshotSha, string ImageId,
    bool HasChanges, bool InScope, bool NothingHidden, bool TestsClean, bool Passed_, string[] Failures, string OutputTail);
