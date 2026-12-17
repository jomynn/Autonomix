using Autonomix.Platform.Workspaces;

namespace Autonomix.Platform.Config;

/// <summary>What was found out about one folder the Owner proposed. Nothing in it is trusted from the browser: it is all computed here.</summary>
public sealed record PathReport(string Input, string? Canonical, bool Exists, string Kind, bool Writable, long? FreeBytes,
    bool WillCreate, List<string> Errors, List<string> Warnings)
{
    public bool Valid => Errors.Count == 0;
}

/// <summary>Folders a proposed path must stay clear of.</summary>
public sealed record PathContext(string DataDir, IReadOnlyList<string> ProtectedPaths, IReadOnlyList<string> SourcePaths)
{
    public static PathContext For(string dataDir, IEnumerable<string>? sources = null) =>
        new(dataDir, [AppContext.BaseDirectory], (sources ?? []).ToList());
}

/// <summary>
/// Server-side rules for a folder the Owner wants as a repository root or workspace root. Rules: absolute, no ".."
/// or control characters, no secret-looking or .git segment, not a symbolic link, never the filesystem top, a home folder
/// or a system folder, never containing (or being) the data folder, the application, or a source repository, and (when asked) writable
/// with room to spare. The stored value is always the canonical path, so a link retargeted later cannot move the root.
/// </summary>
public static class PathRules
{
    public const long MinFreeBytes = 512L * 1024 * 1024;
    public const long WarnFreeBytes = 5L * 1024 * 1024 * 1024;

    private static readonly string[] BroadFolders =
        ["/", "/Users", "/home", "/Volumes", "/System", "/Library", "/Applications", "/etc", "/usr", "/bin", "/sbin", "/opt", "/var", "/tmp", "/private", "/root", "/dev", "/proc", "/sys", "/mnt", "/media"];
    private static readonly string[] SystemFolders = ["/System", "/Library", "/etc", "/usr", "/bin", "/sbin", "/private/etc", "/dev", "/proc", "/sys", "/var/root", "/root"];

    public static PathReport Check(string? input, PathContext ctx, bool allowCreate, bool checkWritable)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        PathReport Done(string? canon = null, bool exists = false, string kind = "invalid", bool writable = false, long? free = null, bool create = false) =>
            new(input ?? "", canon, exists, kind, writable, free, create, errors, warnings);

