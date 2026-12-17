namespace Autonomix.Api;

public sealed class InstanceLockException(string message) : Exception(message);

/// <summary>
/// One running Autonomix per data folder, on one machine. An operating-system lock on a file in the folder, held for the life of the
/// process: the system releases it when the process ends, however it ends, so a crash cannot leave it taken. This protects one machine and
/// one local folder. It is not distributed locking and it is not trustworthy on a network file system.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    public const string FileName = ".autonomix.lock";
    public const int ExitCode = 3;

    private FileStream? _held;

    private InstanceLock(FileStream held) => _held = held;

    public static string Describe(string dataDir) =>
        $"Another Autonomix instance is already using the data folder {dataDir}. Stop it first, or use a different data folder. This instance changed nothing and is exiting.";

    /// <summary>Takes the lock, or throws <see cref="InstanceLockException"/> without having changed anything but the lock file itself.</summary>
    public static InstanceLock Acquire(string dataDir) => Acquire(dataDir, SecondOpenSucceeds);

    /// <param name="secondOpenSucceeds">Opens the lock file a second time while the first handle holds it, and says whether that worked.
    /// Where locks work it fails. It is a parameter so a test can stand in for a file system that ignores locks.</param>
    public static InstanceLock Acquire(string dataDir, Func<string, bool> secondOpenSucceeds)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, FileName);
        FileStream held;
        try { held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
        catch (IOException) { throw new InstanceLockException(Describe(dataDir)); }

        // .NET ignores every flock error except "already locked", "not supported" included. On a file system without lock support both
        // instances would then start without a word. A second open of the same file must be refused if locks work here.
        if (secondOpenSucceeds(path))
        {
            held.Dispose();
            throw new InstanceLockException(
                $"The data folder {dataDir} is on a file system that does not enforce file locks, so Autonomix cannot tell whether another instance is using it. " +
                "Use a data folder on a local disk. This instance changed nothing and is exiting.");
        }
        return new InstanceLock(held);
    }

    private static bool SecondOpenSucceeds(string path)
    {
        try { using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); return true; }
        catch (IOException) { return false; }
    }

    public void Dispose() { _held?.Dispose(); _held = null; }
}
