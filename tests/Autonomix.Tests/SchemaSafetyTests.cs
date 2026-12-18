using Autonomix.Api;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Copies and creation around a schema upgrade must survive a kill, and a failing upgrade must not fill the disk.</summary>
public class SchemaSafetyTests
{
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-safety-" + Guid.NewGuid().ToString("N"));
    private static string[] Copies(string dir) => Directory.GetFiles(dir, "autonomix.db.before-upgrade-*");

    private static async Task<Exception?> RunAsync(string dir, IReadOnlyList<SchemaStep> steps, UpgradeOptions? options = null)
    {
        await using var app = ApiApp.Build(Args(dir));
        var factory = app.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>();
        try { await DbBootstrap.EnsureCreatedAsync(factory, steps, options); return null; }
        catch (Exception e) { return e; }
        finally { SqliteConnection.ClearAllPools(); }
    }

    private static void Sql(System.Data.Common.DbConnection c, System.Data.Common.DbTransaction t, string sql)
    { using var cmd = c.CreateCommand(); cmd.Transaction = t; cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    private static void DropRequiredColumn(string file)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "ALTER TABLE \"WorkItem\" DROP COLUMN \"Title\""; cmd.ExecuteNonQuery();
    }

    // ---- 2. an upgrade that fails on every start ----

    [Fact]
    public async Task The_real_program_with_an_upgrade_that_keeps_failing_prints_a_short_reason_exits_with_code_5_and_keeps_one_copy()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            DropRequiredColumn(file);
            for (var start = 1; start <= 3; start++)
            {
                using var child = await ChildHost.StartAsync(dir);
                Assert.True(await child.WaitForExitAsync(), "it should have exited: " + child.Output);
                Assert.Equal(SchemaUpgradeException.ExitCode, child.Process.ExitCode);
                Assert.Contains("WorkItem.Title", child.Output);
                Assert.Contains("version 0", child.Output);
                Assert.DoesNotContain("Unhandled exception", child.Output);
                Assert.DoesNotContain("   at ", child.Output);   // no stack trace
            }
            Assert.Single(Copies(dir));                              // one copy, not one per start
            Assert.Equal(0, SchemaProbe.UserVersion(file));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task While_an_upgrade_keeps_failing_there_is_one_copy_per_source_version_and_a_copy_of_a_step_that_worked_is_kept()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        try
        {
            IReadOnlyList<SchemaStep> steps = [SchemaSteps.All[0], new(2, "always fails", (c, t) => throw new InvalidOperationException("nope"))];
            for (var start = 1; start <= 5; start++)
            {
                var e = await RunAsync(dir, steps);
                Assert.IsType<SchemaUpgradeException>(e);
            }
            var copies = Copies(dir).Select(Path.GetFileName).Order().ToList();
            Assert.Equal(2, copies.Count);                                                       // v0 (its step worked) and v1 (its step keeps failing)
            Assert.Single(copies, c => c!.EndsWith(".attempt"));
            Assert.Single(copies, c => c!.StartsWith("autonomix.db.before-upgrade-v0-"));       // the successful step's copy is still there
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task When_the_step_finally_works_its_copy_is_kept_under_a_plain_name_and_no_attempt_copy_is_left()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        try
        {
            var fails = true;
            IReadOnlyList<SchemaStep> steps = [SchemaSteps.All[0], new(2, "works on the third try", (c, t) => { if (fails) throw new InvalidOperationException("nope"); })];
            Assert.IsType<SchemaUpgradeException>(await RunAsync(dir, steps));
            Assert.IsType<SchemaUpgradeException>(await RunAsync(dir, steps));
            fails = false;
            Assert.Null(await RunAsync(dir, steps));
            var copies = Copies(dir).Select(Path.GetFileName).ToList();
            Assert.Equal(2, copies.Count);
            Assert.DoesNotContain(copies, c => c!.EndsWith(".attempt"));
        }
        finally { Cleanup(dir); }
    }

    // ---- 1. a kill while the copy is being written ----

    [Fact]
    public async Task A_copy_that_is_still_being_written_never_has_the_name_of_a_copy_and_a_partial_one_is_removed_at_the_next_start()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            string? seenWhileWriting = null;
            var killed = new UpgradeOptions { BeforeBackupRename = temp => { seenWhileWriting = temp; throw new IOException("killed while writing the copy"); } };
            var e = await RunAsync(dir, SchemaSteps.All, killed);

            Assert.IsType<SchemaUpgradeException>(e);
            Assert.NotNull(seenWhileWriting);
            Assert.DoesNotContain("before-upgrade", Path.GetFileName(seenWhileWriting!));   // while it exists it is not called a copy
            Assert.Empty(Copies(dir));                                                       // and no copy is presented
            Assert.Equal(0, SchemaProbe.UserVersion(file));

            // a real kill leaves the temporary file behind: simulate that, and check the next start removes it and then upgrades
            File.WriteAllText(Path.Combine(dir, "autonomix.db.partial-leftover"), "half a database");
            Assert.Null(await RunAsync(dir, SchemaSteps.All));
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.partial-*"));
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            var copy = Assert.Single(Copies(dir), c => Path.GetFileName(c).StartsWith("autonomix.db.before-upgrade-v0-"));
            Assert.Equal(0, SchemaProbe.UserVersion(copy));   // the copy that is presented opens
        }
        finally { Cleanup(dir); }
    }

    // ---- 3. creating and stamping a new database ----

    [Fact]
    public async Task A_kill_between_creating_the_tables_and_stamping_the_version_leaves_an_empty_database_that_is_still_new()
    {
        var dir = NewDir();
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            var killed = new UpgradeOptions { BeforeCreateCommit = () => throw new IOException("killed after the tables, before the version") };
            var e = await RunAsync(dir, SchemaSteps.All, killed);

            Assert.NotNull(e);
            Assert.Empty(SchemaProbe.Tables(file));               // not 26 tables at version 0
            Assert.Equal(0, SchemaProbe.UserVersion(file));

            Assert.Null(await RunAsync(dir, SchemaSteps.All));    // the next start creates it normally
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            Assert.Equal(26, SchemaProbe.Tables(file).Count);   // 25 and EvidenceTail (version 3)
            Assert.Empty(Copies(dir));                            // it was never treated as a legacy database
        }
        finally { Cleanup(dir); }
    }
}
