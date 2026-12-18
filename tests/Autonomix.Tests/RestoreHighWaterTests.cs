using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;

namespace Autonomix.Tests;

/// <summary>
/// Round 3, item 1: the documented restore (docs/09) with the real program. A v0 database is upgraded, records are added, the before-upgrade copy is
/// restored. With <c>evidence.checkpoint</c> AND <c>evidence.highwater</c> moved aside the restored database works and its chain stays valid through new
/// records and a restart. With evidence.highwater left behind (the old procedure) the start stops before anything is changed and says which files to move.
/// </summary>
public class RestoreHighWaterTests
{
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    private static HttpClient Client(ChildHost h, string dir)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{h.Port}") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dir, "owner-token")).Trim());
        return http;
    }

    private static async Task AppendViaApiAsync(HttpClient http, int n)
    {
        for (var i = 0; i < n; i++) Assert.True((await http.PostAsync("/api/provider-keys/reset", null)).IsSuccessStatusCode);   // one evidence record each
    }

    private static async Task<JsonElement> VerifyAsync(HttpClient http) => await http.GetFromJsonAsync<JsonElement>("/api/evidence/verify");

    private static long Newest(string file)
    {
        using var c = SchemaProbe.Open(file);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(Id), 0) FROM Evidence";
        return (long)cmd.ExecuteScalar()!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_documented_restore_keeps_the_chain_valid_and_a_restore_that_leaves_the_high_water_file_is_refused_before_anything_changes(bool moveHighWaterAside)
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            // upgrade the v0 database, then add records so the log is longer than the copy's
            long afterUpgrade;
            using (var first = await ChildHost.StartAsync(dir))
            {
                Assert.False(first.Process.HasExited, first.Output);
                using var http = Client(first, dir);
                await AppendViaApiAsync(http, 5);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                first.Kill();
            }
            afterUpgrade = Newest(file);
            var copy = Directory.GetFiles(dir, "autonomix.db.before-upgrade-v0-*").Single();
            Assert.True(File.Exists(Path.Combine(dir, "evidence.highwater")));
            Assert.Equal(afterUpgrade, HighWaterFile.Read(Path.Combine(dir, "evidence.highwater")).Id);

            // the procedure of docs/09: stop, copy over, remove -wal and -shm, move the checkpoint (and the high-water file) aside
            foreach (var s in new[] { "-wal", "-shm" }) if (File.Exists(file + s)) File.Delete(file + s);
            File.Copy(copy, file, overwrite: true);
            File.Move(Path.Combine(dir, "evidence.checkpoint"), Path.Combine(dir, "evidence.checkpoint.before-restore"));
            if (moveHighWaterAside) File.Move(Path.Combine(dir, "evidence.highwater"), Path.Combine(dir, "evidence.highwater.before-restore"));
            var restoredSha = SchemaProbe.Sha(file);
            var restoredNewest = Newest(file);
            Assert.True(restoredNewest < afterUpgrade);

            if (!moveHighWaterAside)
            {
                var hwBytes = File.ReadAllBytes(Path.Combine(dir, "evidence.highwater"));
                var copiesBefore = Directory.GetFiles(dir, "autonomix.db.before-upgrade-*").OrderBy(x => x).ToArray();
                using var refused = await ChildHost.StartAsync(dir);
                Assert.True(await refused.WaitForExitAsync(), "it should have stopped: " + refused.Output);
                Assert.Equal(SchemaUpgradeException.ExitCode, refused.Process.ExitCode);
                Assert.Contains("evidence.highwater", refused.Output);
                Assert.Contains("evidence.checkpoint", refused.Output);
                Assert.Contains("move", refused.Output);
                Assert.Equal(restoredSha, SchemaProbe.Sha(file));                      // the database is byte for byte as it was restored
                Assert.Equal(0, SchemaProbe.UserVersion(file));
                Assert.Equal(hwBytes, File.ReadAllBytes(Path.Combine(dir, "evidence.highwater")));   // never deleted, lowered or replaced
                Assert.False(File.Exists(Path.Combine(dir, "evidence.checkpoint")));   // nothing was created either
                Assert.Empty(Directory.GetFiles(dir, "*.attempt"));
                Assert.Equal(copiesBefore, Directory.GetFiles(dir, "autonomix.db.before-upgrade-*").OrderBy(x => x).ToArray());   // no new copy was made

                // following what it said makes it start
                File.Move(Path.Combine(dir, "evidence.highwater"), Path.Combine(dir, "evidence.highwater.before-restore"));
            }

            // starts, upgrades again, takes a new baseline; two or more new records; the chain is valid; restart; valid again
            using (var host = await ChildHost.StartAsync(dir))
            {
                Assert.False(host.Process.HasExited, host.Output);
                using var http = Client(host, dir);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                await AppendViaApiAsync(http, 3);
                var v = await VerifyAsync(http);
                Assert.True(v.GetProperty("ok").GetBoolean(), v.ToString());
                host.Kill();
            }
            var afterRestore = Newest(file);
            Assert.True(afterRestore >= restoredNewest + 3);
            using (var again = await ChildHost.StartAsync(dir))
            {
                Assert.False(again.Process.HasExited, again.Output);
                using var http = Client(again, dir);
                var v = await VerifyAsync(http);
                Assert.True(v.GetProperty("ok").GetBoolean(), "after a restart: " + v);
                await AppendViaApiAsync(http, 1);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                again.Kill();
            }
            Assert.True(File.Exists(Path.Combine(dir, "evidence.checkpoint.before-restore")));
            Assert.True(File.Exists(Path.Combine(dir, "evidence.highwater.before-restore")));   // kept, never deleted
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Kills_at_random_moments_while_records_are_written_never_make_the_check_fail()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var rnd = new Random(7);
        try
        {
            for (var round = 0; round < 6; round++)
            {
                var host = await ChildHost.StartAsync(dir);
                try
                {
                    Assert.False(host.Process.HasExited, host.Output);
                    using var http = Client(host, dir);
                    using var stop = new CancellationTokenSource();
                    var writers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
                    {
                        while (!stop.IsCancellationRequested) { try { await http.PostAsync("/api/provider-keys/reset", null, stop.Token); } catch { } }
                    })).ToArray();
                    await Task.Delay(rnd.Next(60, 700));
                    host.Kill();                     // a kill while a record, the checkpoint or the high-water file is being written
                    stop.Cancel();
                    await Task.WhenAll(writers);
                }
                finally { host.Dispose(); }

                using var next = await ChildHost.StartAsync(dir);
                Assert.False(next.Process.HasExited, next.Output);
                using var h2 = Client(next, dir);
                var v = await VerifyAsync(h2);
                Assert.True(v.GetProperty("ok").GetBoolean(), $"round {round}: a kill made the check fail: {v}");
                var hw = HighWaterFile.Read(Path.Combine(dir, "evidence.highwater"));
                if (hw.State == HighWaterState.Ok) Assert.True(hw.Id <= Newest(Path.Combine(dir, "autonomix.db")), "the high-water file ran ahead of the log");
                next.Kill();
            }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task The_before_upgrade_v2_copy_made_by_the_new_step_restores_by_the_documented_procedure_and_a_stray_high_water_file_is_refused()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        try
        {
            using (var first = await ChildHost.StartAsync(dir)) { Assert.False(first.Process.HasExited, first.Output); first.Kill(); }
            SqliteConnection.ClearAllPools();
            using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))   // opening it recovers what the kill left in the -wal file
            {
                c.Open(); using var cmd = c.CreateCommand();
                cmd.CommandText = "DROP TABLE EvidenceTail; PRAGMA user_version = 2; PRAGMA wal_checkpoint(TRUNCATE)";   // a version 2 database
                cmd.ExecuteNonQuery();
            }
            foreach (var f in Directory.GetFiles(dir, "autonomix.db.before-upgrade-*")) File.Delete(f);

            using (var up = await ChildHost.StartAsync(dir))        // the 2 -> 3 step makes its copy and adds records after it
            {
                Assert.False(up.Process.HasExited, up.Output);
                using var http = Client(up, dir);
                await AppendViaApiAsync(http, 3);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                up.Kill();
            }
            var copy = Directory.GetFiles(dir, "autonomix.db.before-upgrade-v2-*").Single();
            Assert.Equal(2, SchemaProbe.UserVersion(copy));
            var copyNewest = Newest(copy);
            Assert.True(Newest(file) > copyNewest);

            foreach (var s in new[] { "-wal", "-shm" }) if (File.Exists(file + s)) File.Delete(file + s);
            File.Copy(copy, file, overwrite: true);
            var kept = copy + ".evidence";
            Assert.True(Directory.Exists(kept), "the step must keep the evidence files that match its copy");
            Assert.True(File.Exists(Path.Combine(kept, "evidence.checkpoint")));
            // the procedure of docs/09: the checkpoint that matched the copy goes back; the newer high-water file is left in place first -> refused
            File.Move(Path.Combine(dir, "evidence.checkpoint"), Path.Combine(dir, "evidence.checkpoint.before-restore"));
            File.Copy(Path.Combine(kept, "evidence.checkpoint"), Path.Combine(dir, "evidence.checkpoint"));
            using (var refused = await ChildHost.StartAsync(dir))
            {
                Assert.True(await refused.WaitForExitAsync(), refused.Output);
                Assert.Equal(SchemaUpgradeException.ExitCode, refused.Process.ExitCode);
                Assert.Equal(2, SchemaProbe.UserVersion(file));
            }
            File.Move(Path.Combine(dir, "evidence.highwater"), Path.Combine(dir, "evidence.highwater.before-restore"));
            if (File.Exists(Path.Combine(kept, "evidence.highwater"))) File.Copy(Path.Combine(kept, "evidence.highwater"), Path.Combine(dir, "evidence.highwater"));
            using (var host = await ChildHost.StartAsync(dir))
            {
                Assert.False(host.Process.HasExited, host.Output);
                using var http = Client(host, dir);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                await AppendViaApiAsync(http, 2);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean());
                host.Kill();
            }
            using (var again = await ChildHost.StartAsync(dir))
            {
                Assert.False(again.Process.HasExited, again.Output);
                using var http = Client(again, dir);
                Assert.True((await VerifyAsync(http)).GetProperty("ok").GetBoolean(), "after a restart");
                again.Kill();
            }
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
        }
        finally { Cleanup(dir); }
    }
}
