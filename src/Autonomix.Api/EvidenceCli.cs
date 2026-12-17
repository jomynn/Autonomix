using System.Text.Json;
using Autonomix.Platform;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Api;

/// <summary>
/// <c>--export-checkpoint &lt;file&gt;</c> writes the evidence checkpoint to a file the Owner can keep elsewhere. <c>--verify-checkpoint &lt;file&gt;</c>
/// checks the log against such a file. Both open the database read-only (it can be in use by the running app), take no instance lock,
/// check the schema version first, and create nothing but the export file. Exit codes: 0 fine, 1 the check failed or was refused, 2 the
/// command could not be carried out.
/// </summary>
public static class EvidenceCli
{
    public const string Export = "--export-checkpoint", VerifyExport = "--verify-checkpoint";

    public static bool Handles(string[] args) => args.Contains(Export) || args.Contains(VerifyExport);

    public static async Task<int> RunAsync(string[] args, TextWriter @out, TextWriter err)
    {
        try { return await RunCoreAsync(args, @out, err); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Any database or file error becomes one short line and exit code 2, never an unhandled exception.
            var line = (e.GetBaseException().Message ?? e.GetType().Name).ReplaceLineEndings(" ").Trim();
            if (line.Length > 200) line = line[..200] + "…";
            err.WriteLine($"The command could not be carried out: {line}");
            return 2;
        }
    }

    private static async Task<int> RunCoreAsync(string[] args, TextWriter @out, TextWriter err)
    {
        var export = args.Contains(Export);
        var flag = export ? Export : VerifyExport;
        var i = Array.IndexOf(args, flag);
        if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) { err.WriteLine($"{flag} needs a file path."); return 2; }
        var target = Path.GetFullPath(args[i + 1]);

        var builder = WebApplication.CreateBuilder(args.Where((a, k) => k != i && k != i + 1).ToArray());
        var opts = new AutonomixOptions();
        builder.Configuration.GetSection(AutonomixOptions.Section).Bind(opts);
        var dataDir = Path.GetFullPath(string.IsNullOrWhiteSpace(opts.DataDir) ? Path.Combine(builder.Environment.ContentRootPath, "data") : opts.DataDir);
        var dbFile = Path.Combine(dataDir, "autonomix.db");
        if (!File.Exists(dbFile)) { err.WriteLine($"There is no database at {dbFile}."); return 2; }

        long version;
        try { version = SchemaVersion.Inspect(dbFile).Version; }
        catch (Exception e) { err.WriteLine($"The database cannot be read: {e.Message}"); return 2; }
        if (version > SchemaVersion.Current) { err.WriteLine(new SchemaTooNewException(dbFile, version, SchemaVersion.Current).Message); return SchemaTooNewException.ExitCode; }
        if (version < 2) { err.WriteLine($"This database is at schema version {version} and has no evidence checkpoint yet. Start the app once so it upgrades the database."); return 2; }

        opts.DataDir = dataDir;
        opts.InspectOnly = true;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(opts));
        services.AddAutonomixCore(new ModelRegistry());
        await using var provider = services.BuildServiceProvider();
        var evidence = provider.GetRequiredService<EvidenceService>();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

        if (!export)
        {
            CheckpointData? given;
            try { given = JsonSerializer.Deserialize<CheckpointData>(File.ReadAllBytes(target), json); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { err.WriteLine($"The export file cannot be read: {e.Message}"); return 2; }
            if (given == null || given.Format != CheckpointFile.Format || given.Hash == null) { err.WriteLine("The export file is not an evidence checkpoint export."); return 2; }

            var r = await evidence.VerifyAgainstExportAsync(given);
            @out.WriteLine(r.Ok ? $"OK: the log of {r.Records} records holds record #{given.Id} exactly as exported ({given.At:u})." : $"FAILED: {r.Reason}");
            foreach (var p in r.Problems ?? []) @out.WriteLine($"  #{p.Id}: {p.Reason}");
            return r.Ok ? 0 : 1;
        }

        // Export: the log is checked first, and nothing is exported while it fails, which includes a latched failure.
        var check = await evidence.VerifyChainAsync();
        if (!check.Ok)
        {
            err.WriteLine($"Refusing to export: the evidence check fails ({check.Checkpoint?.Status ?? "chain"}): {check.Reason}");
            return 1;
        }
        var read = CheckpointFile.Read(CheckpointFile.PathIn(dataDir));
        if (read.State != CheckpointFileState.Ok || read.Data!.Failure != null) { err.WriteLine("Refusing to export: the local checkpoint is not in a good state."); return 1; }
        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent)) { err.WriteLine($"The folder {parent} does not exist. Nothing was created."); return 2; }
        try
        {
            await using var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(fs, read.Data with { Failure = null }, json);
            await fs.FlushAsync();
        }
        catch (IOException e) { err.WriteLine($"Could not write {target}: {e.Message} (an existing file is never overwritten)."); return 2; }
        @out.WriteLine($"Exported the checkpoint (record #{read.Data.Id}, {read.Data.Count} records) to {target}. Keep it somewhere the database's machine cannot change.");
        return 0;
    }
}
