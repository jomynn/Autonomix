using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Api;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Backup;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>ENH-018: a backup is complete or not there, belongs to one moment, and can be checked without touching the data in use.</summary>
public class BackupTests
{
    private static async Task<TestHost> HostAsync(int records = 5, Action<Autonomix.Platform.Config.AutonomixOptions>? configure = null)
    {
        var h = new TestHost(configure);
        await h.AddAgentAndWorkspaceAsync();
        for (var i = 0; i < records; i++) await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "note", null, new { i });
        return h;
    }

    private static string PathOf(TestHost h, BackupMade b) => Path.Combine(h.Get<BackupService>().Folder, b.Backup.Name);
    private static string Temp() => Path.Combine(Path.GetTempPath(), "autonomix-bk-" + Guid.NewGuid().ToString("N"));

    private static string CopyOf(string dir)
    {
        var to = Directory.CreateDirectory(Temp()).FullName;
        foreach (var f in Directory.GetFiles(dir)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        return to;
    }

    private static void Sql(string file, string sql)
    {
        using var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Makes the manifest agree with the files again, as someone who edits a backup on purpose would.</summary>
    private static void Reseal(string dir)
    {
        var path = Path.Combine(dir, BackupManifest.FileName);
        var m = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var f in m["files"]!.AsArray())
        {
            var bytes = File.ReadAllBytes(Path.Combine(dir, f!["name"]!.GetValue<string>()));
            f["bytes"] = bytes.Length;
            f["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        File.WriteAllText(path, m.ToJsonString());
    }

    // ---------- what is in it ----------

    [Fact]
    public async Task A_backup_holds_the_three_files_of_one_moment_and_passes_its_check()
    {
        using var h = await HostAsync();
        var made = await h.Get<BackupService>().MakeAsync("owner");
        var dir = PathOf(h, made);

        Assert.Null(made.Warning);
        Assert.Equal(["autonomix.db", "evidence.checkpoint", "evidence.highwater", "manifest.json"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order());
        var r = await BackupCheck.RunAsync(dir);
        Assert.True(r.Verdict == BackupVerdict.Passed, string.Join("; ", r.Problems));
        Assert.Equal(5, r.Manifest!.Evidence.LastId);
        Assert.Equal(5, r.Manifest.Rows["Evidence"]);
        Assert.Equal(1, r.Manifest.Rows["Agents"]);
        Assert.Equal(5, CheckpointFile.Read(CheckpointFile.PathIn(dir)).Data!.Id);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));

        // Making it is recorded, after the moment it holds, with what identifies it and without a path.
        var rec = (await h.Get<EvidenceService>().ListAsync(null, 1)).Single();
        Assert.Equal("backup_created", rec.Type);
        Assert.Contains(made.Backup.Name, rec.DataJson);
        Assert.Contains(r.Manifest.Files.Single(f => f.Name == "autonomix.db").Sha256, rec.DataJson);
        Assert.DoesNotContain(h.DataDir, rec.DataJson);
        Assert.Equal(made.Backup.Name, Assert.Single(h.Get<BackupService>().List().Backups).Name);
    }

    [Fact]
    public async Task While_others_write_every_backup_still_belongs_to_one_moment()
    {
        using var h = await HostAsync();
        using var stop = new CancellationTokenSource();
        var written = 0;
        var writers = Enumerable.Range(0, 4).Select(n => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (n % 2 == 0) await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "busy", null, new { n });
                else
                {
                    await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();       // a write that makes no evidence
                    db.Messages.Add(new Message { SessionId = "s", TaskId = "t", Role = "user", Content = "x" });
                    await db.SaveChangesAsync();
                }
                Interlocked.Increment(ref written);
            }
        })).ToArray();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var before = Volatile.Read(ref written);
                var made = await h.Get<BackupService>().MakeAsync("owner");
                Assert.Null(made.Warning);
                var dir = PathOf(h, made);
                var r = await BackupCheck.RunAsync(dir);
                Assert.True(r.Verdict == BackupVerdict.Passed, string.Join("; ", r.Problems));
                var tail = r.Manifest!.Evidence.LastId;
                Assert.Equal((tail, tail), (CheckpointFile.Read(CheckpointFile.PathIn(dir)).Data!.Id, HighWaterFile.Read(HighWaterFile.PathIn(dir)).Id));
                while (Volatile.Read(ref written) < before + 8) await Task.Delay(5);                                  // the writers go on
            }
        }
        finally { stop.Cancel(); await Task.WhenAll(writers); }
        Assert.True((await h.Get<EvidenceService>().VerifyChainAsync()).Ok);
    }

    /// <summary>The race above is a matter of luck. Here a write starts exactly where it would do harm, and must wait.</summary>
    [Theory]
    [InlineData("held", true)]             // evidence is held back from the start, so the files cannot lag behind the copy
    [InlineData("counted", false)]         // a write that makes no evidence cannot come between the count and the copy
    [InlineData("database-copied", true)]
    public async Task A_write_that_starts_in_the_middle_waits_until_the_copy_is_done(string stage, bool withEvidence)
    {
        using var h = await HostAsync();
        var s = h.Get<BackupService>();
        var store = h.Get<EvidenceCheckpointStore>();
        Task? write = null;
        using var reached = new ManualResetEventSlim();
        var early = false;
        s.Fault = at =>
        {
            if (at != stage) return;
            store.Fault = x => { if (x == "before-commit") reached.Set(); };
            write = Task.Run(async () =>
            {
                if (withEvidence) { await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "late", null, new { }); return; }
                await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
                db.Messages.Add(new Message { SessionId = "s", TaskId = "t", Role = "user", Content = "late" });
                await db.SaveChangesAsync();
                reached.Set();
            });
            early = reached.Wait(700);
        };
        var made = await s.MakeAsync("owner");
        await write!.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(early, "the write went through while the backup was being taken");
        Assert.True(reached.IsSet);
        var r = await BackupCheck.RunAsync(PathOf(h, made));
        Assert.True(r.Verdict == BackupVerdict.Passed, string.Join("; ", r.Problems));
        Assert.Equal((5L, 0L), (r.Manifest!.Evidence.LastId, r.Manifest.Rows["Messages"]));
    }

    // ---------- interrupted ----------

    [Theory]
    [InlineData("held")]
    [InlineData("counted")]
    [InlineData("database-copied")]
    [InlineData("files-copied")]
    [InlineData("before-manifest")]
    [InlineData("before-rename")]
    public async Task A_stop_at_any_point_leaves_no_backup_and_the_next_one_works(string stage)
    {
        using var h = await HostAsync();
        var s = h.Get<BackupService>();
        s.Fault = at => { if (at == stage) throw new SimulatedCrash(); };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.MakeAsync("owner"));
        Assert.Empty(s.List().Backups);
        Assert.Single(s.List().Unfinished);

        s.Fault = null;
        await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "after", null, new { });                   // nothing is still held
        Assert.Equal(BackupVerdict.Passed, (await BackupCheck.RunAsync(PathOf(h, await s.MakeAsync("owner")))).Verdict);
        Assert.Single(s.List().Backups);
        Assert.Single(s.List().Unfinished);                                                                          // shown, not removed
    }

    [Fact]
    public async Task A_failure_is_reported_and_leaves_nothing_behind()
    {
        using var h = await HostAsync();
        var s = h.Get<BackupService>();
        s.Fault = at => { if (at == "files-copied") throw new IOException("disk full"); };
        Assert.Contains("disk full", (await Assert.ThrowsAsync<BackupException>(() => s.MakeAsync("owner"))).Message);
        Assert.Empty(s.List().Backups);
        Assert.Empty(s.List().Unfinished);
    }

    [Fact]
    public async Task The_real_process_killed_in_the_middle_leaves_no_backup_and_starts_again()
    {
        var dir = Directory.CreateDirectory(Temp()).FullName;
        try
        {
            using (var first = await ChildHost.StartAsync(dir)) { }
            Sql(Path.Combine(dir, "autonomix.db"), "CREATE TABLE \"Filler\" (\"B\" BLOB); INSERT INTO \"Filler\" VALUES (randomblob(150000000)), (randomblob(150000000))");
            var folder = Path.Combine(dir, "backups");
            using (var app = await ChildHost.StartAsync(dir))
            {
                using var c = Owner(dir, app.Port);
                var call = c.PostAsync("/api/backup", null);
                var until = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < until && !(Directory.Exists(folder) && Directory.GetFiles(folder, "autonomix.db", SearchOption.AllDirectories).Any(f => new FileInfo(f).Length > 0))) await Task.Delay(1);
                app.Kill();
                await app.WaitForExitAsync();
                await Assert.ThrowsAnyAsync<Exception>(async () => (await call).EnsureSuccessStatusCode());
            }
            Assert.NotEmpty(Directory.GetDirectories(folder));
            Assert.DoesNotContain(Directory.GetDirectories(folder), d => Path.GetFileName(d).StartsWith("backup-"));
            Sql(Path.Combine(dir, "autonomix.db"), "DROP TABLE \"Filler\"");

            using var again = await ChildHost.StartAsync(dir);
            using var o = Owner(dir, again.Port);
            var list = await o.GetFromJsonAsync<JsonElement>("/api/backup");
            Assert.Equal((0, 1), (list.GetProperty("backups").GetArrayLength(), list.GetProperty("unfinished").GetArrayLength()));
            Assert.True((await o.PostAsync("/api/backup", null)).IsSuccessStatusCode);
            Assert.True((await o.GetFromJsonAsync<JsonElement>("/api/evidence/verify")).GetProperty("ok").GetBoolean());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    private static HttpClient Owner(string dir, int port)
    {
        var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dir, ApiApp.TokenFileName)).Trim());
        return c;
    }

    // ---------- damaged ----------

    public static TheoryData<string, bool> Damages()
    {
        var d = new TheoryData<string, bool>();
        foreach (var f in new[] { "autonomix.db", "evidence.checkpoint", "evidence.highwater", "manifest.json" }) { d.Add("missing:" + f, false); d.Add("flip:" + f, false); d.Add("cut:" + f, false); d.Add("empty:" + f, false); }
        foreach (var reseal in new[] { false, true })
            foreach (var x in new[] { "row removed", "row added", "record removed", "record edited", "newest record removed", "table removed", "table added", "tail removed", "older checkpoint", "checkpoint failed", "higher mark" }) d.Add(x, reseal);
        foreach (var x in new[] { "count edited", "tail edited", "version edited", "file dropped from the manifest", "empty entry", "extra file", "problem noted" }) d.Add(x, true);
        return d;
    }

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task A_damaged_backup_does_not_pass(string what, bool reseal)
    {
        using var h = await HostAsync();
        var dir = CopyOf(PathOf(h, await h.Get<BackupService>().MakeAsync("owner")));
        try
        {
            string At(string f) => Path.Combine(dir, f);
            var db = At("autonomix.db");
            void Manifest(Action<JsonNode> change) { var m = JsonNode.Parse(File.ReadAllText(At("manifest.json")))!; change(m); File.WriteAllText(At("manifest.json"), m.ToJsonString()); }
            void Checkpoint(Func<CheckpointData, CheckpointData> change) => CheckpointFile.Write(At(CheckpointFile.Name), change(CheckpointFile.Read(At(CheckpointFile.Name)).Data!), false);
            if (what.Split(':') is [var how, var file])
            {
                var bytes = File.ReadAllBytes(At(file));
                if (how == "missing") File.Delete(At(file));
                else if (how == "flip") { bytes[bytes.Length / 2] ^= 0x15; File.WriteAllBytes(At(file), bytes); }
                else File.WriteAllBytes(At(file), how == "cut" ? bytes[..(bytes.Length * 2 / 3)] : []);
            }
            else switch (what)
                {
                    case "row removed": Sql(db, "DELETE FROM \"Agents\""); break;
                    case "row added": Sql(db, "INSERT INTO \"Workspaces\" SELECT 'new', \"Name\", \"RootPath\", \"Kind\", \"ReadOnly\", \"CreatedAt\" FROM \"Workspaces\" LIMIT 1"); break;
                    case "record removed": Sql(db, "DELETE FROM \"Evidence\" WHERE \"Id\" = 2"); break;
                    case "record edited": Sql(db, "UPDATE \"Evidence\" SET \"DataJson\" = '{}' WHERE \"Id\" = 2"); break;
                    case "newest record removed": Sql(db, "DELETE FROM \"Evidence\" WHERE \"Id\" = 5"); break;
                    case "table removed": Sql(db, "DROP TABLE \"Approvals\""); break;
                    case "table added": Sql(db, "CREATE TABLE \"Extra\" (\"A\" TEXT)"); break;
                    case "tail removed": Sql(db, "DELETE FROM \"EvidenceTail\""); break;
                    case "older checkpoint": Checkpoint(c => c with { Id = 3 }); break;
                    case "checkpoint failed": Checkpoint(c => c with { Failure = new CheckpointFailure(5, "x", "y", "z", DateTime.UtcNow, 5) }); break;
                    case "higher mark": HighWaterFile.Write(At(HighWaterFile.Name), 99, false); break;
                    case "count edited": Manifest(m => m["rows"]!["Agents"] = 7); break;
                    case "tail edited": Manifest(m => m["evidence"]!["lastId"] = 4); break;
                    case "version edited": Manifest(m => m["schemaVersion"] = 2); break;
                    case "file dropped from the manifest": Manifest(m => m["files"]!.AsArray().RemoveAt(1)); break;
                    case "empty entry": Manifest(m => m["files"]!.AsArray().Add(null)); break;
                    case "extra file": File.WriteAllText(At("owner-token"), "x"); break;
                    case "problem noted": Manifest(m => m["problem"] = "the source was damaged"); break;
                    default: throw new ArgumentException(what);
                }
            if (reseal && what is not ("file dropped from the manifest" or "empty entry")) Reseal(dir);
            var r = await BackupCheck.RunAsync(dir);
            Assert.True(r.Verdict == BackupVerdict.Failed, $"{r.Verdict}: {string.Join("; ", r.Problems)}");
            Assert.NotEmpty(r.Problems);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task What_is_not_a_backup_or_is_from_a_newer_build_is_not_carried_out()
    {
        using var h = await HostAsync();
        var dir = CopyOf(PathOf(h, await h.Get<BackupService>().MakeAsync("owner")));
        var other = Directory.CreateDirectory(Temp()).FullName;
        try
        {
            File.WriteAllText(Path.Combine(other, "notes.txt"), "x");
            foreach (var p in new[] { other, Path.Combine(other, "nothing"), Path.Combine(other, "notes.txt") })
                Assert.Equal(BackupVerdict.NotCarriedOut, (await BackupCheck.RunAsync(p)).Verdict);
            var file = Path.Combine(dir, "manifest.json");
            var text = File.ReadAllText(file);
            foreach (var (from, to) in new[] { ("\"version\": 1", "\"version\": 2"), ("autonomix.backup", "something.else") })
            {
                Assert.Contains(from, text);
                File.WriteAllText(file, text.Replace(from, to));
                Assert.Equal(BackupVerdict.NotCarriedOut, (await BackupCheck.RunAsync(dir)).Verdict);
            }
        }
        finally { Directory.Delete(dir, true); Directory.Delete(other, true); }
    }

    [Fact]
    public async Task A_log_that_already_fails_is_copied_but_never_called_good_and_without_a_checkpoint_nothing_is_made()
    {
        using var h = await HostAsync();
        var s = h.Get<BackupService>();
        Sql(Path.Combine(h.DataDir, "autonomix.db"), "UPDATE \"Evidence\" SET \"DataJson\" = '{}' WHERE \"Id\" = 2");
        var made = await s.MakeAsync("owner");
        Assert.NotNull(made.Warning);
        Assert.NotNull(made.Backup.Problem);
        Assert.Equal(BackupVerdict.Failed, (await BackupCheck.RunAsync(PathOf(h, made))).Verdict);

        foreach (var name in new[] { CheckpointFile.Name, HighWaterFile.Name })
        {
            var path = Path.Combine(h.DataDir, name);
            var keep = File.ReadAllBytes(path);
            File.Delete(path);
            Assert.Contains(name, (await Assert.ThrowsAsync<BackupException>(() => s.MakeAsync("owner"))).Message);
            File.WriteAllText(path, "{broken");
            Assert.Contains(name, (await Assert.ThrowsAsync<BackupException>(() => s.MakeAsync("owner"))).Message);
            File.WriteAllBytes(path, keep);
        }
        Assert.Single(s.List().Backups);
        Assert.Empty(s.List().Unfinished);
    }

    // ---------- the command, the API, a real restore ----------

    private static async Task<(int Exit, string Text)> CommandAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() };
        foreach (var a in args.Prepend(ChildHost.ApiDll())) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, text);
    }

    private static Dictionary<string, string> Fingerprint(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(dir, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + File.GetLastWriteTimeUtc(f).Ticks);

    [Fact]
    public async Task A_restore_into_an_empty_folder_starts_passes_the_chain_check_and_has_the_counts_of_the_source()
    {
        var f = new ApiFixture();
        await f.InitializeAsync();
        var restored = Directory.CreateDirectory(Temp()).FullName;
        try
        {
            using var c = f.Client();
            await f.App.Services.GetRequiredService<AccessTokenService>().CreateAsync("kept", ["read"], 1);
            var agents = (await c.GetFromJsonAsync<JsonElement>("/api/agents")).GetArrayLength();
            var records = (await c.GetFromJsonAsync<JsonElement>("/api/evidence/verify")).GetProperty("records").GetInt64();
            var res = await c.PostAsync("/api/backup", null);
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            var made = await res.Content.ReadFromJsonAsync<JsonElement>();
            var list = await c.GetFromJsonAsync<JsonElement>("/api/backup");
            Assert.Equal(0, list.GetProperty("everyHours").GetInt32());                   // off unless the Owner turns it on
            var dir = Path.Combine(list.GetProperty("folder").GetString()!, made.GetProperty("backup").GetProperty("name").GetString()!);

            var before = Fingerprint(dir);
            var data = CheckpointFile.Read(CheckpointFile.PathIn(f.DataDir)).Data;
            var temps = Directory.GetDirectories(Path.GetTempPath(), BackupCheck.TempPrefix + "*").Length;
            var (exit, text) = await CommandAsync("--check-backup", dir);                  // while the app runs
            Assert.True(exit == 0, text);
            Assert.StartsWith("OK", text);
            Assert.Equal(before, Fingerprint(dir));                                        // the backup is not touched either
            Assert.Equal(data, CheckpointFile.Read(CheckpointFile.PathIn(f.DataDir)).Data);
            Assert.True(Directory.GetDirectories(Path.GetTempPath(), BackupCheck.TempPrefix + "*").Length <= temps);

            foreach (var file in Directory.GetFiles(dir))
            {
                var body = Encoding.Latin1.GetString(File.ReadAllBytes(file));
                Assert.DoesNotContain(f.Token, body);
                if (Path.GetFileName(file) != BackupManifest.FileName) File.Copy(file, Path.Combine(restored, Path.GetFileName(file)));
            }
            using var app = await ChildHost.StartAsync(restored);
            using var o = Owner(restored, app.Port);
            Assert.NotEqual(f.Token, o.DefaultRequestHeaders.Authorization!.Parameter);    // a new Owner token
            var chain = await o.GetFromJsonAsync<JsonElement>("/api/evidence/verify");
            Assert.True(chain.GetProperty("ok").GetBoolean(), chain.GetRawText());
            Assert.Equal((agents, records), ((await o.GetFromJsonAsync<JsonElement>("/api/agents")).GetArrayLength(), chain.GetProperty("records").GetInt64()));
            Assert.Equal("kept", (await o.GetFromJsonAsync<JsonElement>("/api/access-tokens")).GetProperty("tokens")[0].GetProperty("name").GetString());

            File.WriteAllText(Path.Combine(dir, "evidence.highwater"), "{}");
            (exit, text) = await CommandAsync("--check-backup", dir);
            Assert.True(exit == 1 && text.Contains("FAILED"), text);
            Assert.Equal(2, (await CommandAsync("--check-backup", restored + "-none")).Exit);
            Assert.Equal(2, (await CommandAsync("--check-backup")).Exit);
        }
        finally { await f.DisposeAsync(); try { Directory.Delete(restored, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Only_the_owner_can_make_or_list_backups_and_one_runs_at_a_time()
    {
        var f = new ApiFixture();
        await f.InitializeAsync();
        try
        {
            var tokens = f.App.Services.GetRequiredService<AccessTokenService>();
            foreach (var scopes in new[] { AccessScopes.All, [AccessScopes.AuditRead] })
            {
                using var c = f.Client(auth: false);
                c.DefaultRequestHeaders.Authorization = new("Bearer", (await tokens.CreateAsync("t", scopes, 1)).Secret);
                foreach (var (m, p) in new[] { ("GET", "/api/backup"), ("GET", "/api/Backup/"), ("HEAD", "/api/backup"), ("GET", "/api/backup/x"), ("POST", "/api/backup"), ("DELETE", "/api/backup/x") })
                    Assert.True((await c.SendAsync(new HttpRequestMessage(new(m), p))).StatusCode == HttpStatusCode.Forbidden, $"{m} {p}");
            }
            using var owner = f.Client();
            var s = f.App.Services.GetRequiredService<BackupService>();
            using var inside = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            s.Fault = at => { if (at == "files-copied") { inside.Set(); go.Wait(TimeSpan.FromSeconds(20)); } };
            var first = owner.PostAsync("/api/backup", null);
            Assert.True(inside.Wait(TimeSpan.FromSeconds(20)));
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync("/api/backup", null)).StatusCode);
            go.Set();
            Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        }
        finally { await f.DisposeAsync(); }
    }

    // ---------- by time ----------

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task By_time_is_off_by_default_and_when_on_makes_one_when_due_and_never_removes_any()
    {
        var clock = new Clock();
        using var h = new TestHost(null, s => s.AddSingleton<TimeProvider>(clock));
        await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "note", null, new { });
        var b = h.Get<BackupService>();
        Assert.Equal(0, new Autonomix.Platform.Config.AutonomixOptions().Backup.EveryHours);
        Assert.False(await b.TickAsync());

        h.Options.Backup.EveryHours = 24;
        Assert.True(await b.TickAsync());
        Assert.False(await b.TickAsync());
        clock.Now += TimeSpan.FromHours(23);
        Assert.False(await b.TickAsync());
        clock.Now += TimeSpan.FromHours(1.1);
        Assert.True(await b.TickAsync());
        clock.Now += TimeSpan.FromDays(400);
        Assert.True(await b.TickAsync());
        Assert.Equal(3, b.List().Backups.Count);

        // A failure is kept for the Owner to see, and is not tried again at once.
        clock.Now += TimeSpan.FromHours(25);
        b.Fault = _ => throw new IOException("disk full");
        Assert.False(await b.TickAsync());
        Assert.Contains("disk full", b.List().LastScheduledError);
        b.Fault = null;
        Assert.False(await b.TickAsync());
        clock.Now += TimeSpan.FromHours(1.1);
        Assert.True(await b.TickAsync());
        Assert.Null(b.List().LastScheduledError);
        Assert.Equal(4, b.List().Backups.Count);
    }

    [Fact]
    public async Task The_backup_folder_can_be_set_and_must_be_a_full_path()
    {
        var other = Temp();
        using var h = await HostAsync(configure: o => o.Backup.Folder = other);
        try
        {
            var made = await h.Get<BackupService>().MakeAsync("owner");
            Assert.True(File.Exists(Path.Combine(other, made.Backup.Name, "autonomix.db")));
            Assert.False(Directory.Exists(Path.Combine(h.DataDir, "backups")));
            h.Options.Backup.Folder = "relative/folder";
            await Assert.ThrowsAsync<BackupException>(() => h.Get<BackupService>().MakeAsync("owner"));
        }
        finally { Directory.Delete(other, true); }
    }
}
