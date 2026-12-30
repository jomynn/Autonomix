using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Autonomix.Developer.Audit;

// The audit bundle: one JSON file about one node, which can be checked without the database or a network (docs/23).
// These records are the file format. They are separate from the stored entities on purpose, so that a change of an entity cannot change
// the format by accident. A new or changed field needs a new AuditBundle.CurrentVersion.

public sealed record BundleNode(string Id, string ProjectId, string Type, string Name);

public sealed record BundleCheck(string Name, string Status, string Summary, string[] Details);

/// <summary>The hash of the diff each step looked at. The diff itself is not in the bundle.</summary>
public sealed record BundleDiffHashes(string? Verified, string? Reviewed, string? Audited, string? Accepted);

public sealed record BundleVerification(string DiffSha, bool Passed, string[] ChangedFiles, string[] OutOfScope, string[] HiddenFiles, int ExitCode,
    bool TimedOut, int? TestsPassed, int? TestsFailed, int? TestsSkipped, int? TestsTotal, string Framework, string RunId, string SnapshotSha,
    string ImageId, string[] Failures);

/// <summary>A reviewer's own statement about the diff with this hash: a claim.</summary>
public sealed record BundleReview(string TaskId, string AgentName, string Model, string Verdict, string Summary, string Findings, string DiffSha);

/// <param name="RequestedBy">Who asked for the audit; null when that was not recorded.</param>
/// <param name="Provider">The provider that answered; null when that was not recorded.</param>
public sealed record BundleAudit(string DiffSha, bool Passed, BundleCheck[] Checks, string Model, string? Provider, string? RequestedBy, DateTime At);

public sealed record BundleCompletion(string Method, string? Commit, DateTime At);

public sealed record BundleWorkItem(string Id, string NodeId, string Title, string Status, string Branch, string BaseCommit, BundleDiffHashes DiffHashes,
    BundleVerification? Verification, BundleReview[] Reviews, BundleAudit? Audit, string? OwnerDecision, string? OwnerNote, BundleCompletion? Completion);

/// <summary>
/// One evidence record exactly as stored, so its hash can be computed again. <paramref name="Withheld"/>: text that must not leave the machine was
/// masked, so the content no longer gives the stored hash and cannot be checked.
/// </summary>
public sealed record BundleRecord(long Id, string? TaskId, string Kind, string Type, DateTime At, string DataJson, string PrevHash, string Hash, bool Withheld);

/// <summary>Which of the chain's records belong to the node (or to something under it), and how that is known.</summary>
public sealed record BundleTie(long Id, string NodeId, string Via, string Anchor);

/// <summary>
/// Every record from the node's first one up to the checkpoint, without a gap. Records in between that are about other work are included:
/// leaving one out would let an earlier record be changed without the checkpoint showing it.
/// </summary>
public sealed record BundleChain(long FirstId, long LastId, string PrevHash, BundleRecord[] Records, BundleTie[] NodeRecords, string[] Unresolved);

/// <summary>The evidence checkpoint at the time of the export: where the log ended.</summary>
public sealed record BundleAnchor(long Id, string Hash, long Count, DateTime At, bool Baseline);

/// <param name="ContentSha256">Over everything else in the file. It finds an edit outside the records; it is no proof of who made the file.</param>
public sealed record AuditBundle(string Format, int Version, DateTime ExportedAt, BundleNode Node, BundleWorkItem[] WorkItems, BundleChain Chain,
    BundleAnchor Checkpoint, string ContentSha256)
{
    public const string FormatName = "autonomix.audit-bundle";
    public const int CurrentVersion = 1;

    /// <summary>Strict: an unknown, missing or repeated field is an error, not something to skip.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ComputeContentSha() =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { ContentSha256 = "" }, Json))).ToLowerInvariant();
}
