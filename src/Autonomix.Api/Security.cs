namespace Autonomix.Api;

/// <summary>
/// Request gate, in this order: Host must be loopback (stops DNS rebinding), Origin of browser requests must be this
/// app or the local dev server (stops other websites driving the API), then the Owner token is required for /api and /hub.
/// </summary>
public static class Security
{
    private static readonly string[] LoopbackNames = ["127.0.0.1", "localhost", "[::1]"];
    private static readonly int[] DevPorts = [5173];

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
            var protectedPath = path.StartsWithSegments("/api") || path.StartsWithSegments("/hub");
            if (protectedPath && !path.StartsWithSegments("/api/health"))
            {
                var presented = ctx.Request.Headers.Authorization.ToString();
                if (presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) presented = presented[7..];
                else presented = path.StartsWithSegments("/hub") ? ctx.Request.Query["access_token"].ToString() : "";
                if (!token.Matches(presented)) { await Deny(ctx, 401, "owner token required"); return; }
            }
            await next();
        });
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
