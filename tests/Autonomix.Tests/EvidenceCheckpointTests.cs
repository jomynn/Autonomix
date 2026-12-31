using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>ENH-001: the evidence log remembers where it ends, so removing the newest records does not go unseen.</summary>
public class EvidenceCheckpointTests
{
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-cp-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static string CpFile(string dir) => Path.Combine(dir, "evidence.checkpoint");
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    private static async Task<WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static EvidenceService Ev(WebApplication a) => a.Services.GetRequiredService<EvidenceService>();

    private static async Task AppendAsync(WebApplication a, int n, string tag = "t")
    {
        for (var i = 0; i < n; i++) await Ev(a).AppendAsync(EvidenceKind.Observed, tag, null, new { i });
    }

    private static async Task SqlAsync(WebApplication a, string sql)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }

    private static async Task<List<EvidenceRecord>> RecordsAsync(WebApplication a)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
    }

    private static async Task<long> LastIdAsync(WebApplication a) => (await RecordsAsync(a)).Last().Id;

    private static JsonElement Cp(string dir) => JsonDocument.Parse(File.ReadAllText(CpFile(dir))).RootElement.Clone();

    private static async Task StopAsync(WebApplication a) { await a.DisposeAsync(); SqliteConnection.ClearAllPools(); }

    // ---- the end of the log ----

    [Fact]
    public async Task Removing_the_newest_records_is_detected()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 24);
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);

            await SqlAsync(app, "DELETE FROM \"Evidence\" WHERE \"Id\" > 21");

            var c = await Ev(app).VerifyChainAsync();
            Assert.False(c.Ok);
            Assert.Contains("no record with the checkpoint's id", c.Reason);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Removing_every_record_is_detected()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 6);
            await SqlAsync(app, "DELETE FROM \"Evidence\"");
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Removing_from_the_middle_is_still_detected()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 10);
            await SqlAsync(app, "DELETE FROM \"Evidence\" WHERE \"Id\" = 5");
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_new_record_after_a_removal_never_reuses_an_id_at_or_below_the_checkpoint()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 10);
            var issued = await LastIdAsync(app);
            await SqlAsync(app, $"DELETE FROM \"Evidence\" WHERE \"Id\" > {issued - 2}");

            var next = await Ev(app).AppendAsync(EvidenceKind.Observed, "after", null, new { });

            Assert.True(next.Id > issued, $"the new record took id {next.Id}, which was issued before (the newest was {issued})");
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Removing_the_newest_records_and_appending_without_checking_first_is_still_detected()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 10);
            await SqlAsync(app, "DELETE FROM \"Evidence\" WHERE \"Id\" > 7");
            await AppendAsync(app, 3);   // no verification in between

            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_log_that_is_longer_than_its_checkpoint_is_what_a_crash_before_the_checkpoint_write_leaves_and_is_not_tampering()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 12);
            var records = await RecordsAsync(app);
            var behind = records[^3];   // as if the process died after committing the last two records and before writing the checkpoint for them
            var last = records[^1].Id;
            File.WriteAllText(CpFile(dir), JsonSerializer.Serialize(new { format = 1, id = behind.Id, hash = behind.Hash, count = behind.Id, at = DateTime.UtcNow, baseline = false, note = (string?)null, failure = (object?)null }));

            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
            await AppendAsync(app, 1);
            Assert.Equal(last + 1, Cp(dir).GetProperty("id").GetInt64());   // and it catches up
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---- the failure is kept ----

    [Fact]
    public async Task A_last_record_rewritten_with_a_valid_hash_stays_failed_after_more_appends_and_a_restart()
    {
        var dir = NewDir();
        try
        {
            string goodHash; long lastId;
            await using (var app = await StartAsync(dir))
            {
                await AppendAsync(app, 5);
                var last = (await RecordsAsync(app)).Last();
                goodHash = last.Hash;
                // rewrite the newest record's data and give it a valid hash: the chain walk alone cannot see this
                last.DataJson = "{\"i\":999}";
                last.Hash = EvidenceService.ComputeHash(last);
                await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
                    await db.Database.ExecuteSqlAsync($"UPDATE \"Evidence\" SET \"DataJson\" = {last.DataJson}, \"Hash\" = {last.Hash} WHERE \"Id\" = {last.Id}");
                lastId = last.Id;

                var c = await Ev(app).VerifyChainAsync();
                Assert.False(c.Ok);                                   // the checkpoint disagrees
                await AppendAsync(app, 3);
                Assert.False((await Ev(app).VerifyChainAsync()).Ok);  // and more appends do not hide it
            }
            SqliteConnection.ClearAllPools();

            await using (var again = await StartAsync(dir))
            {
                Assert.False((await Ev(again).VerifyChainAsync()).Ok);   // it survived the restart
                await AppendAsync(again, 2);
                Assert.False((await Ev(again).VerifyChainAsync()).Ok);
            }
            var cp = Cp(dir);
            Assert.Equal(lastId, cp.GetProperty("id").GetInt64());       // the checkpoint stayed at its last good value
            Assert.Equal(goodHash, cp.GetProperty("hash").GetString());
            Assert.Equal(JsonValueKind.Object, cp.GetProperty("failure").ValueKind);
            Assert.Equal(lastId + 5, cp.GetProperty("failure").GetProperty("highestIssuedId").GetInt64());   // ids issued since the failure are remembered
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task After_a_failure_ids_keep_rising_across_a_restart_and_none_is_issued_twice()
    {
        var dir = NewDir();
        try
        {
            var ids = new List<long>(); long issued = 0;
            await using (var app = await StartAsync(dir))
            {
                await AppendAsync(app, 10);
                issued = await LastIdAsync(app);
                await SqlAsync(app, $"DELETE FROM \"Evidence\" WHERE \"Id\" > {issued - 4}");   // the checkpoint says {issued}
                for (var i = 0; i < 3; i++) ids.Add((await Ev(app).AppendAsync(EvidenceKind.Observed, "x", null, new { })).Id);
            }
            SqliteConnection.ClearAllPools();
            await using (var again = await StartAsync(dir))
            {
                await SqlAsync(again, $"DELETE FROM \"Evidence\" WHERE \"Id\" >= {ids[1]}");   // remove the newest again
                for (var i = 0; i < 2; i++) ids.Add((await Ev(again).AppendAsync(EvidenceKind.Observed, "x", null, new { })).Id);
            }
            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.All(ids, id => Assert.True(id > issued));
            Assert.Equal(ids.Order().ToList(), ids);
        }
        finally { Cleanup(dir); }
    }

    // ---- the file itself ----

    [Fact]
    public async Task A_database_deleted_next_to_its_checkpoint_is_not_taken_for_a_new_one()
    {
        var dir = NewDir();
        try
        {
            long issued;
            await using (var app = await StartAsync(dir)) { await AppendAsync(app, 6); issued = await LastIdAsync(app); }
            SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(dir, "autonomix.db*")) File.Delete(f);

            await using var again = await StartAsync(dir);
            var c = await Ev(again).VerifyChainAsync();
            Assert.False(c.Ok);
            Assert.Equal(issued, Cp(dir).GetProperty("id").GetInt64());   // the checkpoint was not reset to an empty log
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_missing_checkpoint_is_reported_and_is_not_recreated()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 4);
            File.Delete(CpFile(dir));

            var c = await Ev(app).VerifyChainAsync();
            Assert.False(c.Ok);
            Assert.Contains("missing", c.Reason);
            await AppendAsync(app, 2);
            Assert.False(File.Exists(CpFile(dir)));   // neither a read nor an append recreates it
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task An_unreadable_checkpoint_is_reported_and_is_never_replaced()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 4);
            File.WriteAllText(CpFile(dir), "this is not json {");
            var before = File.ReadAllBytes(CpFile(dir));

            var c = await Ev(app).VerifyChainAsync();
            Assert.False(c.Ok);
            Assert.Contains("cannot be read", c.Reason);
            await AppendAsync(app, 3);
            Assert.Equal(before, File.ReadAllBytes(CpFile(dir)));
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_new_database_gets_its_checkpoint_at_creation_with_id_0()
    {
        var dir = NewDir();
        try
        {
            await using var app = ApiApp.Build(Args(dir));   // creates the database, but does not seed the default agents (which write evidence)
            await DbBootstrap.EnsureCreatedAsync(app.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>());
            var cp = Cp(dir);
            Assert.Equal(0, cp.GetProperty("id").GetInt64());
            Assert.Equal(0, cp.GetProperty("count").GetInt64());
            Assert.False(cp.GetProperty("baseline").GetBoolean());
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---- the upgrade makes the baseline ----

    [Fact]
    public async Task The_1ad066d_database_goes_through_both_steps_and_the_baseline_is_made_once()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            await using (var app = await StartAsync(dir))
            {
                Assert.True((await Ev(app).VerifyChainAsync()).Ok);
            }
            SqliteConnection.ClearAllPools();
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            var cp = Cp(dir);
            Assert.True(cp.GetProperty("baseline").GetBoolean());
            Assert.Equal(15, cp.GetProperty("id").GetInt64());
            var bytes = File.ReadAllBytes(CpFile(dir));

            await using (var again = await StartAsync(dir)) { }   // upgrading again: nothing is made twice
            SqliteConnection.ClearAllPools();
            Assert.Equal(bytes, File.ReadAllBytes(CpFile(dir)));
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_checkpoint_found_at_schema_version_1_is_compared_with_the_log_and_never_replaced()
    {
        // The process died after writing the checkpoint and before setting version 2.
        var dir = SchemaProbe.NewDataDirWithLegacy();
        try
        {
            var rows = SchemaProbe.Rows(Path.Combine(dir, "autonomix.db"))["Evidence"];
            var rec10 = rows.Select(r => r.Split('|').ToDictionary(p => p.Split('=')[0], p => p[(p.IndexOf('=') + 1)..])).Single(d => d["Id"] == "10");
            File.WriteAllText(CpFile(dir), JsonSerializer.Serialize(new { format = 1, id = 10, hash = rec10["Hash"], count = 10, at = DateTime.UtcNow, baseline = false, note = (string?)null, failure = (object?)null }));
            var before = File.ReadAllBytes(CpFile(dir));

            await using var app = await StartAsync(dir);
            Assert.Equal(before, File.ReadAllBytes(CpFile(dir)));      // consistent: kept as it was
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_checkpoint_found_at_version_1_that_disagrees_with_the_log_is_kept_and_the_failure_is_latched()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        try
        {
            File.WriteAllText(CpFile(dir), JsonSerializer.Serialize(new { format = 1, id = 10, hash = new string('a', 64), count = 10, at = DateTime.UtcNow, baseline = false, note = (string?)null, failure = (object?)null }));

            await using var app = await StartAsync(dir);
            var cp = Cp(dir);
            Assert.Equal(10, cp.GetProperty("id").GetInt64());
            Assert.Equal(new string('a', 64), cp.GetProperty("hash").GetString());   // not replaced by a new baseline
            Assert.Equal(JsonValueKind.Object, cp.GetProperty("failure").ValueKind);
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---- a checkpoint that cannot be written ----

    [Fact]
    public async Task A_checkpoint_that_cannot_be_written_is_reported_the_record_is_kept_and_it_catches_up_later()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;   // root ignores file modes
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await AppendAsync(app, 3);
            var before = (await RecordsAsync(app)).Count;
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);   // no new files: the temporary checkpoint file cannot be made
            try
            {
                await AppendAsync(app, 1);
                var c = await Ev(app).VerifyChainAsync();
                Assert.True(c.Ok);                                   // a lagging checkpoint is allowed
                Assert.Equal("writeFailed", c.Checkpoint!.Status);
                Assert.Equal(before + 1, (await RecordsAsync(app)).Count);      // the record is stored
            }
            finally { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

            await AppendAsync(app, 1);
            var after = await Ev(app).VerifyChainAsync();
            Assert.Equal("ok", after.Checkpoint!.Status);
            Assert.Equal(before + 2, Cp(dir).GetProperty("id").GetInt64());
        }
        finally { Cleanup(dir); }
    }
}
