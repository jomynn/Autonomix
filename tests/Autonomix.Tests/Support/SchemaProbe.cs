using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Autonomix.Tests.Support;

/// <summary>Reads a database file the way a stranger would: read-only, no pooling, nothing written.</summary>
public static class SchemaProbe
{
    public static string LegacyFixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-1ad066d.db");

    /// <summary>A data folder holding a copy of the database the 1ad066d build wrote.</summary>
    public static string NewDataDirWithLegacy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.Copy(LegacyFixture, Path.Combine(dir, "autonomix.db"));
        return dir;
    }

    public static SqliteConnection Open(string file)
    {
        var c = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
        c.Open();
        return c;
    }

    public static long UserVersion(string file)
    {
        using var c = Open(file);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)cmd.ExecuteScalar()!;
    }

    public static string Sha(string file) => File.Exists(file) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) : "(absent)";

    public static List<string> Tables(string file)
    {
        using var c = Open(file);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var r = cmd.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }

    /// <summary>Every row of every table as text, keyed by table. Blobs as hex.</summary>
    public static Dictionary<string, HashSet<string>> Rows(string file)
    {
        var result = new Dictionary<string, HashSet<string>>();
        using var c = Open(file);
        foreach (var t in Tables(file))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\"";
            using var r = cmd.ExecuteReader();
            var set = new HashSet<string>();
            while (r.Read())
            {
                var sb = new StringBuilder();
                for (var i = 0; i < r.FieldCount; i++)
                    sb.Append(r.GetName(i)).Append('=').Append(r.IsDBNull(i) ? "<null>" : r.GetValue(i) is byte[] b ? "x" + Convert.ToHexString(b) : r.GetValue(i)).Append('|');
                set.Add(sb.ToString());
            }
            result[t] = set;
        }
        return result;
    }

    /// <summary>Tables with their columns (name, type, not null, key) and every index definition, sorted. What drift would change.</summary>
    public static List<string> Schema(string file)
    {
        var l = new List<string>();
        using var c = Open(file);
        foreach (var t in Tables(file))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT name, type, \"notnull\", pk FROM pragma_table_info('{t}') ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) l.Add($"{t}.{r.GetString(0)} {r.GetString(1)} notnull={r.GetInt32(2)} pk={r.GetInt32(3)}");
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND sql IS NOT NULL ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) l.Add(r.GetString(0));
        }
        return l;
    }

    /// <summary>Makes a database in WAL mode whose newest write, here the version, is still in the -wal file, as after a kill.</summary>
    public static (SqliteConnection Open, string Dir) WalDatabaseWithVersionOnlyInTheWal(long version)
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "autonomix.db");
        var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        foreach (var sql in new[] { "PRAGMA journal_mode=WAL", "PRAGMA wal_autocheckpoint=0", "CREATE TABLE \"FromTheFuture\" (\"Id\" TEXT NOT NULL PRIMARY KEY, \"Extra\" TEXT)", $"PRAGMA user_version={version}" })
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
        }
        return (c, dir);
    }
}
