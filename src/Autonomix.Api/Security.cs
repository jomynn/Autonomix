using System.Text.RegularExpressions;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;

namespace Autonomix.Api;

/// <summary>
/// Request gate, in this order: Host must be loopback (stops DNS rebinding), Origin of browser requests must be this
/// app or the local dev server (stops other websites driving the API), then the Owner token is required for /api and /hub.
/// A personal access token is accepted in its place only for the routes its scopes cover (<see cref="RequiredScope"/>).
/// </summary>
public static class Security
{
    private static readonly string[] LoopbackNames = ["127.0.0.1", "localhost", "[::1]"];
    private static readonly int[] DevPorts = [5173];

    /// <summary>Test hook: runs right before the last check ahead of the handler, so a test can move the clock or start a revoke at that point. Null in the program.</summary>
    public static Func<HttpContext, Task>? BeforeNext { get; set; }

    public static void Use(WebApplication app)
    {
        var token = app.Services.GetRequiredService<OwnerToken>();

        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host;
            if (!LoopbackNames.Contains(host.Host, StringComparer.OrdinalIgnoreCase))
            { await Deny(ctx, 421, "unexpected host"); return; }

            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !OriginAllowed(origin, host))
            { await Deny(ctx, 403, "origin not allowed"); return; }

            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; connect-src 'self' ws://127.0.0.1:* ws://localhost:*; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'";

