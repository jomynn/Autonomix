using System.Runtime.InteropServices;

namespace Autonomix.Platform.Workspaces;

/// <summary>
/// The open flags and the <c>struct stat</c> layout <see cref="SafeFs"/> needs, per operating system and architecture. They differ, and a wrong
/// flag silently turns a safe open into an unsafe one (O_NOFOLLOW read as another bit follows links). Values were taken from the C headers on
/// real systems: macOS arm64 (this machine's headers), and linux/arm64 and linux/amd64 (gcc in a native container, printing O_* and
/// offsetof(struct stat, st_mode)). Linux arm64 does NOT use the asm-generic values for O_NOFOLLOW and O_DIRECTORY: it keeps the older ARM ones
/// (0x8000 and 0x4000), unlike x86-64 (0x20000 and 0x10000). Any other combination returns null: the caller must not guess.
/// </summary>
internal static class SafeFsAbi
{
    internal sealed record Table(int Creat, int Excl, int NoFollow, int Directory, int NonBlock, int CloExec, int ModeOffset, int ModeSize, int StatVer);

    internal static readonly Table MacOs = new(Creat: 0x200, Excl: 0x800, NoFollow: 0x100, Directory: 0x100000, NonBlock: 0x4, CloExec: 0x1000000, ModeOffset: 4, ModeSize: 2, StatVer: 0);
    internal static readonly Table LinuxX64 = new(Creat: 0x40, Excl: 0x80, NoFollow: 0x20000, Directory: 0x10000, NonBlock: 0x800, CloExec: 0x80000, ModeOffset: 24, ModeSize: 4, StatVer: 1);
    internal static readonly Table LinuxArm64 = new(Creat: 0x40, Excl: 0x80, NoFollow: 0x8000, Directory: 0x4000, NonBlock: 0x800, CloExec: 0x80000, ModeOffset: 16, ModeSize: 4, StatVer: 0);

    /// <summary>Null when the combination is not one of the verified ones (also 32-bit ARM, RISC-V, PowerPC, s390x and every other architecture).</summary>
    internal static Table? For(bool macOs, bool linux, Architecture arch) =>
        macOs && arch is Architecture.Arm64 or Architecture.X64 ? MacOs
        : linux && arch == Architecture.X64 ? LinuxX64
        : linux && arch == Architecture.Arm64 ? LinuxArm64
        : null;

    internal static Table? Current() => For(OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);
}
