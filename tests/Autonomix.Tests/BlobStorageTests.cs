using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Autonomix.Platform.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Autonomix.Tests;

/// <summary>
/// A BLOB that holds the bytes of a valid name is not that name. The SQLite driver hands a BLOB to the reader as text, so a value
/// converter alone cannot tell them apart; only the storage type text counts.
/// </summary>
public class BlobStorageTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public BlobStorageTests(ApiFixture f) => _f = f;

    private static IEnumerable<(Type Entity, PropertyInfo Property, StrictTextAttribute Strict)> StrictColumns() =>
        new[] { typeof(IEntity).Assembly, typeof(Autonomix.Developer.WorkItem).Assembly }.Distinct()
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetProperties().Select(p => (Entity: t, Property: p, Strict: p.GetCustomAttribute<StrictTextAttribute>())))
            .Where(x => x.Strict != null)!;

    public static IEnumerable<object[]> Columns() =>
        StrictColumns().OrderBy(x => x.Entity.Name).ThenBy(x => x.Property.Name).Select(x => new object[] { x.Entity.Name + "." + x.Property.Name });

    [Fact]
    public void Every_strict_column_is_covered_by_this_test()
    {
        // 14 [StrictText] columns at the time of writing. A new one is covered automatically; a count that drops means the scan is wrong.
        Assert.True(StrictColumns().Count() >= 14);
    }

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task A_blob_with_the_bytes_of_a_valid_name_reads_as_the_fallback(string column)
    {
        var (entity, property, strict) = StrictColumns().Single(x => x.Entity.Name + "." + x.Property.Name == column);
        var fallback = strict.Fallback;
        var valid = Enum.GetValues(property.PropertyType).Cast<object>().First(v => !v.Equals(fallback) && v.ToString() != "Unrecognized");

        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        string table, id;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var row = Activator.CreateInstance(entity)!;
            property.SetValue(row, valid);
            db.Add(row);
            await db.SaveChangesAsync();
            var key = db.Entry(row).Property("Id").CurrentValue!;
            id = key.ToString()!;
            table = db.Model.FindEntityType(entity)!.GetTableName()!;
            Assert.Equal("text", await TypeOfAsync(db, table, property.Name, db.Entry(row).Property("Id").Metadata.GetColumnName(), id));
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(valid, await ReadAsync(db, entity, property, id));          // as text it is that member
#pragma warning disable EF1002 // table and column names come from the model, the id from this test
            await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{property.Name}\" = CAST(\"{property.Name}\" AS BLOB) WHERE \"Id\" = '{id}'");
#pragma warning restore EF1002
        }
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal("blob", await TypeOfAsync(db, table, property.Name, "Id", id));
            Assert.Equal(fallback, await ReadAsync(db, entity, property, id));        // as a BLOB it is the fallback
            Assert.Equal("blob", await TypeOfAsync(db, table, property.Name, "Id", id));   // and reading changed nothing
        }
    }

    private static async Task<string> TypeOfAsync(AutonomixDb db, string table, string column, string keyColumn, string id)
    {
#pragma warning disable EF1002
        return (await db.Database.SqlQueryRaw<string>($"SELECT typeof(\"{column}\") AS \"Value\" FROM \"{table}\" WHERE \"{keyColumn}\" = '{id}'").ToListAsync()).Single();
#pragma warning restore EF1002
    }

    private static async Task<object?> ReadAsync(AutonomixDb db, Type entity, PropertyInfo property, string id)
    {
        var key = db.Model.FindEntityType(entity)!.FindPrimaryKey()!.Properties.Single();
        var found = await db.FindAsync(entity, Convert.ChangeType(id, key.ClrType));
        Assert.NotNull(found);
        await db.Entry(found!).ReloadAsync();
        return property.GetValue(found);
    }
}

/// <summary>Its own host: the column test above writes evidence rows with made-up hashes, which would break the chain for this one.</summary>
public class BlobEvidenceTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public BlobEvidenceTests(ApiFixture f) => _f = f;

    [Fact]
    public async Task An_evidence_record_whose_data_is_rewritten_as_a_blob_with_the_same_bytes_fails_the_chain()
    {
        var evidence = _f.App.Services.GetRequiredService<EvidenceService>();
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        var rec = await evidence.AppendAsync(EvidenceKind.Observed, "blob_test", null, new { a = 1 });
        Assert.True((await evidence.VerifyChainAsync()).Ok);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlAsync($"UPDATE \"Evidence\" SET \"DataJson\" = CAST(\"DataJson\" AS BLOB) WHERE \"Id\" = {rec.Id}");

        var check = await evidence.VerifyChainAsync();
        Assert.False(check.Ok);
        Assert.Equal(rec.Id, check.FirstBadId);
    }
}

