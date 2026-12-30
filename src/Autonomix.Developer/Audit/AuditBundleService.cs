using System.Text.Json;
using Autonomix.Developer.Map;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Autonomix.Developer.Audit;

/// <summary>Refused: a bundle of this node would not hold, and the message says why. Nothing was produced.</summary>
public sealed class AuditBundleException(string message) : Exception(message);

/// <summary>
/// Builds the audit bundle of a node and everything under it. It never writes. It refuses while the evidence check fails, and it checks the
/// finished bundle the way the reader will, so a stored result that does not match its record is not handed out as if it did.
/// </summary>
public sealed class AuditBundleService(MapService map, TaskGraphStore store, EvidenceService evidence, IDbContextFactory<AutonomixDb> factory, IOptions<AutonomixOptions> opts)
{
    /// <summary>The most records one bundle may hold; they are all kept in memory.</summary>
    public const int MaxRecords = 50_000;
    public const long MaxChars = 64_000_000;

    /// <param name="isSecret">Tells whether a value is the Owner token, which only the API layer knows.</param>
    public async Task<AuditBundle> ExportAsync(string nodeId, Func<string, bool>? isSecret = null, CancellationToken ct = default)
    {
        // One at a time: each reads the whole log and keeps its bundle in memory, and an auditor's token may ask as often as it likes.
        await _one.WaitAsync(ct);
        try { return await BuildAsync(nodeId, isSecret, ct); }
        finally { _one.Release(); }
    }

    private readonly SemaphoreSlim _one = new(1, 1);

    private async Task<AuditBundle> BuildAsync(string nodeId, Func<string, bool>? isSecret, CancellationToken ct)
    {
        var projectId = await map.ProjectOfAsync(nodeId, ct);
        var check = await evidence.VerifyChainAsync(ct);
        if (!check.Ok) throw new AuditBundleException("Nothing was exported, because the evidence check fails: " + check.Reason);
        var scrub = await ScrubberAsync(isSecret, ct);

        using var hold = await evidence.HoldAsync(ct);
        if (hold.Checkpoint is not { State: CheckpointFileState.Ok, Data: { Failure: null } anchor })
            throw new AuditBundleException("Nothing was exported, because the evidence checkpoint cannot be used.");

        var bundle = await store.ReadAsync(projectId, async (db, rows) =>
        {
            // The view of the database is taken: it ends where the checkpoint does. New records need not wait for the rest.
            hold.Dispose();
            var newest = await db.Evidence.MaxAsync(e => (long?)e.Id, ct) ?? 0;
            if (newest != anchor.Id)
                throw new AuditBundleException($"Nothing was exported, because the checkpoint (record #{anchor.Id}) is behind the log (record #{newest}). It catches up with the next record or start.");

            var graph = TaskGraphStore.Build(projectId, rows);
            var nodes = graph.Subtree(nodeId).Append(nodeId).ToHashSet();
            if (rows.Unreadable.Any(u => nodes.Contains(u.NodeId)))
                throw new AuditBundleException("Nothing was exported, because the stored data of a work item under this node cannot be read: " + string.Join(", ", rows.Unreadable.Where(u => nodes.Contains(u.NodeId)).Select(u => u.Id)));
            var scope = await MapService.ScopeAsync(db, rows, nodes, ct);
            var chain = await ChainAsync(db, scope, scrub, ct);
            var node = rows.Nodes.First(n => n.Id == nodeId);
            var items = rows.Items.Where(w => nodes.Contains(w.NodeId!)).OrderBy(w => w.CreatedAt).ThenBy(w => w.Id, StringComparer.Ordinal).Select(w => scrub.CleanPart(View(w))).ToArray();
            return new AuditBundle(AuditBundle.FormatName, AuditBundle.CurrentVersion, DateTime.UtcNow,
                scrub.CleanPart(new BundleNode(node.Id, projectId, node.NodeType.ToString(), node.Name)), items, chain,
                new BundleAnchor(anchor.Id, anchor.Hash, anchor.Count, DateTime.SpecifyKind(anchor.At, DateTimeKind.Utc), anchor.Baseline), "");
        }, ct);

        bundle = bundle with { ContentSha256 = bundle.ComputeContentSha() };
        var result = AuditBundleVerifier.Verify(JsonSerializer.SerializeToUtf8Bytes(bundle, AuditBundle.Json));
        if (result.Verdict == BundleVerdict.Failed)
            throw new AuditBundleException("Nothing was exported, because what is stored for this node does not match its evidence: " + string.Join("; ", result.Problems.Take(5)));
        return bundle;
    }

