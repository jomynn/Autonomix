using System.Text.Json;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer.Audit;

/// <param name="Unreadable">The stored audit cannot be read. Its result is then unknown, not passed.</param>
/// <param name="RequestedBy">Null when it was not recorded (audits from before this was stored).</param>
public sealed record AuditRow(string WorkItemId, string Title, string ProjectId, string ProjectName, string? NodeId, string? DiffSha, bool? Passed, string? Model,
    string? Provider, string? RequestedBy, DateTime? At, string? OwnerDecision, bool Unreadable, IReadOnlyList<BundleCheck> Checks);

/// <summary>One audit as its evidence record tells it.</summary>
public sealed record AuditRun(long EvidenceId, DateTime At, bool Passed, string? DiffSha, string? Model, string? Provider, string? RequestedBy, string Hash);

public sealed record AuditList(int Total, IReadOnlyList<AuditRow> Audits);

public sealed record AuditDetail(string WorkItemId, string Title, string ProjectId, string ProjectName, string? NodeId, string? DiffSha, bool? Passed, string? Model,
    string? Provider, string? RequestedBy, DateTime? At, string? OwnerDecision, bool Unreadable, IReadOnlyList<BundleCheck> Checks, IReadOnlyList<AuditRun> History);

/// <summary>
/// What an auditor may read: the stored audits and their records. It has no way to start, change or decide anything, and it leaves out
/// prompts, worktree paths and diffs. Paths and credentials in what remains are masked, because an audit:read token may be held by someone else.
/// </summary>
public sealed class AuditReader(IDbContextFactory<AutonomixDb> factory, AuditBundleService bundles)
{
    public const int MaxRows = 200;

    private sealed record Stored(string Id, string Title, string ProjectId, string? NodeId, string? AuditJson, string? OwnerDecision);

    private static IQueryable<Stored> Audited(AutonomixDb db, string? id = null) => db.Set<WorkItem>().AsNoTracking().Where(w => w.AuditJson != null && (id == null || w.Id == id))
        .OrderByDescending(w => w.UpdatedAt).ThenBy(w => w.Id).Select(w => new Stored(w.Id, w.Title, w.ProjectId, w.NodeId, w.AuditJson, w.OwnerDecision));

    /// <summary>The newest audit of each work item that has one, the last changed work item first.</summary>
    public async Task<AuditList> ListAsync(int? take, int? skip, Func<string, bool>? isSecret = null, CancellationToken ct = default)
    {
        var scrub = await bundles.ScrubberAsync(isSecret, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var total = await db.Set<WorkItem>().CountAsync(w => w.AuditJson != null, ct);
        var rows = await Audited(db).Skip(Math.Max(skip ?? 0, 0)).Take(Math.Clamp(take ?? 100, 1, MaxRows)).ToListAsync(ct);
        var projects = await ProjectsAsync(db, ct);
        return scrub.CleanPart(new AuditList(total, rows.Select(w => Row(w, projects)).ToList()));
    }

    public async Task<AuditDetail?> GetAsync(string workItemId, Func<string, bool>? isSecret = null, CancellationToken ct = default)
    {
        var scrub = await bundles.ScrubberAsync(isSecret, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await Audited(db, workItemId).FirstOrDefaultAsync(ct) is not { } stored) return null;
        var r = Row(stored, await ProjectsAsync(db, ct));
        var records = await db.Evidence.AsNoTracking().Where(e => (e.Type == "audit_passed" || e.Type == "audit_failed") && e.DataJson.Contains(stored.Id))
            .OrderByDescending(e => e.Id).ToListAsync(ct);
        return scrub.CleanPart(new AuditDetail(r.WorkItemId, r.Title, r.ProjectId, r.ProjectName, r.NodeId, r.DiffSha, r.Passed, r.Model, r.Provider, r.RequestedBy, r.At, r.OwnerDecision,
            r.Unreadable, r.Checks, records.Select(e => Run(e, stored.Id)).OfType<AuditRun>().ToList()));
    }

    private static async Task<Dictionary<string, string>> ProjectsAsync(AutonomixDb db, CancellationToken ct) =>
        await db.Set<Project>().AsNoTracking().Select(p => new { p.Id, p.Name }).ToDictionaryAsync(p => p.Id, p => p.Name, ct);

    private static AuditRow Row(Stored w, Dictionary<string, string> projects)
    {
        AuditReport? a = null;
        try { a = JsonSerializer.Deserialize<AuditReport>(w.AuditJson!, JsonOpts.Default); } catch (JsonException) { }
        // A stored audit without its checks is not a readable one either.
        var bad = a is null || a.Checks == null || a.Checks.Any(c => c == null || c.Name == null || c.Status == null) || a.DiffSha == null || a.Model == null;
        return new AuditRow(w.Id, w.Title, w.ProjectId, projects.GetValueOrDefault(w.ProjectId, ""), w.NodeId, bad ? null : a!.DiffSha, bad ? null : a!.Passed, bad ? null : a!.Model,
            bad ? null : a!.Provider, bad ? null : a!.RequestedBy, bad ? null : a!.At, w.OwnerDecision, bad, bad ? [] : a!.Checks!.Select(c => new BundleCheck(c.Name, c.Status, c.Summary ?? "", c.Details ?? [])).ToList());
    }

    private static AuditRun? Run(EvidenceRecord e, string id)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.DataJson);
            string? Text(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return doc.RootElement.ValueKind == JsonValueKind.Object && Text("id") == id
                ? new AuditRun(e.Id, e.At, e.Type == "audit_passed", Text("diffSha"), Text("model"), Text("provider"), Text("requestedBy"), e.Hash) : null;
        }
        catch (JsonException) { return null; }
    }
}
