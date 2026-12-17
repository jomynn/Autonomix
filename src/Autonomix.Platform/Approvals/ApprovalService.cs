using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.Approvals;

public sealed record ApprovalResult(bool Approved, string Approval, string Reason);

/// <summary>
/// Approvals are bound to one bounded operation: task, workspace, tool and canonical arguments hash.
/// An approval is valid once, until it expires, and only for a call that produces the same hash.
/// Only the Owner-facing API can decide an approval. There is no tool for it, so an agent cannot approve itself.
/// </summary>
public sealed class ApprovalService
{
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly IEventPublisher _events;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiters = new();

    public ApprovalService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IEventPublisher events)
    {
        _factory = factory;
        _evidence = evidence;
        _events = events;
    }

    public static string HashFor(string taskId, string workspaceId, string tool, JsonElement args)
    {
        var canonical = $"{taskId}\n{workspaceId}\n{tool}\n{Canonical(args)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>JSON with sorted property names and no whitespace, so equal arguments always hash equally.</summary>
    public static string Canonical(JsonElement e)
    {
        var sb = new StringBuilder();
        void Write(JsonElement x)
        {
            switch (x.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    var first = true;
                    foreach (var p in x.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                        Write(p.Value);
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var i = 0;
                    foreach (var v in x.EnumerateArray()) { if (i++ > 0) sb.Append(','); Write(v); }
                    sb.Append(']');
                    break;
                default:
                    sb.Append(x.GetRawText());
                    break;
            }
        }
        Write(e);
        return sb.ToString();
    }

    /// <summary>Creates a pending approval and waits for the Owner. Pauses the task's time budget while waiting.</summary>
    public async Task<(ApprovalResult Result, string? ApprovalId, string Hash)> RequestAsync(
        string taskId, string workspaceId, string tool, JsonElement args, TaskBudget budget, TimeSpan timeout, CancellationToken ct)
    {
        var hash = HashFor(taskId, workspaceId, tool, args);
        var a = new Approval
        {
            TaskId = taskId, Tool = tool, ArgsJson = Evidence.Redactor.Redact(Canonical(args)), ArgsHash = hash,
            ExpiresAt = DateTime.UtcNow + timeout,
        };
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters[a.Id] = tcs;

        // The approval row, the task's move to WaitingApproval and the record "approval_requested" are one save. If it fails nothing is stored,
        // no waiter is left behind, and the task does not stay in WaitingApproval.
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct);
            db.Approvals.Add(a);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.Status == AgentTaskStatus.Running, ct);
            if (task != null) task.Status = AgentTaskStatus.WaitingApproval;
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "approval_requested", taskId, new { a.Id, tool, a.ArgsJson, hash, a.ExpiresAt }, ct);
        }
        catch
        {
            _waiters.TryRemove(a.Id, out _);
            throw;
        }
        await _events.PublishAsync("approval", new { a.Id, a.TaskId, a.Tool, status = nameof(ApprovalStatus.Pending) });

        budget.Pause();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            bool approved;
            try { approved = await tcs.Task.WaitAsync(linked.Token); }
            catch (OperationCanceledException)
            {
                var abandoned = ct.IsCancellationRequested;
                var final = await MarkExpiredAsync(a.Id, taskId, abandoned ? "approval_abandoned" : "approval_expired");
                if (abandoned) throw;
                // A decision that was stored just before the expiry is the one final state; report it, not an expiry. The stored status is
                // read, not the waiter: the decision sets the waiter only after its save and its event, so the waiter can still be unset.
                if (final is ApprovalStatus.Approved or ApprovalStatus.Rejected)
                {
                    var yes = final == ApprovalStatus.Approved;
                    return (new ApprovalResult(yes, a.Id, yes ? "approved by the Owner" : "rejected by the Owner"), a.Id, hash);
                }
                return (new ApprovalResult(false, a.Id, "the approval expired without a decision"), a.Id, hash);
            }
            return (new ApprovalResult(approved, a.Id, approved ? "approved by the Owner" : "rejected by the Owner"), a.Id, hash);
        }
        finally
        {
            _waiters.TryRemove(a.Id, out _);
            budget.Resume();
            await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
            await db.Tasks.Where(t => t.Id == taskId && t.Status == AgentTaskStatus.WaitingApproval)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Running));
        }
    }

    /// <summary>
    /// Owner decision. Returns false if the approval is not pending (already decided, expired or unknown). The decision and its record are
    /// saved together; the waiting agent is released and the live event published only after that save. The status is a concurrency token, so
    /// of several requests that arrive together exactly one is stored, and none can overwrite an expiry that came first.
    /// </summary>
    public async Task<bool> DecideAsync(string approvalId, bool approve, string decidedBy, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var status = approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected;
        var a = await db.Approvals.FirstOrDefaultAsync(x => x.Id == approvalId && x.Status == ApprovalStatus.Pending && x.ExpiresAt > now, ct);
        if (a == null) return false;
        a.Status = status; a.DecidedAt = now; a.DecidedBy = decidedBy;
        try
        {
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, approve ? "approval_granted" : "approval_rejected", a.TaskId, new { a.Id, a.Tool, a.ArgsHash, decidedBy }, ct);
        }
        catch (DbUpdateConcurrencyException) { return false; }   // someone decided or expired it between the read and the save
        await _events.PublishAsync("approval", new { a.Id, a.TaskId, a.Tool, status = status.ToString() });
        if (_waiters.TryGetValue(approvalId, out var tcs)) tcs.TrySetResult(approve);
        return true;
    }

    /// <summary>Spends an approval. Succeeds only once, only for the same task and arguments hash, and only before expiry.</summary>
    public async Task<bool> ConsumeAsync(string approvalId, string taskId, string hash, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var a = await db.Approvals.FirstOrDefaultAsync(x => x.Id == approvalId && x.TaskId == taskId && x.ArgsHash == hash
            && x.Status == ApprovalStatus.Approved && x.ExpiresAt > now, ct);
        if (a == null) return false;
        a.Status = ApprovalStatus.Consumed;
        try
        {
            // Spending and its record are one save: if it fails the approval is still unspent, and the caller must not run the tool.
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "approval_consumed", taskId, new { a.Id, a.Tool, a.ArgsHash }, ct);
        }
        catch (DbUpdateConcurrencyException) { return false; }   // spent or expired by someone else first
        return true;
    }

    public async Task<List<Approval>> ListAsync(ApprovalStatus? status, int take = 100, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Approvals.AsNoTracking().AsQueryable();
        if (status != null) q = q.Where(a => a.Status == status);
        return await q.OrderByDescending(a => a.CreatedAt).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }

    /// <summary>
    /// Expires a pending approval and records it, in one save. Returns the final status: Expired if this call did it, otherwise the status
    /// that was stored first (a decision that came before the expiry).
    /// </summary>
    private async Task<ApprovalStatus> MarkExpiredAsync(string id, string taskId, string type)
    {
        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        var a = await db.Approvals.FirstOrDefaultAsync(x => x.Id == id && x.Status == ApprovalStatus.Pending);
        if (a != null)
        {
            a.Status = ApprovalStatus.Expired;
            try { await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, type, taskId, new { a.Id }); return ApprovalStatus.Expired; }
            catch (DbUpdateConcurrencyException) { }
        }
        await using var read = await _factory.CreateDbContextAsync(CancellationToken.None);
        return (await read.Approvals.AsNoTracking().Where(x => x.Id == id).Select(x => x.Status).FirstOrDefaultAsync());
    }

    /// <summary>
    /// Startup: every approval still open (pending, or approved and never spent) expires, each with its own record in one save.
    /// One that cannot be read or saved is reported through <paramref name="skipped"/> and the others still expire.
    /// </summary>
    public async Task<int> ExpireOpenAfterRestartAsync(CancellationToken ct, Action<string, Exception>? skipped = null)
    {
        List<string> ids;
        await using (var db = await _factory.CreateDbContextAsync(ct))
            ids = await db.Approvals.Where(a => a.Status == ApprovalStatus.Pending || a.Status == ApprovalStatus.Approved)
                .OrderBy(a => a.CreatedAt).Select(a => a.Id).ToListAsync(ct);
        var done = 0;
        foreach (var id in ids)
        {
            try
            {
                await using var db = await _factory.CreateDbContextAsync(ct);
                var a = await db.Approvals.FirstOrDefaultAsync(x => x.Id == id && (x.Status == ApprovalStatus.Pending || x.Status == ApprovalStatus.Approved), ct);
                if (a == null) continue;
                var was = a.Status;
                a.Status = ApprovalStatus.Expired;
                await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "approval_expired_by_restart", a.TaskId, new { a.Id, was = was.ToString() }, ct);
                done++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { skipped?.Invoke(id, ex); }
        }
        return done;
    }
}
