using System.Text.RegularExpressions;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.Options;

namespace Autonomix.Developer;

public sealed record ProjectRegistrationRequest(string Name, string SourcePath, string? WorkspaceRoot, string? BaseBranch, string? BaselineCommit,
    string VerifyProfile, string[]? WriteRoots, bool UseExistingClone = false, bool Confirm = false);

public sealed record RegistrationStep(string Name, string Status, string Detail);   // Status: pass | warn | fail

public sealed record RegistrationReport(bool Ok, string Outcome, List<RegistrationStep> Steps, string? SourcePath, string? ClonePath,
    string? SourceBranch, string? BaselineCommit, bool CloneExists, string? ProjectId);

/// <summary>
/// Registers a project from a source repository without ever making the source writable. The source is only read, to make a separate
/// disposable clone inside an allowed repository root; the clone is what becomes the project's repository. Nothing existing is
/// overwritten. Owner-only: no agent tool is given this service.
/// </summary>
public sealed partial class WorkspaceManager
{
    private readonly GitService _git;
    private readonly WorkItemService _work;
    private readonly OwnerConfigService _config;
    private readonly ContainerRunner _runner;
    private readonly EvidenceService _evidence;
    private readonly AutonomixOptions _opts;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkspaceManager(GitService git, WorkItemService work, OwnerConfigService config, ContainerRunner runner, EvidenceService evidence, IOptions<AutonomixOptions> opts)
    {
        _git = git; _work = work; _config = config; _runner = runner; _evidence = evidence; _opts = opts.Value;
    }

    [GeneratedRegex(@"^[0-9a-f]{40,64}$")] private static partial Regex Sha();

    /// <summary>Checks everything and changes nothing.</summary>
    public Task<RegistrationReport> PrepareAsync(ProjectRegistrationRequest r, CancellationToken ct = default) => RunAsync(r, register: false, ct);