    private static async Task<BundleChain> ChainAsync(AutonomixDb db, MapService.Scope scope, BundleScrubber scrub, CancellationToken ct)
    {
        var records = new List<BundleRecord>();
        var ties = new List<BundleTie>();
        var unresolved = (await MapService.MissingAsync(db, scope, ct)).Select(id => $"record #{id} is attached to a blocker but does not exist").ToList();
        long chars = 0;
        await foreach (var r in db.Evidence.AsNoTracking().OrderBy(e => e.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            var (tie, conflict) = MapService.Attribute(r, scope);
            if (conflict) unresolved.Add($"record #{r.Id} and the database name different nodes");
            if (tie is { } t) ties.Add(new BundleTie(r.Id, t.NodeId, t.Via, t.Anchor.ToString()));
            if (ties.Count == 0) continue;      // before the node's first record
            if (records.Count == MaxRecords || (chars += r.DataJson.Length) > MaxChars)
                throw new AuditBundleException($"Nothing was exported: from this node's first record to the end of the log there is more than one bundle may hold ({MaxRecords} records or {MaxChars / 1_000_000} million characters).");
            var (json, masked) = scrub.CleanJson(r.DataJson);
            var (task, type) = (r.TaskId == null ? null : scrub.Clean(r.TaskId), scrub.Clean(r.Type));
            records.Add(new BundleRecord(r.Id, task, r.Kind.ToString(), type, DateTime.SpecifyKind(r.At, DateTimeKind.Utc), json, r.PrevHash, r.Hash,
                masked || task != r.TaskId || type != r.Type));
        }
        if (records.Count == 0) throw new AuditBundleException("Nothing was exported: no evidence record is tied to this node.");
        return new BundleChain(records[0].Id, records[^1].Id, records[0].PrevHash, records.ToArray(), ties.ToArray(), unresolved.ToArray());
    }

    private static BundleWorkItem View(WorkItem w)
    {
        try { return Parts(w); }
        catch (Exception e) when (e is JsonException or ArgumentNullException or NullReferenceException or InvalidOperationException)
        {
            // Damaged stored JSON, or JSON that lacks a part: there is no result to show, and none is made up.
            throw new AuditBundleException($"Nothing was exported, because a stored result of work item {w.Id} cannot be read.");
        }
    }

    private static BundleWorkItem Parts(WorkItem w)
    {
        var v = w.VerificationJson == null ? null : JsonSerializer.Deserialize<VerificationReport>(w.VerificationJson, JsonOpts.Default);
        var a = w.AuditJson == null ? null : JsonSerializer.Deserialize<AuditReport>(w.AuditJson, JsonOpts.Default);
        return new BundleWorkItem(w.Id, w.NodeId!, w.Title, w.Status.ToString(), w.Branch, w.BaseCommit,
            new BundleDiffHashes(w.VerifiedDiffSha, w.ReviewedDiffSha, w.AuditedDiffSha, w.AcceptedDiffSha),
            v == null ? null : new BundleVerification(v.DiffSha, v.Passed_, v.ChangedFiles, v.OutOfScope, v.HiddenFiles, v.ExitCode, v.TimedOut, v.Passed, v.Failed,
                v.Skipped, v.Total, v.Framework, v.RunId, v.SnapshotSha, v.ImageId, v.Failures),
            w.GetReviews().Select(r => new BundleReview(r.TaskId, r.AgentName, r.Model, r.Verdict, r.Summary, r.Findings, r.DiffSha)).ToArray(),
            a == null ? null : new BundleAudit(a.DiffSha, a.Passed, a.Checks.Select(c => new BundleCheck(c.Name, c.Status, c.Summary, c.Details)).ToArray(), a.Model, a.Provider, a.RequestedBy,
                DateTime.SpecifyKind(a.At, DateTimeKind.Utc)),
            w.OwnerDecision, w.OwnerNote,
            w.CompletedAt is { } at ? new BundleCompletion(w.CompletionMethod!.Value.ToString(), w.CompletedCommit, DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null);
    }

    /// <summary>What masks text on its way to someone who is not the Owner.</summary>
    public async Task<BundleScrubber> ScrubberAsync(Func<string, bool>? isSecret, CancellationToken ct = default) => new(await FoldersAsync(ct), isSecret);

    /// <summary>Folders of this machine that a stored text may name.</summary>
    private async Task<List<string?>> FoldersAsync(CancellationToken ct)
    {
        var o = opts.Value;
        await using var db = await factory.CreateDbContextAsync(ct);
        var list = new List<string?> { o.DataDir, o.Workspace.DefaultRoot, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.GetTempPath(), AppContext.BaseDirectory, Environment.CurrentDirectory };
        list.AddRange(o.AllowedRepositoryRoots);
        list.AddRange(await db.Set<Project>().AsNoTracking().Select(p => p.RepoPath).ToListAsync(ct));
        list.AddRange(await db.Workspaces.AsNoTracking().Select(w => w.RootPath).ToListAsync(ct));
        return list;
    }
}
