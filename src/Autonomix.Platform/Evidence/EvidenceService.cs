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

/// <summary>One thing wrong with the log, found by the chain walk.</summary>
public sealed record ChainProblem(long Id, string Reason);

/// <summary>
/// How the log compares with its checkpoint. Status is "ok", "behind" (ok: stopped between the commit and the checkpoint write; the database tail covers it), "baseline" (ok, but earlier removals cannot be ruled out), "writeFailed"
/// (ok, the checkpoint is behind), "none" (a database not yet upgraded), or "failed", "missing", "unreadable", which are not ok.
/// </summary>
public sealed record CheckpointCheck(string Status, string Message, long? Id = null, long? Count = null, DateTime? At = null)
{
    public bool Ok => Status is "ok" or "baseline" or "writeFailed" or "behind" or "none";
}

/// <param name="Ok">False if the chain has any problem or the checkpoint is failed, missing or unreadable.</param>
/// <param name="Problems">The first problems the walk found (it does not stop at the first).</param>
/// <param name="LaterRecordsConsistent">False if a record after the first problem has a wrong hash or does not follow the record before it.
/// A gap alone does not make later records inconsistent: it is reported as the gap. Null when there is no problem.</param>
public sealed record ChainCheck(bool Ok, long Records, long? FirstBadId, string? Reason,
    CheckpointCheck? Checkpoint = null, IReadOnlyList<ChainProblem>? Problems = null, bool? LaterRecordsConsistent = null);

/// <summary>While it is not disposed, no evidence record is written. See <see cref="EvidenceService.HoldAsync"/>.</summary>
public sealed class EvidenceHold(SemaphoreSlim held, CheckpointRead checkpoint, HighWaterRead highWater) : IDisposable
{
    private int _released;
    public CheckpointRead Checkpoint { get; } = checkpoint;
    public HighWaterRead HighWater { get; } = highWater;
    public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) held.Release(); }
}

/// <summary>
/// Append-only evidence with a hash chain and an end checkpoint. Changing, removing from the middle, or reordering stored records is
/// detected by <see cref="VerifyChainAsync"/>; so is removing the newest ones, because the checkpoint remembers where the log ended.
/// Before every append the stored record at the checkpoint's id is compared with the checkpoint. On a mismatch the failure is written
/// into the checkpoint, which then stays at its last good value for good, and new records keep ids above everything issued so far.
/// Checking never writes. This is tamper-evident, not tamper-proof: someone who can rewrite both the database and the checkpoint is not
/// detected; only a copy exported and kept elsewhere can show that.
/// </summary>
public sealed class EvidenceService
{
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly IEventPublisher _events;
    private readonly EvidenceCheckpointStore _checkpoint;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public EvidenceService(IDbContextFactory<AutonomixDb> factory, IEventPublisher events, EvidenceCheckpointStore checkpoint)
    {
        _factory = factory;
        _events = events;
        _checkpoint = checkpoint;
    }

    public async Task<EvidenceRecord> AppendAsync(EvidenceKind kind, string type, string? taskId, object data, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await SaveWithEvidenceAsync(db, kind, type, taskId, data, ct);
    }

