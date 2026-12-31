using System.Data.Common;

namespace Autonomix.Platform.Evidence;

/// <summary>
/// Schema step 2 to 3 (a new numbered step; steps 1 and 2 are untouched). Creates <c>EvidenceTail</c> and gives it its first row, in the one
/// transaction that also sets the version, so a kill leaves either the old database or the new one.
///
/// The first row is the end of the log as it is NOW. It is never made to look better than the folder says: if <c>evidence.highwater</c> or a
/// readable <c>evidence.checkpoint</c> names an id above the newest record (records were removed before this upgrade), the tail takes that id and
/// the checkpoint's hash, so the check keeps failing instead of the upgrade quietly accepting the shorter log. A tail that names a record the log
/// does not have is exactly how a removed record shows.
/// </summary>
public static class EvidenceTailBaseline
{
    // Frozen text: the same table the model creates for a new database (a test compares an upgraded database with a new one).
    public const string CreateSql = "CREATE TABLE \"EvidenceTail\" (\n    \"Id\" INTEGER NOT NULL CONSTRAINT \"PK_EvidenceTail\" PRIMARY KEY,\n    \"LastId\" INTEGER NOT NULL,\n    \"LastHash\" TEXT NOT NULL\n)";

    public static void Apply(DbConnection conn, DbTransaction tx)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(conn.DataSource))!;
        // Created only if it is not there, and an existing row is never replaced: a database that already has the table (a copy of a newer one, or
        // an older one made from the current model) keeps its tail exactly as it is.
        if (!Exists(conn, tx, "EvidenceTail")) Run(conn, tx, CreateSql);
        if (Scalar(conn, tx, "SELECT count(*) FROM \"EvidenceTail\"") > 0) return;

        var (id, hash) = Head(conn, tx);
        var hw = HighWaterFile.Read(HighWaterFile.PathIn(dir));
        var cp = CheckpointFile.Read(CheckpointFile.PathIn(dir));
        var lastId = id; var lastHash = hash;
        if (hw.State == HighWaterState.Ok && hw.Id > lastId) { lastId = hw.Id; lastHash = "(records removed before the upgrade)"; }
        if (cp.State == CheckpointFileState.Ok && cp.Data!.Id > lastId) { lastId = cp.Data.Id; lastHash = cp.Data.Hash; }
        else if (cp.State == CheckpointFileState.Ok && cp.Data!.Id == lastId && lastId > id) lastHash = cp.Data.Hash;

        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO \"EvidenceTail\" (\"Id\", \"LastId\", \"LastHash\") VALUES (1, $id, $hash)";
        var p1 = ins.CreateParameter(); p1.ParameterName = "$id"; p1.Value = lastId; ins.Parameters.Add(p1);
        var p2 = ins.CreateParameter(); p2.ParameterName = "$hash"; p2.Value = lastHash; ins.Parameters.Add(p2);
        ins.ExecuteNonQuery();
    }

    private static (long Id, string Hash) Head(DbConnection c, DbTransaction t)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t;
        cmd.CommandText = "SELECT \"Id\", \"Hash\" FROM \"Evidence\" ORDER BY \"Id\" DESC LIMIT 1";
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (0, "");
        // read around the BLOB guard: a BLOB id or hash cannot be the end of the log, so the step fails and changes nothing
        if (r.GetFieldType(0) == typeof(byte[]) || r.GetFieldType(1) == typeof(byte[]))
            throw new InvalidCastException("the newest evidence record holds a BLOB where its id or hash belongs, so no tail can be taken of the log");
        return (r.GetInt64(0), r.GetString(1));
    }

    private static bool Exists(DbConnection c, DbTransaction t, string table) =>
        Scalar(c, t, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'") > 0;

    private static long Scalar(DbConnection c, DbTransaction t, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t; cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Run(DbConnection c, DbTransaction t, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = t; cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
}
