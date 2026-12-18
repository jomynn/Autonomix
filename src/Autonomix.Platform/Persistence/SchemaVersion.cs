using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Autonomix.Platform.Persistence;

/// <summary>The database was written by a newer build than this one. Nothing was changed.</summary>
public sealed class SchemaTooNewException(string file, long found, int supported) : Exception(
    $"The database {file} has schema version {found}, but this build only understands up to version {supported}. " +
    "It was written by a newer build and is not opened, so nothing in it was changed. Start the newer build, or restore a copy made by this one.")
{
    public const int ExitCode = 4;
}

/// <summary>One numbered upgrade. It runs inside a transaction that also sets the version, so it either happens whole or not at all.</summary>
public sealed record SchemaStep(int To, string Name, Action<DbConnection, DbTransaction> Apply);

public static class SchemaVersion
{
    /// <summary>The version this build writes and understands. A database without one is the legacy version, 0.</summary>
    public const int Current = 3;

    /// <summary>
    /// A read-only connection that does not pool. Never immutable: the commands that use it run beside the live app, and "no -wal file
    /// right now" does not mean nobody will write a moment later. An immutable reader then reads a file that is changing under it and
    /// reports a healthy database as malformed. SQLite may create an empty -wal or a -shm file when this opens a WAL database; that is fine.
    /// </summary>
    public static string ReadOnlyConnectionString(string file) => $"Data Source={file};Mode=ReadOnly;Pooling=False";

    /// <summary>
    /// What a stranger would see: the stored version and the number of tables. It goes through SQLite, read-only and without pooling.
    /// The version is a header field and after a kill it can still be only in the -wal file, so the bytes of the file say nothing and
    /// neither would an immutable open; only SQLite reading the file together with its -wal does. A missing file is version 0 with no tables.
    /// </summary>
    public static (long Version, int Tables) Inspect(string file)
    {
        if (!File.Exists(file)) return (0, 0);
        using var c = new SqliteConnection(ReadOnlyConnectionString(file));
        c.Open();
        using var v = c.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        var version = (long)v.ExecuteScalar()!;
        using var t = c.CreateCommand();
        t.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
        return (version, (int)(long)t.ExecuteScalar()!);
    }
}

/// <summary>
/// The upgrade steps, oldest first. Each is written against a frozen description of the schema it starts from, kept in the repository,
/// never against the model as it is today: the model changes with every release and an old step must keep meaning what it meant.
/// </summary>
public static class SchemaSteps
{
    public static readonly IReadOnlyList<SchemaStep> All =
    [
        new(1, "legacy to version 1: add what the version 1 schema has and the database lacks", FrozenSchema.ApplyV1),
        new(2, "version 2: evidence checkpoint baseline", Autonomix.Platform.Evidence.CheckpointBaseline.Apply),
        new(3, "version 3: evidence tail in the database, written with every record", Autonomix.Platform.Evidence.EvidenceTailBaseline.Apply),
    ];
}

/// <summary>The version 1 schema, as the 1ad066d build wrote it (Persistence/Schema/v1.json).</summary>
public static class FrozenSchema
{
    private sealed record Column(string Name, string Type, bool NotNull, string? Default, int Pk);
    private sealed record Table(string Name, string CreateSql, List<Column> Columns, List<string> Indexes);
    private sealed record Doc(int Version, List<Table> Tables);

    private static readonly Lazy<Doc> V1 = new(() =>
    {
        using var s = typeof(FrozenSchema).Assembly.GetManifestResourceStream("Autonomix.Schema.v1.json")
            ?? throw new InvalidOperationException("The frozen version 1 schema is missing from the build.");
        return JsonSerializer.Deserialize<Doc>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });

    /// <summary>
    /// Creates the tables the database lacks, with their indexes, and adds the optional columns its tables lack. Nothing is dropped,
    /// renamed or rewritten. A required column that is missing cannot be added and stops the upgrade.
    /// </summary>
    public static void ApplyV1(DbConnection conn, DbTransaction tx)
    {
        var have = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Query(conn, tx, "SELECT name FROM sqlite_master WHERE type = 'table'")) have[name] = [];
        foreach (var t in have.Keys.ToList())
            foreach (var col in Query(conn, tx, $"SELECT name FROM pragma_table_info('{t.Replace("'", "''")}')")) have[t].Add(col);

        foreach (var t in V1.Value.Tables)
        {
            if (!have.TryGetValue(t.Name, out var cols))
            {
                // A table is created together with its indexes, in this one transaction, so none is ever left without them.
                Run(conn, tx, t.CreateSql);
                foreach (var ix in t.Indexes) Run(conn, tx, ix);
                continue;
            }
            foreach (var col in t.Columns.Where(c => !cols.Contains(c.Name)))
            {
                if (col.NotNull && col.Default == null)
                    throw new InvalidOperationException($"The database is from an older version and lacks the required column {t.Name}.{col.Name}. Autonomix cannot add it without losing data; restore a copy or ask for help.");
                Run(conn, tx, $"ALTER TABLE \"{t.Name}\" ADD COLUMN \"{col.Name}\" {col.Type} NULL");
            }
        }
    }

    private static void Run(DbConnection conn, DbTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static List<string> Query(DbConnection conn, DbTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }
}
