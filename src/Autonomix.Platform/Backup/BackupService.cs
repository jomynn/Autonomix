using System.Text.Json;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Backup;

/// <summary>
/// Copies the database, <c>evidence.checkpoint</c> and <c>evidence.highwater</c> as they are at one moment. Everything is written into a
/// folder with a temporary name, checked, and renamed when complete, so a folder named <c>backup-…</c> is always a whole one. The Owner
/// token and the provider key files are not copied. Nothing is ever deleted here except what a failed attempt has just written itself.
/// </summary>
public sealed class BackupService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IOptions<AutonomixOptions> options, TimeProvider clock)
{
    public const string Prefix = "backup-", PartialPrefix = ".partial-";
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim _one = new(1, 1);
    private volatile string? _scheduledError;
    private DateTime? _failedAt;

    public string? LastScheduledError => _scheduledError;

    /// <summary>Fault-injection point for tests (null in production), called with the name of the stage just finished.</summary>
    internal Action<string>? Fault { get; set; }

    public string Folder
    {
        get
        {
            var set = options.Value.Backup.Folder.Trim();
            if (set.Length == 0) return Path.Combine(options.Value.DataDir, "backups");
            return Path.IsPathFullyQualified(set) ? Path.GetFullPath(set) : throw new BackupException("Autonomix:Backup:Folder must be a full path");
        }
    }

    /// <param name="reason">"owner" or "schedule".</param>
    public async Task<BackupMade> MakeAsync(string reason, CancellationToken ct = default)
    {
        if (!await _one.WaitAsync(0, ct)) throw new BackupException("a backup is already running");
        try { return await Task.Run(() => MakeOneAsync(reason, ct), ct); }
        finally { _one.Release(); }
    }

