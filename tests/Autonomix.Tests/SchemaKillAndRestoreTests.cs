using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;

namespace Autonomix.Tests;

/// <summary>Workstream D: the real program killed at different moments of a schema upgrade, and the documented restore from a before-upgrade copy, on throw-away folders.</summary>
public class SchemaKillAndRestoreTests
{
    /// <summary>Written to the file named by AMX_NOTES when it is set, so a run can report how many kills landed before the upgrade finished.</summary>
    private static void Note(string line) { var f = Environment.GetEnvironmentVariable("AMX_NOTES"); if (f != null) File.AppendAllText(f, line + "\n"); }

    private static void Cleanup(string dir) { SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }

    private static async Task<List<string>> FreshSchemaAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-fresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var c = await ChildHost.StartAsync(dir);
            Assert.False(c.Process.HasExited, c.Output);
            c.Kill();
            return SchemaProbe.Schema(Path.Combine(dir, "autonomix.db"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_kill_at_any_moment_of_the_upgrade_leaves_a_database_the_next_start_upgrades_to_the_same_schema_with_every_row_kept()
    {
        var fresh = await FreshSchemaAsync();
        var legacyRows = SchemaProbe.Rows(SchemaProbe.LegacyFixture);
        var killedMidway = 0;
        foreach (var delay in new[] { 0, 150, 300, 350, 380, 410, 440, 470, 520, 600, 800, 1000, 1500, 2200 })
        {
            var dir = SchemaProbe.NewDataDirWithLegacy();
            var file = Path.Combine(dir, "autonomix.db");
            try
            {
                var port = ChildHost.FreePort();
                var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in new[] { ChildHost.ApiDll(), "--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", dir, "--environment", "Production" }) psi.ArgumentList.Add(a);
                var p = System.Diagnostics.Process.Start(psi)!;
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                await Task.Delay(delay);
                if (!p.HasExited) { p.Kill(entireProcessTree: true); await p.WaitForExitAsync(); }
                // what the kill left: a version at the end of a whole step (0, 1 or 2). Whether the rest is whole is checked after the next start, below.
                var v = SchemaProbe.UserVersion(file);
                Assert.True(v >= 0 && v <= SchemaVersion.Current, $"after a kill at {delay} ms the version is {v}");
                if (v < SchemaVersion.Current) killedMidway++;
                Note($"kill after {delay} ms: version {v}, process had {(p.ExitCode == 0 ? "exited" : "been killed")}");

                using var again = await ChildHost.StartAsync(dir);
                Assert.False(again.Process.HasExited, $"delay {delay}: " + again.Output);
                again.Kill();
                Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
                Assert.Equal(fresh, SchemaProbe.Schema(file));
                var after = SchemaProbe.Rows(file);
                foreach (var (table, rows) in legacyRows)
                    foreach (var row in rows)
                        Assert.True(after.TryGetValue(table, out var set) && set.Any(r => r.StartsWith(row.Split('|')[0] + "|") || r.Contains(row)),
                            $"delay {delay}: a row of {table} was lost: {row[..Math.Min(80, row.Length)]}");
            }
            finally { Cleanup(dir); }
        }
        Note($"{killedMidway} of 14 kills came before the upgrade finished");
    }

    [Fact]
    public async Task The_before_upgrade_copy_is_the_old_database_and_the_documented_restore_brings_it_back_to_work()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var file = Path.Combine(dir, "autonomix.db");
        var legacySha = SchemaProbe.Sha(file);
        var legacyRows = SchemaProbe.Rows(file);
        try
        {
            // 1. a normal upgrade writes the copy under its final name
            using (var first = await ChildHost.StartAsync(dir)) { Assert.False(first.Process.HasExited, first.Output); first.Kill(); }
            var copy = Directory.GetFiles(dir, "autonomix.db.before-upgrade-v0-*").Single();
            Assert.Empty(Directory.GetFiles(dir, "*.attempt"));
            Assert.Equal(0, SchemaProbe.UserVersion(copy));
            Assert.Equal(legacyRows.Keys.OrderBy(x => x), SchemaProbe.Rows(copy).Keys.OrderBy(x => x));
            foreach (var (t, rows) in legacyRows) Assert.Equal(rows, SchemaProbe.Rows(copy)[t]);     // every row, byte for byte as text
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            Assert.True(File.Exists(Path.Combine(dir, "evidence.checkpoint")));

            // 2. the procedure of docs/09-CONFIGURATION.md: stop, copy over, remove -wal and -shm, move the checkpoint aside, start
            foreach (var s in new[] { "-wal", "-shm" }) if (File.Exists(file + s)) File.Delete(file + s);
            File.Copy(copy, file, overwrite: true);
            File.Move(Path.Combine(dir, "evidence.checkpoint"), Path.Combine(dir, "evidence.checkpoint.before-restore"));
            if (File.Exists(Path.Combine(dir, "evidence.highwater")))   // docs/09 step 4: both files go aside
                File.Move(Path.Combine(dir, "evidence.highwater"), Path.Combine(dir, "evidence.highwater.before-restore"));
            Assert.Equal(0, SchemaProbe.UserVersion(file));

            // 3. it starts, upgrades again, answers, and its evidence chain checks out
            using var host = await ChildHost.StartAsync(dir);
            Assert.False(host.Process.HasExited, host.Output);
            Assert.Equal(SchemaVersion.Current, SchemaProbe.UserVersion(file));
            var token = File.ReadAllText(Path.Combine(dir, "owner-token")).Trim();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{host.Port}") };
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var verify = await http.GetFromJsonAsync<JsonElement>("/api/evidence/verify");
            Assert.True(verify.GetProperty("ok").GetBoolean(), verify.ToString());
            Assert.True((await http.GetAsync("/api/agents")).IsSuccessStatusCode);
            var create = await http.PostAsJsonAsync("/api/projects", new { name = "after-restore", repoPath = Path.Combine(dir, "repos", "none"), baseRef = "main", verifyProfile = "x" });
            Assert.True((int)create.StatusCode < 500, "the restored platform failed on a write: " + await create.Content.ReadAsStringAsync());
            for (var i = 0; i < 2; i++) Assert.True((await http.PostAsync("/api/provider-keys/reset", null)).IsSuccessStatusCode);   // two more records after the restore
            var after = await http.GetFromJsonAsync<JsonElement>("/api/evidence/verify");
            Assert.True(after.GetProperty("ok").GetBoolean(), "after new records: " + after);
            host.Kill();
            using (var again = await ChildHost.StartAsync(dir))     // and after a restart
            {
                Assert.False(again.Process.HasExited, again.Output);
                using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{again.Port}") };
                http2.DefaultRequestHeaders.Authorization = new("Bearer", token);
                var v2 = await http2.GetFromJsonAsync<JsonElement>("/api/evidence/verify");
                Assert.True(v2.GetProperty("ok").GetBoolean(), "after a restart: " + v2);
                again.Kill();
            }
            Assert.True(File.Exists(Path.Combine(dir, "evidence.checkpoint.before-restore")));      // kept, never deleted
            Assert.NotEqual(legacySha, SchemaProbe.Sha(file));
        }
        finally { Cleanup(dir); }
    }
}