/// <summary>Where a BLOB sits in a column that is not strict, and what startup recovery does with it. Its own host: it leaves bad rows behind.</summary>
public class BlobInOtherColumnsTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public BlobInOtherColumnsTests(ApiFixture f) => _f = f;

    private async Task<string> TaskWithStatusBlobAsync(AgentTaskStatus status)
    {
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        await using var db = await factory.CreateDbContextAsync();
        var t = new AgentTask { Status = status };
        db.Tasks.Add(t);
        await db.SaveChangesAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"UPDATE \"Tasks\" SET \"Status\" = CAST(\"Status\" AS BLOB) WHERE \"Id\" = '{t.Id}'");
#pragma warning restore EF1002
        return t.Id;
    }

    [Fact]
    public async Task Startup_recovery_still_runs_with_a_blob_status_in_the_task_table_and_leaves_that_row_alone()
    {
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        var blob = await TaskWithStatusBlobAsync(AgentTaskStatus.Running);
        string real;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var t = new AgentTask { Status = AgentTaskStatus.Running };
            db.Tasks.Add(t);
            await db.SaveChangesAsync();
            real = t.Id;
        }

        var engine = _f.App.Services.GetServices<IHostedService>().OfType<TaskEngine>().Single();
        await engine.RecoverAsync(CancellationToken.None);

        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal(AgentTaskStatus.Interrupted, (await check.Tasks.AsNoTracking().SingleAsync(x => x.Id == real)).Status);
        // A BLOB is not the text "Running", so recovery does not match it; it is not read as text either.
        Assert.Equal("blob", (await check.Database.SqlQuery<string>($"SELECT typeof(\"Status\") AS \"Value\" FROM \"Tasks\" WHERE \"Id\" = {blob}").ToListAsync()).Single());
    }

    [Fact]
    public async Task A_blob_in_a_column_that_is_not_strict_fails_to_read_as_unreadable_text_does_and_in_the_sync_path_too()
    {
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        var blob = await TaskWithStatusBlobAsync(AgentTaskStatus.Succeeded);
        await using var db = await factory.CreateDbContextAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => db.Tasks.AsNoTracking().SingleAsync(x => x.Id == blob));
        Assert.ThrowsAny<Exception>(() => db.Tasks.AsNoTracking().Single(x => x.Id == blob));
    }

    [Fact]
    public async Task The_sync_path_reads_a_strict_blob_as_the_fallback()
    {
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        string id;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var a = new Approval { Status = ApprovalStatus.Approved };
            db.Approvals.Add(a);
            await db.SaveChangesAsync();
            id = a.Id;
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"UPDATE \"Approvals\" SET \"Status\" = CAST(\"Status\" AS BLOB) WHERE \"Id\" = '{id}'");
#pragma warning restore EF1002
        }
        await using var read = await factory.CreateDbContextAsync();
        Assert.Equal(ApprovalStatus.Unrecognized, read.Approvals.AsNoTracking().Single(x => x.Id == id).Status);
    }

    [Fact]
    public async Task Reader_paths_the_guard_covers_and_the_one_it_does_not()
    {
        var factory = _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        await using var db = await factory.CreateDbContextAsync();

        // Through EF, raw SQL included: read as text, a BLOB is the guard's value (GetString and GetFieldValue<string>).
        Assert.Equal(BlobGuardInterceptor.Value, (await db.Database.SqlQuery<string>($"SELECT CAST('VerifiedMerge' AS BLOB) AS \"Value\"").ToListAsync()).Single());
        Assert.Equal(BlobGuardInterceptor.Value, db.Database.SqlQuery<string>($"SELECT CAST('VerifiedMerge' AS BLOB) AS \"Value\"").AsEnumerable().Single());

        // GetValue is not changed: the driver answers a BLOB with byte[], never with a string, so nothing can mistake it for text.
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CAST('VerifiedMerge' AS BLOB)";
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.IsType<byte[]>(r.GetValue(0));
        // Known limit: a command made straight on the connection, not through EF, is not guarded. The code that does this
        // (AutonomixDb's schema upgrade and TaskGraphStore's transaction) reads table names and pragmas, never stored enum values.
        Assert.Equal("VerifiedMerge", r.GetString(0));
    }
}
