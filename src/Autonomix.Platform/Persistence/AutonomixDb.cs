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
    public DbSet<EvidenceTail> EvidenceTail => Set<EvidenceTail>();

    /// <summary>
    /// Every save made while serving an access-token request passes its commit section: a request that was cut (token revoked or expired) saves nothing,
    /// and a save already running finishes before the revocation is acknowledged. Saves outside such a request (the Owner, background runs) are untouched.
    /// Closing what a request already started is done outside it on purpose (<see cref="AccessTokens.LiveRequests.OutsideAsync{T}"/>).
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var live = AccessTokens.LiveRequests.Current;
        if (live == null) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await live.EnterCommitAsync(cancellationToken);
        try { return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
        finally { live.ExitCommit(); }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var live = AccessTokens.LiveRequests.Current;
        if (live == null) return base.SaveChanges(acceptAllChangesOnSuccess);
        live.EnterCommit();
        try { return base.SaveChanges(acceptAllChangesOnSuccess); }
        finally { live.ExitCommit(); }
    }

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
        b.Entity<EvidenceTail>().Property(x => x.Id).ValueGeneratedNever();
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

/// <summary>An upgrade step failed. The database was left at the version before it.</summary>
public sealed class SchemaUpgradeException(string message, Exception inner) : Exception(message, inner)
{
    public const int ExitCode = 5;
}

/// <summary>Points where a test can stop the work, as a kill would. Never set in production.</summary>
public sealed record UpgradeOptions
{
    /// <summary>Called with the finished temporary copy, before it is renamed to its real name.</summary>
    public Action<string>? BeforeBackupRename { get; init; }
    /// <summary>Called inside the transaction that creates a new database, after the tables exist and before the version is set and committed.</summary>
    public Action? BeforeCreateCommit { get; init; }
}

