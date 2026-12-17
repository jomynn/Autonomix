using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Workspaces;

public sealed record FileEntry(string Name, bool IsDirectory, long Size);
public sealed record FileView(string Path, long Size, bool Truncated, bool Binary, string Content);

public sealed class WorkspaceService
{
    public const long MaxViewBytes = 256 * 1024;

    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly AutonomixOptions _opts;

    public WorkspaceService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IOptions<AutonomixOptions> opts)
    {
        _factory = factory;
        _evidence = evidence;
        _opts = opts.Value;
    }

    public string SandboxesRoot => Path.Combine(_opts.DataDir, "workspaces");
    public string WorktreesRoot => Path.Combine(_opts.DataDir, "worktrees");

    public async Task<Persistence.Workspace> CreateSandboxAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80) throw new ArgumentException("name must be 1-80 characters");
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(SandboxesRoot);
        var dir = Path.Combine(PathGuard.Canonicalize(SandboxesRoot), id);
        Directory.CreateDirectory(dir);
        var ws = new Persistence.Workspace { Id = id, Name = name.Trim(), RootPath = dir, Kind = WorkspaceKind.Sandbox };
        await using var db = await _factory.CreateDbContextAsync(ct);
        db.Workspaces.Add(ws);
        // A workspace is the folder an agent may work in: stored with its record or not at all (the empty folder made for it is removed).
        try { await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "workspace_created", null, new { ws.Id, ws.Name, ws.Kind }, ct); }
        catch { try { Directory.Delete(dir); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
        return ws;
    }

    /// <summary>Registers a git worktree folder that the platform created below its own data folder.</summary>
    public async Task<Persistence.Workspace> RegisterWorktreeAsync(string name, string path, bool readOnly, CancellationToken ct = default)
    {
        var canonical = PathGuard.Canonicalize(path);
        if (!PathGuard.IsInside(WorktreesRoot, canonical)) throw new InvalidOperationException("worktrees must live below the platform's worktree folder");
        var ws = new Persistence.Workspace { Name = name, RootPath = canonical, Kind = WorkspaceKind.Worktree, ReadOnly = readOnly };
        await using var db = await _factory.CreateDbContextAsync(ct);
        db.Workspaces.Add(ws);
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "workspace_created", null, new { ws.Id, ws.Name, ws.Kind, ws.ReadOnly }, ct);
        return ws;
    }

    public async Task<Persistence.Workspace?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
    }

    public async Task<List<Persistence.Workspace>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Workspaces.AsNoTracking().OrderByDescending(w => w.CreatedAt).ToListAsync(ct);
    }

    /// <summary>Directory listing for the UI. Same rules as the agent tools: hidden names are not listed.</summary>
    public List<FileEntry> List(Persistence.Workspace ws, string? rel)
    {
        var r = PathGuard.Resolve(ws.RootPath, rel ?? "", Access.Read, [], allowRoot: true);   // the Owner's listing: no path means the root
        if (!r.Allowed) throw new UnauthorizedAccessException(r.Reason);
        if (!Directory.Exists(r.FullPath)) throw new DirectoryNotFoundException();
        var list = new List<FileEntry>();
        if (SafeFs.Supported)
        {
            // From the opened folder, not from a path that could be swapped for a link after the check (see SafeFs).
            List<SafeFs.Entry> entries;
            try { entries = SafeFs.List(ws.RootPath, r.RelPath == "." ? "" : r.RelPath); }
            catch (IOException e) { throw new UnauthorizedAccessException(e.Message); }
            foreach (var e in entries.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (PathGuard.IsGitName(e.Name) || PathGuard.IsSecretName(e.Name) || e.IsLink) continue;
                list.Add(new FileEntry(e.Name, e.IsDirectory, e.Length));
                if (list.Count >= 500) break;
            }
            return list;
        }
        foreach (var e in new DirectoryInfo(r.FullPath).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (PathGuard.IsGitName(e.Name) || PathGuard.IsSecretName(e.Name) || e.LinkTarget != null) continue;
            list.Add(new FileEntry(e.Name, e is DirectoryInfo, e is FileInfo f ? f.Length : 0));
            if (list.Count >= 500) break;
        }
        return list;
    }

    public FileView View(Persistence.Workspace ws, string rel)
    {
        var r = PathGuard.Resolve(ws.RootPath, rel, Access.Read, []);
        if (!r.Allowed) throw new UnauthorizedAccessException(r.Reason);
        if (!File.Exists(r.FullPath)) throw new FileNotFoundException();
        FileStream fs;
        try { fs = SafeFs.Supported ? SafeFs.OpenRead(ws.RootPath, r.RelPath) : new FileStream(r.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
        catch (IOException e) when (SafeFs.Supported) { throw new UnauthorizedAccessException(e.Message); }
        using var _ = fs;
        var length = fs.Length;
        var buf = new byte[Math.Min(length, MaxViewBytes)];
        var n = fs.Read(buf, 0, buf.Length);
        var binary = buf.AsSpan(0, Math.Min(n, 4096)).Contains((byte)0);
        return new FileView(r.RelPath, length, length > MaxViewBytes, binary,
            binary ? "" : System.Text.Encoding.UTF8.GetString(buf, 0, n));
    }
}
