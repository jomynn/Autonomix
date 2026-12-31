using System.Text;
using System.Text.Json;
using Autonomix.Platform.Config;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Evidence;

/// <summary>
/// Written when a check finds that the log does not match its checkpoint. From then on the checkpoint stays at its last good value
/// (<see cref="CheckpointData.Id"/>, <see cref="CheckpointData.Hash"/>) and only <see cref="HighestIssuedId"/> moves, so a later append
/// can never reuse an id that was handed out, and the failure survives a restart.
/// </summary>
public sealed record CheckpointFailure(long ExpectedId, string ExpectedHash, string Found, string Reason, DateTime FirstSeen, long HighestIssuedId);

/// <summary>Where the evidence log should end: the newest record's id and hash and the number of records, with the time it was written.</summary>
public sealed record CheckpointData(int Format, long Id, string Hash, long Count, DateTime At, bool Baseline, string? Note, CheckpointFailure? Failure);

/// <summary>Thrown by a test's fault hook to stand for the process dying at that point: nothing after it runs, and no store swallows it. Never thrown in production.</summary>
internal sealed class SimulatedCrash : Exception { }

public enum CheckpointFileState { Missing, Unreadable, Ok }

public sealed record CheckpointRead(CheckpointFileState State, CheckpointData? Data, string? Error);

/// <summary>The checkpoint file in the data folder. Written atomically (temporary file, flush, rename); never written by a read.</summary>
public static class CheckpointFile
{
    public const string Name = "evidence.checkpoint";
    public const int Format = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathIn(string dataDir) => Path.Combine(dataDir, Name);

    public static CheckpointRead Read(string path)
    {
        if (!File.Exists(path)) return new(CheckpointFileState.Missing, null, null);
        try
        {
            var data = JsonSerializer.Deserialize<CheckpointData>(File.ReadAllBytes(path), Json);
            if (data == null || data.Format != Format || data.Id < 0 || data.Count < 0 || data.Hash == null || (data.Id > 0 && data.Hash.Length != 64))
                return new(CheckpointFileState.Unreadable, null, "the checkpoint file is not in the expected form");
            return new(CheckpointFileState.Ok, data, null);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(CheckpointFileState.Unreadable, null, e.Message);
        }
    }

    /// <param name="flush">Force the data to the disk before the rename. Without it a power loss can leave the checkpoint older than the log, which is allowed.</param>
    /// <param name="fault">Called at "temp-half" (half of the bytes are in the temporary file), "before-rename" (the temporary file is complete and closed)
    /// and "after-rename". Null in production; the fault-injection tests make it throw.</param>
    public static void Write(string path, CheckpointData data, bool flush, Action<string>? fault = null)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
                fs.Write(bytes, 0, bytes.Length / 2);
                fault?.Invoke("temp-half");
                fs.Write(bytes, bytes.Length / 2, bytes.Length - bytes.Length / 2);
                fs.Flush(flush);
            }
            fault?.Invoke("before-rename");
            File.Move(temp, path, overwrite: true);
            fault?.Invoke("after-rename");
        }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    /// <summary>
    /// A kill between creating the temp file and renaming it leaves <c>evidence.checkpoint.tmp-*</c> behind. Call only while holding the
    /// instance lock: then no writer of this folder is running and every such file is stale. Nothing else is touched.
    /// </summary>
    public static void RemoveStaleTemps(string dataDir)
    {
        try
        {
            foreach (var f in Directory.GetFiles(dataDir, Name + ".tmp-*"))
            {
                try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
    }

    public static CheckpointData New(long id, string hash, long count, bool baseline, string? note, CheckpointFailure? failure = null) =>
        new(Format, id, hash, count, DateTime.UtcNow, baseline, note, failure);

    public const string BaselineNote = "Taken when this database was upgraded to schema version 2. Records removed before then cannot be ruled out.";
}

/// <summary>The one writer of the checkpoint file while the app runs. Reads and writes the file each time, so a change made from outside is seen.</summary>
public sealed class EvidenceCheckpointStore(IOptions<AutonomixOptions> options)
{
    private readonly string _path = CheckpointFile.PathIn(options.Value.DataDir);
    private readonly bool _flush = options.Value.EvidenceCheckpointFlush;
    private volatile string? _writeFailed;

    public string Path => _path;

    /// <summary>Set while the last attempt to write the checkpoint failed. The record is stored; the checkpoint is behind, which is allowed.</summary>
    public string? WriteFailed => _writeFailed;

    public CheckpointRead Read() => CheckpointFile.Read(_path);

    private readonly string _highWaterPath = HighWaterFile.PathIn(options.Value.DataDir);
    public HighWaterRead ReadHighWater() => HighWaterFile.Read(_highWaterPath);

    /// <summary>
    /// Moves the high-water mark up to <paramref name="id"/> after a commit. Never throws and never lowers it. An unreadable file is left as
    /// it is (not replaced). A failed write leaves the mark behind the log, which is allowed: the log's own newest id still counts.
    /// </summary>
    public void WriteHighWater(long id)
    {
        try
        {
            var cur = HighWaterFile.Read(_highWaterPath);
            if (cur.State == HighWaterState.Unreadable || (cur.State == HighWaterState.Ok && cur.Id >= id)) return;
            HighWaterFile.Write(_highWaterPath, id, _flush, Fault);
        }
        catch (Exception e) when (e is not SimulatedCrash) { }
    }

    /// <summary>Fault-injection point for tests (null in production): called with the stage name; throwing simulates a failure there.</summary>
    public Action<string>? Fault { get; set; }

    /// <summary>
    /// Never throws: it runs after the database commit, so a failure here must not make the caller think the save failed. Any failure, not only
    /// an I/O error, leaves the checkpoint behind the log (allowed) and is reported as "writeFailed" until a later write succeeds.
    /// </summary>
    public void Write(CheckpointData data)
    {
        try { CheckpointFile.Write(_path, data, _flush, Fault); _writeFailed = null; }
        catch (Exception e) when (e is not SimulatedCrash) { _writeFailed = e.Message; }
    }
}
