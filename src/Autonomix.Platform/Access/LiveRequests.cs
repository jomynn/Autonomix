using System.Collections.Concurrent;

namespace Autonomix.Platform.AccessTokens;

/// <summary>A request of a revoked or expired access token was cut. Derives from <see cref="OperationCanceledException"/> so callers treat it as a stop, never as a failure to retry.</summary>
public sealed class TokenCutException() : OperationCanceledException("the access token was revoked or expired; the request was cut");

/// <summary>The one rule for token expiry, used everywhere (admission, commit section, hub delivery, sweep, listing): at <c>now == ExpiresAt</c> the token is expired.</summary>
public static class TokenClock
{
    public static DateTime Now(TimeProvider time) => time.GetUtcNow().UtcDateTime;
    /// <summary>Compared as instants in .NET, never as text: the stored text can have any number of fractional digits.</summary>
    public static bool Expired(DateTime expiresAt, DateTime now) => expiresAt.Ticks <= now.Ticks;
}

/// <summary>
/// One request that was let in with an access token. A WebSocket or SSE connection is one long request. <see cref="Cut"/> aborts it and waits
/// until a database save of this request that is already running has finished; after that no save of this request can start.
/// </summary>
public sealed class LiveRequest : IDisposable
{
    private readonly LiveRequests _owner;
    private readonly Action _abort;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _commit = new(1, 1);
    private volatile bool _cut;
    internal readonly long Key;

    internal LiveRequest(LiveRequests owner, TimeProvider time, long key, string tokenId, DateTime expiresAt, Action abort)
    { _owner = owner; _time = time; Key = key; TokenId = tokenId; ExpiresAt = expiresAt; _abort = abort; }

    public string TokenId { get; }
    public DateTime ExpiresAt { get; }
    public bool IsCut => _cut;

    /// <summary>Marks the request cut, aborts the connection, then waits for a save of this request that is in progress.</summary>
    public async Task CutAsync()
    {
        _cut = true;
        try { _abort(); } catch { /* an aborted or finished request cannot be aborted again */ }
        await _commit.WaitAsync();     // a save in progress holds this; once we have it, none is running and none can start (they see _cut)
        _commit.Release();
    }

    /// <summary>Called right before a save of this request. Throws <see cref="TokenCutException"/> when the request was cut; otherwise holds the commit section until <see cref="ExitCommit"/>.</summary>
    internal async Task EnterCommitAsync(CancellationToken ct)
    {
        await _commit.WaitAsync(ct);
        Check();
    }

    internal void EnterCommit()
    {
        _commit.Wait();
        Check();
    }

    /// <summary>Inside the commit section: a cut request, or one whose token expired (at or after ExpiresAt), stores nothing and is aborted.</summary>
    private void Check()
    {
        if (!_cut && TokenClock.Expired(ExpiresAt, TokenClock.Now(_time))) { _cut = true; try { _abort(); } catch { } }
        if (_cut) { _commit.Release(); throw new TokenCutException(); }
    }

    internal void ExitCommit() => _commit.Release();

    public void Dispose() => _owner.Remove(this);
}

/// <summary>
/// The live requests of access tokens, by token id. The token gate registers a request here BEFORE it checks again that the token is not blocked, and
/// removes it when the request ends. <see cref="AccessTokenService.RevokeAsync"/> cuts every request of the token; a timer cuts the requests of a token
/// at its <c>ExpiresAt</c> (one timer for all, because a token can last 90 days, more than one delay call accepts). The Owner is never registered.
/// </summary>
public sealed class LiveRequests : IDisposable
{
    private readonly ConcurrentDictionary<long, LiveRequest> _all = new();
    private readonly ITimer _expiry;
    private readonly TimeProvider _time;
    private long _next;

    private static readonly AsyncLocal<LiveRequest?> CurrentRequest = new();

    public LiveRequests(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _expiry = _time.CreateTimer(_ => _ = SweepAsync(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
    }

    /// <summary>The access-token request the running code belongs to, or null (the Owner, a background run, startup).</summary>
    public static LiveRequest? Current { get => CurrentRequest.Value; set => CurrentRequest.Value = value; }

    /// <summary>
    /// Runs <paramref name="work"/> outside the request, so its saves are not refused when the request's token was revoked or expired. Only for
    /// closing what an admitted request already started: putting back the status of a run that did not happen, and recording a run or a call that
    /// did. Never for the change the request asks for; that must stay inside the commit section.
    /// </summary>
    public static async Task<T> OutsideAsync<T>(Func<Task<T>> work)
    {
        Current = null;      // an async method's change of an AsyncLocal ends with the method, so the caller still belongs to the request
        return await work();
    }

    public static Task OutsideAsync(Func<Task> work) => OutsideAsync(async () => { await work(); return true; });

    public int Count => _all.Count;
    public int CountFor(string tokenId) => _all.Values.Count(r => r.TokenId == tokenId);

    public LiveRequest Register(string tokenId, DateTime expiresAt, Action abort)
    {
        var r = new LiveRequest(this, _time, Interlocked.Increment(ref _next), tokenId, expiresAt, abort);
        _all[r.Key] = r;
        return r;
    }

    internal void Remove(LiveRequest r) => _all.TryRemove(r.Key, out _);

    /// <summary>Cuts every registered request of the token and waits for their saves that were running. Never throws.</summary>
    public async Task CutAsync(string tokenId)
    {
        var mine = _all.Values.Where(r => r.TokenId == tokenId).ToList();
        await Task.WhenAll(mine.Select(async r => { try { await r.CutAsync(); } catch { } }));
    }

    /// <summary>Cuts the requests of every token that has expired by now. Runs from the timer; public so a test can run it at a chosen time.</summary>
    public async Task SweepAsync()
    {
        try
        {
            var now = TokenClock.Now(_time);
            var due = _all.Values.Where(r => !r.IsCut && TokenClock.Expired(r.ExpiresAt, now)).ToList();
            foreach (var r in due) await r.CutAsync();
        }
        catch { /* the next tick tries again */ }
    }

    public void Dispose() => _expiry.Dispose();
}
