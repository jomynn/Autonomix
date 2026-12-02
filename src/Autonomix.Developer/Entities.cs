using System.Text.Json;
using Autonomix.Platform.Persistence;

namespace Autonomix.Developer;

public enum WorkItemStatus { Created, Developing, Verifying, Reviewing, ReadyForOwner, NeedsWork, Failed }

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
    public string? DeveloperTaskId { get; set; }
    public string? ReviewerTaskId { get; set; }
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

    public string? OwnerDecision { get; set; }
    public string? OwnerNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public string[] GetWriteRoots() => JsonSerializer.Deserialize<string[]>(WriteRootsJson, JsonOpts.Default) ?? [];
    public void SetWriteRoots(IEnumerable<string> r) => WriteRootsJson = JsonSerializer.Serialize(r.ToArray(), JsonOpts.Default);
}

public sealed record VerificationReport(
    string DiffSha, string[] ChangedFiles, string[] OutOfScope, string[] HiddenFiles,
    int ExitCode, bool TimedOut, int? Passed, int? Failed, int? Skipped, int? Total, string Framework,
    long Ms, string RunId, string SnapshotSha, string ImageId,
    bool HasChanges, bool InScope, bool NothingHidden, bool TestsClean, bool Passed_, string[] Failures, string OutputTail);