    /// <summary>Does the same checks, then (with the Owner's confirmation) clones, verifies and registers the clone as the project's repository.</summary>
    public async Task<RegistrationReport> RegisterAsync(ProjectRegistrationRequest r, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await RunAsync(r, register: true, ct); }
        finally { _gate.Release(); }
    }

    private async Task<RegistrationReport> RunAsync(ProjectRegistrationRequest r, bool register, CancellationToken ct)
    {
        var steps = new List<RegistrationStep>();
        string? source = null, clone = null, branch = null, baseline = null; var cloneExists = false;
        RegistrationReport Stop(string outcome = "failed") => new(false, outcome, steps, source, clone, branch, baseline, cloneExists, null);
        bool Fail(string name, string detail) { steps.Add(new(name, "fail", detail)); return false; }
        void Pass(string name, string detail) => steps.Add(new(name, "pass", detail));

        // 1. request
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80) { Fail("Project", "name must be 1-80 characters"); return Stop(); }
        if (_runner.Find(r.VerifyProfile ?? "") == null) { Fail("Verification profile", $"unknown profile '{r.VerifyProfile}'"); return Stop(); }
        var writeRoots = (r.WriteRoots ?? []).Select(w => w.Trim().TrimEnd('/')).Where(w => w.Length > 0).Distinct().ToList();
        foreach (var w in writeRoots)
            if (!PathGuard.TrySplit(w, out var segs, out var err) || segs.Length == 0) { Fail("Write roots", $"'{w}': {(err.Length > 0 ? err : "must be a sub-folder")}"); return Stop(); }
        Pass("Request", $"project '{r.Name.Trim()}', verification profile '{r.VerifyProfile}', {writeRoots.Count} default write root(s)");

        // 2. source repository (read only)
        var roots = _opts.AllowedRepositoryRoots.Select(PathGuard.Canonicalize).Select(x => x.TrimEnd('/')).ToList();
        if (string.IsNullOrWhiteSpace(r.SourcePath) || !r.SourcePath.StartsWith('/') || r.SourcePath.Split('/').Any(s => s is ".." or ".") || r.SourcePath.Any(c => c < 0x20))
        { Fail("Source repository", "an absolute path without '.' or '..' is required"); return Stop(); }
        try { source = await _git.ValidateSourceAsync(r.SourcePath, ct); }
        catch (GitException e) { Fail("Source repository", e.Message); return Stop(); }
        var dataDir = PathGuard.Canonicalize(_opts.DataDir).TrimEnd('/');
        if (roots.Any(x => PathRules.Inside(x, source)))
        { Fail("Source repository", "the source is inside an allowed repository root; that would let agents write to it. Keep sources outside every root."); return Stop(); }
        if (PathRules.Inside(dataDir, source) || PathRules.Inside(source, dataDir) || roots.Any(x => PathRules.Inside(source, x)))
        { Fail("Source repository", "the source overlaps the Autonomix data folder or a repository root"); return Stop(); }
        if (new DirectoryInfo(r.SourcePath.TrimEnd('/')).LinkTarget != null) { Fail("Source repository", "the source path is a symbolic link; give its real location"); return Stop(); }
        Pass("Source repository", source + " is a Git repository outside every allowed root; it is only read");

        // 3. workspace root
        var wsInput = string.IsNullOrWhiteSpace(r.WorkspaceRoot) ? _opts.Workspace.DefaultRoot : r.WorkspaceRoot;
        var wsReport = PathRules.Check(wsInput, PathContext.For(_opts.DataDir, [source]), allowCreate: false, checkWritable: true);
        if (!wsReport.Valid) { Fail("Workspace root", string.Join("; ", wsReport.Errors)); return Stop(); }
        var wsRoot = wsReport.Canonical!;
        if (!roots.Any(x => PathRules.Inside(x, wsRoot))) { Fail("Workspace root", $"{wsRoot} is not inside an allowed repository root that is in force now (a root saved but not yet restarted is not in force)"); return Stop(); }
        if (PathRules.Same(wsRoot, source) || PathRules.Inside(wsRoot, source) || PathRules.Inside(source, wsRoot)) { Fail("Workspace root", "the workspace and the source must be separate locations"); return Stop(); }
        Pass("Workspace root", $"{wsRoot} exists, is writable and is inside an allowed root");

        // 4. git status, branch and baseline of the source
        string tip; string before;
        try
        {
            var current = await _git.CurrentBranchAsync(source, ct);
            branch = string.IsNullOrWhiteSpace(r.BaseBranch) ? current : r.BaseBranch.Trim();
            if (branch == "HEAD") { Fail("Base branch", "the source is on a detached HEAD; name the base branch"); return Stop(); }
            if (!await _git.BranchExistsAsync(source, branch, ct)) { Fail("Base branch", $"'{branch}' is not a local branch of the source (a tag or remote-tracking name is not accepted)"); return Stop(); }
            tip = await _git.ResolveCommitAsync(source, branch, ct);
            baseline = string.IsNullOrWhiteSpace(r.BaselineCommit) ? tip : r.BaselineCommit.Trim().ToLowerInvariant();
            if (!Sha().IsMatch(baseline)) { Fail("Baseline commit", "give the full commit id (40 hexadecimal characters) or leave it empty for the branch tip"); return Stop(); }
            baseline = await _git.ResolveCommitAsync(source, baseline, ct);
            if (baseline != tip && !await _git.IsAncestorAsync(source, baseline, tip, ct)) { Fail("Baseline commit", $"{baseline[..12]} is not on branch '{branch}'"); return Stop(); }
            var dirty = await _git.UncommittedAsync(source, ct);
            before = await _git.FingerprintAsync(source, ct);
            steps.Add(new("Source status", dirty.Length == 0 ? "pass" : "warn",
                dirty.Length == 0 ? $"clean; branch '{current}'" : $"{dirty.Length} uncommitted change(s) in the source. They are NOT copied: the clone is made from commit {baseline[..12]} only."));
            Pass("Baseline", $"branch '{branch}' at {tip[..12]}; the project will start from {baseline[..12]}");
        }
        catch (GitException e) { Fail("Source branch and baseline", e.Message); return Stop(); }

        // 5. the clone
        var slug = Regex.Replace(r.Name.Trim().ToLowerInvariant(), @"[^a-z0-9._-]+", "-").Trim('-', '.');
        if (slug.Length == 0) { Fail("Clone", "the project name gives an empty folder name"); return Stop(); }
        clone = wsRoot + "/" + slug;
        cloneExists = Directory.Exists(clone) || File.Exists(clone);
        if (cloneExists)
        {
            if (!r.UseExistingClone) { Fail("Clone", $"{clone} already exists. It is never overwritten; choose another project name or confirm that the existing clone should be used."); return Stop(); }
            var why = await CheckExistingCloneAsync(clone, source, branch, baseline, ct);
            if (why != null) { Fail("Existing clone", why); return Stop(); }
            Pass("Existing clone", "is a separate repository inside an allowed root, clean, on the base branch at the baseline, with no remote pointing at the source");
        }
        else steps.Add(new("Clone", "pass", $"will be created at {clone} (not yet created)"));

        if (!register) return new(true, "ready", steps, source, clone, branch, baseline, cloneExists, null);
        if (!r.Confirm) return new(true, "confirmation-required", steps, source, clone, branch, baseline, cloneExists, null);

        // 6. act
        var created = false;
        string? projectId = null;
        try
        {
            if (!cloneExists)
            {
                await _git.CloneAsync(source, clone, branch, baseline, ct);
                created = true;
                Pass("Clone created", clone);
            }
            var why = await CheckExistingCloneAsync(clone, source, branch, baseline, ct);
            if (why != null) throw new GitException(why);
            Pass("Clone verified", $"inside an allowed root, distinct from the source, HEAD and '{branch}' at {baseline[..12]}, no remote to the source, no shared object store");

            var after = await _git.FingerprintAsync(source, ct);
            if (after != before) throw new GitException("the source repository changed during registration; this must never happen");
            Pass("Source unchanged", "HEAD, every ref and the working-tree status are the same as before");

            var canClone = PathGuard.Canonicalize(clone);
            var writable = new[] { Path.Combine(_opts.DataDir, "worktrees"), Path.Combine(_opts.DataDir, "workspaces") };
            if (_git.IsAllowedRepoPath(source) || writable.Any(w => PathGuard.IsInside(w, source)))
                throw new GitException("the source lies where agents can write");
            Pass("Source not writable by agents", "agents write only inside a work item's worktree (below the data folder, made from the clone); the source is outside every folder their tools can reach");

            if ((await _work.ListProjectsAsync(ct)).Any(x => PathRules.Same(PathGuard.Canonicalize(x.RepoPath), canClone)))
                throw new GitException("a project already uses this clone");
            var project = await _work.CreateProjectAsync(r.Name.Trim(), canClone, branch, r.VerifyProfile!, ct);
            projectId = project.Id;
            Pass("Project registered", $"repository {canClone}, base '{branch}'");
            await _config.RecordProjectSourceAsync(new ProjectSource
            {
                ProjectId = project.Id, Name = project.Name, SourcePath = source, SourceBranch = branch, BaselineCommit = baseline,
                WorkspaceRoot = wsRoot, ClonePath = canClone, Strategy = WorkspaceOptions.DisposableClone, WriteRoots = writeRoots,
            }, ct);
            await _evidence.AppendAsync(EvidenceKind.Observed, "project_registered_from_source", null,
                new { project.Id, project.Name, source, clone = canClone, branch, baseline, strategy = WorkspaceOptions.DisposableClone, createdClone = created, writeRoots }, ct);
            return new(true, "registered", steps, source, canClone, branch, baseline, true, project.Id);
        }
        catch (Exception e)
        {
            if (projectId == null && created) TryRemoveOwnClone(clone, wsRoot, source);       // also when the request is cancelled
            if (projectId != null && e is not OperationCanceledException)
            {
                // The project exists and uses this clone, so the clone stays. Say exactly what is missing.
                steps.Add(new("Record", "fail", "the project is registered, but its source record or evidence entry could not be written: " + e.Message + ". Check the data folder, then look at the project under Developer."));
                return new(false, "registered-incomplete", steps, source, clone, branch, baseline, true, projectId);
            }
            if (e is GitException or WorkItemException or IOException or UnauthorizedAccessException)
            {
                steps.Add(new("Registration", "fail", e.Message));
                return new(false, "failed", steps, source, clone, branch, baseline, cloneExists, null);
            }
            throw;
        }
    }

    /// <summary>Why an existing folder cannot serve as the project's isolated clone, or null when it can.</summary>
    private async Task<string?> CheckExistingCloneAsync(string clone, string source, string branch, string baseline, CancellationToken ct)
    {
        try
        {
            var canon = await _git.ValidateRepositoryAsync(clone, ct);          // inside an allowed root, real top folder, safe configuration
            if (PathRules.Same(canon, source) || PathRules.Inside(canon, source) || PathRules.Inside(source, canon)) return "the clone and the source are not separate locations";
            if (File.Exists(Path.Combine(canon, ".git", "objects", "info", "alternates"))) return "the clone borrows objects from another repository (alternates); it is not isolated";
            foreach (var url in await _git.RemoteUrlsAsync(canon, ct))
            {
                var u = url.StartsWith("file://") ? url[7..] : url;
                var local = u.StartsWith('/') || u.StartsWith("./") || u.StartsWith("../") || (!u.Contains("://") && !u.Contains(':'));   // a path, not a network address
                if (local && PathRules.Same(PathGuard.Canonicalize(u.StartsWith('/') ? u : Path.Combine(canon, u)), source)) return "the clone has the source as a remote";
            }
            if ((await _git.UncommittedAsync(canon, ct)).Length > 0) return "the clone has uncommitted changes";
            if (await _git.CurrentBranchAsync(canon, ct) != branch) return $"the clone is not on branch '{branch}'";
            if (await _git.HeadAsync(canon, ct) != baseline) return $"HEAD in the clone is not at the baseline commit {baseline[..12]}";
            if (await _git.ResolveCommitAsync(canon, branch, ct) != baseline) return $"branch '{branch}' in the clone is not at the baseline commit {baseline[..12]}";
            return null;
        }
        catch (GitException e) { return e.Message; }
    }

    /// <summary>Removes a clone this call made, and only that: it must be inside the workspace root and never the source.</summary>
    public static void TryRemoveOwnClone(string clone, string wsRoot, string source)
    {
        try
        {
            var c = PathGuard.Canonicalize(clone);
            if (PathRules.Inside(wsRoot, c) && !PathRules.Same(c, wsRoot) && !PathRules.Inside(c, source) && !PathRules.Inside(source, c)) Directory.Delete(c, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left for the Owner to remove */ }
    }
}
