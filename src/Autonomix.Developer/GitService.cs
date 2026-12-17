using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autonomix.Platform.Config;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.Options;

namespace Autonomix.Developer;

public sealed class GitException(string message) : Exception(message);

public sealed record DiffResult(string Patch, string Sha, string[] Files, bool Truncated);

/// <summary>
/// Git, run safely. No shell, a minimal environment, no user or system configuration, hooks and fsmonitor off,
/// external diff and text conversion off. Repositories whose own configuration defines filters or commands are refused,
/// because git would run those programs on the host. The platform never commits, pushes, merges or deletes branches.
/// </summary>
public sealed partial class GitService
{
    public const int MaxPatchChars = 200_000;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/\-]{0,100}$")] private static partial Regex RefName();

    // Configuration keys through which git would run a program, or reach out beyond the repository.
    [GeneratedRegex(@"^(filter\..+|diff\..+\.(command|textconv)|diff\.external|merge\..+\.driver|core\.(fsmonitor|hookspath|sshcommand|editor|pager|askpass|gitproxy|attributesfile|excludesfile|worktree)|credential\..+|include\..+|includeif\..+|url\..+|remote\..+\.(uploadpack|receivepack|proxy)|alias\..+|gpg\..+|sequence\.editor)=",
        RegexOptions.IgnoreCase)]
    private static partial Regex DangerousKey();

    private readonly AutonomixOptions _opts;

    public GitService(IOptions<AutonomixOptions> opts) => _opts = opts.Value;

    private string HomeDir
    {
        get { var d = Path.Combine(_opts.DataDir, "githome"); Directory.CreateDirectory(d); return d; }
    }

    private static readonly string[] SafeConfig =
    [
        "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "core.pager=cat",
        "-c", "diff.external=", "-c", "core.editor=true", "-c", "gc.auto=0", "-c", "maintenance.auto=false",
        "-c", "core.quotePath=false", "-c", "protocol.ext.allow=never", "-c", "protocol.file.allow=never",
    ];

    private Dictionary<string, string> Env(Dictionary<string, string>? extra = null)
    {
        var e = SafeProcess.MinimalEnv();
        e["HOME"] = HomeDir;
        e["GIT_CONFIG_GLOBAL"] = "/dev/null";
        e["GIT_CONFIG_NOSYSTEM"] = "1";
        e["GIT_TERMINAL_PROMPT"] = "0";
        e["GIT_ASKPASS"] = "/usr/bin/false";
        e["GIT_OPTIONAL_LOCKS"] = "0";
        e["GIT_NO_REPLACE_OBJECTS"] = "1";   // a commit is read as itself, not as whatever a replace ref puts in its place
        e["LC_ALL"] = "C";
        if (extra != null) foreach (var (k, v) in extra) e[k] = v;
        return e;
    }

    public async Task<ProcessResult> RunAsync(string dir, IEnumerable<string> args, Dictionary<string, string>? extraEnv = null, int timeoutSeconds = 60, CancellationToken ct = default)
    {
        var full = SafeConfig.Concat(args).ToList();
        var r = await SafeProcess.RunAsync("git", full, dir, Env(extraEnv), TimeSpan.FromSeconds(timeoutSeconds), ct);
        return r;
    }

    private async Task<string> OkAsync(string dir, IEnumerable<string> args, Dictionary<string, string>? extraEnv = null, CancellationToken ct = default)
    {
        var r = await RunAsync(dir, args, extraEnv, ct: ct);
        if (r.ExitCode != 0) throw new GitException($"git {args.First()} failed: {Trim(r.Stderr)}");
        return r.Stdout;
    }

    /// <summary>A repository must lie strictly inside one of the Owner's disposable roots (Q10).</summary>
    public bool IsAllowedRepoPath(string canonicalPath) =>
        _opts.AllowedRepositoryRoots.Any(r =>
            PathGuard.IsInside(r, canonicalPath) &&
            !string.Equals(PathGuard.Canonicalize(r).TrimEnd('/'), canonicalPath.TrimEnd('/'), StringComparison.Ordinal));

    /// <summary>Checks that a repository may be used. Returns its canonical path.</summary>
    public async Task<string> ValidateRepositoryAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) throw new GitException("repository folder does not exist");
        var canon = PathGuard.Canonicalize(path);
        if (_opts.AllowedRepositoryRoots.Count == 0) throw new GitException("no repository root is configured; repositories are only allowed in disposable areas");
        if (!IsAllowedRepoPath(canon))
            throw new GitException("repository is outside the allowed disposable roots: " + string.Join(", ", _opts.AllowedRepositoryRoots));
        await ValidateStructureAsync(canon, ct);
        return canon;
    }

    /// <summary>
    /// A source repository the Owner points at: a real repository top folder with safe configuration. It does NOT have to be inside an
    /// allowed root, and must not be: it is only ever read (to make a disposable clone), never registered for agents.
    /// </summary>
    public async Task<string> ValidateSourceAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) throw new GitException("source repository folder does not exist");
        var canon = PathGuard.Canonicalize(path).TrimEnd('/');
        await ValidateStructureAsync(canon, ct);
        return canon;
    }

    private async Task ValidateStructureAsync(string canon, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(canon, ".git"))) throw new GitException("not the top folder of a git repository (.git folder missing)");
        if (new DirectoryInfo(Path.Combine(canon, ".git")).LinkTarget != null) throw new GitException(".git must not be a symbolic link");

        var top = (await OkAsync(canon, ["rev-parse", "--show-toplevel"], ct: ct)).Trim();
        if (PathGuard.Canonicalize(top) != canon) throw new GitException("path is not the repository's top folder");

        var cfg = await OkAsync(canon, ["config", "--local", "--list"], ct: ct);
        foreach (var line in cfg.Split('\n'))
            if (DangerousKey().IsMatch(line.Trim()))
                throw new GitException("repository configuration defines commands, filters or includes that git would run: " + line.Split('=')[0]);
        if (File.Exists(Path.Combine(canon, ".gitmodules"))) throw new GitException("repositories with submodules are not supported");
    }

    public async Task<string> ResolveCommitAsync(string repo, string gitRef, CancellationToken ct = default)
    {
        if (!RefName().IsMatch(gitRef) || gitRef.Contains("..")) throw new GitException("invalid ref name");
        var sha = (await OkAsync(repo, ["rev-parse", "--verify", "--end-of-options", gitRef + "^{commit}"], ct: ct)).Trim();
        return sha;
    }

    /// <summary>A local branch, not a tag or a remote-tracking name.</summary>
    public async Task<bool> BranchExistsAsync(string repo, string branch, CancellationToken ct = default)
    {
        if (!RefName().IsMatch(branch) || branch.Contains("..")) return false;
        return (await RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", "refs/heads/" + branch], ct: ct)).ExitCode == 0;
    }

    public async Task<string> CurrentBranchAsync(string repo, CancellationToken ct = default) =>
        (await OkAsync(repo, ["rev-parse", "--abbrev-ref", "HEAD"], ct: ct)).Trim();

    /// <summary>Everything that identifies a repository's state without changing it: HEAD, all refs, and the working-tree status.</summary>
    public async Task<string> FingerprintAsync(string repo, CancellationToken ct = default)
    {
        var refs = await OkAsync(repo, ["for-each-ref", "--format=%(refname) %(objectname)"], ct: ct);
        var status = await OkAsync(repo, ["status", "--porcelain", "--untracked-files=all"], ct: ct);
        return Hash((await HeadAsync(repo, ct)) + "\n" + refs + "\n" + status);
    }

    public async Task<string[]> RemoteUrlsAsync(string repo, CancellationToken ct = default) =>
        (await RunAsync(repo, ["config", "--local", "--get-regexp", @"^remote\..*\.url$"], ct: ct)).Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2).Last()).ToArray();

    /// <summary>
    /// Makes a standalone clone of <paramref name="source"/> at <paramref name="dest"/>, checked out at <paramref name="sha"/> on <paramref name="branch"/>.
    /// Objects are copied (no hard links, no alternates), hooks are not copied, and the remote is removed so nothing in the clone points back at the source.
    /// Never overwrites: <paramref name="dest"/> must not exist.
    /// </summary>
    public async Task CloneAsync(string source, string dest, string branch, string sha, CancellationToken ct = default)
    {
        if (!RefName().IsMatch(branch) || branch.Contains("..")) throw new GitException("invalid branch name");
        if (!Regex.IsMatch(sha, "^[0-9a-f]{40,64}$")) throw new GitException("invalid commit id");
        if (Directory.Exists(dest) || File.Exists(dest)) throw new GitException("the clone folder already exists; it is never overwritten");
        var parent = Path.GetDirectoryName(dest)!;
        try
        {
            await OkAsync(parent, ["-c", "protocol.file.allow=always", "clone", "--no-checkout", "--no-hardlinks", "--template=", "--quiet", "--", source, dest], ct: ct);
            await OkAsync(dest, ["remote", "remove", "origin"], ct: ct);
            await OkAsync(dest, ["checkout", "-q", "-B", branch, sha], ct: ct);
        }
        catch { try { if (Directory.Exists(dest)) Directory.Delete(dest, true); } catch { /* a half-made clone of our own making */ } throw; }
    }

    public async Task AddWorktreeAsync(string repo, string branch, string dir, string baseSha, CancellationToken ct = default)
    {
        if (!RefName().IsMatch(branch)) throw new GitException("invalid branch name");
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) throw new GitException("worktree folder is not empty");
        Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
        await OkAsync(repo, ["worktree", "add", "-b", branch, "--end-of-options", dir, baseSha], ct: ct);
    }

    /// <summary>
    /// The full change against the base commit, including new files, computed in a temporary index so the worktree's
    /// own index is never touched. The hash identifies exactly what was verified and reviewed.
    /// </summary>
    public async Task<DiffResult> DiffAsync(string worktree, string baseSha, CancellationToken ct = default)
    {
        var idx = Path.Combine(HomeDir, "idx-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = idx };
        try
        {
            await OkAsync(worktree, ["read-tree", baseSha], env, ct);
            await OkAsync(worktree, ["add", "-A", "--", "."], env, ct);
            var patch = await PatchAsync(worktree, baseSha, env, complete: false, ct);
            var names = await OkAsync(worktree, ["diff", "--cached", "--no-ext-diff", "--ignore-submodules=none", "--name-only", "-z", baseSha], env, ct);
            var files = names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var sha = Hash(patch);
            var trunc = patch.Length > MaxPatchChars;
            return new DiffResult(trunc ? patch[..MaxPatchChars] + "\n... (diff truncated)\n" : patch, sha, files, trunc);
        }
        finally { try { File.Delete(idx); } catch { } }
    }

    /// <summary>
    /// The hash <see cref="DiffAsync"/> would give for exactly what a commit holds. The files in the worktree are not looked at: an ignored
    /// file that was force-added, or an index flag that hides a difference, cannot make the two disagree unnoticed.
    /// </summary>
    public async Task<string> CommitDiffShaAsync(string worktree, string baseSha, string commit, CancellationToken ct = default)
    {
        var idx = Path.Combine(HomeDir, "idx-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = idx };
        try
        {
            await OkAsync(worktree, ["read-tree", commit], env, ct);
            return Hash(await PatchAsync(worktree, baseSha, env, complete: true, ct));
        }
        finally { try { File.Delete(idx); } catch { } }
    }

    /// <param name="complete">Refuse, rather than return the start of it, a patch too large to capture whole.</param>
    private async Task<string> PatchAsync(string worktree, string baseSha, Dictionary<string, string> env, bool complete, CancellationToken ct)
    {
        var r = await RunAsync(worktree, ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=none", "-M", "--binary", "--full-index", baseSha], env, ct: ct);
        if (r.ExitCode != 0) throw new GitException($"git diff failed: {Trim(r.Stderr)}");
        if (complete && r.StdoutTruncated) throw new GitException("the change is too large to check; name the commit yourself");
        return r.Stdout;
    }

    private static string Hash(string patch) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(patch))).ToLowerInvariant();

    /// <summary>Files git would ignore. Agents write through tools only, so a hidden file is unexpected and fails verification.</summary>
    public async Task<string[]> IgnoredFilesAsync(string worktree, CancellationToken ct = default)
    {
        var o = await OkAsync(worktree, ["ls-files", "--others", "--ignored", "--exclude-standard", "-z"], ct: ct);
        return o.Split('\0', StringSplitOptions.RemoveEmptyEntries).Take(50).ToArray();
    }

    public async Task<string> HeadAsync(string dir, CancellationToken ct = default) =>
        (await OkAsync(dir, ["rev-parse", "HEAD"], ct: ct)).Trim();

    /// <summary>What is modified, staged or untracked (ignored files aside). Empty means clean.</summary>
    public async Task<string[]> UncommittedAsync(string dir, CancellationToken ct = default) =>
        (await OkAsync(dir, ["status", "--porcelain", "--untracked-files=all"], ct: ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line[3..]).ToArray();

    /// <summary>Whether <paramref name="commit"/> is <paramref name="of"/> or one of its ancestors. Both must be commit ids.</summary>
    public async Task<bool> IsAncestorAsync(string repo, string commit, string of, CancellationToken ct = default)
    {
        if (!RefName().IsMatch(commit) || !RefName().IsMatch(of)) throw new GitException("invalid commit id");
        var r = await RunAsync(repo, ["merge-base", "--is-ancestor", commit, of], ct: ct);
        return r.ExitCode switch { 0 => true, 1 => false, _ => throw new GitException($"git merge-base failed: {Trim(r.Stderr)}") };
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s.Trim();
}
