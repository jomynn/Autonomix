using System.Text.Json;
using System.Text.Json.Serialization;
using Autonomix.Platform.Evidence;

namespace Autonomix.Platform.Backup;

/// <summary>The backup was not made, or could not be looked at. Nothing in the data folder was changed.</summary>
public sealed class BackupException(string message) : Exception(message);

public sealed record BackupFile(string Name, long Bytes, string Sha256);

/// <summary>Where the evidence log of the copied database ends.</summary>
public sealed record BackupTail(long LastId, string LastHash);

/// <param name="Rows">Rows of every table of the source, counted while no one could write to it, before the copy was made.</param>
/// <param name="Problem">Why the copy did not pass its own check when it was made, or null. A damaged log can be backed up, but is not called good.</param>
public sealed record BackupManifest(string Format, int Version, DateTime CreatedAt, string Reason, long SchemaVersion, BackupTail Evidence,
    SortedDictionary<string, long> Rows, BackupFile[] Files, string? Problem)
{
    public const string FormatName = "autonomix.backup";
    public const int CurrentVersion = 1;
    public const string FileName = "manifest.json";
    public const string Database = "autonomix.db";

    /// <summary>What a backup holds besides its manifest. Nothing else is copied, and nothing else is accepted in one.</summary>
    public static readonly string[] Contents = [Database, CheckpointFile.Name, HighWaterFile.Name];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    };
}

/// <param name="Readable">False when the folder has no manifest that can be read: it is listed so that it is not overlooked, and not as a backup.</param>
public sealed record BackupInfo(string Name, bool Readable, DateTime? CreatedAt, string? Reason, long Bytes, long? EvidenceRecords, long? SchemaVersion, string? Problem);

/// <param name="Unfinished">Folders a backup left behind when the program stopped in the middle. They are not backups and are never removed automatically.</param>
/// <param name="Disk">Whether the folder is on the disk of the data: "same", "different" or "unknown" (<see cref="BackupDisk"/>). Warn unless it is "different".</param>
public sealed record BackupList(string Folder, int EveryHours, bool Running, IReadOnlyList<BackupInfo> Backups, IReadOnlyList<string> Unfinished, string? LastScheduledError, string Disk);

/// <param name="Warning">Set when the backup is there but something about it needs the Owner's attention.</param>
public sealed record BackupMade(BackupInfo Backup, string? Warning);
