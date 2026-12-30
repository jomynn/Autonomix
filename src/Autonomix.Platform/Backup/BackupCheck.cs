using System.Security.Cryptography;
using System.Text.Json;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Backup;

/// <summary>NotCarriedOut: the folder is not a backup, or not one this build can read. That says nothing good about it.</summary>
public enum BackupVerdict { Passed, Failed, NotCarriedOut }
public sealed record BackupCheckResult(BackupVerdict Verdict, IReadOnlyList<string> Problems, BackupManifest? Manifest);

/// <summary>
/// A restore that is thrown away: the backup's files are copied into a new temporary folder and examined there. The backup itself is only
/// read, and the data folder in use is not known here at all. It shows that the backup is whole and agrees with itself; someone who
/// rewrites every file of it and the manifest is found only by comparing with a checkpoint kept elsewhere.
/// </summary>
public static class BackupCheck
{
    public const string TempPrefix = "autonomix-check-";
    private const long MaxManifestBytes = 4 * 1024 * 1024;

    public static async Task<BackupCheckResult> RunAsync(string path, CancellationToken ct = default)
    {
        static BackupCheckResult No(string why) => new(BackupVerdict.NotCarriedOut, [why], null);
        static BackupCheckResult Bad(BackupManifest? m, params string[] why) => new(BackupVerdict.Failed, why, m);

        if (!Directory.Exists(path)) return No($"There is no folder {path}.");
        var present = Directory.GetFileSystemEntries(path).Select(p => Path.GetFileName(p)!).ToHashSet(StringComparer.Ordinal);
        if (!present.Contains(BackupManifest.FileName))
            return present.Overlaps(BackupManifest.Contents) ? Bad(null, $"{BackupManifest.FileName} is missing, so what the backup should hold is not known.") : No($"{path} is not a backup: it has no {BackupManifest.FileName}.");
        BackupManifest m;
        try { m = ReadManifest(path); }
        catch (NotSupportedException e) { return No(e.Message); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return Bad(null, $"{BackupManifest.FileName} cannot be read: {e.Message}"); }

        var problems = new List<string>();
        if (m.Files.Contains(null!)) return Bad(null, $"{BackupManifest.FileName} holds an empty entry.");      // not refused by the reader
        if (!m.Files.Select(f => f.Name).Order(StringComparer.Ordinal).SequenceEqual(BackupManifest.Contents.Order(StringComparer.Ordinal)))
            problems.Add($"{BackupManifest.FileName} does not list exactly the files a backup holds.");
        problems.AddRange(BackupManifest.Contents.Where(f => !present.Contains(f)).Select(f => $"{f} is missing."));
        problems.AddRange(present.Except(BackupManifest.Contents).Where(f => f != BackupManifest.FileName).Select(f => $"{f} does not belong in a backup."));
        problems.AddRange(BackupManifest.Contents.Where(present.Contains).Where(f => !File.Exists(Path.Combine(path, f)) || new FileInfo(Path.Combine(path, f)).LinkTarget != null).Select(f => $"{f} is not a plain file."));
        if (problems.Count > 0) return new(BackupVerdict.Failed, problems, m);

        var temp = Path.Combine(Path.GetTempPath(), TempPrefix + Guid.NewGuid().ToString("N"));
        CreatePrivate(temp);
        try
        {
            foreach (var f in m.Files)
            {
                ct.ThrowIfCancellationRequested();
                // The copy is what is hashed and what is examined, so nothing can change between the two.
                var copy = Path.Combine(temp, f.Name);
                File.Copy(Path.Combine(path, f.Name), copy);
                if (Describe(copy) != f) problems.Add($"{f.Name} is not the file the backup was made with: its size or hash differs.");
            }
            if (problems.Count == 0) problems.AddRange(await ExamineAsync(temp, m.SchemaVersion, m.Evidence, m.Rows, ct));
        }
        finally { try { Directory.Delete(temp, true); } catch (IOException) { } }
        // Said when it was made: the source was already damaged, or the copy did not pass then.
        if (m.Problem != null) problems.Add("When it was made: " + m.Problem);
        return new(problems.Count == 0 ? BackupVerdict.Passed : BackupVerdict.Failed, problems, m);
    }