    private async Task<BackupMade> MakeOneAsync(string reason, CancellationToken ct)
    {
        var root = Folder;
        var at = clock.GetUtcNow().UtcDateTime;
        var name = $"{Prefix}{at:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var partial = Path.Combine(root, PartialPrefix + name);
        BackupManifest manifest;
        try
        {
            Directory.CreateDirectory(root);
            BackupCheck.CreatePrivate(partial);
            var file = Path.Combine(partial, BackupManifest.Database);
            long version;
            BackupTail tail;
            SortedDictionary<string, long> rows;

            // No evidence can be written while this is held, so the two files and the database end at the same record.
            using (var hold = await evidence.HoldAsync(ct))
            {
                if (hold.Checkpoint.State != CheckpointFileState.Ok) throw new BackupException($"{CheckpointFile.Name} is {hold.Checkpoint.State.ToString().ToLowerInvariant()}, so a complete backup cannot be made. The evidence check says what to do.");
                if (hold.HighWater.State != HighWaterState.Ok) throw new BackupException($"{HighWaterFile.Name} is {hold.HighWater.State.ToString().ToLowerInvariant()}, so a complete backup cannot be made. The evidence check says what to do.");

                Fault?.Invoke("held");
                string source;
                await using (var db = await factory.CreateDbContextAsync(ct)) source = db.Database.GetConnectionString()!;
                source = new SqliteConnectionStringBuilder(source) { Pooling = false }.ToString();
                using var counting = new SqliteConnection(source);
                counting.Open();
                // An immediate transaction keeps out every other writer, also those that make no evidence, until the copy is done. So the
                // counts, taken from the source itself, are of exactly what is copied. Readers are not held up.
                using var alone = counting.BeginTransaction(deferred: false);
                version = (long)BackupCheck.Scalar(counting, "PRAGMA user_version", alone)!;
                rows = BackupCheck.CountRows(counting, alone);
                tail = BackupCheck.Tail(counting, alone) ?? throw new BackupException("the evidence tail is missing from the database, so a complete backup cannot be made. The evidence check says what to do.");
                Fault?.Invoke("counted");
                using (var copying = new SqliteConnection(source))
                {
                    copying.Open();
                    using var cmd = copying.CreateCommand();
                    cmd.CommandTimeout = 0;
                    cmd.CommandText = $"VACUUM INTO '{file.Replace("'", "''")}'";
                    cmd.ExecuteNonQuery();
                }
                Fault?.Invoke("database-copied");
                foreach (var f in new[] { CheckpointFile.Name, HighWaterFile.Name }) File.Copy(Path.Combine(options.Value.DataDir, f), Path.Combine(partial, f));
                Fault?.Invoke("files-copied");
            }

            var problems = await BackupCheck.ExamineAsync(partial, version, tail, rows, ct);
            foreach (var side in new[] { "-wal", "-shm", "-journal" }) File.Delete(file + side);      // left by reading the copy
            foreach (var f in BackupManifest.Contents) ToDisk(Path.Combine(partial, f));
            Fault?.Invoke("before-manifest");
            manifest = new BackupManifest(BackupManifest.FormatName, BackupManifest.CurrentVersion, at, reason, version, tail, rows,
                BackupManifest.Contents.Select(f => BackupCheck.Describe(Path.Combine(partial, f))).ToArray(), problems.Count == 0 ? null : string.Join(" ", problems.Take(5)));
            var list = Path.Combine(partial, BackupManifest.FileName);
            await File.WriteAllBytesAsync(list, JsonSerializer.SerializeToUtf8Bytes(manifest, BackupManifest.Json), ct);
            ToDisk(list);
            Fault?.Invoke("before-rename");
            Directory.Move(partial, Path.Combine(root, name));
        }
        catch (Exception e) when (e is not SimulatedCrash)
        {
            // Only this attempt's own folder, by its exact name.
            try { if (Directory.Exists(partial)) Directory.Delete(partial, true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            if (e is IOException or UnauthorizedAccessException or SqliteException) throw new BackupException("The backup could not be made: " + e.Message);
            throw;
        }

        // The backup is there from here on, whatever happens to its record.
        var warning = manifest.Problem == null ? null : "The backup was made, but it does not pass its check: " + manifest.Problem;
        try
        {
            await evidence.AppendAsync(EvidenceKind.Executed, "backup_created", null, new
            {
                name, reason, evidence = manifest.Evidence, manifest.SchemaVersion, ok = manifest.Problem == null,
                files = manifest.Files.Select(f => new { f.Name, f.Bytes, f.Sha256 }),
            }, CancellationToken.None);
        }
        catch (Exception e) when (e is not SimulatedCrash) { warning = string.Join(" ", new[] { warning, "The backup was made, but its evidence record could not be written: " + e.Message }.OfType<string>()); }
        return new BackupMade(Info(Path.Combine(root, name)), warning);
    }

    private static void ToDisk(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        s.Flush(flushToDisk: true);
    }

    /// <summary>The backups in the folder, newest first, by their manifests. The files are not checked here: that is <c>--check-backup</c>.</summary>
    public BackupList List()
    {
        var root = Folder;
        var folders = Directory.Exists(root) ? Directory.GetDirectories(root) : [];
        return new BackupList(root, Math.Max(options.Value.Backup.EveryHours, 0), _one.CurrentCount == 0,
            folders.Where(d => Path.GetFileName(d).StartsWith(Prefix, StringComparison.Ordinal)).Select(Info).OrderByDescending(b => b.CreatedAt ?? DateTime.MinValue).ThenByDescending(b => b.Name, StringComparer.Ordinal).ToList(),
            _one.CurrentCount == 0 ? [] : folders.Select(d => Path.GetFileName(d)!).Where(n => n.StartsWith(PartialPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList(),
            _scheduledError, BackupDisk.Of(options.Value.DataDir, root));
    }

    private static BackupInfo Info(string folder)
    {
        var name = Path.GetFileName(folder)!;
        long bytes = 0;
        try
        {
            bytes = new DirectoryInfo(folder).GetFiles().Sum(f => f.Length);
            var m = BackupCheck.ReadManifest(folder);
            return new BackupInfo(name, true, m.CreatedAt, m.Reason, bytes, m.Rows.GetValueOrDefault("Evidence"), m.SchemaVersion, m.Problem);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            return new BackupInfo(name, false, null, null, bytes, null, null, "its manifest cannot be read: " + e.Message);
        }
    }

    /// <summary>Makes a backup if the Owner asked for them by time and the newest is old enough. True if one was made.</summary>
    public async Task<bool> TickAsync(CancellationToken ct = default)
    {
        var hours = options.Value.Backup.EveryHours;
        if (hours <= 0 || _one.CurrentCount == 0) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        if (_failedAt is { } f && now - f < RetryAfter && now >= f) return false;
        try
        {
            // The newest backup of any kind counts. One dated in the future (the clock was set back) does not hold the next one up.
            if (List().Backups.Any(b => b.CreatedAt is { } at && at <= now && now - at < TimeSpan.FromHours(hours))) return false;
            var made = await MakeAsync("schedule", ct);
            _failedAt = null;
            _scheduledError = made.Warning;
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _failedAt = now;
            _scheduledError = $"{now:u}: {e.Message}";
            return false;
        }
    }
}

public sealed class BackupRunner(BackupService backups, ILogger<BackupRunner> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var before = backups.LastScheduledError;
                await backups.TickAsync(ct);
                if (backups.LastScheduledError is { } e && e != before) log.LogWarning("scheduled backup: {Problem}", e);
            }
        }
        catch (OperationCanceledException) { }
    }
}
