using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Execution;

public sealed class ContainerException(string message) : Exception(message);

public sealed record ContainerRun(
    string RunId, string ProfileId, string ImageId, string Command, string SnapshotSha,
    int ExitCode, bool TimedOut, bool Cancelled, string Stdout, string Stderr, bool OutputTruncated, long Ms, int FilesCopied)
{
    public string Combined => Stdout + (Stderr.Length > 0 ? "\n" + Stderr : "");
}

/// <summary>
/// Runs an Owner-defined profile in a container against a throw-away copy of the workspace.
/// Controls applied on every run: no privileged mode, all capabilities dropped, no new privileges, non-root user,
/// read-only root file system and read-only workspace mount, no network, memory/CPU/process limits, a fixed
/// environment (no host variables), no Docker socket or host path other than the snapshot, hard time limit, kill on cancel.
/// These reduce the damage test code can do. They are not a proof of isolation: see docs/04-SECURITY-MODEL.md.
/// </summary>
public sealed partial class ContainerRunner
{
    public const long MaxSnapshotBytes = 200L * 1024 * 1024;
    public const long MaxFileBytes = 20L * 1024 * 1024;
    public const int MaxFiles = 20_000;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")] private static partial Regex EnvName();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.:/@\-]*$")] private static partial Regex ImageRef();

    private readonly AutonomixOptions _opts;
    private readonly EvidenceService _evidence;

    public ContainerRunner(IOptions<AutonomixOptions> opts, EvidenceService evidence)
    {
        _opts = opts.Value;
        _evidence = evidence;
    }

    public string RunsRoot => Path.Combine(_opts.DataDir, "runs");

    public const string LabelKey = "autonomix.data";

    /// <summary>Names one data folder: a hash of its canonical path, so a container can be tied to the folder that started it and to no other.</summary>
    public static string LabelValue(string dataDir) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PathGuard.Canonicalize(Path.GetFullPath(dataDir))))).ToLowerInvariant()[..24];

    public string Label => LabelKey + "=" + LabelValue(_opts.DataDir);

    /// <summary>
    /// Called once at start-up, under the instance lock, so no run of this folder is live: removes the containers this data folder
    /// started and left behind (a stop with SIGKILL or a crash during a verification), and the run folders of those runs. A container
    /// is removed only when its label names this folder, read again from the container itself; never by its name alone, and never one
    /// that another data folder or another program started. Returns the ids removed. Docker being absent is not an error.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveLeftoversAsync(CancellationToken ct)
    {
        var removed = new List<string>();
        var env = SafeProcess.MinimalEnv("DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG");
        try
        {
            var list = await SafeProcess.RunAsync("docker", ["ps", "-a", "-q", "--no-trunc", "--filter", "label=" + Label], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), ct);
            if (list.ExitCode == 0)
                foreach (var id in list.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{64}$")) continue;
                    var has = await SafeProcess.RunAsync("docker", ["inspect", "--format", "{{index .Config.Labels \"" + LabelKey + "\"}}", id], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), ct);
                    if (has.ExitCode != 0 || has.Stdout.Trim() != LabelValue(_opts.DataDir)) continue;
                    var rm = await SafeProcess.RunAsync("docker", ["rm", "-f", id], Path.GetTempPath(), env, TimeSpan.FromSeconds(30), ct);
                    if (rm.ExitCode == 0) removed.Add(id);
                }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* no Docker: nothing of ours can be running */ }
        try
        {
            if (Directory.Exists(RunsRoot))
                foreach (var d in new DirectoryInfo(RunsRoot).EnumerateDirectories())
                    if (!d.Attributes.HasFlag(FileAttributes.ReparsePoint)) try { d.Delete(true); } catch { }
        }
        catch { /* best effort */ }
        return removed;
    }

    public RunProfile? Find(string id) => _opts.RunProfiles.FirstOrDefault(p => p.Id == id);

    public static void ValidateProfile(RunProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.Id)) throw new ContainerException("profile id is empty");
        if (p.Network != "none") throw new ContainerException("only network 'none' is supported");
        if (p.Command.Count == 0) throw new ContainerException("profile command is empty");
        if (!ImageRef().IsMatch(p.Image)) throw new ContainerException("profile image reference is not valid");
        if (p.MemoryMb is < 64 or > 4096) throw new ContainerException("memory must be 64-4096 MB");
        if (p.Cpus is < 0.1 or > 4) throw new ContainerException("cpus must be 0.1-4");
        if (p.PidsLimit is < 16 or > 1024) throw new ContainerException("pids limit must be 16-1024");
        if (p.TimeoutSeconds is < 1 or > 1800) throw new ContainerException("timeout must be 1-1800 seconds");
        foreach (var k in p.Env.Keys)
            if (!EnvName().IsMatch(k)) throw new ContainerException($"invalid environment variable name '{k}'");
    }

    public async Task<ContainerRun> RunAsync(RunProfile profile, string workspaceRoot, string? taskId, CancellationToken ct)
    {
        ValidateProfile(profile);
        var runId = Guid.NewGuid().ToString("N")[..12];
        var name = "ax-" + runId;
        var env = SafeProcess.MinimalEnv("DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG");

        // 1. The image must already exist locally (never pulled) and match the pinned id, if one is set.
        var inspect = await SafeProcess.RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", profile.Image], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), ct);
        if (inspect.ExitCode != 0) throw new ContainerException($"image '{profile.Image}' is not available locally (or Docker is not running)");
        var imageId = inspect.Stdout.Trim();
        if (profile.ImageId.Length > 0 && !string.Equals(profile.ImageId, imageId, StringComparison.OrdinalIgnoreCase))
            throw new ContainerException($"image id changed: expected {profile.ImageId}, found {imageId}");

        // 2. Copy the workspace. The container sees only this copy, read-only, so nothing it does can reach the real files.
        var runDir = Path.Combine(PathGuard.Canonicalize(Directory.CreateDirectory(RunsRoot).FullName), runId);
        var snap = Path.Combine(runDir, "ws");
        if (snap.Contains(',') || snap.Contains('\n')) throw new ContainerException("the data folder path contains a character that is not safe in a mount option");
        Directory.CreateDirectory(snap);
        try
        {
            string sha; int files;
            try { (sha, files) = Snapshot(workspaceRoot, snap, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ContainerException(e.Message); }   // names the file; no run
            var args = BuildArgs(profile, name, snap, Label);
            var cmdLine = "docker " + string.Join(' ', args.Where(a => a != name));

            var r = await SafeProcess.RunAsync("docker", args, runDir, env, TimeSpan.FromSeconds(profile.TimeoutSeconds + 5), ct,
                onKill: () => KillContainerAsync(name, env));
            // The container is killed when the profile's own limit is hit; the process limit above is a backstop.
            var timedOut = r.TimedOut;

            var result = new ContainerRun(runId, profile.Id, imageId, string.Join(' ', profile.Command), sha,
                r.ExitCode, timedOut, r.Cancelled, r.Stdout, r.Stderr, r.StdoutTruncated || r.StderrTruncated, r.Ms, files);

            // Outside the request: the container ran, so it is recorded even if the access token that asked for it was revoked meanwhile.
            await LiveRequests.OutsideAsync(() => _evidence.AppendAsync(EvidenceKind.Executed, "container_run", taskId, new
            {
                runId, profile = profile.Id, imageId, command = result.Command, snapshotSha256 = sha, files,
                limits = new { profile.MemoryMb, profile.Cpus, profile.PidsLimit, profile.TimeoutSeconds, network = profile.Network },
                result.ExitCode, result.TimedOut, result.Cancelled, result.Ms,
                stdoutTail = Tail(r.Stdout, 1500), stderrTail = Tail(r.Stderr, 1500),
            }, CancellationToken.None));
            return result;
        }
        finally
        {
            await KillContainerAsync(name, env);       // no-op if it already exited
            try { Directory.Delete(runDir, true); } catch { /* cleaned up on next start */ }
        }
    }

    public static List<string> BuildArgs(RunProfile p, string containerName, string snapshotDir, string? label = null)
    {
        var a = new List<string>
        {
            "run", "--rm", "--name", containerName, "--pull", "never",
            "--network", "none",
            "--read-only",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--pids-limit", p.PidsLimit.ToString(),
            "--memory", p.MemoryMb + "m", "--memory-swap", p.MemoryMb + "m",
            "--cpus", p.Cpus.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ulimit", "nofile=1024:1024",
            "--user", "65534:65534",
            "--init",
            "--log-driver", "none",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=64m",
            "--mount", $"type=bind,src={snapshotDir},dst=/workspace,readonly",
            "--workdir", "/workspace",
            "-e", "HOME=/tmp",
        };
        if (label != null) { a.Insert(2, "--label"); a.Insert(3, label); }
        foreach (var (k, v) in p.Env.OrderBy(x => x.Key, StringComparer.Ordinal)) { a.Add("-e"); a.Add($"{k}={v}"); }
        a.Add(p.Image);
        a.AddRange(p.Command);
        return a;
    }

    private static async Task KillContainerAsync(string name, IReadOnlyDictionary<string, string> env)
    {
        try { await SafeProcess.RunAsync("docker", ["rm", "-f", name], Path.GetTempPath(), env, TimeSpan.FromSeconds(20), CancellationToken.None); }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Copies regular files only: no symlinks, no .git, no secret-looking names. Returns a hash of paths and contents so the
    /// evidence says exactly what was tested.
    /// </summary>
    public static (string Sha, int Files) Snapshot(string root, string dest, CancellationToken ct)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0; var count = 0;

        // Folders and files are reached through the workspace root one opened folder at a time (SafeFs), so a folder swapped for a link while
        // the copy runs cannot pull files from outside the workspace into the snapshot.
        const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        // Whatever cannot be read stops the run and is named: tests run on a part of the workspace would be reported as if they had seen all of it.
        static IOException Unreadable(string rel, string why) => new($"cannot copy '{(rel.Length == 0 ? "." : rel)}' for the run: {why}");

        List<SafeFs.Entry> Entries(string rel)
        {
            try { return ListFolder(rel); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unreadable(rel, e.Message); }
        }

        FileStream Open(string r)
        {
            try { return SafeFs.Supported ? SafeFs.OpenReadListed(root, r) : File.OpenRead(Path.Combine(root, r)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unreadable(r, e.Message); }
        }

        List<SafeFs.Entry> ListFolder(string rel) =>
            SafeFs.Supported ? SafeFs.ListListed(root, rel)
            : new DirectoryInfo(Path.Combine(root, rel)).EnumerateFileSystemInfos()
                .Select(e => new SafeFs.Entry(e.Name, e is DirectoryInfo, e.LinkTarget != null, e is FileInfo fi ? fi.Length : 0)).ToList();

        void Walk(string dst, string rel)
        {
            foreach (var e in Entries(rel).OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsLink || PathGuard.IsGitName(e.Name) || PathGuard.IsSecretName(e.Name) || e.Name.StartsWith(".ax-")) continue;
                var r = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (e.Error != null) throw Unreadable(r, e.Error);
                var target = Path.Combine(dst, e.Name);
                if (e.IsDirectory)
                {
                    Directory.CreateDirectory(target);
                    File.SetUnixFileMode(target, DirMode);
                    Walk(target, r);
                }
                else
                {
                    if (e.Length > MaxFileBytes) throw new ContainerException($"file too large for a run snapshot: {r}");
                    total += e.Length;
                    if (++count > MaxFiles || total > MaxSnapshotBytes) throw new ContainerException("workspace is too large for a run snapshot");
                    bool exec;
                    using (var from = Open(r))
                    {
                        exec = (File.GetUnixFileMode(from.SafeFileHandle) & UnixFileMode.UserExecute) != 0;
                        using var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        from.CopyTo(to);
                    }
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                        | (exec ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0));
                    h.AppendData(Encoding.UTF8.GetBytes(r + "\0"));
                    using var fs = File.OpenRead(target);
                    h.AppendData(SHA256.HashData(fs));
                }
            }
        }
        Walk(dest, "");
        File.SetUnixFileMode(dest, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return (Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant(), count);
    }

    private static string Tail(string s, int n) => Redactor.Redact(s.Length <= n ? s : "…" + s[^n..]);
}
