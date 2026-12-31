using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Mcp;

public sealed record McpServerInput(
    string Name, string? Description, string Image, string[]? Command, Dictionary<string, string>? Env,
    McpTransport Transport = McpTransport.Stdio, int MemoryMb = 256, double Cpus = 0.5, int CallTimeoutSeconds = 30, int MaxResultChars = 12_000);

/// <summary>What a probe found: the image that ran and the tool list the Owner would be approving.</summary>
public sealed record McpProbe(string ImageId, McpManifest Manifest);

public sealed record McpServerView(McpServer Server, IReadOnlyList<McpToolPin> Tools);

/// <summary>A pinned tool and the server it belongs to, as of the last change the Owner made.</summary>
public sealed record McpCatalogEntry(McpServer Server, McpToolPin Pin);

/// <summary>
/// The MCP registry and its running servers. Every change to what agents can reach goes through the Owner here:
/// register (Pending, nothing visible), probe (look at the tool list), approve (pin that exact list and image), set per-tool risk and
/// auto-allow, disable, delete. A server whose tool list or image differs from the pinned one when it starts is marked Drifted and
/// its tools stop working until the Owner approves again.
/// </summary>
public sealed partial class McpService : IAsyncDisposable, IDisposable
{
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,22}[a-z0-9])?$")] private static partial Regex ServerName();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.:/@\-]*$")] private static partial Regex ImageRef();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")] private static partial Regex EnvName();

    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly IMcpSessionFactory _sessions;
    private readonly AutonomixOptions _opts;

    private volatile IReadOnlyDictionary<string, McpCatalogEntry>? _catalog;
    private readonly object _catalogLock = new();

    /// <summary>
    /// Servers blocked in memory before the change that blocks them is stored: disabled, deleted or drifted. The catalog shows them with the
    /// forced status until the change is stored (then the entry is removed) or the program restarts. A permission is never left open
    /// because its record could not be written.
    /// </summary>
    private readonly ConcurrentDictionary<string, (McpServerStatus Status, string Reason)> _forced = new();

    private sealed class Slot
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public IMcpSession? Session;
        public DateTime LastUsed;
    }
    private readonly ConcurrentDictionary<string, Slot> _slots = new();
    private readonly Timer _idle;

    public McpService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IMcpSessionFactory sessions, IOptions<AutonomixOptions> opts)
    {
        _factory = factory;
        _evidence = evidence;
        _sessions = sessions;
        _opts = opts.Value;
        _idle = new Timer(_ => _ = StopIdleAsync(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    public bool Enabled => _opts.Mcp.Enabled;

    /// <summary>The engine's cap on any tool result. MCP output is cut to fit inside it, wrapper included.</summary>
    public int MaxToolOutputChars => _opts.Engine.MaxToolOutputChars;

    private void RequireEnabled()
    {
        if (!Enabled) throw new McpException("MCP support is turned off (Autonomix:Mcp:Enabled)");
    }

    // ---------- catalog ----------

    /// <summary>Every pinned tool by its agent-facing name. Empty while the feature is off.</summary>
    public IReadOnlyDictionary<string, McpCatalogEntry> Catalog
    {
        get
        {
            if (!Enabled) return new Dictionary<string, McpCatalogEntry>();
            var c = _catalog;
            if (c != null) return c;
            lock (_catalogLock) return _catalog ??= Load();
        }
    }

    private IReadOnlyDictionary<string, McpCatalogEntry> Load()
    {
        using var db = _factory.CreateDbContext();
        var servers = db.Set<McpServer>().AsNoTracking().ToDictionary(s => s.Id);
        foreach (var (fid, f) in _forced)
            if (servers.TryGetValue(fid, out var fs)) { fs.Status = f.Status; fs.StatusReason = f.Reason; }
        return db.Set<McpToolPin>().AsNoTracking().ToList()
            .Where(p => servers.ContainsKey(p.ServerId))
            .ToDictionary(p => p.ToolName, p => new McpCatalogEntry(servers[p.ServerId], p), StringComparer.Ordinal);
    }

    private void Reload()
    {
        lock (_catalogLock) _catalog = Load();
    }

    // ---------- Owner operations ----------

    public async Task<List<McpServerView>> ListAsync(CancellationToken ct = default)
    {
        RequireEnabled();
        await using var db = await _factory.CreateDbContextAsync(ct);
        var servers = await db.Set<McpServer>().AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var pins = await db.Set<McpToolPin>().AsNoTracking().ToListAsync(ct);
        return servers.Select(s => new McpServerView(s, pins.Where(p => p.ServerId == s.Id).OrderBy(p => p.ToolName).ToList())).ToList();
    }

    public async Task<McpServer> CreateAsync(McpServerInput i, CancellationToken ct = default)
    {
        RequireEnabled();
        Validate(i);
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (await db.Set<McpServer>().CountAsync(ct) >= _opts.Mcp.MaxServers) throw new McpException($"at most {_opts.Mcp.MaxServers} MCP servers can be registered");
        if (await db.Set<McpServer>().AnyAsync(s => s.Name == i.Name, ct)) throw new McpException($"a server named '{i.Name}' already exists");
        var s = new McpServer
        {
            Name = i.Name, Description = i.Description ?? "", Transport = i.Transport, Image = i.Image,
            CommandJson = JsonSerializer.Serialize(i.Command ?? [], JsonOpts.Default),
            EnvJson = JsonSerializer.Serialize(i.Env ?? new(), JsonOpts.Default),
            MemoryMb = i.MemoryMb, Cpus = i.Cpus, CallTimeoutSeconds = i.CallTimeoutSeconds, MaxResultChars = i.MaxResultChars,
        };
        db.Add(s);
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "mcp_server_registered", null,
            new { s.Id, s.Name, s.Image, command = i.Command ?? [], envNames = (i.Env ?? new()).Keys.Order(), s.MemoryMb, s.Cpus }, ct);
        Reload();
        return s;
    }

    /// <summary>Starts the server once, reads its tool list and stops it. Pins nothing.</summary>
    public async Task<McpProbe> ProbeAsync(string id, CancellationToken ct = default)
    {
        RequireEnabled();
        var s = await GetAsync(id, ct) ?? throw new FileNotFoundException();
        var (session, imageId, tools) = await StartAndListAsync(s, ct);
        await using (session)
        {
            var manifest = McpManifests.Build(s.Name, tools);
            await _evidence.AppendAsync(EvidenceKind.Observed, "mcp_probe", null, new { s.Id, s.Name, imageId, manifest.Sha, tools = manifest.Tools.Select(t => t.ToolName) }, ct);
            return new McpProbe(imageId, manifest);
        }
    }

    /// <summary>
    /// Pins the server's tool list and image. The Owner passes the tool-list hash and image id they reviewed; the server is probed
    /// again and both must still match, so what is approved is exactly what was looked at. Re-approval keeps each tool's risk but
    /// turns auto-allow off.
    /// </summary>
    public async Task<McpServerView> ApproveAsync(string id, string expectedSha, string expectedImageId, CancellationToken ct = default)
    {
        RequireEnabled();
        if (string.IsNullOrWhiteSpace(expectedSha) || string.IsNullOrWhiteSpace(expectedImageId))
            throw new McpException("approval needs the tool-list hash and image id from the review");
        var probe = await ProbeAsync(id, ct);
        if (!string.Equals(probe.Manifest.Sha, expectedSha, StringComparison.Ordinal))
            throw new McpException("the server's tool list is not the one that was reviewed; review it again");
        if (!string.Equals(probe.ImageId, expectedImageId, StringComparison.OrdinalIgnoreCase))
            throw new McpException("the server's image is not the one that was reviewed; review it again");

        await ResetSessionAsync(id);
        await using var db = await _factory.CreateDbContextAsync(ct);
        var s = await db.Set<McpServer>().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new FileNotFoundException();
        var old = await db.Set<McpToolPin>().Where(p => p.ServerId == id).ToListAsync(ct);
        db.RemoveRange(old);
        var pins = probe.Manifest.Tools.Select(t => new McpToolPin
        {
            ServerId = id, RemoteName = t.RemoteName, ToolName = t.ToolName, Description = t.Description,
            SchemaJson = t.Schema.ToJsonString(),
            Risk = old.FirstOrDefault(o => o.RemoteName == t.RemoteName)?.Risk ?? McpRisk.External,
            AutoAllow = false,
        }).ToList();
        db.AddRange(pins);
        s.ImageId = probe.ImageId;
        s.ManifestSha = probe.Manifest.Sha;
        s.Status = McpServerStatus.Approved;
        s.StatusReason = null;
        s.ApprovedAt = DateTime.UtcNow;
        // The pins, the server's new state and the record are one save: an approval never exists without its record.
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "mcp_server_approved", null,
            new { s.Id, s.Name, s.ImageId, s.ManifestSha, tools = pins.Select(p => p.ToolName) }, ct);
        _forced.TryRemove(id, out _);
        Reload();
        return new McpServerView(s, pins);
    }

    public async Task<McpServer?> DisableAsync(string id, CancellationToken ct = default)
    {
        RequireEnabled();
        return await SetStatusAsync(id, McpServerStatus.Disabled, "disabled by the Owner", "mcp_server_disabled", ct);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        RequireEnabled();
        await using var db = await _factory.CreateDbContextAsync(ct);
        var s = await db.Set<McpServer>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return false;
        // Blocked in memory first (as disabled), then the removal and its record are one save, then the container is stopped.
        // From here the request's own cancellation is not used: a closed browser tab must not leave the removal unstored.
        Force(id, McpServerStatus.Disabled, "being deleted by the Owner");
        try
        {
            try
            {
                db.RemoveRange(await db.Set<McpToolPin>().Where(p => p.ServerId == id).ToListAsync(CancellationToken.None));
                db.Remove(s);
                await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "mcp_server_deleted", null, new { s.Id, s.Name }, CancellationToken.None);
            }
            catch (Exception e) { throw NotStored($"MCP server '{s.Name}' was NOT deleted", e); }
            _forced.TryRemove(id, out _);
            Reload();
        }
        finally { await ResetSessionAsync(id); }   // waits for a call that is running; the container is stopped whether or not the save worked
        return true;
    }

    public async Task<McpToolPin?> UpdateToolAsync(string pinId, McpRisk risk, bool autoAllow, CancellationToken ct = default)
    {
        RequireEnabled();
        if (autoAllow && risk != McpRisk.Read) throw new McpException("only tools marked Read can run without approval");
        await using var db = await _factory.CreateDbContextAsync(ct);
        var p = await db.Set<McpToolPin>().FirstOrDefaultAsync(x => x.Id == pinId, ct);
        if (p == null) return null;
        p.Risk = risk;
        p.AutoAllow = autoAllow;
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "mcp_tool_updated", null, new { p.Id, p.ToolName, risk = risk.ToString(), autoAllow }, ct);
        Reload();
        return p;
    }

    public async Task<McpServer?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<McpServer>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
    }

    private void Force(string id, McpServerStatus status, string reason)
    {
        _forced[id] = (status, reason);
        Reload();
    }

    private static ChangeNotStoredException NotStored(string what, Exception inner) => new(
        $"{what}: its record could not be written, so nothing was stored. The server is blocked in this program until it restarts; after a restart " +
        "it is as it was before. Fix the cause and do it again.", inner);

    /// <summary>
    /// Blocked in memory first, then the new state and its record are one save. If the save fails nothing is stored, the server stays blocked
    /// until restart, and the Owner is told so (<see cref="ChangeNotStoredException"/>); it is never shown as done.
    /// </summary>
    private async Task<McpServer?> SetStatusAsync(string id, McpServerStatus status, string reason, string recordType, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var s = await db.Set<McpServer>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return null;
        Force(id, status, reason);
        // Stored before the container is stopped, because stopping waits for a call that is running and the program could end meanwhile. The request's
        // own cancellation is not used from here on: a closed browser tab must not leave the change unstored.
        s.Status = status;
        s.StatusReason = reason;
        try
        {
            try { await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, recordType, null, new { s.Id, s.Name }, CancellationToken.None); }
            catch (Exception e) { throw NotStored($"MCP server '{s.Name}' was NOT {(status == McpServerStatus.Disabled ? "disabled" : "changed")}", e); }
            _forced.TryRemove(id, out _);
            Reload();
        }
        // Catalog first, then the container: a call waiting for the server re-checks the catalog once it gets its turn.
        finally { await ResetSessionAsync(id); }
        return s;
    }

    // ---------- calls ----------

    /// <summary>
    /// Runs one tool call on the server's container, starting it if needed. Calls to one server run one at a time.
    /// Starting has its own time budget (<see cref="McpOptions.StartTimeoutSeconds"/>); <paramref name="callTimeout"/> covers only the
    /// call, so a server slower to start than its call limit still works. A start that finds a different tool list or image marks the
    /// server Drifted and fails the call. A call that times out or breaks the connection stops the container; the next call starts a
    /// fresh one.
    /// </summary>
    public async Task<McpCallResult> CallAsync(McpCatalogEntry entry, JsonElement args, TimeSpan callTimeout, CancellationToken ct)
    {
        var slot = _slots.GetOrAdd(entry.Server.Id, _ => new Slot());
        await slot.Lock.WaitAsync(ct);
        try
        {
            // The Owner may have disabled, deleted or re-approved the server while this call waited for its turn.
            if (!Catalog.TryGetValue(entry.Pin.ToolName, out var now) || now.Server.Status != McpServerStatus.Approved
                || now.Server.ManifestSha != entry.Server.ManifestSha || now.Server.ImageId != entry.Server.ImageId)
                throw new McpException($"MCP server '{entry.Server.Name}' was changed or turned off while this call waited");

            if (slot.Session is not { IsAlive: true })
            {
                if (slot.Session != null) await slot.Session.DisposeAsync();
                slot.Session = null;
                slot.Session = await StartCheckedAsync(entry.Server, ct);
            }
            slot.LastUsed = DateTime.UtcNow;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(callTimeout);
            try
            {
                return await slot.Session.CallToolAsync(entry.Pin.RemoteName, args, timeout.Token);
            }
            catch (Exception e) when (e is OperationCanceledException || (e is McpException && !slot.Session.IsAlive))
            {
                await slot.Session.DisposeAsync();
                slot.Session = null;
                throw;
            }
        }
        finally { slot.Lock.Release(); }
    }

    /// <summary>
    /// Starts the server and reads its tool list within <see cref="McpOptions.StartTimeoutSeconds"/>. A server that starts but never
    /// answers tools/list is stopped instead of holding the request (and its container) open.
    /// </summary>
    private async Task<(IMcpSession Session, string ImageId, IReadOnlyList<McpToolInfo> Tools)> StartAndListAsync(McpServer server, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(_opts.Mcp.StartTimeoutSeconds);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(limit);
        IMcpSession? session = null;
        try
        {
            var (s, imageId) = await _sessions.StartAsync(server, budget.Token);
            session = s;
            return (s, imageId, await s.ListToolsAsync(budget.Token));
        }
        catch (Exception e)
        {
            if (session != null) await session.DisposeAsync();
            if (e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new McpException($"MCP server '{server.Name}' did not start and list its tools within {limit.TotalSeconds:0} seconds");
            throw;
        }
    }

    private async Task<IMcpSession> StartCheckedAsync(McpServer server, CancellationToken ct)
    {
        var (session, imageId, tools) = await StartAndListAsync(server, ct);
        string? drift = null;
        if (!string.Equals(imageId, server.ImageId, StringComparison.OrdinalIgnoreCase)) drift = "the image changed since approval";
        else if (McpManifests.Sha(tools) != server.ManifestSha) drift = "the tool list changed since approval";
        if (drift == null) return session;

        await session.DisposeAsync();
        // Blocked in memory first. The state and the record of the drift are one save; if it fails the server is still blocked here and the
        // drift is found again at the next start of its container, so the failure to store is not a way to keep a drifted server running.
        Force(server.Id, McpServerStatus.Drifted, drift);
        var stored = true;
        try
        {
            await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
            var s = await db.Set<McpServer>().FirstOrDefaultAsync(x => x.Id == server.Id, CancellationToken.None);
            if (s != null)
            {
                s.Status = McpServerStatus.Drifted; s.StatusReason = drift;
                await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "mcp_drift", null, new { server.Id, server.Name, reason = drift, pinnedImage = server.ImageId, imageId }, CancellationToken.None);
            }
            _forced.TryRemove(server.Id, out _);
        }
        catch (Exception e) when (e is not OperationCanceledException) { stored = false; }
        Reload();
        throw new McpException($"MCP server '{server.Name}' is off: {drift}. The Owner must approve it again." +
            (stored ? "" : " (The change could not be recorded; the server stays blocked until this program restarts.)"));
    }

    public async Task ResetSessionAsync(string serverId)
    {
        if (!_slots.TryGetValue(serverId, out var slot)) return;
        await slot.Lock.WaitAsync();
        try
        {
            if (slot.Session != null) await slot.Session.DisposeAsync();
            slot.Session = null;
        }
        finally { slot.Lock.Release(); }
    }

    private async Task StopIdleAsync()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-_opts.Mcp.IdleStopSeconds);
        foreach (var (id, slot) in _slots)
        {
            if (slot.Session == null || slot.LastUsed > cutoff || !slot.Lock.Wait(0)) continue;
            try
            {
                if (slot.Session != null && slot.LastUsed <= cutoff) { await slot.Session.DisposeAsync(); slot.Session = null; }
            }
            finally { slot.Lock.Release(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _idle.DisposeAsync();
        foreach (var id in _slots.Keys) await ResetSessionAsync(id);
    }

    /// <summary>A plain ServiceProvider.Dispose refuses services that are only IAsyncDisposable.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ---------- validation ----------

    public static void Validate(McpServerInput i)
    {
        if (i.Transport != McpTransport.Stdio) throw new McpException("only stdio servers are supported; remote servers need their own Owner decision");
        if (i.Name is null || !ServerName().IsMatch(i.Name)) throw new McpException("name must be 1-24 lowercase letters, digits or dashes, starting and ending with a letter or digit");
        if ((i.Description ?? "").Length > 500) throw new McpException("description is limited to 500 characters");
        if (i.Image is null || i.Image.Length > 200 || !ImageRef().IsMatch(i.Image)) throw new McpException("image reference is not valid");
        var cmd = i.Command ?? [];
        if (cmd.Length > 32) throw new McpException("command is limited to 32 arguments");
        foreach (var c in cmd)
            if (c is null || c.Length > 512 || c.Contains('\0') || c.Contains('\n')) throw new McpException("a command argument is empty, too long or has a line break");
        var env = i.Env ?? new();
        if (env.Count > 32) throw new McpException("environment is limited to 32 variables");
        foreach (var (k, v) in env)
        {
            if (!EnvName().IsMatch(k)) throw new McpException($"invalid environment variable name '{k}'");
            if (v is null || v.Length > 1024 || v.Contains('\n') || v.Contains('\0')) throw new McpException($"environment variable '{k}' has a value that is too long or has a line break");
            // Credentials do not belong in the database. A server that needs one is out of scope for this phase.
            if (Redactor.Redact($"{k}={v}") != $"{k}={v}") throw new McpException($"environment variable '{k}' looks like a credential; credentials are not stored");
        }
        if (i.MemoryMb is < 64 or > 2048) throw new McpException("memory must be 64-2048 MB");
        if (i.Cpus is < 0.1 or > 2) throw new McpException("cpus must be 0.1-2");
        if (i.CallTimeoutSeconds is < 1 or > 300) throw new McpException("call timeout must be 1-300 seconds");
        if (i.MaxResultChars is < 500 or > 100_000) throw new McpException("result limit must be 500-100000 characters");
    }
}
