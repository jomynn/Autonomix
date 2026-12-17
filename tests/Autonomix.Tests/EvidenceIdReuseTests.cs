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
/// Round 2, work item 2. An evidence id handed out once is never handed out again, even when the newest rows were deleted and the checkpoint
/// cannot say where the log ended. Ids come from the rows, the checkpoint, the failure latch and the separate high-water file
/// (<c>evidence.highwater</c>); if none of the last three can be used, creating evidence is refused and nothing is reset, recreated or deleted.
/// </summary>
public class EvidenceIdReuseTests
{
    private sealed class Crash : Exception { }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-idreuse-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static string Cp(string dir) => CheckpointFile.PathIn(dir);
    private static string Hw(string dir) => HighWaterFile.PathIn(dir);
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    private static async Task<WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task StopAsync(WebApplication a) { await a.DisposeAsync(); SqliteConnection.ClearAllPools(); }
    private static EvidenceService Ev(WebApplication a) => a.Services.GetRequiredService<EvidenceService>();
    private static EvidenceCheckpointStore Store(WebApplication a) => a.Services.GetRequiredService<EvidenceCheckpointStore>();
    private static Task<EvidenceRecord> Append(WebApplication a, string tag, CancellationToken ct = default) => Ev(a).AppendAsync(EvidenceKind.Observed, tag, null, new { tag }, ct);

