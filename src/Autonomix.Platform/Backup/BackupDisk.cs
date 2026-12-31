using System.Text.RegularExpressions;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Platform.Backup;

/// <summary>
/// Whether the backups are on the disk of the data. A backup there is lost together with the data. "different" takes the warning away, so it is said only
/// when Linux names the disks behind both folders and they share none. Everything else is "same" or "unknown": macOS and Windows, a network or memory
/// file system, a loop device, a volume that is not fully known. What a virtual machine shows as two disks may still be one disk of its host.
/// </summary>
internal static partial class BackupDisk
{
    public const string Same = "same", Different = "different", Unknown = "unknown";

    [GeneratedRegex(@"^(nvme\d+)n\d+$")]
    private static partial Regex NvmeNamespace();

    public static string Of(string dataFolder, string backupFolder)
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return Unknown;
            return Compare(Existing(dataFolder), Existing(backupFolder), File.ReadAllLines("/proc/self/mountinfo"), "/sys/dev/block");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return Unknown; }
    }

    /// <summary>The folder, or the nearest one above it that is there, with links resolved.</summary>
    private static string Existing(string folder)
    {
        var f = Path.GetFullPath(folder);
        while (!Directory.Exists(f) && Path.GetDirectoryName(f) is { } up) f = up;
        return PathGuard.Canonicalize(f);
    }

    /// <param name="mounts">The lines of /proc/self/mountinfo.</param>
    /// <param name="sysBlock">/sys/dev/block: one link per block device, named by its number.</param>
    public static string Compare(string data, string backup, IReadOnlyList<string> mounts, string sysBlock)
    {
        if (DeviceOf(data, mounts) is not { } a || DeviceOf(backup, mounts) is not { } b) return Unknown;
        if (a == b) return Same;
        var (disksA, allA) = Disks(a, sysBlock);
        var (disksB, allB) = Disks(b, sysBlock);
        return disksA.Overlaps(disksB) ? Same : allA && allB ? Different : Unknown;
    }

    /// <summary>The device number of the file system a folder is on: the longest mount point above it; of several at one place, the last one covers the others.</summary>
    private static string? DeviceOf(string folder, IReadOnlyList<string> mounts)
    {
        string? device = null;
        var longest = -1;
        foreach (var line in mounts)
        {
            var f = line.Split(' ');
            if (f.Length < 6) continue;
            var point = Regex.Replace(f[4], @"\\([0-7]{3})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString()).TrimEnd('/');
            if ((folder == point || folder.StartsWith(point + "/", StringComparison.Ordinal)) && point.Length >= longest) (device, longest) = (f[2], point.Length);
        }
        return device;
    }

    /// <summary>The whole disks behind a device, and whether that is all of them.</summary>
    private static (HashSet<string> Names, bool All) Disks(string device, string sysBlock)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var link = Path.Combine(sysBlock, device);
        return Directory.Exists(link) ? (names, Add(PathGuard.Canonicalize(link), names, 0)) : (names, false);
    }

    private static bool Add(string dir, HashSet<string> names, int depth)
    {
        if (depth > 8) return false;
        if (File.Exists(Path.Combine(dir, "partition"))) return Path.GetDirectoryName(dir) is { } disk && Add(disk, names, depth + 1);
        var slaves = Path.Combine(dir, "slaves");
        var below = Directory.Exists(slaves) ? Directory.GetFileSystemEntries(slaves) : [];
        if (below.Length > 0) return below.Aggregate(true, (all, s) => Add(PathGuard.Canonicalize(s), names, depth + 1) && all);      // a volume, a RAID, an encrypted disk
        if (dir.Contains("/virtual/", StringComparison.Ordinal)) return false;                                                        // loop, network or memory device
        var name = Path.GetFileName(dir);
        names.Add(NvmeNamespace().Match(name) is { Success: true } m ? m.Groups[1].Value : name);                                     // namespaces of one drive are one disk
        return true;
    }
}
