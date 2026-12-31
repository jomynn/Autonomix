using System.Text.Json;

namespace Autonomix.Platform.Evidence;

/// <summary>Refused: the highest evidence id ever issued cannot be established, so a new record could reuse an id that was handed out before.</summary>
public sealed class EvidenceIdUnavailableException(string message) : InvalidOperationException(message);

public enum HighWaterState { Missing, Unreadable, Ok }

public sealed record HighWaterRead(HighWaterState State, long Id, string? Error);

/// <summary>
/// A second, separate record of the highest evidence id issued, kept beside the checkpoint (<c>evidence.highwater</c>). It exists for one case:
/// the checkpoint is missing or unreadable and the newest evidence rows were deleted, so the surviving rows no longer say which ids were used.
/// Like the checkpoint it is written after the database commit (it follows the log, never leads it, so an id that was not stored is never
/// burned and the chain has no false gap), atomically, and it is never replaced while unreadable.
/// </summary>
public static class HighWaterFile
{
    public const string Name = "evidence.highwater";
    public const int Format = 1;

    private sealed record Body(int Format, long Id);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string PathIn(string dataDir) => Path.Combine(dataDir, Name);

    public static HighWaterRead Read(string path)
    {
        if (!File.Exists(path)) return new(HighWaterState.Missing, 0, null);
        try
        {
            var b = JsonSerializer.Deserialize<Body>(File.ReadAllBytes(path), Json);
            if (b == null || b.Format != Format || b.Id < 0) return new(HighWaterState.Unreadable, 0, "the high-water file is not in the expected form");
            return new(HighWaterState.Ok, b.Id, null);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(HighWaterState.Unreadable, 0, e.Message);
        }
    }

    public static void Write(string path, long id, bool flush, Action<string>? fault = null)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Body(Format, id), Json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flush);
            }
            fault?.Invoke("highwater-before-rename");
            File.Move(temp, path, overwrite: true);
        }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    /// <summary>Same rule as <see cref="CheckpointFile.RemoveStaleTemps"/>: only while holding the instance lock.</summary>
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
}
