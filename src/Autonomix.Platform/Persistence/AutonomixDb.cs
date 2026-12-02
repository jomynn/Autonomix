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
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        // Enums are stored as text so the database is readable without the code.
        c.Properties<Enum>().HaveConversion<string>();
    }
}

public static class DbBootstrap
{
    /// <summary>Creates the schema if missing and switches SQLite to WAL. No migrations in the MVP: see docs.</summary>
    public static async Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }
}
