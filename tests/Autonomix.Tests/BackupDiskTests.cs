using System.Text.Json;
using Autonomix.Platform.Backup;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

/// <summary>
/// Whether the backup folder is on another disk than the data. "different" is the only answer that takes the warning away, so it is given only when
/// both disks are known and none is shared.
/// </summary>
public sealed class BackupDiskTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "autonomix-disk-" + Guid.NewGuid().ToString("N"))).FullName;
    private string Sys => Path.Combine(_dir, "dev", "block");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>A small copy of what Linux shows in /sys: two disks (a has two partitions), a volume over each, one over both, a loop device.</summary>
    public BackupDiskTests()
    {
        Directory.CreateDirectory(Sys);
        void Device(string number, string path, bool partition = false, params string[] slaves)
        {
            var d = Directory.CreateDirectory(Path.Combine(_dir, "devices", path)).FullName;
            if (partition) File.WriteAllText(Path.Combine(d, "partition"), "1");
            foreach (var s in slaves) { Directory.CreateDirectory(Path.Combine(d, "slaves")); Directory.CreateSymbolicLink(Path.Combine(d, "slaves", Path.GetFileName(s)), Path.Combine(_dir, "devices", s)); }
            Directory.CreateSymbolicLink(Path.Combine(Sys, number), d);
        }
        Device("8:0", "pci0/block/sda"); Device("8:1", "pci0/block/sda/sda1", true); Device("8:2", "pci0/block/sda/sda2", true);
        Device("8:16", "pci1/block/sdb"); Device("8:17", "pci1/block/sdb/sdb1", true);
        Device("259:0", "pci2/nvme/nvme0/nvme0n1"); Device("259:1", "pci2/nvme/nvme0/nvme0n2");
        Device("253:0", "virtual/block/dm-0", false, "pci0/block/sda/sda2");
        Device("253:1", "virtual/block/dm-1", false, "pci1/block/sdb/sdb1");
        Device("253:2", "virtual/block/dm-2", false, "pci0/block/sda/sda2", "pci1/block/sdb/sdb1");
        Device("253:3", "virtual/block/dm-3", false, "virtual/block/dm-1");
        Device("253:4", "virtual/block/dm-4", false, "pci1/block/sdb/sdb1", "virtual/block/loop0");
        Device("7:0", "virtual/block/loop0");
    }

    private string Compare(string dataDevice, string backupDevice) => BackupDisk.Compare("/data", "/mnt/copy/backups",
        [$"20 1 {dataDevice} / / rw - ext4 /dev/x rw", $"21 20 {backupDevice} / /mnt/copy rw shared:1 - ext4 /dev/y rw"], Sys);

    [Theory]
    [InlineData("8:1", "8:17", "different")]
    [InlineData("8:0", "8:16", "different")]
    [InlineData("253:0", "253:1", "different")]      // volumes on different disks
    [InlineData("8:1", "253:3", "different")]        // a volume on a volume on the other disk
    [InlineData("8:1", "8:1", "same")]
    [InlineData("8:1", "8:2", "same")]               // two partitions of one disk
    [InlineData("8:1", "253:0", "same")]             // a volume on the disk of the data
    [InlineData("259:0", "259:1", "same")]           // two namespaces of one NVMe drive
    [InlineData("259:0", "8:1", "different")]
    [InlineData("253:2", "8:17", "same")]            // one of its two disks is shared
    [InlineData("8:1", "7:0", "unknown")]            // a file used as a disk: it can be anywhere
    [InlineData("8:1", "253:4", "unknown")]          // partly on something unknown
    [InlineData("8:1", "0:45", "unknown")]           // network, memory, overlay, btrfs
    [InlineData("0:45", "0:45", "same")]             // the same mounted file system, whatever it is
    [InlineData("8:1", "9:9", "unknown")]            // not in /sys
    public void Only_two_known_disks_that_share_nothing_are_called_different(string data, string backup, string want)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(want, Compare(data, backup));
    }

    [Fact]
    public void The_mount_is_the_nearest_one_above_the_folder_and_the_last_one_made_there()
    {
        if (OperatingSystem.IsWindows()) return;
        string[] mounts =
        [
            "20 1 8:1 / / rw - ext4 /dev/sda1 rw",
            "21 20 8:17 / /mnt/my\\040disk rw - ext4 /dev/sdb1 rw",
            "22 20 8:17 / /mnt/over rw - ext4 /dev/sdb1 rw",
            "23 22 8:2 / /mnt/over rw - ext4 /dev/sda2 rw",
        ];
        Assert.Equal("different", BackupDisk.Compare("/data", "/mnt/my disk/backups", mounts, Sys));
        Assert.Equal("same", BackupDisk.Compare("/data", "/mnt/my disk2/backups", mounts, Sys));     // a name that only begins the same
        Assert.Equal("same", BackupDisk.Compare("/data", "/mnt/over/backups", mounts, Sys));         // mounted over
        Assert.Equal("unknown", BackupDisk.Compare("/data", "/mnt/my disk/backups", [], Sys));
        Assert.Equal("unknown", BackupDisk.Compare("/data", "/mnt/my disk/backups", ["", "not a mount line", "1 2 3"], Sys));
    }

    [Fact]
    public void The_list_of_backups_says_it_for_the_default_folder_which_is_never_called_different()
    {
        using var h = new TestHost();
        var list = h.Get<BackupService>().List();
        Assert.Equal(OperatingSystem.IsLinux() ? "same" : "unknown", list.Disk);
        Assert.False(Directory.Exists(list.Folder));                               // asked before the folder exists, and it is not made for it
        Assert.Contains("\"disk\":", JsonSerializer.Serialize(list, JsonSerializerOptions.Web));
    }

    [Fact]
    public void A_backup_folder_that_is_a_link_is_judged_by_where_it_leads()
    {
        if (!OperatingSystem.IsLinux()) return;
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var link = Path.Combine(_dir, "link");
        Directory.CreateSymbolicLink(link, "/proc");                                // certainly another file system, and no known disk
        Assert.Equal("unknown", BackupDisk.Of(data, Path.Combine(link, "backups")));
        Assert.Equal("same", BackupDisk.Of(data, Path.Combine(_dir, "not", "made", "yet")));
    }
}
