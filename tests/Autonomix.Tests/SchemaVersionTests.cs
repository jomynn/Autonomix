using Autonomix.Api;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>ENH-019: a stored schema version, numbered upgrade steps, and a refusal to open a database from a newer build.</summary>
public class SchemaVersionTests
{
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];

    private static async Task<Microsoft.AspNetCore.Builder.WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    [Fact]
    public async Task A_database_from_a_newer_build_is_refused_and_left_byte_for_byte_unchanged()
    {
        var (c, dir) = SchemaProbe.WalDatabaseWithVersionOnlyInTheWal(999);
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            c.Dispose();   // closing checkpoints: the version is now in the main file
            SqliteConnection.ClearAllPools();
            var (db, wal) = (SchemaProbe.Sha(file), SchemaProbe.Sha(file + "-wal"));
            Assert.Equal(999, SchemaProbe.UserVersion(file));

            var e = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(dir));
            Assert.Contains("newer", e.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(db, SchemaProbe.Sha(file));
            // Reading a WAL-mode database makes SQLite create an empty -wal and a -shm beside it when they are missing. No content changes.
            Assert.True(SchemaProbe.Sha(file + "-wal") == wal || (wal == "(absent)" && new FileInfo(file + "-wal").Length == 0));
            Assert.Equal(["FromTheFuture"], SchemaProbe.Tables(file));      // nothing was created beside it
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.before-upgrade-*"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_version_that_is_still_only_in_the_wal_file_is_seen_and_refused_and_both_files_are_left_as_they_were()
    {
        var (c, source) = SchemaProbe.WalDatabaseWithVersionOnlyInTheWal(999);
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            // What a kill leaves: the main file and the -wal file, copied while the writer is still open and has not checkpointed.
            File.Copy(Path.Combine(source, "autonomix.db"), file);
            File.Copy(Path.Combine(source, "autonomix.db-wal"), file + "-wal");
            c.Dispose();
            SqliteConnection.ClearAllPools();

            // The header of the main file says 0: reading the header bytes, or opening with immutable=1, would answer 0 and let the app write.
            var header = File.ReadAllBytes(file);
            Assert.Equal(0, (header[60] << 24) | (header[61] << 16) | (header[62] << 8) | header[63]);
            Assert.True(new FileInfo(file + "-wal").Length > 0);
            var (db, wal) = (SchemaProbe.Sha(file), SchemaProbe.Sha(file + "-wal"));
            Assert.Equal(999, SchemaProbe.UserVersion(file));   // a normal read-only open sees it

            var e = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(dir));
            Assert.Contains("newer", e.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(db, SchemaProbe.Sha(file));
            Assert.Equal(wal, SchemaProbe.Sha(file + "-wal"));
        }
        finally { Cleanup(dir); Cleanup(source); }
    }

    [Fact]
    public async Task A_database_from_the_1ad066d_build_is_upgraded_with_its_data_intact_a_copy_taken_and_its_chain_valid()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            Assert.Equal(0, SchemaProbe.UserVersion(file));        // no version yet: the legacy version
            var before = SchemaProbe.Rows(file);
            Assert.True(before["Evidence"].Count >= 10);

            await using var app = await StartAsync(dir);

            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            var after = SchemaProbe.Rows(file);
            foreach (var (table, rows) in before) Assert.True(rows.IsSubsetOf(after[table]), $"rows of {table} changed or went missing");
            Assert.True((await app.Services.GetRequiredService<EvidenceService>().VerifyChainAsync()).Ok);

            var copies = Directory.GetFiles(dir, "autonomix.db.before-upgrade-*");
            Assert.Equal(2, copies.Length);   // one before each of the two steps, to version 1 and to version 2
            var copy = Assert.Single(copies, c => Path.GetFileName(c).StartsWith("autonomix.db.before-upgrade-v0-"));
            Assert.Equal(before["Evidence"], SchemaProbe.Rows(copy)["Evidence"]);   // the copy is what was there before
            Assert.Equal(0, SchemaProbe.UserVersion(copy));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_new_database_is_stamped_with_the_current_version_and_a_second_start_changes_nothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-schema-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            await using (var app = await StartAsync(dir)) { }
            SqliteConnection.ClearAllPools();
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.before-upgrade-*"));

            await using (var app = await StartAsync(dir)) { }
            SqliteConnection.ClearAllPools();
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.before-upgrade-*"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task The_upgraded_legacy_database_and_a_new_one_have_the_same_tables_columns_and_indexes()
    {
        var legacy = SchemaProbe.NewDataDirWithLegacy();
        var fresh = Path.Combine(Path.GetTempPath(), "autonomix-schema-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var a = await StartAsync(legacy)) { }
            await using (var b = await StartAsync(fresh)) { }
            SqliteConnection.ClearAllPools();
            Assert.Equal(SchemaProbe.Schema(Path.Combine(fresh, "autonomix.db")), SchemaProbe.Schema(Path.Combine(legacy, "autonomix.db")));
        }
        finally { Cleanup(legacy); Cleanup(fresh); }
    }

    [Fact]
    public async Task A_legacy_database_missing_a_table_and_an_optional_column_gets_both_in_the_upgrade()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                c.Open();
                foreach (var sql in new[] { "DROP TABLE \"Team\"", "ALTER TABLE \"WorkItem\" DROP COLUMN \"AuditJson\"" })
                { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            }
            SqliteConnection.ClearAllPools();

            await using (var app = await StartAsync(dir)) { }
            SqliteConnection.ClearAllPools();

            Assert.Contains("Team", SchemaProbe.Tables(file));
            Assert.Contains(SchemaProbe.Schema(file), l => l.StartsWith("WorkItem.AuditJson "));
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_database_already_at_the_current_version_is_not_repaired_by_guesswork()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                c.Open();
                foreach (var sql in new[] { "ALTER TABLE \"WorkItem\" DROP COLUMN \"AuditJson\"", $"PRAGMA user_version={SchemaVersion.Current}" })
                { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            }
            SqliteConnection.ClearAllPools();

            await using (var app = await StartAsync(dir)) { }
            SqliteConnection.ClearAllPools();

            Assert.DoesNotContain(SchemaProbe.Schema(file), l => l.StartsWith("WorkItem.AuditJson "));   // the old "add whatever is missing" is gone
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.before-upgrade-*"));
        }
        finally { Cleanup(dir); }
    }

    private static void Sql(System.Data.Common.DbConnection c, System.Data.Common.DbTransaction t, string sql)
    { using var cmd = c.CreateCommand(); cmd.Transaction = t; cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    private static async Task<Exception> RunStepsAsync(string dir, IReadOnlyList<SchemaStep> steps)
    {
        await using var app = ApiApp.Build(Args(dir));   // builds the services; does not open the database
        var factory = app.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        return await Record.ExceptionAsync(() => DbBootstrap.EnsureCreatedAsync(factory, steps));
    }

    [Fact]
    public async Task A_step_that_fails_leaves_the_database_usable_at_the_version_before_it_with_a_copy_taken()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            var before = SchemaProbe.Rows(file);
            var e = await RunStepsAsync(dir, [SchemaSteps.All[0], new(2, "fails after changing something", (c, t) => { Sql(c, t, "CREATE TABLE \"Half\" (\"Id\" TEXT)"); throw new InvalidOperationException("step 2 broke"); })]);
            SqliteConnection.ClearAllPools();

            Assert.IsType<SchemaUpgradeException>(e);
            Assert.Equal("step 2 broke", e.InnerException!.Message);
            Assert.Equal(1, SchemaProbe.UserVersion(file));                    // step 1 stands, step 2 did not happen
            Assert.DoesNotContain("Half", SchemaProbe.Tables(file));           // and left nothing behind
            foreach (var (table, rows) in before) Assert.True(rows.IsSubsetOf(SchemaProbe.Rows(file)[table]));
            Assert.Equal(2, Directory.GetFiles(dir, "autonomix.db.before-upgrade-*").Length);   // one copy before each step

            // and it starts normally afterwards
            await using var app = await StartAsync(dir);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_first_step_that_fails_part_way_leaves_the_legacy_database_as_it_was()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            var schema = SchemaProbe.Schema(file);
            var e = await RunStepsAsync(dir, [new(1, "fails", (c, t) => { Sql(c, t, "ALTER TABLE \"WorkItem\" ADD COLUMN \"Half\" TEXT NULL"); throw new InvalidOperationException("boom"); })]);
            SqliteConnection.ClearAllPools();

            Assert.IsType<SchemaUpgradeException>(e);
            Assert.Equal("boom", e.InnerException!.Message);
            Assert.Equal(0, SchemaProbe.UserVersion(file));
            Assert.Equal(schema, SchemaProbe.Schema(file));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_later_step_that_adds_a_column_does_not_collide_with_step_1_because_step_1_uses_the_frozen_schema()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            // A stand-in for a future version 2 that adds a column to a table. Step 1 must not add it first, as it would if it read the live model.
            var e = await RunStepsAsync(dir, [SchemaSteps.All[0], new(2, "adds a column", (c, t) => Sql(c, t, "ALTER TABLE \"WorkItem\" ADD COLUMN \"FutureColumn\" TEXT NULL"))]);
            SqliteConnection.ClearAllPools();

            Assert.Null(e);
            Assert.Equal(2, SchemaProbe.UserVersion(file));
            Assert.Contains(SchemaProbe.Schema(file), l => l.StartsWith("WorkItem.FutureColumn "));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_legacy_database_missing_a_required_column_stops_the_upgrade_and_changes_nothing()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            // Rebuild WorkItem without its required Title column: SQLite can drop it, and it is NOT NULL in version 1.
            using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand(); cmd.CommandText = "ALTER TABLE \"WorkItem\" DROP COLUMN \"Title\""; cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            var schema = SchemaProbe.Schema(file);

            var e = await RunStepsAsync(dir, SchemaSteps.All);
            SqliteConnection.ClearAllPools();

            Assert.Contains("WorkItem.Title", e.Message);
            Assert.Equal(0, SchemaProbe.UserVersion(file));
            Assert.Equal(schema, SchemaProbe.Schema(file));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task The_real_program_prints_the_reason_and_exits_with_code_4_on_a_newer_database()
    {
        var (c, dir) = SchemaProbe.WalDatabaseWithVersionOnlyInTheWal(999);
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            c.Dispose(); SqliteConnection.ClearAllPools();
            var sha = SchemaProbe.Sha(file);
            using var child = await ChildHost.StartAsync(dir);
            Assert.True(await child.WaitForExitAsync(), "it should have exited: " + child.Output);
            Assert.Equal(SchemaTooNewException.ExitCode, child.Process.ExitCode);
            Assert.Contains("newer build", child.Output);
            Assert.Equal(sha, SchemaProbe.Sha(file));
        }
        finally { Cleanup(dir); }
    }
}
