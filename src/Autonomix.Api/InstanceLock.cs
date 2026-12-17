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
    private FolderLock? _folder;

    private InstanceLock(FileStream held, FolderLock? folder) { _held = held; _folder = folder; }

    public static string Describe(string dataDir) =>
        $"Another Autonomix instance is already using the data folder {dataDir}. Stop it first, or use a different data folder. This instance changed nothing and is exiting.";

    /// <summary>Takes the lock, or throws <see cref="InstanceLockException"/> without having changed anything but the lock file itself.</summary>
    public static InstanceLock Acquire(string dataDir) => Acquire(dataDir, SecondOpenSucceeds);

    /// <param name="secondOpenSucceeds">Opens the lock file a second time while the first handle holds it, and says whether that worked.
    /// Where locks work it fails. It is a parameter so a test can stand in for a file system that ignores locks.</param>
    public static InstanceLock Acquire(string dataDir, Func<string, bool> secondOpenSucceeds) => Acquire(dataDir, secondOpenSucceeds, OpenExclusive);

    private static FileStream OpenExclusive(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);

    /// <summary>
    /// True when the error says the file is locked by someone else, and not that the disk is full, read-only or failing. On Unix .NET
    /// puts the raw errno in HResult (EWOULDBLOCK: 35 on macOS and the BSDs, 11 on Linux); on Windows it is a sharing or lock violation.
    /// </summary>
    public static bool IsLockedByAnother(IOException e) =>
        OperatingSystem.IsWindows() ? e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : OperatingSystem.IsLinux() ? e.HResult == 11
        : e.HResult == 35;

    /// <param name="open">Opens the lock file exclusively; a parameter so a test can make the disk fail.</param>
    public static InstanceLock Acquire(string dataDir, Func<string, bool> secondOpenSucceeds, Func<string, FileStream> open) =>
        Acquire(dataDir, secondOpenSucceeds, open, null);

    /// <param name="secondFolderLockSucceeds">Takes the folder lock a second time while the first holds it; a parameter so a test can stand in
    /// for a file system that ignores folder locks. Default: the real check.</param>
    public static InstanceLock Acquire(string dataDir, Func<string, bool> secondOpenSucceeds, Func<string, FileStream> open, Func<string, bool>? secondFolderLockSucceeds)
    {
        var path = Path.Combine(dataDir, FileName);
        FileStream held;
        try
        {
            Directory.CreateDirectory(dataDir);
            held = open(path);
        }
        catch (IOException e) when (IsLockedByAnother(e)) { throw new InstanceLockException(Describe(dataDir)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not a lock held by someone else: a full, read-only or failing disk, or a path that cannot be opened. Still no start.
            throw new InstanceLockException($"Autonomix could not take its lock on {path}: {e.Message} It did not start and changed nothing.");
        }

        // .NET ignores every flock error except "already locked", "not supported" included. On a file system without lock support both
        // instances would then start without a word. A second open of the same file must be refused if locks work here.
        bool ignoresLocks;
        try { ignoresLocks = secondOpenSucceeds(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            held.Dispose();
            throw new InstanceLockException($"Autonomix could not check its lock on {path}: {e.Message} It did not start and changed nothing.");
        }
        if (ignoresLocks)
        {
            held.Dispose();
            throw new InstanceLockException(
                $"The data folder {dataDir} is on a file system that does not enforce file locks, so Autonomix cannot tell whether another instance is using it. " +
                "Use a data folder on a local disk. This instance changed nothing and is exiting.");
        }

        // The file lock does not survive deleting the lock file (the next instance makes a new one). A lock on the folder itself does.
        FolderLock? folder = null;
        if (FolderLock.Supported)
        {
            try
            {
                folder = FolderLock.TryTake(dataDir);
                if (folder == null) { held.Dispose(); throw new InstanceLockException(Describe(dataDir)); }
                if ((secondFolderLockSucceeds ?? FolderLock.SecondLockSucceeds)(dataDir))
                {
                    folder.Dispose(); held.Dispose();
                    throw new InstanceLockException(
                        $"The data folder {dataDir} is on a file system that does not enforce folder locks, so Autonomix cannot tell whether another instance is using it. " +
                        "Use a data folder on a local disk. This instance changed nothing and is exiting.");
                }
            }
            catch (IOException e)
            {
                folder?.Dispose(); held.Dispose();
                throw new InstanceLockException($"Autonomix could not take its lock on the folder {dataDir}: {e.Message} It did not start and changed nothing.");
            }
        }
        return new InstanceLock(held, folder);
    }

    private static bool SecondOpenSucceeds(string path)
    {
        try { using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); return true; }
        catch (IOException e) when (IsLockedByAnother(e)) { return false; }
    }

    public void Dispose() { _folder?.Dispose(); _folder = null; _held?.Dispose(); _held = null; }
}
