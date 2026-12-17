using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.Evidence;

/// <summary>Receives events for live views. The API layer supplies a SignalR implementation.</summary>
public interface IEventPublisher
{
    Task PublishAsync(string name, object payload);
}

public sealed class NullEventPublisher : IEventPublisher
{
    public Task PublishAsync(string name, object payload) => Task.CompletedTask;
}

public sealed record ChainCheck(bool Ok, long Records, long? FirstBadId, string? Reason);

/// <summary>
/// Append-only evidence with a hash chain. Changing, removing from the middle, or reordering stored records is detected by
/// <see cref="VerifyChainAsync"/>. Removing the newest records is not: nothing stored says where the log should end, and a new
/// record then takes the next free id, so it can reuse a removed one. Nor does the chain prevent tampering by a process that can
/// write the database file and also recompute every later hash. It is tamper-evident, not tamper-proof.
/// </summary>
public sealed class EvidenceService
{
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly IEventPublisher _events;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public EvidenceService(IDbContextFactory<AutonomixDb> factory, IEventPublisher events)
    {
        _factory = factory;
        _events = events;
    }

    public async Task<EvidenceRecord> AppendAsync(EvidenceKind kind, string type, string? taskId, object data, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await SaveWithEvidenceAsync(db, kind, type, taskId, data, ct);
    }

    /// <summary>
    /// Saves the changes pending in <paramref name="db"/> together with the record of them, in one transaction:
    /// either both are stored or neither is.
    /// </summary>
    public async Task<EvidenceRecord> SaveWithEvidenceAsync(AutonomixDb db, EvidenceKind kind, string type, string? taskId, object data, CancellationToken ct = default)
    {
        var json = Redactor.Redact(JsonSerializer.Serialize(data, JsonOpts.Default));
        await _lock.WaitAsync(ct);
        try
        {
            var last = await db.Evidence.AsNoTracking().OrderByDescending(x => x.Id)
                .Select(x => new { x.Id, x.Hash }).FirstOrDefaultAsync(ct);
            var rec = new EvidenceRecord
            {
                Id = (last?.Id ?? 0) + 1,
                TaskId = taskId,
                Kind = kind,
                Type = type,
                DataJson = json,
                At = DateTime.UtcNow,
                PrevHash = last?.Hash ?? "",
            };
            rec.Hash = ComputeHash(rec);
            db.Evidence.Add(rec);
            await db.SaveChangesAsync(ct);
            _ = _events.PublishAsync("evidence", new { rec.Id, rec.TaskId, kind = rec.Kind.ToString(), rec.Type, rec.At });
            return rec;
        }
        finally { _lock.Release(); }
    }

    public static string ComputeHash(EvidenceRecord r)
    {
        var canonical = string.Join('\n', r.Id.ToString(), r.TaskId ?? "", r.Kind.ToString(), r.Type,
            r.At.Ticks.ToString(), r.DataJson, r.PrevHash);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public async Task<ChainCheck> VerifyChainAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        string prev = "";
        long expectedId = 1, count = 0;
        await foreach (var r in db.Evidence.AsNoTracking().OrderBy(x => x.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            if (r.Id != expectedId) return new(false, count, r.Id, $"gap or reorder: expected id {expectedId}");
            if (r.PrevHash != prev) return new(false, count, r.Id, "previous hash does not match");
            if (r.Hash != ComputeHash(r)) return new(false, count, r.Id, "record content does not match its hash");
            prev = r.Hash;
            expectedId++;
        }
        return new(true, count, null, null);
    }

    public async Task<List<EvidenceRecord>> ListAsync(string? taskId, int take, long? beforeId = null, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Evidence.AsNoTracking().AsQueryable();
        if (taskId != null) q = q.Where(x => x.TaskId == taskId);
        if (beforeId != null) q = q.Where(x => x.Id < beforeId);
        return await q.OrderByDescending(x => x.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }

    /// <summary>The access log: access-token use, MCP gateway calls and publications, and pre-merge audits.</summary>
    public async Task<List<EvidenceRecord>> ListActivityAsync(int take, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Evidence.AsNoTracking()
            .Where(x => x.Type.StartsWith("access_token.") || x.Type.StartsWith("mcp_gateway.") || x.Type.StartsWith("audit_"))
            .OrderByDescending(x => x.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }
}
