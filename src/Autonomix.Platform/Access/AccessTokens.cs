using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.AccessTokens;

/// <summary>
/// A personal access token for scripts and tools. Only a SHA-256 hash of the secret is stored; the secret is shown once.
/// Scopes are deliberately narrow: approvals, Owner decisions, configuration and key management are never reachable with one.
/// </summary>
public sealed class AccessToken : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>The first characters of the secret, shown so the Owner can tell tokens apart. Not enough to use it.</summary>
    public string Prefix { get; set; } = "";
    public string Hash { get; set; } = "";
    public string ScopesJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    public string[] GetScopes() => JsonSerializer.Deserialize<string[]>(ScopesJson) ?? [];
}

public static class AccessScopes
{
    public const string Read = "read";
    public const string TasksCreate = "tasks:create";
    public const string WorkItemsRun = "work-items:run";
    /// <summary>Only POST /mcp (the MCP gateway). Grants nothing under /api.</summary>
    public const string McpInvoke = "mcp:invoke";
    public static readonly string[] All = [Read, TasksCreate, WorkItemsRun, McpInvoke];
}

public sealed class AccessTokenException(string message) : Exception(message);

public sealed record CreatedAccessToken(AccessToken Token, string Secret);

public sealed class AccessTokenService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence)
{
    public const string SecretPrefix = "amx_pat_";
    public const int MaxActive = 10;
    public const int MaxDays = 90;
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    public static string HashOf(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    public async Task<CreatedAccessToken> CreateAsync(string name, IEnumerable<string> scopes, int expiresInDays, CancellationToken ct = default)
    {
        name = (name ?? "").Trim();
        if (name.Length is < 1 or > 60) throw new AccessTokenException("give the token a name of 1 to 60 characters");
        var raw = (scopes ?? []).ToArray();
        if (raw.Any(string.IsNullOrWhiteSpace)) throw new AccessTokenException("a scope cannot be empty");
        var s = raw.Select(x => x.Trim()).Distinct().ToArray();
        if (s.Length == 0) throw new AccessTokenException("choose at least one scope");
        var unknown = s.Except(AccessScopes.All).ToList();
        if (unknown.Count > 0) throw new AccessTokenException($"unknown scope: {string.Join(", ", unknown)}. Allowed: {string.Join(", ", AccessScopes.All)}");
        if (expiresInDays is < 1 or > MaxDays) throw new AccessTokenException($"expiry must be 1 to {MaxDays} days");

        // Count and insert under one lock, so two requests at once cannot both pass the limit (one process owns the database).
        await _create.WaitAsync(ct);
        try { return await InsertAsync(name, s, expiresInDays, ct); }
        finally { _create.Release(); }
    }

    private readonly SemaphoreSlim _create = new(1, 1);

    private async Task<CreatedAccessToken> InsertAsync(string name, string[] s, int expiresInDays, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var active = await db.Set<AccessToken>().CountAsync(t => t.RevokedAt == null && t.ExpiresAt > now, ct);
        if (active >= MaxActive) throw new AccessTokenException($"there are already {MaxActive} active tokens; revoke one first");

        var secret = SecretPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var token = new AccessToken
        {
            Name = name, Prefix = secret[..(SecretPrefix.Length + 6)], Hash = HashOf(secret),
            ScopesJson = JsonSerializer.Serialize(s), CreatedAt = now, ExpiresAt = now.AddDays(expiresInDays),
        };
        db.Add(token);
        await db.SaveChangesAsync(ct);
        await evidence.AppendAsync(EvidenceKind.Executed, "access_token.created", null,
            new { token.Id, token.Name, token.Prefix, scopes = s, token.ExpiresAt }, ct);
        return new(token, secret);
    }

    public async Task<List<AccessToken>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<AccessToken>().AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
    }

    public async Task<AccessToken> RevokeAsync(string id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var t = await db.Set<AccessToken>().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new FileNotFoundException();
        if (t.RevokedAt == null)
        {
            t.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await evidence.AppendAsync(EvidenceKind.Executed, "access_token.revoked", null, new { t.Id, t.Name, t.Prefix }, ct);
        }
        return t;
    }

    /// <summary>Returns the token for a presented secret if it is known, not revoked and not expired; otherwise null.</summary>
    public async Task<AccessToken?> ValidateAsync(string? presented, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(presented) || !presented.StartsWith(SecretPrefix, StringComparison.Ordinal) || presented.Length > 100) return null;
        var hash = HashOf(presented);
        await using var db = await factory.CreateDbContextAsync(ct);
        var t = await db.Set<AccessToken>().FirstOrDefaultAsync(x => x.Hash == hash, ct);
        var now = DateTime.UtcNow;
        if (t == null || t.RevokedAt != null || t.ExpiresAt <= now) return null;
        if (t.LastUsedAt == null || now - t.LastUsedAt > TouchEvery)
        {
            t.LastUsedAt = now;
            await db.SaveChangesAsync(ct);
        }
        return t;
    }
}
