using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Autonomix.Platform.Persistence;

/// <summary>Entity types that other modules (for example the developer plane) add to the shared model.</summary>
public sealed class ModelRegistry
{
    private readonly List<Type> _types = new();
    public IReadOnlyList<Type> Types => _types;

    public ModelRegistry AddAssembly(System.Reflection.Assembly assembly)
    {
        foreach (var t in assembly.GetTypes())
            if (!t.IsAbstract && typeof(IEntity).IsAssignableFrom(t) && !_types.Contains(t))
                _types.Add(t);
        return this;
    }
}

/// <summary>EF caches one model per context type by default. The model depends on which modules registered entities, so key it on them.</summary>
public sealed class RegistryModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
    {
        var types = context is AutonomixDb db ? string.Join("|", db.RegisteredTypeNames) : "";
        return (context.GetType(), types, designTime);
    }
}

public sealed class UtcDateTimeConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>
{
    public UtcDateTimeConverter() : base(v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc)) { }
}

public sealed class NullableUtcDateTimeConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>
{
    public NullableUtcDateTimeConverter() : base(
        v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v) { }
}

public sealed class AutonomixDb : DbContext
{
    private readonly ModelRegistry _registry;

    public AutonomixDb(DbContextOptions<AutonomixDb> options, ModelRegistry registry) : base(options)
    {
        _registry = registry;
    }

    internal IEnumerable<string> RegisteredTypeNames => _registry.Types.Select(t => t.FullName ?? t.Name).OrderBy(n => n, StringComparer.Ordinal);

    public DbSet<AgentProfile> Agents => Set<AgentProfile>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<AgentTask> Tasks => Set<AgentTask>();
    public DbSet<Approval> Approvals => Set<Approval>();
    public DbSet<EvidenceRecord> Evidence => Set<EvidenceRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        foreach (var t in _registry.Types) b.Entity(t);

        foreach (var property in b.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
            if (property.PropertyInfo?.GetCustomAttributes(typeof(StrictTextAttribute), false).FirstOrDefault() is StrictTextAttribute strict)
                property.SetValueConverter((Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter)Activator.CreateInstance(
                    typeof(StrictTextConverter<>).MakeGenericType(property.ClrType), strict.Fallback)!);

        b.Entity<EvidenceRecord>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.TaskId);
        });
        b.Entity<Message>().HasIndex(x => new { x.SessionId, x.Id });
        b.Entity<AgentTask>().HasIndex(x => x.Status);
        b.Entity<AgentTask>().HasIndex(x => x.SessionId);
        b.Entity<Approval>().HasIndex(x => x.Status);
        b.Entity<AgentProfile>().HasIndex(x => x.Name).IsUnique();
        b.Entity<AccessTokens.AccessToken>().HasIndex(x => x.Hash).IsUnique();
        b.Entity<Kickoff.DocReviewDocument>().HasIndex(x => new { x.ReviewId, x.Name, x.Version }).IsUnique();
        b.Entity<Kickoff.DocReviewQuestion>().HasIndex(x => new { x.ReviewId, x.Round });
        b.Entity<Kickoff.DocReviewStep>().HasIndex(x => x.ReviewId);
        b.Entity<Gateway.PublishedAgent>().HasIndex(x => x.ToolName).IsUnique();
        b.Entity<Wiki.WikiPage>().HasIndex(x => new { x.AgentId, x.Path }).IsUnique();
        b.Entity<Wiki.WikiRevision>().HasIndex(x => new { x.PageId, x.Version });
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        // Enums are stored as text so the database is readable without the code.
        c.Properties<Enum>().HaveConversion<string>();

        // Every timestamp in this system is UTC. SQLite hands dates back with an unspecified kind, which the API would serialise without
        // a "Z" and a browser would then read as local time. Mark them UTC on the way in and out. The stored text, and so every evidence
        // hash (which uses ticks), is unchanged.
        c.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        c.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }
}

public static class DbBootstrap
{
    /// <summary>
    /// Creates the schema if missing and switches SQLite to WAL. There are no migrations in the MVP, but a database made by an earlier
    /// version is upgraded in one narrow way: columns the model has and the table lacks are ADDED (nullable columns only).
    /// Nothing is dropped, renamed, rewritten or deleted. A consistent copy of the database is made first.
    /// </summary>
    public static async Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        await AddMissingTablesAsync(db, ct);
        await AddMissingColumnsAsync(db, ct);
    }

    /// <summary>Creates tables (and their indexes) that the model has and an older database lacks. Existing tables are never touched.</summary>
    public static async Task<List<string>> AddMissingTablesAsync(AutonomixDb db, CancellationToken ct = default)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) have.Add(r.GetString(0));
        }
        var missing = db.Model.GetEntityTypes().Select(e => e.GetTableName()).Where(t => t != null && !have.Contains(t!)).Select(t => t!).Distinct().ToList();
        if (missing.Count == 0) return [];

        await BackupAsync(conn, ct);
        var script = db.Database.GenerateCreateScript();
        // All or nothing: a table left without its indexes would be taken as present at the next start and never get them.
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(script, ";\\s*\\r?\\n"))
        {
            var stmt = raw.Trim();
            if (!stmt.StartsWith("CREATE ", StringComparison.OrdinalIgnoreCase)) continue;
            var isTable = stmt.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase);
            var m = isTable
                ? System.Text.RegularExpressions.Regex.Match(stmt, "^CREATE TABLE (?:IF NOT EXISTS )?\"([^\"]+)\"")
                : System.Text.RegularExpressions.Regex.Match(stmt, "^CREATE (?:UNIQUE )?INDEX (?:IF NOT EXISTS )?\"[^\"]+\" ON \"([^\"]+)\"");
            if (!m.Success || !missing.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase)) continue;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = stmt;
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return missing;
    }

    private static async Task BackupAsync(System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        var file = conn.DataSource;
        if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
        var bak = $"{file}.before-upgrade-{DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture)}";
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"VACUUM INTO '{bak.Replace("'", "''")}'";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<List<string>> AddMissingColumnsAsync(AutonomixDb db, CancellationToken ct = default)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);

        var missing = new List<(string Table, string Column, string Type)>();
        foreach (var et in db.Model.GetEntityTypes())
        {
            var table = et.GetTableName();
            if (table == null) continue;
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) have.Add(r.GetString(1));
            }
            foreach (var prop in et.GetProperties())
            {
                var col = prop.GetColumnName();
                if (have.Contains(col)) continue;
                if (!prop.IsNullable)
                    throw new InvalidOperationException($"The database is from an older version and lacks the required column {table}.{col}. Automatic upgrade only adds optional columns; keep a copy of data/autonomix.db and start with a new data folder.");
                missing.Add((table, col, prop.GetColumnType()));
            }
        }
        if (missing.Count == 0) return [];

        await BackupAsync(conn, ct);
        foreach (var (table, col, type) in missing)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{col}\" {type} NULL";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return missing.Select(m => $"{m.Table}.{m.Column}").ToList();
    }
}
