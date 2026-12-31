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
    /// <summary>Only the audits and a node's audit bundle (GET). Never together with another scope: whoever audits must not be able to act.</summary>
    public const string AuditRead = "audit:read";
    /// <summary>The scopes that may be combined.</summary>
    public static readonly string[] All = [Read, TasksCreate, WorkItemsRun, McpInvoke];
    /// <summary>Every scope a token can be made with.</summary>
    public static readonly string[] Offered = [.. All, AuditRead];
}

public sealed class AccessTokenException(string message) : Exception(message);


public sealed record CreatedAccessToken(AccessToken Token, string Secret);

/// <summary>
/// What a presented secret came to. <see cref="StateUnavailable"/> is not "unknown": the stored state of the token (revocation, expiry, scopes) could
/// not be read or trusted, so the token is refused. An unreadable state never means "nothing is revoked".
/// </summary>
public enum TokenAuthState { Valid, Unknown, Revoked, Expired, StateUnavailable }

public sealed record TokenAuth(TokenAuthState State, AccessToken? Token = null, string? Problem = null);

/// <summary>
/// The outcome of a revocation that is durable (REVOKED). <see cref="RecordWritten"/> false means the token IS revoked and stays revoked, and only its
/// evidence record could not be written (<see cref="RecordProblem"/>); repeating the revoke writes the record. A revocation that could not be stored
/// is not a result: it is a <see cref="ChangeNotStoredException"/> (REVOCATION_FAILED).
/// </summary>
public sealed record RevokeResult(AccessToken Token, bool AlreadyRevoked, bool RecordWritten, string? RecordProblem);

public sealed class AccessTokenService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, LiveRequests? live = null, TimeProvider? clock = null)
{
    private readonly TimeProvider _time = clock ?? TimeProvider.System;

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
        var unknown = s.Except(AccessScopes.Offered).ToList();
        if (unknown.Count > 0) throw new AccessTokenException($"unknown scope: {string.Join(", ", unknown)}. Allowed: {string.Join(", ", AccessScopes.Offered)}");
        if (s.Contains(AccessScopes.AuditRead) && s.Length > 1) throw new AccessTokenException($"{AccessScopes.AuditRead} cannot be combined with another scope: make a separate token for the auditor");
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
        var now = TokenClock.Now(_time);
        // Counted in .NET, not by comparing text in SQL: the expiry is stored as text and must be compared as an instant (see TokenClock). Each expiry is read on
        // its own, so a damaged value (a blob, garbage) cannot stop other tokens from being created; such a row is not counted as active (it cannot be used).
        var active = 0;
        foreach (var tid in await db.Set<AccessToken>().AsNoTracking().Where(t => t.RevokedAt == null).Select(t => t.Id).ToListAsync(ct))
        {
            try { if (!TokenClock.Expired(await db.Set<AccessToken>().AsNoTracking().Where(t => t.Id == tid).Select(t => t.ExpiresAt).SingleAsync(ct), now)) active++; }
            catch (Exception e) when (e is not OperationCanceledException) { /* unreadable: not active */ }
        }
        if (active >= MaxActive) throw new AccessTokenException($"there are already {MaxActive} active tokens; revoke one first");

