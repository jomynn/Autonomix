using System.Text.Json;

namespace Autonomix.Platform.Persistence;

/// <summary>Marker for entity types registered into the shared database model (also by other modules).</summary>
public interface IEntity { }

/// <summary><see cref="Unrecognized"/> is a stored value nothing wrote: it may use no tool.</summary>
public enum AgentRole { General, Developer, Reviewer, Unrecognized }

public enum AgentTaskStatus { Queued, Running, WaitingApproval, Succeeded, Failed, Cancelled, TimedOut, Interrupted }

public enum TaskKind { Chat, Developer, Review }

public enum WorkspaceKind { Sandbox, Worktree }

/// <summary><see cref="Unrecognized"/> is a stored value nothing wrote: it approves nothing.</summary>
public enum ApprovalStatus { Pending, Approved, Rejected, Consumed, Expired, Unrecognized }

/// <summary>What the platform knows about a statement. Never upgraded by an agent's own claim.</summary>
/// <summary><see cref="Unrecognized"/> is a stored value nothing wrote. The record's hash then no longer matches, so verification fails.</summary>
public enum EvidenceKind { Claimed, Observed, Executed, Verified, Unrecognized }

/// <summary>What an agent may do. Role ceilings in the policy engine always apply on top.</summary>
public sealed record Grants(
    string[] Tools,
    string[] RunProfiles,
    string[] ApprovalRequired)
{
    public static Grants None { get; } = new([], [], []);
}

public sealed class AgentProfile : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    [StrictText(AgentRole.Unrecognized)]
    public AgentRole Role { get; set; }
    public string Model { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string GrantsJson { get; set; } = JsonSerializer.Serialize(Grants.None);
    public int MaxIterations { get; set; } = 12;
    public int MaxToolCalls { get; set; } = 40;
    public int MaxDurationSeconds { get; set; } = 600;
    public int ToolTimeoutSeconds { get; set; } = 60;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Grants GetGrants() =>
        JsonSerializer.Deserialize<Grants>(GrantsJson, JsonOpts.Default) ?? Grants.None;

    public void SetGrants(Grants g) => GrantsJson = JsonSerializer.Serialize(g, JsonOpts.Default);
}

public sealed class Session : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AgentId { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Message : IEntity
{
    public long Id { get; set; }
    public string SessionId { get; set; } = "";
    public string? TaskId { get; set; }
    /// <summary>user, assistant or tool.</summary>
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string? ToolCallsJson { get; set; }
    public string? ToolName { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Workspace : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string RootPath { get; set; } = "";
    /// <summary>A stored value nothing wrote reads as a worktree, which may never be written as a whole.</summary>
    [StrictText(WorkspaceKind.Worktree)]
    public WorkspaceKind Kind { get; set; }
    public bool ReadOnly { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class AgentTask : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    /// <summary>A stored value nothing wrote reads as chat, which gets no review tools.</summary>
    [StrictText(TaskKind.Chat)]
    public TaskKind Kind { get; set; }
    public string Prompt { get; set; } = "";
    /// <summary>JSON array of workspace-relative folders the task may write. "." means the whole sandbox workspace.</summary>
    public string WriteRootsJson { get; set; } = "[]";
    public string? WorkItemId { get; set; }
    /// <summary>A concurrency token: a save made from a status that changed meanwhile is refused, so a cancel and a start cannot overwrite each other.</summary>
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Queued;
    /// <summary>The agent's final message. A claim, not a result.</summary>
    public string? Result { get; set; }
    public string? Error { get; set; }
    public int Iterations { get; set; }
    public int ToolCalls { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    public string[] GetWriteRoots() =>
        JsonSerializer.Deserialize<string[]>(WriteRootsJson, JsonOpts.Default) ?? [];

    public void SetWriteRoots(IEnumerable<string> roots) =>
        WriteRootsJson = JsonSerializer.Serialize(roots.ToArray(), JsonOpts.Default);

    public bool IsFinal => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed
        or AgentTaskStatus.Cancelled or AgentTaskStatus.TimedOut or AgentTaskStatus.Interrupted;
}

public sealed class Approval : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TaskId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ArgsJson { get; set; } = "";
    /// <summary>SHA-256 over task, workspace, tool and canonical arguments. The approval is valid for this hash only.</summary>
    public string ArgsHash { get; set; } = "";
    [StrictText(ApprovalStatus.Unrecognized)]
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public ApprovalStatus Status { get; set; } = ApprovalStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

public sealed class EvidenceRecord : IEntity
{
    /// <summary>Position in the hash chain, assigned by the evidence service.</summary>
    public long Id { get; set; }
    public string? TaskId { get; set; }
    [StrictText(EvidenceKind.Unrecognized)]
    public EvidenceKind Kind { get; set; }
    public string Type { get; set; } = "";
    public string DataJson { get; set; } = "{}";
    public DateTime At { get; set; } = DateTime.UtcNow;
    public string PrevHash { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>
/// The end of the evidence log as the DATABASE knows it: one row (Id 1), updated in the same transaction as every evidence record, so the record
/// and this row exist together or not at all. It cannot fall behind the log by a crash. The checkpoint and high-water files outside the database
/// follow it and may lag, never lead. Deleting the newest record leaves this row naming a record that is gone.
/// </summary>
public sealed class EvidenceTail : IEntity
{
    public int Id { get; set; } = 1;
    public long LastId { get; set; }
    public string LastHash { get; set; } = "";
}

public static class JsonOpts
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        // Keeps quotes as \" (not \u0022) so stored JSON stays readable and the redactor sees normal escapes.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