            var path = ctx.Request.Path;
            var protectedPath = path.StartsWithSegments("/api") || path.StartsWithSegments("/hub") || path.StartsWithSegments("/mcp");
            if (protectedPath && !path.StartsWithSegments("/api/health"))
            {
                var presented = ctx.Request.Headers.Authorization.ToString();
                if (presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) presented = presented[7..];
                else presented = path.StartsWithSegments("/hub") ? ctx.Request.Query["access_token"].ToString() : "";
                if (!token.Matches(presented))
                {
                    if (!presented.StartsWith(AccessTokenService.SecretPrefix, StringComparison.Ordinal)) { await Deny(ctx, 401, "owner token required"); return; }
                    var auth = await ctx.RequestServices.GetRequiredService<AccessTokenService>().AuthenticateAsync(presented, ctx.RequestAborted);
                    if (auth.State == TokenAuthState.StateUnavailable)
                    {
                        // The stored state of this token cannot be read or trusted: refused (never "nothing is revoked"). Only the error type is logged, never the token.
                        ctx.RequestServices.GetRequiredService<ILogger<AccessTokenService>>().LogWarning("an access token was refused because its stored state could not be read ({Problem})", auth.Problem);
                        await Deny(ctx, 503, "the stored state of this access token cannot be read, so it is refused"); return;
                    }
                    var pat = auth.Token;
                    if (auth.State != TokenAuthState.Valid || pat == null) { await Deny(ctx, 401, "access token is unknown, expired or revoked"); return; }
                    // Register this request first, THEN check again that the token is not blocked: a revoke that starts after the registration cuts this
                    // request, one that started before it is seen by the check. Either way the request does not outlive the revoke. Removed when it ends.
                    var service = ctx.RequestServices.GetRequiredService<AccessTokenService>();
                    var live = ctx.RequestServices.GetRequiredService<LiveRequests>().Register(pat.Id, pat.ExpiresAt, ctx.Abort);
                    try
                    {
                        if (service.IsBlocked(pat.Id)) { await Deny(ctx, 401, "access token is unknown, expired or revoked"); return; }
                        LiveRequests.Current = live;
                        var need = RequiredScope(ctx.Request.Method, path);
                        if (need == null) { await Deny(ctx, 403, "this action needs the Owner token; access tokens cannot do it"); return; }
                        // Such a token cannot be made. If one is stored all the same, nothing it could do is safe to assume.
                        if (pat.GetScopes() is { Length: > 1 } mixed && mixed.Contains(AccessScopes.AuditRead)) { await Deny(ctx, 403, "this access token mixes the audit scope with others, so it is refused"); return; }
                        if (!pat.GetScopes().Contains(need)) { await Deny(ctx, 403, $"access token lacks the '{need}' scope"); return; }
                        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !path.StartsWithSegments("/hub"))
                            await ctx.RequestServices.GetRequiredService<EvidenceService>().AppendAsync(EvidenceKind.Observed, "access_token.used", null,
                                new { tokenId = pat.Id, pat.Name, pat.Prefix, method = ctx.Request.Method, path = path.Value }, ctx.RequestAborted);
                        ctx.Items["actor"] = "token:" + pat.Name;
                        ctx.Items["accessToken"] = pat;
                        // The last application check before the handler: same rule as everywhere (block, and expiry through the injected clock).
                        var time = ctx.RequestServices.GetRequiredService<TimeProvider>();
                        if (BeforeNext != null) await BeforeNext(ctx);
                        if (service.IsBlocked(pat.Id) || TokenClock.Expired(pat.ExpiresAt, TokenClock.Now(time))) { await Deny(ctx, 401, "access token is unknown, expired or revoked"); return; }
                        await next();
                    }
                    catch (TokenCutException) { ctx.Abort(); }
                    finally { LiveRequests.Current = null; live.Dispose(); }
                    return;
                }
            }
            await next();
        });
    }

    private static readonly Regex WorkItemRun = new("^/api/work-items/[A-Za-z0-9_-]+/(start|verify|review|audit)$", RegexOptions.Compiled);
    private static readonly Regex AuditRoute = new("^/api/(audits(/[^/]+)?|nodes/[^/]+/export)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TaskCancel = new("^/api/tasks/[A-Za-z0-9_-]+/cancel$", RegexOptions.Compiled);

    /// <summary>
    /// The scope an access token needs for a request, or null when only the Owner token may make it. Anything not listed here is
    /// Owner-only: approvals, Owner decisions, agents, teams, projects, schedules, settings, model checks and key management.
    /// </summary>
    public static string? RequiredScope(string method, PathString path)
    {
        var p = (path.Value ?? "").TrimEnd('/');
        // The MCP gateway is its own scope, and mcp:invoke reaches nothing else.
        if (path.StartsWithSegments("/mcp")) return AccessScopes.McpInvoke;     // GET and DELETE then get 405 from the endpoint
        if (p.StartsWith("/api/access-tokens", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/api/provider-keys", StringComparison.OrdinalIgnoreCase)) return null;
        // Kickoff documents may be confidential and are sent to the cloud providers the Owner allowed for document review: Owner only, even to read.
        if (p.Equals("/api/kickoff", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/api/kickoff/", StringComparison.OrdinalIgnoreCase)) return null;
        // Owner configuration and project registration: Owner only, even to read (paths, validation results and change history).
        if (p.Equals("/api/settings/configuration", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/api/settings/configuration/", StringComparison.OrdinalIgnoreCase)
            || p.Equals("/api/settings/projects", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/api/settings/projects/", StringComparison.OrdinalIgnoreCase)) return null;
        // Backups: Owner only, even to list (they name folders of this machine).
        if (p.StartsWith("/api/backup", StringComparison.OrdinalIgnoreCase)) return null;
        // The audits and a node's bundle have their own scope: a read token does not reach them, and an audit token reaches nothing else.
        if (AuditRoute.IsMatch(p)) return HttpMethods.IsGet(method) ? AccessScopes.AuditRead : null;
        if (p.StartsWith("/api/audits", StringComparison.OrdinalIgnoreCase)) return null;
        if (path.StartsWithSegments("/hub")) return AccessScopes.Read;                 // live events (negotiate is a POST)
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return AccessScopes.Read;
        if (!HttpMethods.IsPost(method)) return null;
        if (p is "/api/tasks" or "/api/work-items" || TaskCancel.IsMatch(p)) return AccessScopes.TasksCreate;
        if (WorkItemRun.IsMatch(p)) return AccessScopes.WorkItemsRun;
        return null;
    }

    private static bool OriginAllowed(string origin, HostString host)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        if (o.Scheme != "http") return false;
        if (!LoopbackNames.Contains(o.Host is "::1" ? "[::1]" : o.Host, StringComparer.OrdinalIgnoreCase)) return false;
        return o.Port == (host.Port ?? 80) || DevPorts.Contains(o.Port);
    }

    private static async Task Deny(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new { error = message });
    }
}