        if (string.IsNullOrWhiteSpace(input)) { errors.Add("path is empty"); return Done(); }
        if (input.Length > 1024) { errors.Add("path is too long"); return Done(); }
        if (input != input.Trim()) { errors.Add("path has leading or trailing spaces"); return Done(); }
        if (input.Any(c => c < 0x20 || c == 0x7f || c == '\\')) { errors.Add("path contains a control character or backslash"); return Done(); }
        if (!input.StartsWith('/')) { errors.Add("path must be absolute (start with /); relative paths and ~ are not accepted"); return Done(); }
        var segs = input.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Any(s => s == ".." || s == ".")) { errors.Add("path traversal ('.' or '..' segments) is not allowed"); return Done(); }
        if (segs.Any(s => PathGuard.IsGitName(s) || PathGuard.IsSecretName(s))) { errors.Add("path contains a .git, secret-like or credential folder"); return Done(); }

        var full = "/" + string.Join('/', segs);
        string canon;
        var exists = Directory.Exists(full);
        var create = false;
        if (!exists && new DirectoryInfo(full).LinkTarget != null) { errors.Add("the path is a symbolic link that does not lead to a folder; give a real folder"); return Done(); }
        if (exists)
        {
            if (new DirectoryInfo(full).LinkTarget != null) { errors.Add("the folder is a symbolic link; give its real location"); return Done(); }
            canon = PathGuard.Canonicalize(full).TrimEnd('/');
            if (canon.Length == 0) canon = "/";
        }
        else if (File.Exists(full)) { errors.Add("a file exists at this path"); return Done(); }
        else
        {
            var parent = Path.GetDirectoryName(full)!;
            if (!Directory.Exists(parent)) { errors.Add("the folder does not exist and neither does its parent; create it first"); return Done(kind: "missing"); }
            if (!allowCreate) { errors.Add("the folder does not exist"); return Done(kind: "missing"); }
            canon = PathGuard.Canonicalize(parent).TrimEnd('/') + "/" + segs[^1];
            create = true;
            warnings.Add("the folder does not exist and will be created when you save");
        }

        var canonSegs = canon.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (canonSegs.Length < 3 || BroadFolders.Any(b => Same(canon, b)) || Same(canon, Home()))
        { errors.Add("too broad: it would expose a whole disk, user folder or system area; choose a dedicated folder at least three levels deep"); return Done(canon, exists, exists ? "directory" : "missing"); }
        if (SystemFolders.Any(b => Inside(b, canon))) { errors.Add("inside a system folder"); return Done(canon, exists, exists ? "directory" : "missing"); }
        if (canonSegs.Any(s => PathGuard.IsGitName(s) || PathGuard.IsSecretName(s))) { errors.Add("its real location contains a .git, secret-like or credential folder"); return Done(canon, exists, exists ? "directory" : "missing"); }

        // The data folder holds the database, evidence, the Owner token and the configuration: it must never become, or contain, a root.
        var data = PathGuard.Canonicalize(ctx.DataDir).TrimEnd('/');
        if (Inside(canon, data)) errors.Add("it would contain the Autonomix data folder (database, evidence, Owner token and configuration)");
        else if (Inside(data, canon) && !Inside(data + "/repos", canon)) errors.Add("it is inside the Autonomix data folder; only its 'repos' folder may be used");
        foreach (var p in ctx.ProtectedPaths)
            if (!string.IsNullOrEmpty(p) && Inside(canon, PathGuard.Canonicalize(p).TrimEnd('/'))) { errors.Add("it would contain the Autonomix application"); break; }
        foreach (var src in ctx.SourcePaths)
        {
            var s = PathGuard.Canonicalize(src).TrimEnd('/');
            if (Inside(canon, s) || Inside(s, canon)) errors.Add($"it overlaps the source repository {s}; agents must never write there");
        }

        string kind;
        if (!exists) kind = "missing";
        else if (Directory.Exists(Path.Combine(canon, ".git")) || File.Exists(Path.Combine(canon, ".git")))
        { kind = "git-repository"; errors.Add("this folder is itself a Git repository; a root must be a folder that will contain repositories"); }
        else kind = "directory";
        if (canon != full && exists) warnings.Add("a parent folder is a symbolic link; the real location is saved: " + canon);

        var writable = false;
        long? free = null;
        if (exists && checkWritable)
        {
            try
            {
                var probe = Path.Combine(canon, ".autonomix-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "x"); File.Delete(probe); writable = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { errors.Add("the folder is not writable by Autonomix"); }
            try
            {
                free = new DriveInfo(canon).AvailableFreeSpace;
                if (free < MinFreeBytes) errors.Add($"only {free / 1024 / 1024} MB free; at least {MinFreeBytes / 1024 / 1024} MB is required");
                else if (free < WarnFreeBytes) warnings.Add($"low free space ({free / 1024 / 1024} MB)");
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { warnings.Add("free space could not be determined"); }
        }
        return Done(canon, exists, kind, writable, free, create);
    }

    public static bool Same(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> or below it. Both must already be canonical.</summary>
    public static bool Inside(string parent, string child)
    {
        var p = parent.TrimEnd('/') + "/";
        var c = child.TrimEnd('/') + "/";
        return c.StartsWith(p, StringComparison.Ordinal);
    }

    private static string Home()
    {
        var h = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(h) ? "/nonexistent-home" : PathGuard.Canonicalize(h).TrimEnd('/');
    }
}