public static class DbBootstrap
{
    /// <summary>
    /// Opens the database for use. Order matters. First the stored version is read, through SQLite, read-only, before anything is
    /// created or changed and before the journal mode is touched: a database from a newer build is refused and left byte for byte as it
    /// was. A new database is created from the model and stamped with the current version in ONE transaction, so a kill cannot leave
    /// tables without a version. A database at an older version (a database with no version is the legacy version, 0) goes through the
    /// numbered steps, oldest first. A copy is made before each step, and the step and the new version are written in one transaction,
    /// so a step that fails changes nothing and is reported as <see cref="SchemaUpgradeException"/>. A database already at the
    /// current version is not "repaired": an unexpected shape there is a defect to look at, not something to fix by guessing.
    /// </summary>
    public static Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, CancellationToken ct = default) =>
        EnsureCreatedAsync(factory, SchemaSteps.All, null, ct);

    public static Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, IReadOnlyList<SchemaStep> steps, CancellationToken ct = default) =>
        EnsureCreatedAsync(factory, steps, null, ct);

    public static async Task EnsureCreatedAsync(IDbContextFactory<AutonomixDb> factory, IReadOnlyList<SchemaStep> steps, UpgradeOptions? options, CancellationToken ct = default)
    {
        var current = steps.Count == 0 ? 0 : steps.Max(s => s.To);
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = db.Database.GetDbConnection();
        var file = conn.DataSource;

        var (found, tables) = SchemaVersion.Inspect(file);
        if (found > current) throw new SchemaTooNewException(file, found, current);
        // Before anything is created, copied or changed: a restored older copy next to the newer evidence.highwater must not be upgraded.
        if (tables > 0 && found < 3 && steps.Any(s => s.To == 3))
        {
            try { Autonomix.Platform.Evidence.CheckpointBaseline.RefuseIfHighWaterIsAhead(file); }
            catch (Autonomix.Platform.Evidence.HighWaterAheadException e)
            {
                throw new SchemaUpgradeException($"The upgrade of {file} was not started. {e.Message}", e);
            }
        }
        DeleteStalePartialCopies(file);

        if (tables == 0)
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);   // on an empty file: a kill after this leaves it empty, which is still "new"
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            try
            {
                foreach (var raw in System.Text.RegularExpressions.Regex.Split(db.Database.GenerateCreateScript(), ";\\s*\\r?\\n"))
                {
                    var stmt = raw.Trim().TrimEnd(';');
                    if (stmt.Length == 0) continue;
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = stmt;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await using (var tail = conn.CreateCommand())
                {
                    tail.Transaction = tx;
                    tail.CommandText = "INSERT INTO \"EvidenceTail\" (\"Id\", \"LastId\", \"LastHash\") VALUES (1, 0, '')";   // an empty log
                    await tail.ExecuteNonQueryAsync(ct);
                }
                Autonomix.Platform.Evidence.CheckpointBaseline.ForNewDatabase(Path.GetDirectoryName(Path.GetFullPath(file))!);   // the file first, then the version
                options?.BeforeCreateCommit?.Invoke();
                await using var stamp = conn.CreateCommand();
                stamp.Transaction = tx;
                stamp.CommandText = $"PRAGMA user_version = {current}";
                await stamp.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
            return;
        }

        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        foreach (var step in steps.Where(s => s.To > found).OrderBy(s => s.To))
        {
            var from = (int)SchemaVersion.Inspect(file).Version;
            string? attempt = null;
            try
            {
                if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
                attempt = await BackupAsync(conn, from, options, ct);   // VACUUM cannot run inside a transaction
                KeepEvidenceFilesBeside(file, attempt);                   // the checkpoint and high-water file that match this copy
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
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new SchemaUpgradeException(
                    $"The upgrade from schema version {from} to {step.To} failed: {e.Message} The database was left at version {from} and nothing was changed" +
                    (attempt == null ? "." : $"; the copy made before the step is {attempt}."), e);
            }
            // The step is done: its copy becomes a permanent one. A copy from a step that failed keeps the ".attempt" name and is replaced, never added to.
            var final = $"{file}.before-upgrade-v{from}-{DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture)}";
            File.Move(attempt, final);
            if (Directory.Exists(attempt + ".evidence")) Directory.Move(attempt + ".evidence", final + ".evidence");
        }
    }

    private static void DeleteStalePartialCopies(string file)
    {
        var dir = Path.GetDirectoryName(file);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        foreach (var f in Directory.GetFiles(dir, Path.GetFileName(file) + ".partial-*")) { try { File.Delete(f); } catch (IOException) { } }
    }

    /// <summary>
    /// Copies <c>evidence.checkpoint</c> and <c>evidence.highwater</c> (as they are, readable or not) into a folder next to the copy, named like it plus
    /// ".evidence". A restored copy needs the checkpoint that matched its log: from schema version 2 on a missing checkpoint is never recreated, so
    /// "move it aside" would leave the restored database failing for good. A folder, so the file counts of the copies stay as they were. Replaced on each
    /// attempt, like the copy. Nothing is deleted.
    /// </summary>
    private static void KeepEvidenceFilesBeside(string dbFile, string attempt)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbFile))!;
        var target = attempt + ".evidence";
        if (Directory.Exists(target)) Directory.Delete(target, true);
        foreach (var name in new[] { Autonomix.Platform.Evidence.CheckpointFile.Name, Autonomix.Platform.Evidence.HighWaterFile.Name })
        {
            var src = Path.Combine(dir, name);
            if (!File.Exists(src)) continue;
            Directory.CreateDirectory(target);
            File.Copy(src, Path.Combine(target, name), overwrite: true);
        }
    }

    /// <summary>
    /// A copy of the database before a step. It is written under a temporary name and renamed only when complete, so a partial file is never
    /// presented as a copy. While an upgrade keeps failing there is one copy per source version ("...before-upgrade-v0.attempt"), replaced
    /// by a fresh one each time, so repeated starts cannot fill the disk. When the step succeeds the copy is renamed and kept for good.
    /// </summary>
    private static async Task<string> BackupAsync(System.Data.Common.DbConnection conn, int from, UpgradeOptions? options, CancellationToken ct)
    {
        var file = conn.DataSource;
        var attempt = $"{file}.before-upgrade-v{from}.attempt";
        var temp = $"{file}.partial-{Guid.NewGuid():N}";
        try
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"VACUUM INTO '{temp.Replace("'", "''")}'";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            options?.BeforeBackupRename?.Invoke(temp);
            File.Move(temp, attempt, overwrite: true);
        }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
        return attempt;
    }
}
