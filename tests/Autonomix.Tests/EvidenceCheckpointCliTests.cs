using System.Diagnostics;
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

/// <summary>--export-checkpoint and --verify-checkpoint: read-only, no instance lock, and nothing created but the export.</summary>
public class EvidenceCheckpointCliTests
{
    private static string NewDir() => Path.Combine(Path.GetTempPath(), "autonomix-cli-" + Guid.NewGuid().ToString("N"));
    private static string[] Args(string dir) => ["--urls", $"http://127.0.0.1:{ChildHost.FreePort()}", "--Autonomix:DataDir", dir, "--environment", "Production"];
    private static void Cleanup(string dir) { try { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { } }

    private static async Task<WebApplication> StartAsync(string dir)
    {
        var app = ApiApp.Build(Args(dir));
        try { await ApiApp.InitialiseAsync(app); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task AppendAsync(WebApplication a, int n, string tag = "t")
    {
        for (var i = 0; i < n; i++) await a.Services.GetRequiredService<EvidenceService>().AppendAsync(EvidenceKind.Observed, tag, null, new { i });
    }

    private static async Task SqlAsync(WebApplication a, string sql)
    {
        await using var db = await a.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }

    private static async Task<(int Exit, string Output)> CliAsync(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(ChildHost.ApiDll());
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--Autonomix:DataDir"); psi.ArgumentList.Add(dir);
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, text);
    }

    // SQLite may add an empty -wal or a -shm when a read-only open meets a WAL database; that is accepted. Nothing else may appear.
    private static List<string> Names(string dir) => Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName)
        .Where(n => !n!.EndsWith("-wal") && !n.EndsWith("-shm")).Order().ToList()!;

    [Fact]
    public async Task Export_while_the_app_runs_creates_only_the_export_and_the_log_verifies_against_it()
    {
        var dir = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            using var running = await ChildHost.StartAsync(dir);
            Assert.False(running.Process.HasExited, running.Output);
            var names = Names(dir);
            var export = Path.Combine(outDir, "checkpoint.json");

            var (exit, text) = await CliAsync(dir, "--export-checkpoint", export);

            Assert.True(exit == 0, text);                  // works with the app running: no instance lock is needed
            Assert.True(File.Exists(export));
            Assert.Equal(["checkpoint.json"], Names(outDir));
            Assert.Equal(names, Names(dir));               // nothing was created in the data folder
            var (v, vtext) = await CliAsync(dir, "--verify-checkpoint", export);
            Assert.True(v == 0, vtext);
            Assert.Contains("OK", vtext);
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task Export_creates_no_companion_files_when_the_app_is_stopped()
    {
        var dir = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            await using (var app = await StartAsync(dir)) await AppendAsync(app, 4);
            SqliteConnection.ClearAllPools();
            var names = Names(dir);

            var (exit, text) = await CliAsync(dir, "--export-checkpoint", Path.Combine(outDir, "c.json"));

            Assert.True(exit == 0, text);
            Assert.Equal(names, Names(dir));     // no lock file and nothing else (SQLite's own -wal/-shm are not counted)
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task Export_is_refused_while_a_failure_is_latched_and_creates_nothing()
    {
        var dir = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            await using (var app = await StartAsync(dir))
            {
                await AppendAsync(app, 8);
                await SqlAsync(app, "DELETE FROM \"Evidence\" WHERE \"Id\" > 6");
                await AppendAsync(app, 1);   // the next append latches the failure
            }
            SqliteConnection.ClearAllPools();

            var (exit, text) = await CliAsync(dir, "--export-checkpoint", Path.Combine(outDir, "c.json"));

            Assert.Equal(1, exit);
            Assert.Contains("Refusing to export", text);
            Assert.Empty(Names(outDir));
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task A_database_and_checkpoint_replaced_together_pass_locally_and_fail_against_the_export()
    {
        var real = NewDir(); var fake = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            var export = Path.Combine(outDir, "c.json");
            await using (var app = await StartAsync(real)) await AppendAsync(app, 6, "real");
            SqliteConnection.ClearAllPools();
            Assert.Equal(0, (await CliAsync(real, "--export-checkpoint", export)).Exit);

            await using (var app = await StartAsync(fake)) await AppendAsync(app, 9, "forged");   // a different, internally consistent log
            SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(real, "autonomix.db*")) File.Delete(f);
            File.Copy(Path.Combine(fake, "autonomix.db"), Path.Combine(real, "autonomix.db"));
            File.Copy(Path.Combine(fake, "evidence.checkpoint"), Path.Combine(real, "evidence.checkpoint"), overwrite: true);

            await using (var app = await StartAsync(real))
                Assert.True((await app.Services.GetRequiredService<EvidenceService>().VerifyChainAsync()).Ok);   // passes locally
            SqliteConnection.ClearAllPools();

            var (exit, text) = await CliAsync(real, "--verify-checkpoint", export);
            Assert.Equal(1, exit);                                   // and fails against the copy kept elsewhere
            Assert.Contains("FAILED", text);
        }
        finally { Cleanup(real); Cleanup(fake); Cleanup(outDir); }
    }

    [Fact]
    public async Task A_log_that_only_grew_since_the_export_still_verifies_and_one_that_lost_its_tail_does_not()
    {
        var dir = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            var export = Path.Combine(outDir, "c.json");
            await using (var app = await StartAsync(dir)) await AppendAsync(app, 5);
            SqliteConnection.ClearAllPools();
            Assert.Equal(0, (await CliAsync(dir, "--export-checkpoint", export)).Exit);

            await using (var app = await StartAsync(dir)) await AppendAsync(app, 3);
            SqliteConnection.ClearAllPools();
            Assert.Equal(0, (await CliAsync(dir, "--verify-checkpoint", export)).Exit);

            await using (var app = await StartAsync(dir)) await SqlAsync(app, "DELETE FROM \"Evidence\" WHERE \"Id\" > 6");
            SqliteConnection.ClearAllPools();
            var (exit, text) = await CliAsync(dir, "--verify-checkpoint", export);
            Assert.Equal(1, exit);
            Assert.Contains("no record", text);
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task A_database_from_before_the_checkpoint_is_not_exported_and_nothing_is_created()
    {
        var dir = SchemaProbe.NewDataDirWithLegacy();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            var names = Names(dir);
            var (exit, text) = await CliAsync(dir, "--export-checkpoint", Path.Combine(outDir, "c.json"));

            Assert.Equal(2, exit);
            Assert.Contains("schema version 0", text);
            Assert.Equal(names, Names(dir));
            Assert.Empty(Names(outDir));
            Assert.Equal(0, SchemaProbe.UserVersion(Path.Combine(dir, "autonomix.db")));   // not upgraded by a read-only command
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }

    [Fact]
    public async Task An_existing_export_file_is_never_overwritten_and_a_bad_export_file_is_refused()
    {
        var dir = NewDir();
        var outDir = NewDir(); Directory.CreateDirectory(outDir);
        try
        {
            await using (var app = await StartAsync(dir)) await AppendAsync(app, 3);
            SqliteConnection.ClearAllPools();
            var export = Path.Combine(outDir, "c.json");
            File.WriteAllText(export, "keep me");

            var (exit, text) = await CliAsync(dir, "--export-checkpoint", export);
            Assert.Equal(2, exit);
            Assert.Equal("keep me", File.ReadAllText(export));

            var (bad, _) = await CliAsync(dir, "--verify-checkpoint", export);   // "keep me" is not an export
            Assert.Equal(2, bad);
        }
        finally { Cleanup(dir); Cleanup(outDir); }
    }
}
