using System.Text.Json;
using System.Text.Json.Serialization;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Config;

/// <summary>A source repository the Owner pointed at. It is a reference only: agents work in <see cref="ClonePath"/>, never here.</summary>
public sealed class ProjectSource
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string SourceBranch { get; set; } = "";
    public string BaselineCommit { get; set; } = "";
    public string WorkspaceRoot { get; set; } = "";
    public string ClonePath { get; set; } = "";
    public string Strategy { get; set; } = WorkspaceOptions.DisposableClone;
    public List<string> WriteRoots { get; set; } = new();
    public DateTime RegisteredAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The Owner's saved configuration (owner-config.json in the data folder). Only values the Owner set are present.</summary>
public sealed class OwnerConfigFile
{
    public int Revision { get; set; }
    public List<string>? AllowedRepositoryRoots { get; set; }
    public WorkspaceOptions? Workspace { get; set; }
    public List<ProjectSource> ProjectSources { get; set; } = new();
    public DateTime? SavedAt { get; set; }
    public DateTime? ValidatedAt { get; set; }
}

public sealed record ConfigProposal(List<string>? AllowedRepositoryRoots, WorkspaceOptions? Workspace);
public sealed record ConfigChange(string Field, object? Before, object? After);
public sealed record ValidationReport(bool Valid, List<PathReport> Roots, PathReport? WorkspaceRoot, List<string> Errors, List<string> Warnings, List<ConfigChange> Changes);

public sealed class ConfigConflictException(string message) : Exception(message);
public sealed class ConfigSaveException(string message, Exception inner) : Exception(message, inner);

public sealed record SaveOutcome(string Status, ValidationReport Report, int Revision, bool RestartRequired);

/// <summary>What was read at startup: where each value came from, and the values the running process uses.</summary>
public sealed class OwnerConfigState
{
    public const string KeyRoots = "AllowedRepositoryRoots";
    public const string KeyDefaultRoot = "Workspace:DefaultRoot";
    public const string KeyStrategy = "Workspace:Strategy";
    public const string KeyMode = "Workspace:ExecutionMode";
    public static readonly string[] Keys = [KeyRoots, KeyDefaultRoot, KeyStrategy, KeyMode];

    public string FilePath { get; init; } = "";
    public OwnerConfigFile File { get; set; } = new();
    public List<string> LoadErrors { get; } = new();
    /// <summary>Keys that an environment variable or command-line argument sets. They win over anything the Owner saves.</summary>
    public HashSet<string> Overrides { get; } = new();
    /// <summary>Keys whose effective value came from the Owner's saved file.</summary>
    public HashSet<string> FromOwner { get; } = new();
    /// <summary>Keys the base configuration (appsettings) set.</summary>
    public HashSet<string> FromAppSettings { get; } = new();
    public List<string> StartupRoots { get; private set; } = new();
    public WorkspaceOptions StartupWorkspace { get; private set; } = new();

    public void MarkStartup(AutonomixOptions o)
    {
        StartupRoots = o.AllowedRepositoryRoots.ToList();
        StartupWorkspace = new WorkspaceOptions { DefaultRoot = o.Workspace.DefaultRoot, Strategy = o.Workspace.Strategy, ExecutionMode = o.Workspace.ExecutionMode };
    }
}

