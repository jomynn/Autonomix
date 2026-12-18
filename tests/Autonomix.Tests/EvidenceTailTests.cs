using System.Net.Http.Json;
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

/// <summary>
/// M1-R3-FIX-01. A record can be committed while evidence.checkpoint and evidence.highwater still name the one before it (a stop between the
/// commit and the file writes). If the newest record is then deleted, nothing outside the database knew it existed. The database now keeps a tail
/// (<c>EvidenceTail</c>: newest id and hash) that is written in the SAME transaction as the record, so there is no moment at which the record
/// exists and the tail does not; the two files follow it and may only lag.
/// </summary>
public class EvidenceTailTests
{
    private sealed class Crash : Exception { }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-tail-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    private static async Task<WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static EvidenceService Ev(WebApplication a) => a.Services.GetRequiredService<EvidenceService>();
    private static EvidenceCheckpointStore Store(WebApplication a) => a.Services.GetRequiredService<EvidenceCheckpointStore>();
    private static Task<EvidenceRecord> Append(WebApplication a, string tag) => Ev(a).AppendAsync(EvidenceKind.Observed, tag, null, new { tag });
    private static async Task StopAsync(WebApplication a) { await a.DisposeAsync(); SqliteConnection.ClearAllPools(); }

    /// <summary>Plain SQL on the closed database file, as someone with the file would do it.</summary>
    private static void Sql(string dir, string sql)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    private static long Newest(string dir)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COALESCE(MAX(Id), 0) FROM Evidence";
        return (long)cmd.ExecuteScalar()!;
    }

    // B: the primary regression
    [Fact]
    public async Task B_a_committed_record_whose_checkpoint_and_high_water_writes_never_happened_cannot_be_deleted_unseen()
    {
        var dir = NewDir();
        try
        {
            long committed;
            var app = await StartAsync(dir);
            try
            {
                await Append(app, "one"); await Append(app, "two");
                Store(app).Fault = s => { if (s == "after-commit") throw new Crash(); };   // the process dies right after the database commit
                await Assert.ThrowsAsync<Crash>(() => Append(app, "committed-then-crash"));
                committed = Newest(dir);
                Assert.True(CheckpointFile.Read(CheckpointFile.PathIn(dir)).Data!.Id < committed);     // the checkpoint still names the record before
                Assert.True(HighWaterFile.Read(HighWaterFile.PathIn(dir)).Id < committed);             // so does the high-water file
            }
            finally { await StopAsync(app); }

            Sql(dir, $"DELETE FROM Evidence WHERE Id = {committed}");                                   // the newest committed record is deleted

            await using var again = await StartAsync(dir);                                              // restart
            var check = await Ev(again).VerifyChainAsync();
            Assert.False(check.Ok, "a committed evidence record was deleted and the check says the log is fine");
        }
        finally { Cleanup(dir); }
    }

    private static string Cp(string dir) => CheckpointFile.PathIn(dir);
    private static string Hw(string dir) => HighWaterFile.PathIn(dir);
    private static void Crashes(WebApplication a, string stage) => Store(a).Fault = s => { if (s == stage) throw new SimulatedCrash(); };

    private static string[] Dump(string dir, string table)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT * FROM {table} ORDER BY 1";
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i).ToString())));
        return rows.ToArray();
    }

    // ---------- A: commit, then the process dies before the files ----------

    [Fact]
    public async Task A_a_commit_followed_by_a_stop_is_reported_as_behind_then_caught_up_at_the_next_start_and_the_id_is_not_reused()
    {
        var dir = NewDir();
        try
        {
            long committed;
            var app = await StartAsync(dir);
            try
            {
                await Append(app, "one");
                Crashes(app, "after-commit");
                await Assert.ThrowsAsync<SimulatedCrash>(() => Append(app, "committed-then-stop"));
                committed = Newest(dir);
                var c1 = await Ev(app).VerifyChainAsync();
                Assert.True(c1.Ok, c1.Reason);                                   // the record is stored and the database's tail covers it
                Assert.Equal("behind", c1.Checkpoint!.Status);                  // but it does not pretend the external files cover it
                Assert.Contains("behind", c1.Checkpoint.Message);
            }
            finally { await StopAsync(app); }

            await using var again = await StartAsync(dir);
            var c2 = await Ev(again).VerifyChainAsync();
            Assert.True(c2.Ok, c2.Reason);
            Assert.Equal("ok", c2.Checkpoint!.Status);                          // recovered by the start, not left as it was
            Assert.Equal(committed, CheckpointFile.Read(Cp(dir)).Data!.Id);
            Assert.Equal(committed, HighWaterFile.Read(Hw(dir)).Id);
            Assert.Equal(committed + 1, (await Append(again, "next")).Id);     // no id reused, none skipped
            Assert.True((await Ev(again).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // B2: the same, but the next thing that happens is an append rather than a check
    [Fact]
    public async Task B_after_the_stop_and_the_deletion_a_new_record_does_not_take_the_deleted_id_and_the_gap_stays_visible()
    {
        var dir = NewDir();
        try
        {
            long committed;
            var app = await StartAsync(dir);
            try { await Append(app, "one"); Crashes(app, "after-commit"); await Assert.ThrowsAsync<SimulatedCrash>(() => Append(app, "x")); committed = Newest(dir); }
            finally { await StopAsync(app); }
            Sql(dir, $"DELETE FROM Evidence WHERE Id = {committed}");
            await using var again = await StartAsync(dir);
            Assert.False((await Ev(again).VerifyChainAsync()).Ok);
            var next = await Append(again, "after-deletion");
            Assert.True(next.Id > committed, $"id {next.Id} reuses the deleted record's id {committed}");
            var c = await Ev(again).VerifyChainAsync();
            Assert.False(c.Ok);                                                  // still failing: nothing was reset
            Assert.Contains(c.Problems!, p => p.Reason.Contains("gap"));
        }
        finally { Cleanup(dir); }
    }

    // ---------- C and D: a stop at every stage of an append, with and without a deletion, then a restart ----------

    public static IEnumerable<object[]> Matrix() =>
        new[] { "before-commit", "after-commit", "before-checkpoint", "temp-half", "before-rename", "after-rename", "before-highwater", "highwater-before-rename", "after-persist" }
            .SelectMany(st => new[] { false, true }.Select(del => new object[] { st, del }));

    [Theory, MemberData(nameof(Matrix))]
    public async Task C_a_stop_at_each_stage_of_an_append_is_recovered_or_detected_and_no_id_is_reused(string stage, bool deleteNewest)
    {
        var dir = NewDir();
        try
        {
            long before, after;
            var app = await StartAsync(dir);
            try
            {
                await Append(app, "one"); await Append(app, "two");
                before = Newest(dir);
                Crashes(app, stage);
                await Assert.ThrowsAsync<SimulatedCrash>(() => Append(app, "dies-at-" + stage));
                after = Newest(dir);
            }
            finally { await StopAsync(app); }
            Assert.Equal(stage == "before-commit" ? before : before + 1, after);   // committed or not, exactly as the stage says

            if (deleteNewest) Sql(dir, "DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)");

            await using var again = await StartAsync(dir);                          // D: restart
            var check = await Ev(again).VerifyChainAsync();
            if (deleteNewest)
            {
                Assert.False(check.Ok, $"after a stop at {stage} and the deletion of the newest record the check says the log is fine");
                var next = await Append(again, "after-deletion");
                Assert.True(next.Id > after, $"id {next.Id} reuses an id that was issued (newest was {after})");
                Assert.False((await Ev(again).VerifyChainAsync()).Ok);             // the failure is not reset by appending
            }
            else
            {
                Assert.True(check.Ok, $"after a stop at {stage}: {check.Reason}");
                Assert.Equal("ok", check.Checkpoint!.Status);
                Assert.Equal(after, CheckpointFile.Read(Cp(dir)).Data!.Id);          // recovered to the newest stored record
                Assert.Equal(after, HighWaterFile.Read(Hw(dir)).Id);
                Assert.Equal(after + 1, (await Append(again, "next")).Id);
                Assert.True((await Ev(again).VerifyChainAsync()).Ok);
            }
        }
        finally { Cleanup(dir); }
    }

    // ---------- D: recovery never resets anything ----------

    [Fact]
    public async Task D_a_latched_failure_survives_the_restart_and_the_catch_up()
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one"); await Append(app, "two");
            }
            Sql(dir, "DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)");
            await using (var second = await StartAsync(dir)) { await Append(second, "after"); }   // the checkpoint notices and latches
            var latched = File.ReadAllBytes(Cp(dir));
            Assert.NotNull(CheckpointFile.Read(Cp(dir)).Data!.Failure);
            await using var third = await StartAsync(dir);
            Assert.Equal(latched, File.ReadAllBytes(Cp(dir)));                     // not rewritten by the start
            Assert.False((await Ev(third).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task D_the_catch_up_writes_nothing_when_the_records_after_the_checkpoint_do_not_agree_with_their_hashes()
    {
        var dir = NewDir();
        try
        {
            var app = await StartAsync(dir);
            try
            {
                await Append(app, "one"); Crashes(app, "after-commit");
                await Assert.ThrowsAsync<SimulatedCrash>(() => Append(app, "x"));
                var committed = Newest(dir);
                Sql(dir, $"UPDATE Evidence SET DataJson = '{{\"tampered\":true}}' WHERE Id = {committed}");   // the hash column is untouched, the content is not
                var cpBefore = File.ReadAllBytes(Cp(dir)); var hwBefore = File.ReadAllBytes(Hw(dir));
                Assert.Equal(0, await Ev(app).CatchUpAnchorsAsync());                           // the start's recovery step, called directly
                Assert.Equal(cpBefore, File.ReadAllBytes(Cp(dir)));
                Assert.Equal(hwBefore, File.ReadAllBytes(Hw(dir)));
                Assert.False((await Ev(app).VerifyChainAsync()).Ok);
            }
            finally { await StopAsync(app); }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task D_a_missing_tail_row_fails_the_check_and_refuses_new_evidence_and_is_not_recreated()
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir)) { await Append(app, "one"); }
            Sql(dir, "DELETE FROM EvidenceTail");
            await using var again = await StartAsync(dir);
            var c = await Ev(again).VerifyChainAsync();
            Assert.False(c.Ok);
            Assert.Contains("tail", c.Reason);
            await Assert.ThrowsAsync<EvidenceIdUnavailableException>(() => Append(again, "refused"));
            Assert.Empty(Dump(dir, "EvidenceTail"));
        }
        finally { Cleanup(dir); }
    }

    // ---------- E: verification reads only, and detects deletion, truncation and corruption ----------

    [Fact]
    public async Task E_verification_changes_no_row_and_no_file_not_even_a_modification_time()
    {
        var dir = NewDir();
        try
        {
            var app = await StartAsync(dir);
            try
            {
                await Append(app, "one");
                Crashes(app, "after-commit");
                await Assert.ThrowsAsync<SimulatedCrash>(() => Append(app, "x"));      // the files are behind: the state a careless check would "fix"
                var files = new[] { Cp(dir), Hw(dir) };
                var bytes = files.Select(File.ReadAllBytes).ToArray(); var times = files.Select(File.GetLastWriteTimeUtc).ToArray();
                var ev = Dump(dir, "Evidence"); var tail = Dump(dir, "EvidenceTail");
                for (var i = 0; i < 3; i++) Assert.True((await Ev(app).VerifyChainAsync()).Ok);
                Assert.Equal(ev, Dump(dir, "Evidence")); Assert.Equal(tail, Dump(dir, "EvidenceTail"));
                for (var i = 0; i < files.Length; i++) { Assert.Equal(bytes[i], File.ReadAllBytes(files[i])); Assert.Equal(times[i], File.GetLastWriteTimeUtc(files[i])); }
                Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
            }
            finally { await StopAsync(app); }
        }
        finally { Cleanup(dir); }
    }

    [Theory]
    [InlineData("DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)")]                                    // deletion
    [InlineData("DELETE FROM Evidence WHERE Id > (SELECT MAX(Id) FROM Evidence) - 3")]                                // truncation of three
    [InlineData("UPDATE EvidenceTail SET LastHash = 'corrupted'")]                                                     // a corrupted tail
    [InlineData("DELETE FROM EvidenceTail")]                                                                           // a deleted tail
    [InlineData("UPDATE EvidenceTail SET LastId = LastId - 1")]                                                        // a lowered tail
    [InlineData("DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence); UPDATE EvidenceTail SET LastId = (SELECT MAX(Id) FROM Evidence), LastHash = (SELECT Hash FROM Evidence ORDER BY Id DESC LIMIT 1)")]   // newest deleted AND the tail lowered to match
    [InlineData("UPDATE Evidence SET DataJson = '{}' WHERE Id = (SELECT MAX(Id) FROM Evidence)")]                      // the newest record rewritten
    [InlineData("INSERT INTO Evidence (Id, TaskId, Kind, Type, DataJson, At, PrevHash, Hash) SELECT MAX(Id) + 1, NULL, 'Observed', 'forged', '{}', '2026-01-01 00:00:00', Hash, 'x' FROM Evidence")]   // a record added outside the app
    public async Task E_deletion_truncation_and_corruption_are_detected_after_a_restart(string sql)
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir)) { for (var i = 0; i < 4; i++) await Append(app, "t" + i); }
            Sql(dir, sql);
            await using var again = await StartAsync(dir);
            var c = await Ev(again).VerifyChainAsync();
            Assert.False(c.Ok, "the check says the log is fine after: " + sql);
        }
        finally { Cleanup(dir); }
    }

    // ---------- schema 2 -> 3 ----------

    private static void MakeVersion2(string dir) => Sql(dir, "DROP TABLE EvidenceTail; PRAGMA user_version = 2");

    [Fact]
    public async Task M_a_version_2_database_is_upgraded_to_3_with_its_data_a_copy_and_a_tail_that_matches_its_log()
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir)) { await Append(app, "one"); await Append(app, "two"); }
            MakeVersion2(dir);
            var evBefore = Dump(dir, "Evidence");
            await using var again = await StartAsync(dir);
            SqliteConnection.ClearAllPools();
            Assert.Equal(3, SchemaProbe.UserVersion(Path.Combine(dir, "autonomix.db")));
            Assert.Single(Directory.GetFiles(dir, "autonomix.db.before-upgrade-v2-*"));
            Assert.Equal(evBefore, Dump(dir, "Evidence").Take(evBefore.Length).ToArray());
            var tail = Dump(dir, "EvidenceTail").Single().Split('|');
            Assert.Equal(Newest(dir).ToString(), tail[1]);
            Assert.True((await Ev(again).VerifyChainAsync()).Ok);
            Assert.Equal(Newest(dir) + 1, (await Append(again, "after")).Id);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task M_an_upgrade_never_accepts_a_shorter_log_than_the_checkpoint_names()
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir)) { for (var i = 0; i < 3; i++) await Append(app, "t" + i); }
            File.Delete(Hw(dir));                                                                    // only the checkpoint file remembers the end
            Sql(dir, "DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)");
            MakeVersion2(dir);
            await using var again = await StartAsync(dir);
            Assert.False((await Ev(again).VerifyChainAsync()).Ok);                                   // the tail took the checkpoint's id, so the removal still shows
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task M_a_version_2_database_with_a_high_water_file_ahead_of_its_log_is_not_upgraded()
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir)) { for (var i = 0; i < 3; i++) await Append(app, "t" + i); }
            Sql(dir, "DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)");
            MakeVersion2(dir);
            var sha = SchemaProbe.Sha(Path.Combine(dir, "autonomix.db")); var hw = File.ReadAllBytes(Hw(dir));
            var e = await Assert.ThrowsAsync<SchemaUpgradeException>(() => StartAsync(dir));
            Assert.Contains("evidence.highwater", e.Message);
            SqliteConnection.ClearAllPools();
            Assert.Equal(2, SchemaProbe.UserVersion(Path.Combine(dir, "autonomix.db")));
            Assert.Equal(hw, File.ReadAllBytes(Hw(dir)));
            Assert.Empty(Directory.GetFiles(dir, "autonomix.db.before-upgrade-*"));
        }
        finally { Cleanup(dir); }
    }
}
