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
/// Work order 3, proof 4: fault injection around the evidence save and the checkpoint write. A fault is made at each point (before the database
/// commit, after it, while the temporary file is half written, before the rename, after the rename), as an I/O error, as a process death
/// (restart on what was left on disk) and as a cancellation. After every case: the checkpoint's id exists in the database with the same hash,
/// or the status is not "ok". Most of these are guards: they pass on the code as it was, and the one fix (the store catches every failure of
/// the write, not only I/O errors) has its own test.
/// </summary>
public class CheckpointFaultTests
{
    private sealed class Crash : Exception { }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-fault-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static string CpFile(string dir) => CheckpointFile.PathIn(dir);
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }
    private static string[] Temps(string dir) => Directory.GetFiles(dir, CheckpointFile.Name + ".tmp-*");

    private static async Task<WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task StopAsync(WebApplication a) { await a.DisposeAsync(); SqliteConnection.ClearAllPools(); }
    private static EvidenceService Ev(WebApplication a) => a.Services.GetRequiredService<EvidenceService>();
    private static EvidenceCheckpointStore Store(WebApplication a) => a.Services.GetRequiredService<EvidenceCheckpointStore>();
    private static Task Append(WebApplication a, string tag, CancellationToken ct = default) => Ev(a).AppendAsync(EvidenceKind.Observed, tag, null, new { tag }, ct);

    private static async Task<long> CountAsync(WebApplication a)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return await db.Evidence.LongCountAsync();
    }

    private static async Task SqlAsync(WebApplication a, string sql)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }

    /// <summary>The invariant, computed without the service's own comparison: the checkpoint's record exists with the same hash, or the status is not "ok".</summary>
    private static async Task<string> InvariantAsync(WebApplication a, string dir, bool mustBeOk)
    {
        var read = CheckpointFile.Read(CpFile(dir));
        var status = (await Ev(a).VerifyChainAsync()).Checkpoint!.Status;
        if (read.State == CheckpointFileState.Ok && read.Data!.Id > 0)
        {
            await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
            var stored = await db.Evidence.AsNoTracking().Where(x => x.Id == read.Data.Id).Select(x => x.Hash).FirstOrDefaultAsync();
            var exists = stored == read.Data.Hash;
            if (status is "ok" or "baseline" or "writeFailed") Assert.True(exists, $"status {status} but record #{read.Data.Id} is not stored with the checkpoint's hash");
            if (mustBeOk) Assert.True(exists, $"the checkpoint names record #{read.Data.Id}, which is not stored with that hash");
        }
        else if (mustBeOk) Assert.Fail("the checkpoint file is not readable: " + read.State);
        return status;
    }

    public static IEnumerable<object[]> Stages() => new[] { "before-commit", "after-commit", "temp-half", "before-rename", "after-rename" }.Select(s => new object[] { s });

    // ---------- an I/O error at each point ----------

    [Theory, MemberData(nameof(Stages))]
    public async Task An_io_error_at_each_point_leaves_the_checkpoint_naming_a_stored_record_and_a_restart_catches_up(string stage)
    {
        var dir = NewDir();
        try
        {
            string status;
            long stored;
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one"); await Append(app, "two");
                var before = await CountAsync(app);
                var armed = true;
                Store(app).Fault = s => { if (armed && s == stage) { armed = false; throw new IOException("injected at " + stage); } };

                var failed = false;
                try { await Append(app, "three"); } catch (IOException) { failed = true; }

                stored = await CountAsync(app);
                if (stage == "before-commit") { Assert.True(failed); Assert.Equal(before, stored); }            // nothing was stored
                else if (stage == "after-commit") { Assert.True(failed); Assert.Equal(before + 1, stored); }    // stored; the caller was told it failed (a process death looks the same)
                else { Assert.False(failed, "a failed checkpoint write must not fail the save"); Assert.Equal(before + 1, stored); }
                Assert.Empty(Temps(dir));   // a failed write cleans up its temporary file

                status = await InvariantAsync(app, dir, mustBeOk: true);
                Assert.NotEqual("failed", status);
                if (stage is "temp-half" or "before-rename") Assert.Equal("writeFailed", status);
            }

            await using var again = await StartAsync(dir);
            Assert.NotEqual("failed", await InvariantAsync(again, dir, mustBeOk: true));
            await Append(again, "four");
            Assert.Equal("ok", await InvariantAsync(again, dir, mustBeOk: true));
            Assert.Equal(await CountAsync(again), CheckpointFile.Read(CpFile(dir)).Data!.Id);   // caught up
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_failure_of_any_kind_while_writing_the_checkpoint_does_not_fail_the_save()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            var armed = true;
            Store(app).Fault = s => { if (armed && s == "before-rename") { armed = false; throw new InvalidOperationException("not an I/O error"); } };

            await Append(app, "two");   // the record is committed; the write fails after it

            Assert.Equal("writeFailed", await InvariantAsync(app, dir, mustBeOk: true));
            await Append(app, "three");
            Assert.Equal("ok", await InvariantAsync(app, dir, mustBeOk: true));
        }
        finally { Cleanup(dir); }
    }

    // ---------- a process death at each point: restart on what was left ----------

    [Theory, MemberData(nameof(Stages))]
    public async Task A_process_death_at_each_point_is_restarted_on_what_it_left(string stage)
    {
        var dir = NewDir();
        try
        {
            long count;
            await using (var app = await StartAsync(dir))
            {
                await Append(app, "one"); await Append(app, "two");
                // the death is simulated: the exception stops the save where a kill would, and the files are then left as a kill leaves them
                Store(app).Fault = s => { if (s == stage) throw new Crash(); };
                try { await Append(app, "three"); } catch (Crash) { }
                count = await CountAsync(app);
                Store(app).Fault = null;
            }
            var cp = CheckpointFile.Read(CpFile(dir)).Data!;
            // what a kill leaves that a thrown exception does not: the temporary file (half or whole), never a half-written checkpoint
            if (stage == "temp-half") File.WriteAllText(CpFile(dir) + ".tmp-dead", JsonSerializer.Serialize(cp)[..20]);
            if (stage == "before-rename") File.WriteAllText(CpFile(dir) + ".tmp-dead", JsonSerializer.Serialize(cp with { Id = count }));

            await using var again = await StartAsync(dir);

            Assert.Empty(Temps(dir));   // stale temporaries are removed at start, under the instance lock
            Assert.NotEqual("failed", await InvariantAsync(again, dir, mustBeOk: true));
            await Append(again, "four");
            Assert.Equal("ok", await InvariantAsync(again, dir, mustBeOk: true));
        }
        finally { Cleanup(dir); }
    }

    // ---------- cancellation at each point ----------

    [Theory, MemberData(nameof(Stages))]
    public async Task A_cancellation_at_each_point_either_stores_nothing_or_stores_the_record_and_its_checkpoint(string stage)
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            var before = await CountAsync(app);
            using var cts = new CancellationTokenSource();
            Store(app).Fault = s => { if (s == stage) cts.Cancel(); };

            var cancelled = false;
            try { await Append(app, "two", cts.Token); } catch (OperationCanceledException) { cancelled = true; }

            var after = await CountAsync(app);
            if (stage == "before-commit") { Assert.True(cancelled); Assert.Equal(before, after); }
            else { Assert.False(cancelled, "the commit was made; what follows it does not use the token"); Assert.Equal(before + 1, after); }
            Assert.Equal("ok", await InvariantAsync(app, dir, mustBeOk: true));
            Assert.Empty(Temps(dir));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_token_that_is_cancelled_before_the_call_stores_nothing()
    {
        var dir = NewDir();
        try
        {
            await using var app = await StartAsync(dir);
            await Append(app, "one");
            var before = await CountAsync(app);
            using var cts = new CancellationTokenSource(); cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Append(app, "two", cts.Token));
            Assert.Equal(before, await CountAsync(app));
            Assert.Equal("ok", await InvariantAsync(app, dir, mustBeOk: true));
        }
        finally { Cleanup(dir); }
    }

    // ---------- a mismatch whose latch cannot be written ----------

    [Fact]
    public async Task A_mismatch_whose_latch_cannot_be_written_is_still_reported_and_is_latched_at_the_next_chance_and_the_checkpoint_never_moves_past_it()
    {
        var dir = NewDir();
        try
        {
            string goodHash;
            await using (var app = await StartAsync(dir))
            {
                for (var i = 0; i < 3; i++) await Append(app, "r" + i);
                var cp = CheckpointFile.Read(CpFile(dir)).Data!;
                goodHash = cp.Hash;
                await SqlAsync(app, $"UPDATE \"Evidence\" SET \"Hash\" = '{new string('a', 64)}' WHERE \"Id\" = {cp.Id}");   // the checkpoint's record is rewritten

                Store(app).Fault = s => { if (s == "temp-half") throw new IOException("the disk refuses the checkpoint"); };
                await Append(app, "after tamper");   // detects the mismatch; the latch and the new position cannot be written

                var read = CheckpointFile.Read(CpFile(dir)).Data!;
                Assert.Null(read.Failure);                    // not latched yet
                Assert.Equal((cp.Id, goodHash), (read.Id, read.Hash));   // and not moved
                var check = await Ev(app).VerifyChainAsync();
                Assert.False(check.Ok);
                Assert.Equal("failed", check.Checkpoint!.Status);       // still reported, from the comparison itself

                Store(app).Fault = null;
                await Append(app, "next chance");

                var latched = CheckpointFile.Read(CpFile(dir)).Data!;
                Assert.NotNull(latched.Failure);
                Assert.Equal((cp.Id, goodHash), (latched.Id, latched.Hash));   // never moved past the mismatch
                Assert.True(latched.Failure!.HighestIssuedId >= await CountAsync(app));
            }

            await using var again = await StartAsync(dir);   // and it survives a restart
            Assert.Equal("failed", (await Ev(again).VerifyChainAsync()).Checkpoint!.Status);
            Assert.Equal(goodHash, CheckpointFile.Read(CpFile(dir)).Data!.Hash);
            Assert.NotNull(CheckpointFile.Read(CpFile(dir)).Data!.Failure);
        }
        finally { Cleanup(dir); }
    }
}