    /// <exception cref="NotSupportedException">Another kind of file, or a newer version.</exception>
    public static BackupManifest ReadManifest(string folder)
    {
        var file = new FileInfo(Path.Combine(folder, BackupManifest.FileName));
        if (file.Length > MaxManifestBytes) throw new InvalidDataException("it is too large");
        var bytes = File.ReadAllBytes(file.FullName);
        using (var doc = JsonDocument.Parse(bytes))
        {
            // Read first and by itself, so that a newer version is said to be newer and not damaged.
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("it names no format");
            if (f.GetString() != BackupManifest.FormatName) throw new NotSupportedException("This is not an Autonomix backup.");
            if (!doc.RootElement.TryGetProperty("version", out var v) || !v.TryGetInt32(out var n)) throw new InvalidDataException("it names no version");
            if (n != BackupManifest.CurrentVersion) throw new NotSupportedException($"This backup has format version {n}; this build reads version {BackupManifest.CurrentVersion}.");
        }
        return JsonSerializer.Deserialize<BackupManifest>(bytes, BackupManifest.Json) ?? throw new InvalidDataException("it is empty");
    }

    public static BackupFile Describe(string file)
    {
        using var s = File.OpenRead(file);
        return new BackupFile(Path.GetFileName(file), s.Length, Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant());
    }

    /// <summary>Only this user may look inside: a backup holds conversations and code.</summary>
    internal static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The rows of every table, through a connection the caller has opened.</summary>
    internal static SortedDictionary<string, long> CountRows(SqliteConnection c, SqliteTransaction? tx = null)
    {
        var names = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) names.Add(r.GetString(0));
        }
        var rows = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var n in names) rows[n] = (long)Scalar(c, $"SELECT count(*) FROM \"{n.Replace("\"", "\"\"")}\"", tx)!;
        return rows;
    }

    internal static object? Scalar(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    internal static BackupTail? Tail(SqliteConnection c, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT \"LastId\", \"LastHash\" FROM \"EvidenceTail\" WHERE \"Id\" = 1";
        using var r = cmd.ExecuteReader();
        return r.Read() ? new BackupTail(r.GetInt64(0), r.GetString(1)) : null;
    }

    /// <summary>Examines a data folder that nobody uses, read-only: SQLite's own check, version, rows, the end of the log, and the evidence chain with its files.</summary>
    internal static async Task<List<string>> ExamineAsync(string folder, long version, BackupTail tail, SortedDictionary<string, long> rows, CancellationToken ct)
    {
        var problems = new List<string>();
        var file = Path.Combine(folder, BackupManifest.Database);
        try
        {
            using (var c = new SqliteConnection(SchemaVersion.ReadOnlyConnectionString(file)))
            {
                c.Open();
                if (Scalar(c, "PRAGMA integrity_check(1)") as string is var state && state != "ok") { problems.Add("The database is damaged: " + state); return problems; }
                var v = (long)Scalar(c, "PRAGMA user_version")!;
                if (v != version) problems.Add($"The database has schema version {v}, not {version} as the source had.");
                var have = CountRows(c);
                foreach (var t in rows.Keys.Union(have.Keys).Order(StringComparer.Ordinal))
                {
                    long? was = rows.TryGetValue(t, out var a) ? a : null, now = have.TryGetValue(t, out var b) ? b : null;
                    if (was != now) problems.Add($"Table {t} has {now?.ToString() ?? "no"} rows; the source had {was?.ToString() ?? "no such table"}.");
                }
                if (Tail(c) is var t0 && t0 != tail) problems.Add($"The evidence log ends at record #{t0?.LastId.ToString() ?? "(unknown)"}, which is not the end recorded for the source (#{tail.LastId}).");
            }
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Options.Create(new AutonomixOptions { DataDir = folder, InspectOnly = true }));
            services.AddAutonomixCore(new ModelRegistry());
            await using var provider = services.BuildServiceProvider();
            var chain = await provider.GetRequiredService<EvidenceService>().VerifyChainAsync(ct);
            if (!chain.Ok) problems.Add("The evidence check fails: " + chain.Reason);
            if (HighWaterFile.Read(HighWaterFile.PathIn(folder)) is { State: not HighWaterState.Ok } hw) problems.Add($"{HighWaterFile.Name} cannot be used: {hw.Error ?? "it is missing"}");
        }
        catch (Exception e) when (e is SqliteException or InvalidCastException or FormatException or InvalidOperationException)
        {
            problems.Add("The database cannot be read: " + e.GetBaseException().Message);
        }
        return problems;
    }
}