        var secret = SecretPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var token = new AccessToken
        {
            Name = name, Prefix = secret[..(SecretPrefix.Length + 6)], Hash = HashOf(secret),
            ScopesJson = JsonSerializer.Serialize(s), CreatedAt = now, ExpiresAt = now.AddDays(expiresInDays),
        };
        db.Add(token);
        // The token and its record are one save. If it fails no token exists and the secret is never returned.
        await evidence.SaveWithEvidenceAsync(db, EvidenceKind.Executed, "access_token.created", null,
            new { token.Id, token.Name, token.Prefix, scopes = s, token.ExpiresAt }, ct);
        return new(token, secret);
    }

    public async Task<List<AccessToken>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<AccessToken>().AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
    }

    /// <summary>
    /// Tokens this process refuses because a revocation was started on them. Added BEFORE anything is stored and never removed while the process runs:
    /// removing it after the save would let a validation that read the row just before the commit succeed after the revocation was acknowledged.
    /// The database is the durable state; this set only makes the refusal immediate and covers a save that failed (see <see cref="RevokeAsync"/>).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _blocked = new();

    private readonly SemaphoreSlim _revoke = new(1, 1);

    /// <summary>True when this process refuses the token because a revocation was started on it (see <see cref="_blocked"/>). The database stays the durable state.</summary>
    public bool IsBlocked(string id) => _blocked.ContainsKey(id);

    /// <summary>
    /// Raised with the token id as soon as this process starts refusing a token, before the revocation is stored, so open live connections of that token
    /// can be closed at once (fail closed, also when the store then fails). Handlers must not throw; one that does cannot stop the revocation.
    /// </summary>
    public event Action<string>? Revoking;

    public const string RevokedType = "access_token.revoked";

    /// <summary>
    /// Revokes a token durably. REVOKED means the revocation (<c>RevokedAt</c> on the token's own row) is committed in its OWN transaction, before and
    /// independent of its evidence record: a restart does not reactivate the token and a failure of the record cannot undo it.
    ///
    /// Order: (1) this process starts refusing the token; (2) the revocation is committed; (3) the record is appended.
    /// - (2) fails: nothing is stored. <see cref="ChangeNotStoredException"/> says so (REVOCATION_FAILED). This process keeps refusing the token until
    ///   it restarts; after a restart the token works again unless the revoke is repeated. Nothing here promises more than that.
    /// Guarantee: when this returns or throws, every request of the token that was let in is aborted, a database save of it that was already running
    /// has finished, and no further save of it can start (each save passes the request's commit section, which refuses a cut request). The one exception
    /// is closing what the request had already started (<see cref="LiveRequests.OutsideAsync{T}"/>): the record of a run or call that took place, and the undone status of an
    /// item whose run gave no result. A result that comes after the cut is not stored. What the
    /// guarantee does not cover: a side effect outside the database that the request already started, such as a file written in a workspace.
    /// - (3) fails: the token stays revoked. The result says the record is missing; repeating the revoke writes it.
    /// Two revokes of one token run one after the other: the second finds it revoked and adds nothing but a missing record.
    /// </summary>
    public async Task<RevokeResult> RevokeAsync(string id, CancellationToken ct = default)
    {
        await _revoke.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var t = await db.Set<AccessToken>().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new FileNotFoundException();
            _blocked[t.Id] = 0;                                       // (1) the safe direction first
            try { Revoking?.Invoke(t.Id); } catch { /* closing live connections is best effort here; delivery is also checked per event */ }
            // (1b) every live request of the token is aborted and a save of it that is running is awaited, also when the store below fails (fail closed).
            // After this a request of this token can store nothing: new requests see the block, running ones are cut (see LiveRequest).
            if (live != null) await live.CutAsync(t.Id);

            var already = t.RevokedAt != null;
            if (!already)
            {
                t.RevokedAt = TokenClock.Now(_time);
                // (2) the durable state, alone. Not cancelled with the request: this process already refuses the token, so a closed browser tab must
                // not leave a token that looks revoked but works again after a restart.
                try { await db.SaveChangesAsync(CancellationToken.None); }
                catch (Exception e)
                {
                    throw new ChangeNotStoredException(
                        "The revocation was NOT completed (REVOCATION_FAILED): it could not be stored. This program refuses the token until it restarts. " +
                        "After a restart the token works again unless you revoke it again, so fix the cause and revoke it again.", e);
                }
            }

            // (3) the record, after the revocation is durable. Not cancelled with the request: the revocation it describes is already stored.
            if (already && await HasRecordAsync(t.Id)) return new(t, true, true, null);
            try
            {
                await evidence.AppendAsync(EvidenceKind.Executed, RevokedType, null,
                    already ? new { t.Id, t.Name, t.Prefix, recordedLate = true, t.RevokedAt } : new { t.Id, t.Name, t.Prefix }, CancellationToken.None);
                return new(t, already, true, null);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new(t, already, false,
                    $"The token IS revoked and stays revoked after a restart, but the evidence record of the revocation could not be written ({e.GetType().Name}). " +
                    "Fix the cause and revoke it again to write the record.");
            }
        }
        finally { _revoke.Release(); }
    }

    /// <summary>The revoked tokens among <paramref name="tokens"/> whose revocation has no evidence record; the Owner can write it by revoking again. Empty when the log cannot be read.</summary>
    public async Task<HashSet<string>> MissingRecordsAsync(IEnumerable<AccessToken> tokens, CancellationToken ct = default)
    {
        var revoked = tokens.Where(t => t.RevokedAt != null).Select(t => t.Id).ToHashSet();
        if (revoked.Count == 0) return revoked;
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var records = await db.Evidence.AsNoTracking().Where(e => e.Type == RevokedType).Select(e => e.DataJson).ToListAsync(ct);
            revoked.RemoveWhere(id => records.Any(r => r.Contains(id)));
            return revoked;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return []; }   // the list of tokens must still be shown
    }

    private async Task<bool> HasRecordAsync(string tokenId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Evidence.AsNoTracking().AnyAsync(e => e.Type == RevokedType && e.DataJson.Contains(tokenId));
    }

    /// <summary>
    /// Decides a presented secret. Every way in goes through here (the API middleware is the only caller; the MCP gateway and the live-events hub use
    /// what it decided). The stored state is read as one row; if any part of it cannot be read (a damaged value, a database error) the answer is
    /// <see cref="TokenAuthState.StateUnavailable"/> and the token is refused, only that token: another token's row is not read.
    /// </summary>
    public async Task<TokenAuth> AuthenticateAsync(string? presented, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(presented) || !presented.StartsWith(SecretPrefix, StringComparison.Ordinal) || presented.Length > 100) return new(TokenAuthState.Unknown);
        var hash = HashOf(presented);
        AccessToken? t;
        await using var db = await factory.CreateDbContextAsync(ct);
        try
        {
            t = await db.Set<AccessToken>().FirstOrDefaultAsync(x => x.Hash == hash, ct);
            if (t != null) _ = t.GetScopes();                         // an unreadable scope list is an unreadable state too
        }
        catch (Exception e) when (e is not OperationCanceledException) { return new(TokenAuthState.StateUnavailable, null, e.GetType().Name); }

        var now = TokenClock.Now(_time);
        if (t == null) return new(TokenAuthState.Unknown);
        if (_blocked.ContainsKey(t.Id) || t.RevokedAt != null) return new(TokenAuthState.Revoked);
        if (TokenClock.Expired(t.ExpiresAt, now)) return new(TokenAuthState.Expired);
        if (t.LastUsedAt == null || now - t.LastUsedAt > TouchEvery)
        {
            t.LastUsedAt = now;
            try { await db.SaveChangesAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException) { return new(TokenAuthState.StateUnavailable, null, e.GetType().Name); }
        }
        if (_blocked.ContainsKey(t.Id)) return new(TokenAuthState.Revoked);   // a revocation that began while this was reading
        return new(TokenAuthState.Valid, t);
    }

    /// <summary>Returns the token for a presented secret if it is known, not revoked, not expired and its state is readable; otherwise null.</summary>
    public async Task<AccessToken?> ValidateAsync(string? presented, CancellationToken ct = default)
    {
        var a = await AuthenticateAsync(presented, ct);
        return a.State == TokenAuthState.Valid ? a.Token : null;
    }
}
