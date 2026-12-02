using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Gateway;

namespace Autonomix.Api;

/// <summary>
/// POST /mcp: an MCP server over Streamable HTTP (JSON responses only, no event stream, no sessions). Loopback only, like the rest of
/// the API. Only an access token with the mcp:invoke scope is accepted; the Owner token is refused so it never ends up in a plugin.
/// Methods: initialize, ping, tools/list, tools/call. Notifications get 202. Each published agent is one tool taking { message }.
/// </summary>
public static class McpGatewayEndpoint
{
    public static readonly string[] ProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    public static void Map(WebApplication app)
    {
        app.MapPost("/mcp", Handle);
        app.MapGet("/mcp", () => Results.StatusCode(405));      // no server-initiated stream
        app.MapDelete("/mcp", () => Results.StatusCode(405));   // no sessions to end
    }

    private static async Task<IResult> Handle(HttpContext ctx, McpGatewayService gw)
    {
        if (!gw.Enabled) return Results.NotFound(new { error = "the MCP gateway is turned off" });
        if (ctx.Items["accessToken"] is not AccessToken pat)
            return Results.Json(new { error = "the MCP gateway takes an access token with the mcp:invoke scope, not the Owner token" }, statusCode: 403);

        var max = Math.Max(1024, gw.Options.MaxRequestBytes);
        if (ctx.Request.ContentLength > max) return Results.StatusCode(413);
        JsonNode? req;
        try
        {
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > max) return Results.StatusCode(413);
            }
            req = JsonNode.Parse(ms.ToArray());
        }
        catch (JsonException) { return Rpc(null, error: (-32700, "parse error")); }

        if (req is JsonArray) return Rpc(null, error: (-32600, "batches are not supported"));
        if (req is not JsonObject o || Str(o["jsonrpc"]) != "2.0" || Str(o["method"]) is not { } method)
            return Rpc(null, error: (-32600, "invalid request"));
        var id = o["id"]?.DeepClone();
        var p = o["params"] as JsonObject;

        try { gw.CountRequest(pat.Id); }
        catch (GatewayRateLimitException e) { return Rpc(id, error: (-32000, e.Message), status: 429); }

        if (id == null) return Results.Accepted();               // a notification, e.g. notifications/initialized

        try
        {
            switch (method)
            {
                case "initialize":
                    var asked = Str(p?["protocolVersion"]);
                    return Rpc(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersions.Contains(asked) ? asked : ProtocolVersions[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "autonomix-gateway", ["version"] = "1.0.0" },
                        ["instructions"] = "Each tool is an Autonomix agent. Send { \"message\": \"...\" }; the answer is plain text. The agent cannot take actions.",
                    });
                case "ping":
                    return Rpc(id, new JsonObject());
                case "tools/list":
                    var tools = new JsonArray();
                    foreach (var t in await gw.VisibleToolsAsync(ctx.RequestAborted)) tools.Add(ToolJson(t));
                    return Rpc(id, new JsonObject { ["tools"] = tools });
                case "tools/call":
                    if (Str(p?["name"]) is not { } name) return Rpc(id, error: (-32602, "params.name must be a string"));
                    var message = p?["arguments"] is JsonObject args ? Str(args["message"]) : null;
                    try
                    {
                        var text = await gw.CallAsync(name, message, new GatewayCaller(pat.Id, pat.Name), ctx.RequestAborted);
                        return Rpc(id, ToolResult(text, isError: false));
                    }
                    catch (McpGatewayException e) { return Rpc(id, ToolResult(e.Message, isError: true)); }
                    catch (FileNotFoundException e) { return Rpc(id, error: (-32602, e.Message)); }
                default:
                    return Rpc(id, error: (-32601, $"method not found: {method}"));
            }
        }
        catch (McpGatewayException e) { return Rpc(id, error: (-32603, e.Message)); }
    }

    /// <summary>The node's value if it is a JSON string; null for anything else (a number, an object, missing). Never throws.</summary>
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static JsonObject ToolJson(PublishedAgent t) => new()
    {
        ["name"] = t.ToolName,
        ["description"] = t.Description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["message"] = new JsonObject { ["type"] = "string", ["description"] = "What to ask the agent.", ["maxLength"] = t.MaxInputChars },
            },
            ["required"] = new JsonArray("message"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private static IResult Rpc(JsonNode? id, JsonObject? result = null, (int Code, string Message)? error = null, int status = 200)
    {
        var r = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone() };
        if (error is { } e) r["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
        else r["result"] = result ?? new JsonObject();
        return Results.Content(r.ToJsonString(), "application/json", statusCode: status);
    }
}