public static class OwnerConfigStore
{
    public const string FileName = "owner-config.json";
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// Applies the Owner's saved values to <paramref name="opts"/> (already bound from appsettings and environment) wherever no
    /// environment variable or command-line argument sets the same key. Precedence: environment, then Owner-saved, then appsettings, then built-in defaults.
    /// A damaged or unsafe file never stops startup: it is reported, the previous copy is tried, and otherwise it is ignored.
    /// </summary>
    public static OwnerConfigState Load(AutonomixOptions opts, IConfiguration environmentAndCommandLine)
    {
        var state = new OwnerConfigState { FilePath = Path.Combine(opts.DataDir, FileName) };
        foreach (var k in OwnerConfigState.Keys)
            if (environmentAndCommandLine.GetSection(AutonomixOptions.Section + ":" + k).Exists()) state.Overrides.Add(k);
        if (opts.AllowedRepositoryRoots.Count > 0) state.FromAppSettings.Add(OwnerConfigState.KeyRoots);
        if (opts.Workspace.DefaultRoot.Length > 0) state.FromAppSettings.Add(OwnerConfigState.KeyDefaultRoot);

        var file = TryRead(state.FilePath, state.LoadErrors) ?? TryRead(state.FilePath + ".prev", state.LoadErrors, "previous copy ");
        if (file != null)
        {
            state.File = file;
            var ctx = PathContext.For(opts.DataDir, file.ProjectSources.Select(s => s.SourcePath));
            if (file.AllowedRepositoryRoots is { Count: > 0 } && !state.Overrides.Contains(OwnerConfigState.KeyRoots))
            {
                var bad = file.AllowedRepositoryRoots.Select(r => PathRules.Check(r, ctx, false, false)).FirstOrDefault(r => r.Errors.Count > 0 && !r.Errors.Any(e => e.StartsWith("the folder does not exist")));
                if (bad != null) state.LoadErrors.Add($"Saved repository root '{bad.Input}' was ignored at startup: {bad.Errors[0]}");
                else { opts.AllowedRepositoryRoots = file.AllowedRepositoryRoots.ToList(); state.FromOwner.Add(OwnerConfigState.KeyRoots); }
            }
            if (file.Workspace is { } w)
            {
                if (!string.IsNullOrEmpty(w.DefaultRoot) && !state.Overrides.Contains(OwnerConfigState.KeyDefaultRoot)) { opts.Workspace.DefaultRoot = w.DefaultRoot; state.FromOwner.Add(OwnerConfigState.KeyDefaultRoot); }
                if (WorkspaceOptions.Strategies.Contains(w.Strategy) && !state.Overrides.Contains(OwnerConfigState.KeyStrategy)) { opts.Workspace.Strategy = w.Strategy; state.FromOwner.Add(OwnerConfigState.KeyStrategy); }
                if (WorkspaceOptions.ExecutionModes.Contains(w.ExecutionMode) && !state.Overrides.Contains(OwnerConfigState.KeyMode)) { opts.Workspace.ExecutionMode = w.ExecutionMode; state.FromOwner.Add(OwnerConfigState.KeyMode); }
            }
        }
        return state;
    }

    /// <summary>
    /// Run after the roots are final (defaults filled in). A saved default workspace root that is not inside a root now in force is not applied:
    /// the roots may have been overridden by the environment or rejected at startup since it was saved.
    /// </summary>
    public static void Reconcile(AutonomixOptions opts, OwnerConfigState state)
    {
        if (!state.FromOwner.Contains(OwnerConfigState.KeyDefaultRoot)) return;
        var roots = opts.AllowedRepositoryRoots.Select(r => PathGuard.Canonicalize(r).TrimEnd('/')).ToList();
        var d = PathGuard.Canonicalize(opts.Workspace.DefaultRoot).TrimEnd('/');
        if (roots.Any(r => PathRules.Inside(r, d))) return;
        state.LoadErrors.Add($"The saved default workspace root '{opts.Workspace.DefaultRoot}' was ignored at startup: it is not inside a repository root now in force.");
        state.FromOwner.Remove(OwnerConfigState.KeyDefaultRoot);
        opts.Workspace.DefaultRoot = "";
    }

    private static OwnerConfigFile? TryRead(string path, List<string> errors, string label = "")
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<OwnerConfigFile>(File.ReadAllText(path), Json) ?? throw new JsonException("empty"); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"The Owner's {label}configuration file could not be read ({e.GetType().Name}); it was ignored.");
            return null;
        }
    }
}

/// <summary>
/// The only way the Owner's configuration changes. Owner endpoints only: no agent tool is given this service. A save is validated as a
/// whole, needs the Owner's confirmation, is refused if someone else saved first (revision check), is written atomically, and is
/// recorded in evidence; if recording fails the previous file is put back. Changes take effect at the next start.
/// </summary>
public sealed class OwnerConfigService
{
    private readonly OwnerConfigState _state;
    private readonly AutonomixOptions _opts;
    private readonly EvidenceService _evidence;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime? _lastValidatedAt;
    private bool _lastValidationOk;

