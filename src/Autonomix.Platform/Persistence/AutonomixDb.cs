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
    /// Opens the database for use. Order matters. First the stored version is read, through SQLite, read-only, before anything is
    /// created or changed and before the journal mode is touched: a database from a newer build is refused and left byte for byte as it
    /// was. A new database is created from the model and stamped with the current version. A database at an older version (a database
    /// with no version is the legacy version, 0) goes through the numbered steps, oldest first. A copy is made before each step, and
    /// the step and the new version are written in one transaction, so a step that fails changes nothing. A database already at the
    /// current version is not "repaired": an unexpected shape there is a defect to look at, not something to fix by guessing.
    /// </summary>
    public static Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, CancellationToken ct = default) =>
        EnsureCreatedAsync(factory, SchemaSteps.All, ct);

    public static async Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, IReadOnlyList<SchemaStep> steps, CancellationToken ct = default)
    {
        var current = steps.Count == 0 ? 0 : steps.Max(s => s.To);
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = db.Database.GetDbConnection();
        var file = conn.DataSource;

        var (found, tables) = SchemaVersion.Inspect(file);
        if (found > current) throw new SchemaTooNewException(file, found, current);

        if (tables == 0)
        {
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            await db.Database.ExecuteSqlRawAsync($"PRAGMA user_version = {current};", ct);
            return;
        }

        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        foreach (var step in steps.Where(s => s.To > found).OrderBy(s => s.To))
        {
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await BackupAsync(conn, ct);   // VACUUM cannot run inside a transaction
            await using var tx = await conn.BeginTransactionAsync(ct);
            try
            {
                step.Apply(conn, tx);
                await using var stamp = conn.CreateCommand();
                stamp.Transaction = tx;
                stamp.CommandText = $"PRAGMA user_version = {step.To}";
                await stamp.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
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
}