    private static async Task<List<long>> IdsAsync(WebApplication a)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
    }

    private static async Task DeleteNewestAsync(WebApplication a)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM Evidence WHERE Id = (SELECT MAX(Id) FROM Evidence)");
    }

    private static async Task<long> NewestAsync(WebApplication a) => (await IdsAsync(a)).Last();

    // ---------- the audit's case ----------

    [Fact]
    public async Task A_missing_checkpoint_and_a_deleted_newest_row_do_not_let_the_id_be_issued_again()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            for (var i = 0; i < 4; i++) await Append(app, "t" + i);
            var issued = await NewestAsync(app);
            File.Delete(Cp(dir));
            await DeleteNewestAsync(app);

            var next = await Append(app, "after");
            Assert.True(next.Id > issued, $"id {next.Id} was issued again (the deleted newest record had id {issued})");
            Assert.False(File.Exists(Cp(dir)));                 // not recreated
            var c = await Ev(app).VerifyChainAsync();
            Assert.False(c.Ok);                                  // the gap and the missing checkpoint are both still visible
            Assert.Contains(c.Problems!, p => p.Reason.Contains("gap"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task An_unreadable_checkpoint_and_a_deleted_newest_row_do_not_let_the_id_be_issued_again()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            for (var i = 0; i < 4; i++) await Append(app, "t" + i);
            var issued = await NewestAsync(app);
            File.WriteAllText(Cp(dir), "not json {");
            var before = File.ReadAllBytes(Cp(dir));
            await DeleteNewestAsync(app);

            var next = await Append(app, "after");
            Assert.True(next.Id > issued, $"id {next.Id} was issued again (the deleted newest record had id {issued})");
            Assert.Equal(before, File.ReadAllBytes(Cp(dir)));    // never replaced
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---------- fail closed when the high-water mark cannot be established ----------

    [Fact]
    public async Task With_no_usable_checkpoint_and_no_usable_high_water_file_new_evidence_is_refused_and_nothing_is_touched()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            for (var i = 0; i < 3; i++) await Append(app, "t" + i);
            await DeleteNewestAsync(app);
            File.Delete(Cp(dir));
            File.Delete(Hw(dir));
            var ids = await IdsAsync(app);

            var e = await Assert.ThrowsAsync<EvidenceIdUnavailableException>(() => Append(app, "refused"));
            Assert.Contains("restore evidence.checkpoint", e.Message);
            Assert.Equal(ids, await IdsAsync(app));              // nothing stored
            Assert.False(File.Exists(Cp(dir)));                  // nothing recreated
            Assert.False(File.Exists(Hw(dir)));
            Assert.False((await Ev(app).VerifyChainAsync()).Ok); // and the chain is never reported valid
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task An_unreadable_checkpoint_and_an_unreadable_high_water_file_refuse_and_neither_is_replaced()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one"); await Append(app, "two");
            File.WriteAllText(Cp(dir), "garbage"); File.WriteAllText(Hw(dir), "garbage too");
            var cpBytes = File.ReadAllBytes(Cp(dir)); var hwBytes = File.ReadAllBytes(Hw(dir));
            var ids = await IdsAsync(app);

            await Assert.ThrowsAsync<EvidenceIdUnavailableException>(() => Append(app, "refused"));
            Assert.Equal(ids, await IdsAsync(app));
            Assert.Equal(cpBytes, File.ReadAllBytes(Cp(dir)));
            Assert.Equal(hwBytes, File.ReadAllBytes(Hw(dir)));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task The_checkpoint_restored_from_an_export_is_the_recovery_and_evidence_flows_again()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one"); await Append(app, "two");
            var saved = File.ReadAllBytes(Cp(dir));              // what an export holds (same file format)
            File.Delete(Cp(dir)); File.Delete(Hw(dir));
            await Assert.ThrowsAsync<EvidenceIdUnavailableException>(() => Append(app, "refused"));
            File.WriteAllBytes(Cp(dir), saved);
            var rec = await Append(app, "again");
            Assert.True(rec.Id > 2);
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---------- a checkpoint that is behind (a failed write) ----------

    [Fact]
    public async Task A_failed_checkpoint_write_after_the_commit_and_then_a_deleted_newest_row_do_not_let_the_id_be_issued_again()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one"); await Append(app, "two");
            Store(app).Fault = s => { if (s == "temp-half") throw new IOException("injected"); };   // the checkpoint write fails; the save does not
            var last = await Append(app, "three");
            Store(app).Fault = null;
            Assert.Equal("writeFailed", (await Ev(app).VerifyChainAsync()).Checkpoint!.Status);   // the checkpoint is behind the log
            await DeleteNewestAsync(app);                         // the row the checkpoint never named

            var next = await Append(app, "four");
            Assert.True(next.Id > last.Id, $"id {next.Id} was issued again (it had been issued as {last.Id})");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_restart_after_a_checkpoint_failure_keeps_every_issued_id_unique()
    {
        var dir = NewDir();
        try
        {
            long issued;
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one");
                Store(app).Fault = s => { if (s == "before-rename") throw new IOException("injected"); };
                issued = (await Append(app, "two")).Id;           // stored; checkpoint stays behind, and so would a process death here
                await DeleteNewestAsync(app);
                File.Delete(Cp(dir));
            }
            await using var again = await StartAsync(dir);        // restart on what was left on disk
            var all = new List<long>(await IdsAsync(again));
            var rec = await Append(again, "after-restart");
            Assert.True(rec.Id > issued, $"id {rec.Id} was issued again (it had been issued as {issued})");
            Assert.Equal(all.Count + 1, (await IdsAsync(again)).Distinct().Count());
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_failed_high_water_write_does_not_fail_the_save_and_the_next_id_still_follows_the_log()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            Store(app).Fault = s => { if (s == "highwater-before-rename") throw new IOException("injected"); };
            var rec = await Append(app, "two");
            Store(app).Fault = null;
            var next = await Append(app, "three");
            Assert.Equal(rec.Id + 1, next.Id);
            Assert.Empty(Directory.GetFiles(dir, HighWaterFile.Name + ".tmp-*"));
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---------- cancellation and exceptions ----------

    [Theory]
    [InlineData("before-commit")]
    public async Task A_failure_or_cancellation_before_the_commit_burns_no_id_and_leaves_no_false_gap(string stage)
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            var before = (await IdsAsync(app)).Last();
            Store(app).Fault = s => { if (s == stage) throw new Crash(); };
            await Assert.ThrowsAsync<Crash>(() => Append(app, "dies"));
            using var cts = new CancellationTokenSource(); cts.Cancel();
            Store(app).Fault = null;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Append(app, "cancelled", cts.Token));
            var hw = HighWaterFile.Read(Hw(dir));
            Assert.Equal(before, hw.Id);                          // the high-water mark never ran ahead of what was stored

            var next = await Append(app, "next");
            Assert.Equal(before + 1, next.Id);
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);   // no gap was made by the failed attempts
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_failure_right_after_the_commit_keeps_the_record_stored_and_the_chain_valid_this_is_the_documented_window()
    {
        // Guard, not a claim of uniqueness: the high-water file is written after the commit (like the checkpoint), so a process death between
        // the two leaves it one behind. The record is stored and the chain is valid. Only if that one row is then deleted too, while the checkpoint
        // is also gone, could its id come back: docs/21 lists this window.
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            Store(app).Fault = s => { if (s == "after-commit") throw new Crash(); };
            await Assert.ThrowsAsync<Crash>(() => Append(app, "stored-but-reported-failed"));
            Store(app).Fault = null;
            Assert.True((await IdsAsync(app)).Count >= 2);   // the record was stored although the caller was told it failed
            Assert.True(HighWaterFile.Read(Hw(dir)).Id <= await NewestAsync(app));   // behind or equal, never ahead of the stored log
            var next = await Append(app, "next");
            Assert.Equal(await NewestAsync(app), next.Id);
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    // ---------- the existing behaviour that must not change ----------

    [Fact]
    public async Task With_a_good_checkpoint_the_new_file_changes_nothing_and_a_latched_failure_still_latches()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            for (var i = 0; i < 3; i++) await Append(app, "t" + i);
            Assert.True((await Ev(app).VerifyChainAsync()).Ok);
            Assert.Equal(await NewestAsync(app), HighWaterFile.Read(Hw(dir)).Id);

            var issued = await NewestAsync(app);
            await DeleteNewestAsync(app);
            var next = await Append(app, "after");               // the checkpoint notices: the failure is latched, ids stay above
            Assert.True(next.Id > issued);
            Assert.Equal("failed", (await Ev(app).VerifyChainAsync()).Checkpoint!.Status);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task An_unreadable_high_water_file_with_a_good_checkpoint_is_left_alone_and_evidence_continues()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            File.WriteAllText(Hw(dir), "garbage");
            var bytes = File.ReadAllBytes(Hw(dir));
            var rec = await Append(app, "two");
            Assert.Equal(bytes, File.ReadAllBytes(Hw(dir)));
            Assert.True(rec.Id > 1);
        }
        finally { Cleanup(dir); }
    }

    // ---------- round 3, item 2: the check itself looks at the high-water file ----------

    [Fact]
    public async Task With_the_checkpoint_one_behind_a_deleted_newest_row_is_reported_by_the_check_because_of_the_high_water_file()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one"); await Append(app, "two");
            Store(app).Fault = s => { if (s == "temp-half") throw new IOException("injected"); };   // the checkpoint write fails; the record is stored
            await Append(app, "three");
            Store(app).Fault = null;
            Assert.Equal("writeFailed", (await Ev(app).VerifyChainAsync()).Checkpoint!.Status);
            await DeleteNewestAsync(app);                          // the row the checkpoint never named: it still finds its own record

            var c = await Ev(app).VerifyChainAsync();
            Assert.False(c.Ok, "the log lost its newest record and the check still says ok");
            Assert.Equal("failed", c.Checkpoint!.Status);
            Assert.Contains("tail", c.Reason);   // the database tail names the record that is gone (and so would evidence.highwater)
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task The_check_stays_read_only_with_the_high_water_file_too()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one"); await Append(app, "two");
            await DeleteNewestAsync(app);
            var files = new[] { Cp(dir), Hw(dir) };
            var bytes = files.Select(File.ReadAllBytes).ToArray();
            var times = files.Select(File.GetLastWriteTimeUtc).ToArray();
            var ids = await IdsAsync(app);
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
            Assert.False((await Ev(app).VerifyChainAsync()).Ok);
            for (var i = 0; i < files.Length; i++) { Assert.Equal(bytes[i], File.ReadAllBytes(files[i])); Assert.Equal(times[i], File.GetLastWriteTimeUtc(files[i])); }
            Assert.Equal(ids, await IdsAsync(app));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally { Cleanup(dir); }
    }

    [Theory]
    [InlineData("before-commit")]
    [InlineData("after-commit")]
    [InlineData("temp-half")]
    [InlineData("before-rename")]
    [InlineData("highwater-before-rename")]
    public async Task A_failure_at_any_point_of_a_write_never_makes_the_check_fail_and_a_restart_agrees(string stage)
    {
        var dir = NewDir();
        try
        {
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one"); await Append(app, "two");
                var armed = true;
                Store(app).Fault = s => { if (armed && s == stage) { armed = false; throw new IOException("injected at " + stage); } };
                try { await Append(app, "three"); } catch (IOException) { }
                Store(app).Fault = null;
                var c = await Ev(app).VerifyChainAsync();
                Assert.NotEqual("failed", c.Checkpoint!.Status);
                Assert.True(c.Ok || c.Checkpoint.Status == "writeFailed", $"after a fault at {stage}: {c.Reason}");
            }
            await using var again = await StartAsync(dir);
            var v = await Ev(again).VerifyChainAsync();
            Assert.True(v.Ok, $"after a restart following a fault at {stage}: {v.Reason}");
            await Append(again, "four");
            Assert.True((await Ev(again).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_leftover_temporary_high_water_file_and_a_file_one_behind_are_what_a_kill_leaves_and_neither_fails_the_check()
    {
        var dir = NewDir();
        try
        {
            long newest;
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one"); await Append(app, "two"); await Append(app, "three");
                newest = await NewestAsync(app);
            }
            HighWaterFile.Write(Hw(dir), newest - 1, flush: true);   // as if the kill came after the commit of the newest record and before the file caught up
            File.WriteAllText(Hw(dir) + ".tmp-deadbeef", "{\"format\":1,\"i");   // a half-written temporary file of the killed write
            await using var again = await StartAsync(dir);           // the start under the lock removes stale temporaries
            Assert.Empty(Directory.GetFiles(dir, HighWaterFile.Name + ".tmp-*"));
            var v = await Ev(again).VerifyChainAsync();
            Assert.True(v.Ok, v.Reason);
            var rec = await Append(again, "four");
            Assert.True(rec.Id > newest);
            Assert.Equal(await NewestAsync(again), rec.Id);
            Assert.Equal(rec.Id, HighWaterFile.Read(Hw(dir)).Id);   // caught up
            Assert.True((await Ev(again).VerifyChainAsync()).Ok);
        }
        finally { Cleanup(dir); }
    }
}