    public OwnerConfigService(OwnerConfigState state, IOptions<AutonomixOptions> opts, EvidenceService evidence)
    {
        _state = state; _opts = opts.Value; _evidence = evidence;
    }

    public OwnerConfigState State => _state;
    public AutonomixOptions Effective => _opts;

    public OwnerConfigFile Snapshot() { lock (_state) return Clone(_state.File); }

    public (DateTime? At, bool Ok) LastValidation => (_lastValidatedAt ?? _state.File.ValidatedAt, _lastValidatedAt != null ? _lastValidationOk : _state.File.ValidatedAt != null);

    private PathContext Ctx() => PathContext.For(_opts.DataDir, _state.File.ProjectSources.Select(s => s.SourcePath));

    /// <summary>Checks a proposal without saving anything. Overridden fields must keep their effective value.</summary>
    public ValidationReport Validate(ConfigProposal p)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var ctx = Ctx();
        var roots = new List<PathReport>();
        var rootInputs = p.AllowedRepositoryRoots ?? RootsBase();

        if (p.AllowedRepositoryRoots != null && _state.Overrides.Contains(OwnerConfigState.KeyRoots) && !SameList(Canon(p.AllowedRepositoryRoots), Canon(_opts.AllowedRepositoryRoots)))
            errors.Add("AllowedRepositoryRoots is set by an environment variable or command-line argument; it cannot be changed here");
        if (rootInputs.Count == 0) errors.Add("at least one repository root is required");
        if (rootInputs.Count > 20) errors.Add("at most 20 repository roots");
        var inForce = _opts.AllowedRepositoryRoots.Select(Canon).ToHashSet();
        foreach (var r in rootInputs.Take(20))
        {
            var rep = PathRules.Check(r, ctx, allowCreate: true, checkWritable: true);
            // A root already in force that the Owner is not changing: a full disk or a read-only moment is reported, but does not block an unrelated edit.
            if (rep.Canonical != null && inForce.Contains(rep.Canonical))
                foreach (var e in rep.Errors.Where(e => e.StartsWith("the folder is not writable") || e.Contains(" MB free;")).ToList()) { rep.Errors.Remove(e); rep.Warnings.Add(e); }
            roots.Add(rep);
        }
        var canon = roots.Where(r => r.Canonical != null && r.Valid).Select(r => r.Canonical!).ToList();
        var dup = canon.GroupBy(c => c).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) errors.Add("the same folder is listed twice: " + dup.Key);
        for (var i = 0; i < canon.Count; i++)
            for (var j = 0; j < canon.Count; j++)
                if (i != j && canon[i] != canon[j] && PathRules.Inside(canon[i], canon[j])) { warnings.Add($"{canon[j]} is inside {canon[i]}; the outer root already covers it"); }

        PathReport? ws = null;
        var w = p.Workspace;
        if (w != null)
        {
            ValidateOverride(OwnerConfigState.KeyDefaultRoot, w.DefaultRoot, _opts.Workspace.DefaultRoot, errors);
            ValidateOverride(OwnerConfigState.KeyStrategy, w.Strategy, _opts.Workspace.Strategy, errors);
            ValidateOverride(OwnerConfigState.KeyMode, w.ExecutionMode, _opts.Workspace.ExecutionMode, errors);
            if (!WorkspaceOptions.Strategies.Contains(w.Strategy)) errors.Add($"workspace strategy '{w.Strategy}' is not supported; supported: {string.Join(", ", WorkspaceOptions.Strategies)}");
            if (!WorkspaceOptions.ExecutionModes.Contains(w.ExecutionMode)) errors.Add($"execution mode '{w.ExecutionMode}' is not supported; supported: {string.Join(", ", WorkspaceOptions.ExecutionModes)}");
            if (!string.IsNullOrEmpty(w.DefaultRoot))
            {
                ws = PathRules.Check(w.DefaultRoot, ctx, allowCreate: true, checkWritable: true);
                if (ws.Valid && ws.Canonical != null && !canon.Any(r => PathRules.Inside(r, ws.Canonical)))
                    ws.Errors.Add("the workspace root must be one of the repository roots or inside one; clones elsewhere could not be registered");
            }
            else errors.Add("the default workspace root is required");
        }

        if (w == null && p.AllowedRepositoryRoots != null)
        {
            var cur = Snapshot().Workspace?.DefaultRoot;
            var keep = Canon(string.IsNullOrEmpty(cur) || _state.Overrides.Contains(OwnerConfigState.KeyDefaultRoot) ? _opts.Workspace.DefaultRoot : cur);
            if (keep.Length > 0 && !canon.Any(r => PathRules.Inside(r, keep)))
                errors.Add($"the default workspace root {keep} would no longer be inside a repository root; send a workspace root with the new roots");
        }
        var changes = Diff(p, roots, ws);
        var valid = errors.Count == 0 && roots.All(r => r.Valid) && (ws?.Valid ?? true);
        _lastValidatedAt = DateTime.UtcNow; _lastValidationOk = valid;
        return new ValidationReport(valid, roots, ws, errors, warnings, changes);
    }

    private void ValidateOverride(string key, string proposed, string effective, List<string> errors)
    {
        if (_state.Overrides.Contains(key) && !string.Equals(Canon(proposed), Canon(effective), StringComparison.Ordinal))
            errors.Add($"{key} is set by an environment variable or command-line argument; it cannot be changed here");
    }

    /// <summary>The roots that apply after a restart: the saved list, unless the environment sets them.</summary>
    private List<string> RootsBase() => _state.Overrides.Contains(OwnerConfigState.KeyRoots) ? _opts.AllowedRepositoryRoots : Snapshot().AllowedRepositoryRoots ?? _opts.AllowedRepositoryRoots;

    private static string Canon(string s) => string.IsNullOrWhiteSpace(s) || !s.StartsWith('/') ? s : PathGuard.Canonicalize(s).TrimEnd('/');
    private static List<string> Canon(IEnumerable<string> l) => l.Select(Canon).ToList();

    /// <summary>Changes are compared by real location, so a trailing slash or a symlinked parent is not a change.</summary>
    private List<ConfigChange> Diff(ConfigProposal p, List<PathReport> rootReports, PathReport? wsReport)
    {
        var list = new List<ConfigChange>();
        var cur = Snapshot();
        var before = RootsBase();
        var afterRoots = p.AllowedRepositoryRoots == null || _state.Overrides.Contains(OwnerConfigState.KeyRoots) ? null : rootReports.Select(r => r.Canonical ?? r.Input).ToList();
        if (afterRoots != null && !SameList(Canon(before), afterRoots)) list.Add(new(OwnerConfigState.KeyRoots, before, afterRoots));
        if (p.Workspace is { } w)
        {
            // What would apply after a restart: the saved value if there is one, else the running one. Keys set by the environment never change here.
            var saved = cur.Workspace;
            string Pick(string key, string? s, string running) => _state.Overrides.Contains(key) || string.IsNullOrEmpty(s) ? running : s;
            var bRoot = Pick(OwnerConfigState.KeyDefaultRoot, saved?.DefaultRoot, _opts.Workspace.DefaultRoot);
            var bStrat = Pick(OwnerConfigState.KeyStrategy, saved?.Strategy, _opts.Workspace.Strategy);
            var bMode = Pick(OwnerConfigState.KeyMode, saved?.ExecutionMode, _opts.Workspace.ExecutionMode);
            var wsAfter = wsReport?.Canonical ?? w.DefaultRoot;
            if (!_state.Overrides.Contains(OwnerConfigState.KeyDefaultRoot) && Canon(bRoot) != wsAfter) list.Add(new(OwnerConfigState.KeyDefaultRoot, bRoot, wsAfter));
            if (!_state.Overrides.Contains(OwnerConfigState.KeyStrategy) && bStrat != w.Strategy) list.Add(new(OwnerConfigState.KeyStrategy, bStrat, w.Strategy));
            if (!_state.Overrides.Contains(OwnerConfigState.KeyMode) && bMode != w.ExecutionMode) list.Add(new(OwnerConfigState.KeyMode, bMode, w.ExecutionMode));
        }
        return list;
    }

    /// <summary>
    /// Validates and saves. Status: "invalid" (nothing written), "unchanged", "confirmation-required" (nothing written; the changes are in the report),
    /// "saved". A stale <paramref name="expectedRevision"/> throws <see cref="ConfigConflictException"/>.
    /// </summary>
    public async Task<SaveOutcome> SaveAsync(ConfigProposal proposal, int expectedRevision, bool confirm, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (expectedRevision != _state.File.Revision)
                throw new ConfigConflictException($"the configuration changed since you loaded it (revision {_state.File.Revision}, yours {expectedRevision}); reload and try again");
            var report = Validate(proposal);
            if (!report.Valid) return new SaveOutcome("invalid", report, _state.File.Revision, RestartRequired());
            if (report.Changes.Count == 0) return new SaveOutcome("unchanged", report, _state.File.Revision, RestartRequired());
            if (!confirm) return new SaveOutcome("confirmation-required", report, _state.File.Revision, RestartRequired());

            var madeFolders = new List<string>();
            void UndoFolders() { foreach (var d in madeFolders.AsEnumerable().Reverse()) { try { Directory.Delete(d); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not empty or not ours any more: leave it */ } } }
            try
            {
                foreach (var r in report.Roots.Concat(report.WorkspaceRoot is null ? [] : [report.WorkspaceRoot]))
                    if (r.WillCreate && r.Canonical != null && !Directory.Exists(r.Canonical)) { Directory.CreateDirectory(r.Canonical); madeFolders.Add(r.Canonical); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { UndoFolders(); throw new ConfigSaveException("a folder could not be created, so nothing was saved: " + e.Message, e); }

            var next = Clone(_state.File);
            // Store canonical paths: a link retargeted later cannot move a root.
            if (proposal.AllowedRepositoryRoots != null && !_state.Overrides.Contains(OwnerConfigState.KeyRoots))
                next.AllowedRepositoryRoots = report.Roots.Select(r => r.Canonical!).ToList();
            if (proposal.Workspace != null)
            {
                // Keys set by the environment are not saved: the Owner's file keeps only what the Owner chose.
                var w = next.Workspace ?? new WorkspaceOptions { DefaultRoot = "" };
                if (!_state.Overrides.Contains(OwnerConfigState.KeyDefaultRoot)) w.DefaultRoot = report.WorkspaceRoot!.Canonical!;
                if (!_state.Overrides.Contains(OwnerConfigState.KeyStrategy)) w.Strategy = proposal.Workspace.Strategy;
                if (!_state.Overrides.Contains(OwnerConfigState.KeyMode)) w.ExecutionMode = proposal.Workspace.ExecutionMode;
                next.Workspace = w;
            }
            next.Revision++;
            next.SavedAt = DateTime.UtcNow; next.ValidatedAt = DateTime.UtcNow;
            var changes = report.Changes.Select(c => new ConfigChange(c.Field, c.Before, CanonicalAfter(c, next))).ToList();

            bool backedUp;
            try { backedUp = WriteAtomic(next); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { UndoFolders(); throw new ConfigSaveException("the configuration could not be written, so nothing was changed: " + e.Message, e); }
            try
            {
                await _evidence.AppendAsync(EvidenceKind.Observed, "owner_config.changed", null,
                    new { revision = next.Revision, actor = "owner", changes, restartRequired = true }, ct);
            }
            catch
            {
                RestorePrevious(backedUp);          // the change is not on record, so it does not stand
                UndoFolders();
                throw;
            }
            lock (_state) _state.File = next;
            return new SaveOutcome("saved", report with { Changes = changes }, next.Revision, RestartRequired());
        }
        finally { _gate.Release(); }
    }

    /// <summary>Remembers a registered project's source reference (a reference only; nothing here makes the source writable).</summary>
    public async Task RecordProjectSourceAsync(ProjectSource src, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var next = Clone(_state.File);
            next.ProjectSources.Add(src);          // not a settings change: the revision and "last change" stay, so an open form is not made stale
            WriteAtomic(next);
            lock (_state) _state.File = next;
        }
        finally { _gate.Release(); }
    }

    private static object? CanonicalAfter(ConfigChange c, OwnerConfigFile next) => c.Field switch
    {
        OwnerConfigState.KeyRoots => next.AllowedRepositoryRoots ?? (object?)c.After,
        OwnerConfigState.KeyDefaultRoot => next.Workspace?.DefaultRoot ?? c.After,
        _ => c.After,
    };

    public bool RestartRequired() => PendingRestart(OwnerConfigState.KeyRoots) || PendingRestart(OwnerConfigState.KeyDefaultRoot)
        || PendingRestart(OwnerConfigState.KeyStrategy) || PendingRestart(OwnerConfigState.KeyMode);

    /// <summary>True when the saved value differs from the one the running process uses (and nothing overrides it).</summary>
    public bool PendingRestart(string key)
    {
        if (_state.Overrides.Contains(key)) return false;
        var f = Snapshot();
        return key switch
        {
            OwnerConfigState.KeyRoots => f.AllowedRepositoryRoots != null && !SameList(Canon(f.AllowedRepositoryRoots), Canon(_state.StartupRoots)),
            OwnerConfigState.KeyDefaultRoot => f.Workspace != null && f.Workspace.DefaultRoot.Length > 0 && Canon(f.Workspace.DefaultRoot) != Canon(_state.StartupWorkspace.DefaultRoot),
            OwnerConfigState.KeyStrategy => f.Workspace != null && f.Workspace.Strategy != _state.StartupWorkspace.Strategy,
            OwnerConfigState.KeyMode => f.Workspace != null && f.Workspace.ExecutionMode != _state.StartupWorkspace.ExecutionMode,
            _ => false,
        };
    }

    // ---- file handling

    private string Path_ => _state.FilePath;

    /// <returns>True when the previous file was copied to <c>.prev</c> by this write.</returns>
    private bool WriteAtomic(OwnerConfigFile f)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path_)!);
        var backedUp = false;
        if (File.Exists(Path_))
        {
            // Only a file that reads back is kept as the previous copy: a damaged one must not replace the last good copy.
            var readable = false;
            try { readable = JsonSerializer.Deserialize<OwnerConfigFile>(File.ReadAllText(Path_), OwnerConfigStore.Json) != null; } catch (JsonException) { }
            if (readable) { CopyPrivate(Path_, Path_ + ".prev"); backedUp = true; }
            else CopyPrivate(Path_, Path_ + ".damaged");
        }
        var tmp = Path_ + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, PrivateWrite(FileMode.CreateNew)))
            {
                JsonSerializer.Serialize(fs, f, OwnerConfigStore.Json);
                fs.Flush(true);
            }
            File.Move(tmp, Path_, overwrite: true);       // rename is atomic: a reader sees the old file or the new one, never half of it
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* temp file; ignore */ } }
        return backedUp;
    }

    /// <summary>Puts back the file this save replaced, or removes the one it created. Only a backup made by this save is used.</summary>
    private void RestorePrevious(bool backedUp)
    {
        if (backedUp) File.Move(Path_ + ".prev", Path_, overwrite: true);
        else File.Delete(Path_);
    }

    private static FileStreamOptions PrivateWrite(FileMode mode) => new()
    { Mode = mode, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };

    /// <summary>Copies with mode 600 from the first byte (the mode is ignored on platforms without Unix permissions).</summary>
    private static void CopyPrivate(string from, string to)
    {
        using var src = File.OpenRead(from);
        using var dst = new FileStream(to, PrivateWrite(FileMode.Create));
        src.CopyTo(dst);
    }

    private static OwnerConfigFile Clone(OwnerConfigFile f) => JsonSerializer.Deserialize<OwnerConfigFile>(JsonSerializer.Serialize(f, OwnerConfigStore.Json), OwnerConfigStore.Json)!;

    private static bool SameList(IEnumerable<string> a, IEnumerable<string> b) => a.SequenceEqual(b, StringComparer.Ordinal);
}
