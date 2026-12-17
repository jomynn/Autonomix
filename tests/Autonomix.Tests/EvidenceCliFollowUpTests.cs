using System.Diagnostics;
using Autonomix.Api;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Review of ENH-001: the commands never open the database immutable, turn any database error into exit 2, and startup removes stale checkpoint temp files.</summary>
public class EvidenceCliFollowUpTests
{
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-fu-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    /// <summary>A stopped data folder at schema version 2 with some records and no -wal or -shm left.</summary>
    private static async Task MakeAsync(string dir, int records = 5)
    {
        var app = ApiApp.Build(Args(dir));
        await ApiApp.InitialiseAsync(app);
        for (var i = 0; i < records; i++) await app.Services.GetRequiredService<EvidenceService>().AppendAsync(EvidenceKind.Observed, "t", null, new { i });
        await app.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(string dir, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var exit = await EvidenceCli.RunAsync([.. args, "--Autonomix:DataDir", dir], o, e);
        return (exit, o.ToString(), e.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void The_read_only_connection_is_never_immutable(bool wal, bool shm)
    {
        var dir = NewDir(); Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "x.db");
            File.WriteAllBytes(file, []);
            if (wal) File.WriteAllBytes(file + "-wal", []);
            if (shm) File.WriteAllBytes(file + "-shm", []);
            var cs = SchemaVersion.ReadOnlyConnectionString(file);
            Assert.DoesNotContain("immutable", cs, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Mode=ReadOnly", cs);
            Assert.Contains("Pooling=False", cs);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Verifying_beside_a_second_connection_that_keeps_opening_writing_and_closing_never_fails_on_a_healthy_database()
    {
        var dir = NewDir(); var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            await MakeAsync(dir);
            var export = Path.Combine(outDir, "cp.json");
            Assert.Equal(0, (await RunAsync(dir, "--export-checkpoint", export)).Exit);

            var stop = false;
            using (var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False"))
            { c.Open(); using var m = c.CreateCommand(); m.CommandText = "CREATE TABLE zz_churn(n INTEGER, pad TEXT)"; m.ExecuteNonQuery(); }
            var churn = Task.WhenAll(Enumerable.Range(0, 1).Select(_ => Task.Run(() =>
            {
                // Pooling off: the last connection to close removes the -wal, then the next one to open and write creates it again.
                var cs = $"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False;Default Timeout=30";
                                while (!Volatile.Read(ref stop))
                {
                    using var c = new SqliteConnection(cs);
                    c.Open();
                    using var m = c.CreateCommand();
                    // Enough pages that closing the connection checkpoints a lot into the main file, while a reader may be looking at it.
                    m.CommandText = "WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 300) INSERT INTO zz_churn SELECT n, hex(randomblob(2000)) FROM s";
                    m.ExecuteNonQuery();
                    c.Close();
                    Thread.Sleep(Random.Shared.Next(1, 6));   // a gap in which no connection is open and there is no -wal
                }
            })));

            var bad = new List<string>();
            for (var i = 0; i < 60; i++)
            {
                try
                {
                    var (exit, o, e) = await RunAsync(dir, "--verify-checkpoint", export);
                    if (exit != 0) bad.Add($"exit {exit}: {o} {e}");
                }
                catch (Exception ex) { bad.Add("unhandled: " + ex.Message); }
            }
            Volatile.Write(ref stop, true);
            await churn;
            Assert.True(bad.Count == 0, string.Join("\n", bad.Take(3)));
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Theory]
    [InlineData("--verify-checkpoint")]
    [InlineData("--export-checkpoint")]
    public async Task A_database_error_is_a_short_message_and_exit_2_never_an_unhandled_exception(string command)
    {
        var dir = NewDir(); var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            await MakeAsync(dir);
            var export = Path.Combine(outDir, "cp.json");
            Assert.Equal(0, (await RunAsync(dir, "--export-checkpoint", export)).Exit);
            if (command == "--export-checkpoint") File.Delete(export);

            // The version stays 2, the evidence table is gone: the first query fails.
            using (var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False"))
            {
                c.Open(); using var m = c.CreateCommand(); m.CommandText = "DROP TABLE Evidence"; m.ExecuteNonQuery();
            }

            var (exit, o, e) = await RunAsync(dir, command, export);
            Assert.Equal(2, exit);
            var text = o + e;
            Assert.DoesNotContain("   at ", text);
            Assert.True(text.Trim().Length is > 0 and < 400, text);
            Assert.False(File.Exists(export) && command == "--export-checkpoint");
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task Startup_removes_stale_checkpoint_temp_files_under_the_lock_and_nothing_else()
    {
        var dir = NewDir();
        try
        {
            await MakeAsync(dir);
            var stale = new[] { "evidence.checkpoint.tmp-" + Guid.NewGuid().ToString("N"), "evidence.checkpoint.tmp-" + Guid.NewGuid().ToString("N") };
            var keep = new[] { "evidence.checkpoint.saved", "evidence.checkpoint.moved-aside", "notes.tmp-1" };
            foreach (var f in stale.Concat(keep)) File.WriteAllText(Path.Combine(dir, f), "x");
            var cp = File.ReadAllBytes(Path.Combine(dir, CheckpointFile.Name));

            // A second instance is refused by the lock before it touches anything.
            var first = ApiApp.Build(Args(dir));
            try
            {
                Assert.All(stale, f => Assert.True(File.Exists(Path.Combine(dir, f)) == false, "removed by the first instance: " + f));
                foreach (var f in stale) File.WriteAllText(Path.Combine(dir, f), "x");   // put them back while the first one runs
                Assert.Throws<InstanceLockException>(() => ApiApp.Build(Args(dir)));
                Assert.All(stale, f => Assert.True(File.Exists(Path.Combine(dir, f)), "a refused instance changed the folder: " + f));
            }
            finally { await first.DisposeAsync(); SqliteConnection.ClearAllPools(); }

            Assert.All(keep, f => Assert.True(File.Exists(Path.Combine(dir, f)), f));
            Assert.Equal(cp, File.ReadAllBytes(Path.Combine(dir, CheckpointFile.Name)));
        }
        finally { Cleanup(dir); }
    }
}
