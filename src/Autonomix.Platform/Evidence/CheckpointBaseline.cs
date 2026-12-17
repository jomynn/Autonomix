using System.Data.Common;

namespace Autonomix.Platform.Evidence;

/// <summary>
/// Schema step 1 to 2. Takes the first checkpoint of an existing database, once, at startup under the instance lock: the file is written
/// first, then the version is set. If the process dies between the two, the next start finds the checkpoint and the old version: it
/// compares the log with that checkpoint and never replaces it. A checkpoint file that cannot be read is left exactly as it is.
/// </summary>
public static class CheckpointBaseline
{
    public static void Apply(DbConnection conn, DbTransaction tx)
    {
        var path = CheckpointFile.PathIn(Path.GetDirectoryName(Path.GetFullPath(conn.DataSource))!);
        var existing = CheckpointFile.Read(path);

        if (existing.State == CheckpointFileState.Unreadable) return;   // never replaced; the check reports it

        if (existing.State == CheckpointFileState.Ok)
        {
            var cp = existing.Data!;
            if (cp.Failure != null || cp.Id == 0) return;
            var stored = HashAt(conn, tx, cp.Id);
            if (stored == cp.Hash) return;
            // The log does not match the checkpoint found: keep it, and latch the failure so it survives.
            var reason = stored == null ? "the log has no record with the checkpoint's id (the newest records were removed)" : "the record at the checkpoint's id has a different hash (it was rewritten, or the log was replaced)";
            CheckpointFile.Write(path, cp with { Failure = new CheckpointFailure(cp.Id, cp.Hash, stored ?? "(no such record)", reason, DateTime.UtcNow, Math.Max(cp.Id, HeadId(conn, tx))) }, flush: true);
            return;
        }

        var (id, hash) = Head(conn, tx);
        var count = Count(conn, tx);
        CheckpointFile.Write(path, CheckpointFile.New(id, hash, count, baseline: count > 0, note: count > 0 ? CheckpointFile.BaselineNote : null), flush: true);
    }

    /// <summary>The first checkpoint of a new database: an empty log. An existing file is left alone, so a database that went missing next to a checkpoint is not made to look new.</summary>
    public static void ForNewDatabase(string dataDir)
    {
        var path = CheckpointFile.PathIn(dataDir);
        if (CheckpointFile.Read(path).State != CheckpointFileState.Missing) return;
        CheckpointFile.Write(path, CheckpointFile.New(0, "", 0, baseline: false, note: null), flush: true);
    }

    private static (long Id, string Hash) Head(DbConnection c, DbTransaction t)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t;
        cmd.CommandText = "SELECT \"Id\", \"Hash\" FROM \"Evidence\" ORDER BY \"Id\" DESC LIMIT 1";
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (0, "");
        // This read goes straight to the driver, around the BLOB guard, which would read a BLOB as its bytes spelled out. The newest
        // record holding one cannot be the end of the log: refuse, so the step fails and changes nothing (the database is not upgraded).
        if (r.GetFieldType(0) == typeof(byte[]) || r.GetFieldType(1) == typeof(byte[]))
            throw new InvalidCastException("the newest evidence record holds a BLOB where its id or hash belongs, so no checkpoint can be taken of the log");
        return (r.GetInt64(0), r.GetString(1));
    }

    private static long HeadId(DbConnection c, DbTransaction t) => Head(c, t).Id;

    private static long Count(DbConnection c, DbTransaction t)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t;
        cmd.CommandText = "SELECT count(*) FROM \"Evidence\"";
        return (long)cmd.ExecuteScalar()!;
    }

    private static string? HashAt(DbConnection c, DbTransaction t, long id)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t;
        cmd.CommandText = "SELECT \"Hash\" FROM \"Evidence\" WHERE \"Id\" = $id";
        var p = cmd.CreateParameter(); p.ParameterName = "$id"; p.Value = id; cmd.Parameters.Add(p);
        return cmd.ExecuteScalar() as string;
    }
}