    /// <summary>
    /// Saves the changes pending in <paramref name="db"/> together with the record of them, in one transaction:
    /// either both are stored or neither is.
    /// It must not run inside a transaction of the caller's: it writes the checkpoint file right after its own save, and if an outer
    /// transaction then rolled back, the checkpoint would be ahead of the log and a false failure would be latched for good.
    /// </summary>
    public async Task<EvidenceRecord> SaveWithEvidenceAsync(AutonomixDb db, EvidenceKind kind, string type, string? taskId, object data, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction != null)
            throw new InvalidOperationException("SaveWithEvidenceAsync must not run inside an open transaction: the evidence checkpoint is written right after the save and could not be taken back.");
        var json = Redactor.Redact(JsonSerializer.Serialize(data, JsonOpts.Default));
        await _lock.WaitAsync(ct);
        try
        {
            var last = await db.Evidence.AsNoTracking().OrderByDescending(x => x.Id)
                .Select(x => new { x.Id, x.Hash }).FirstOrDefaultAsync(ct);

            // Compare the stored record at the checkpoint's id with the checkpoint, every time. One row, not a chain walk.
            var cp = _checkpoint.Read();
            var data0 = cp.State == CheckpointFileState.Ok ? cp.Data : null;
            if (data0 is { Failure: null, Id: > 0 })
            {
                var stored = await db.Evidence.AsNoTracking().Where(x => x.Id == data0.Id).Select(x => x.Hash).FirstOrDefaultAsync(ct);
                if (stored != data0.Hash)
                {
                    data0 = data0 with { Failure = new CheckpointFailure(data0.Id, data0.Hash, stored ?? "(no such record)", MismatchReason(stored), DateTime.UtcNow, Math.Max(last?.Id ?? 0, data0.Id)) };
                    _checkpoint.Write(data0);
                }
            }

            // Ids stay above the log, the checkpoint, the high-water file and everything issued since a failure: an id is never handed out twice.
            // If the checkpoint cannot be used and the high-water file cannot either, the highest id ever issued is not known (the newest rows
            // may have been deleted): refuse, rather than guess from the rows that are left. Nothing is reset, recreated or deleted.
            var hw = _checkpoint.ReadHighWater();
            if (cp.State != CheckpointFileState.Ok && hw.State != HighWaterState.Ok && (cp.State == CheckpointFileState.Unreadable || await SchemaVersionAsync(db, ct) >= 2))
                throw new EvidenceIdUnavailableException(
                    $"No evidence record was written: the evidence checkpoint is {(cp.State == CheckpointFileState.Missing ? "missing" : "unreadable")} and the high-water file " +
                    $"({HighWaterFile.Name}) is {(hw.State == HighWaterState.Missing ? "missing" : "unreadable")}, so the highest evidence id ever issued cannot be established " +
                    "and an id could be used twice. Nothing was changed. Recovery: stop the app, restore evidence.checkpoint from the last export " +
                    "(check it first with --verify-checkpoint), then start the app.");
            // The database's own tail row (EvidenceTail) is read inside the same unit of work and written with the record: the record and the tail commit
            // together or not at all. Missing, it is not recreated here (that would hide a removal): evidence is refused and the Owner is told.
            var tail = await db.EvidenceTail.FirstOrDefaultAsync(x => x.Id == 1, ct)
                ?? throw new EvidenceIdUnavailableException("No evidence record was written: the database's evidence tail row (EvidenceTail) is missing, so the end of the log cannot be established and nothing is assumed. Nothing was changed. Restore the database from a copy made by this version, or ask for help; the row is never recreated automatically.");
            var id = Math.Max(Math.Max(Math.Max(Math.Max(last?.Id ?? 0, data0?.Id ?? 0), data0?.Failure?.HighestIssuedId ?? 0), hw.State == HighWaterState.Ok ? hw.Id : 0), tail.LastId) + 1;
            var rec = new EvidenceRecord
            {
                Id = id,
                TaskId = taskId,
                Kind = kind,
                Type = type,
                DataJson = json,
                At = DateTime.UtcNow,
                PrevHash = last?.Hash ?? "",
            };
            rec.Hash = ComputeHash(rec);
            db.Evidence.Add(rec);
            tail.LastId = rec.Id; tail.LastHash = rec.Hash;          // same SaveChanges, so the same transaction as the record
            _checkpoint.Fault?.Invoke("before-commit");
            await db.SaveChangesAsync(ct);
            _checkpoint.Fault?.Invoke("after-commit");
            _checkpoint.Fault?.Invoke("before-checkpoint");

            // After the commit: the checkpoint follows the log, never leads it. A missing or unreadable file is not recreated or replaced.
            if (data0 != null)
            {
                _checkpoint.Write(data0.Failure == null
                    ? data0 with { Id = rec.Id, Hash = rec.Hash, Count = rec.Id, At = DateTime.UtcNow }
                    : data0 with { Failure = data0.Failure with { HighestIssuedId = rec.Id } });
            }
            _checkpoint.Fault?.Invoke("before-highwater");
            _checkpoint.WriteHighWater(rec.Id);
            _checkpoint.Fault?.Invoke("after-persist");
            _ = _events.PublishAsync("evidence", new { rec.Id, rec.TaskId, kind = rec.Kind.ToString(), rec.Type, rec.At });
            return rec;
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Holds back every new record until it is disposed, and tells where the log ends. The database, the checkpoint and the high-water file
    /// agree meanwhile, so a copy or a view of the database taken now belongs to exactly this checkpoint. Keep it short: everything that
    /// records evidence waits.
    /// </summary>
    public async Task<EvidenceHold> HoldAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return new EvidenceHold(_lock, _checkpoint.Read(), _checkpoint.ReadHighWater()); }
        catch { _lock.Release(); throw; }
    }

    /// <summary>
    /// What a start does about a stop between a commit and the file writes (the tail is already in the database, the checkpoint or the high-water file
    /// is behind). Under the instance lock, before anything else writes evidence. It moves the files FORWARD to the tail and only when everything
    /// agrees: the tail names the newest record with the hash it was stored with, the checkpoint (if readable and not failed) names a record the log
    /// still has with its hash, and every record after it links to the one before and has its own hash. It never lowers or replaces an unreadable
    /// file, never recreates a missing checkpoint, never clears a failure; if anything disagrees it writes nothing and the check reports it.
    /// Returns what it moved (0: nothing to do or nothing safe to do).
    /// </summary>
    public async Task<long> CatchUpAnchorsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct);
            if (await SchemaVersionAsync(db, ct) < 3) return 0;
            var hw = _checkpoint.ReadHighWater();
            var cp = _checkpoint.Read();
            var tail = await db.EvidenceTail.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
            if (tail == null || tail.LastId <= 0) return 0;
            var row = await db.Evidence.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tail.LastId, ct);
            var newest = await db.Evidence.AsNoTracking().MaxAsync(x => (long?)x.Id, ct) ?? 0;
            if (row == null || row.Hash != tail.LastHash || row.Hash != ComputeHash(row) || newest != tail.LastId) return 0;   // the tail and the log disagree: write nothing

            long moved = 0;
            if (cp.State == CheckpointFileState.Ok && cp.Data!.Failure == null && cp.Data.Id < tail.LastId)
            {
                var anchorHash = cp.Data.Id == 0 ? "" : await db.Evidence.AsNoTracking().Where(x => x.Id == cp.Data.Id).Select(x => x.Hash).FirstOrDefaultAsync(ct);
                if (anchorHash == cp.Data.Hash)
                {
                    var prev = anchorHash; var expected = cp.Data.Id + 1; var ok = true;
                    await foreach (var r in db.Evidence.AsNoTracking().Where(x => x.Id > cp.Data.Id).OrderBy(x => x.Id).AsAsyncEnumerable().WithCancellation(ct))
                    {
                        if (r.Id != expected || r.PrevHash != prev || r.Hash != ComputeHash(r)) { ok = false; break; }
                        prev = r.Hash; expected++;
                    }
                    if (ok && prev == tail.LastHash)
                    {
                        _checkpoint.Write(cp.Data with { Id = tail.LastId, Hash = tail.LastHash, Count = tail.LastId, At = DateTime.UtcNow });
                        moved += tail.LastId - cp.Data.Id;
                    }
                }
            }
            if (hw.State is HighWaterState.Ok or HighWaterState.Missing && cp.State == CheckpointFileState.Ok && (hw.State == HighWaterState.Missing || hw.Id < tail.LastId))
            {
                _checkpoint.WriteHighWater(tail.LastId);
                moved = Math.Max(moved, 1);
            }
            return moved;
        }
        finally { _lock.Release(); }
    }

    private sealed class TailProbe
    {
        public long? TailId { get; set; }
        public string? TailHash { get; set; }
        public long? Newest { get; set; }
        public string? HashAtTail { get; set; }
    }

    private static async Task<long> SchemaVersionAsync(AutonomixDb db, CancellationToken ct)
    {
        try { return (await db.Database.SqlQuery<long>($"SELECT user_version AS Value FROM pragma_user_version").ToListAsync(ct)).Single(); }
        catch (Exception e) when (e is not OperationCanceledException) { return SchemaVersion.Current; }
    }

    private static string MismatchReason(string? stored) => stored == null
        ? "the log has no record with the checkpoint's id (the newest records were removed)"
        : "the record at the checkpoint's id has a different hash (it was rewritten, or the log was replaced)";

    public static string ComputeHash(EvidenceRecord r)
    {
        var canonical = string.Join('\n', r.Id.ToString(), r.TaskId ?? "", r.Kind.ToString(), r.Type,
            r.At.Ticks.ToString(), r.DataJson, r.PrevHash);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>Walks the whole log and compares it with the checkpoint. Reads only: it creates, changes and latches nothing.</summary>
    public async Task<ChainCheck> VerifyChainAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var walk = await WalkAsync(db, ct);
        var cp = await CompareWithCheckpointAsync(db, ct);
        var ok = walk.Problems.Count == 0 && cp.Ok;
        var reason = walk.Problems.Count > 0 ? walk.Problems[0].Reason : cp.Ok ? null : cp.Message;
        return new ChainCheck(ok, walk.Records, walk.Problems.Count > 0 ? walk.Problems[0].Id : null, reason, cp, walk.Problems,
            walk.Problems.Count > 0 ? walk.LaterConsistent : null);
    }

    /// <summary>The chain walk alone, then the log against an exported checkpoint instead of the local one. Reads only.</summary>
    public async Task<ChainCheck> VerifyAgainstExportAsync(CheckpointData export, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var walk = await WalkAsync(db, ct);
        CheckpointCheck cp;
        if (export.Id == 0) cp = new("ok", "the export was taken of an empty log");
        else
        {
            var stored = await db.Evidence.AsNoTracking().Where(x => x.Id == export.Id).Select(x => x.Hash).FirstOrDefaultAsync(ct);
            cp = stored == export.Hash
                ? new("ok", $"the log still holds record #{export.Id} exactly as it was exported", export.Id, export.Count, export.At)
                : new("failed", stored == null
                    ? $"the log has no record #{export.Id}, which the export has: records were removed, or this is a different log"
                    : $"record #{export.Id} differs from the export: it was rewritten, or this is a different log", export.Id, export.Count, export.At);
        }
        var ok = walk.Problems.Count == 0 && cp.Ok;
        return new ChainCheck(ok, walk.Records, walk.Problems.Count > 0 ? walk.Problems[0].Id : null,
            walk.Problems.Count > 0 ? walk.Problems[0].Reason : cp.Ok ? null : cp.Message, cp, walk.Problems, walk.Problems.Count > 0 ? walk.LaterConsistent : null);
    }

    private sealed record Walk(long Records, List<ChainProblem> Problems, bool LaterConsistent);

    private const int MaxProblems = 50;

    private static async Task<Walk> WalkAsync(AutonomixDb db, CancellationToken ct)
    {
        string prev = "";
        long expectedId = 1, count = 0;
        var problems = new List<ChainProblem>();
        var seenProblem = false;
        var laterConsistent = true;
        await foreach (var r in db.Evidence.AsNoTracking().OrderBy(x => x.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            var thisProblem = false;
            // A gap is reported and the walk goes on from this record: what comes after is checked too.
            if (r.Id != expectedId) { Add(problems, r.Id, $"gap or reorder: expected id {expectedId}"); thisProblem = true; }
            var broken = false;
            if (r.PrevHash != prev) { Add(problems, r.Id, "previous hash does not match"); broken = true; }
            if (r.Hash != ComputeHash(r)) { Add(problems, r.Id, "record content does not match its hash"); broken = true; }
            if (seenProblem && broken) laterConsistent = false;
            if (broken || thisProblem) seenProblem = true;
            prev = r.Hash;
            expectedId = r.Id + 1;
        }
        return new Walk(count, problems, laterConsistent);

        static void Add(List<ChainProblem> l, long id, string reason) { if (l.Count < MaxProblems) l.Add(new ChainProblem(id, reason)); }
    }

    private async Task<CheckpointCheck> CompareWithCheckpointAsync(AutonomixDb db, CancellationToken ct)
    {
        var hwBefore = _checkpoint.ReadHighWater();   // before the log is read, see below
        var read = _checkpoint.Read();
        long version;
        try { version = (await db.Database.SqlQuery<long>($"SELECT user_version AS Value FROM pragma_user_version").ToListAsync(ct)).Single(); }
        catch (Exception) { version = SchemaVersion.Current; }

        switch (read.State)
        {
            case CheckpointFileState.Missing:
                return version >= 2
                    ? new("missing", "The evidence checkpoint file is missing, so the end of the log cannot be checked. It was deleted or moved. It is not recreated automatically.")
                    : new("none", "This database has not been upgraded to the version that keeps a checkpoint.");
            case CheckpointFileState.Unreadable:
                return new("unreadable", $"The evidence checkpoint file cannot be read ({read.Error}), so the end of the log cannot be checked. It is left as it is.");
        }

        var cp = read.Data!;
        if (cp.Failure is { } f)
            return new("failed", $"The evidence log does not match its checkpoint: {f.Reason}. Expected record #{f.ExpectedId} with hash {Short(f.ExpectedHash)}; found {Short(f.Found)}. First seen {f.FirstSeen:u}. {Causes}", cp.Id, cp.Count, cp.At);

        if (cp.Id > 0)
        {
            var stored = await db.Evidence.AsNoTracking().Where(x => x.Id == cp.Id).Select(x => x.Hash).FirstOrDefaultAsync(ct);
            if (stored != cp.Hash)
                return new("failed", $"The evidence log does not match its checkpoint: {MismatchReason(stored)}. Expected record #{cp.Id} with hash {Short(cp.Hash)}; found {Short(stored ?? "(no such record)")}. {Causes}", cp.Id, cp.Count, cp.At);
        }
        // The database's own tail (EvidenceTail), checked against the log in ONE statement, so both come from the same snapshot of the database. The files
        // were read before, so they can only be older than what is read here, never newer: a file ahead of the tail is a database that went back.
        // Version 3 and later only. Read-only.
        long behindBy = 0;
        if (version >= 3)
        {
            TailProbe? t;
            try
            {
                t = (await db.Database.SqlQuery<TailProbe>($"""
                    SELECT t.LastId AS TailId, t.LastHash AS TailHash, (SELECT MAX(Id) FROM Evidence) AS Newest, (SELECT Hash FROM Evidence WHERE Id = t.LastId) AS HashAtTail
                    FROM EvidenceTail t WHERE t.Id = 1
                    """).ToListAsync(ct)).SingleOrDefault();
            }
            catch (Exception e) when (e is InvalidCastException or Microsoft.Data.Sqlite.SqliteException)
            {
                return new("failed", $"The evidence tail in the database cannot be read ({e.Message}), so the end of the log cannot be checked. It is left as it is. {Causes}", cp.Id, cp.Count, cp.At);
            }
            if (t == null || t.TailId == null)
                return new("failed", $"The evidence tail row is missing from the database, so the end of the log cannot be checked: it was deleted. It is not recreated automatically. {Causes}", cp.Id, cp.Count, cp.At);
            var newestRow = t.Newest ?? 0;
            if (newestRow < t.TailId)
                return new("failed", $"The evidence log ends at record #{newestRow}, but the database's tail says record #{t.TailId} was stored: the newest records were removed. {Causes}", cp.Id, cp.Count, cp.At);
            if (newestRow > t.TailId)
                return new("failed", $"The evidence log holds records up to #{newestRow}, but the database's tail says #{t.TailId} was the last one stored: records were added outside the app. {Causes}", cp.Id, cp.Count, cp.At);
            if (t.TailId > 0 && t.HashAtTail != t.TailHash)
                return new("failed", $"Record #{t.TailId} differs from what the database's tail recorded when it was stored (it was rewritten). {Causes}", cp.Id, cp.Count, cp.At);
            if (cp.Id > t.TailId)
                return new("failed", $"The checkpoint names record #{cp.Id}, above the database's tail #{t.TailId}: the database went back to an older state. {Causes}", cp.Id, cp.Count, cp.At);
            if (hwBefore.State == HighWaterState.Ok && hwBefore.Id > t.TailId)
                return new("failed", $"{HighWaterFile.Name} names record #{hwBefore.Id}, above the database's tail #{t.TailId}: the database went back to an older state. {Causes}", cp.Id, cp.Count, cp.At);
            behindBy = t.TailId.Value - cp.Id;
        }
        // The high-water file follows the log (written after each commit), so a readable id above the log's newest id means rows were removed that the
        // checkpoint may not name (it can be one behind after a failed write). Read the file first, then the log: a record committed in between
        // only makes the log newer, never the file. Read-only: nothing is written, latched or repaired.
        if (hwBefore.State == HighWaterState.Ok)
        {
            var newest = await db.Evidence.AsNoTracking().MaxAsync(x => (long?)x.Id, ct) ?? 0;
            if (hwBefore.Id > newest)
                return new("failed", $"The evidence log ends at record #{newest}, but {HighWaterFile.Name} says records up to #{hwBefore.Id} were issued: the newest records were removed (or an older database copy was restored without moving {HighWaterFile.Name} aside). {Causes}", cp.Id, cp.Count, cp.At);
        }
        if (_checkpoint.WriteFailed is { } wf)
            return new("writeFailed", $"The checkpoint could not be written the last time ({wf}). The record was stored; the checkpoint is behind the log, which is allowed. It catches up on the next write.", cp.Id, cp.Count, cp.At);
        if (behindBy > 0)
            return new("behind", $"The checkpoint is {behindBy} record(s) behind the database's tail: the app stopped between a commit and the checkpoint write. The records are stored and covered by the tail. The checkpoint catches up at the next start or write; it is never moved back.", cp.Id, cp.Count, cp.At);
        if (cp.Baseline)
            return new("baseline", "The log matches its checkpoint. The checkpoint was first taken when this database was upgraded, so records removed before then cannot be ruled out.", cp.Id, cp.Count, cp.At);
        return new("ok", "The log matches its checkpoint.", cp.Id, cp.Count, cp.At);
    }

    private const string Causes = "Records were removed or rewritten, or the database was replaced. A power loss on a disk that reordered writes can look the same, because the checkpoint is written after the database commit.";

    private static string Short(string h) => h.Length > 12 ? h[..12] + "…" : h;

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
