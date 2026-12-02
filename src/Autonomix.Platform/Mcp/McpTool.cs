using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Tools;

namespace Autonomix.Platform.Mcp;

/// <summary>
/// One pinned MCP tool as an agent tool. The model is shown the pinned name, description and schema, never the server's live text.
/// The call goes through the same executor as every built-in tool: schema check, policy (with approval by default), time limit,
/// evidence. Output is cut to the server's limit, redacted and wrapped as untrusted data.
/// </summary>
public sealed class McpTool(McpCatalogEntry entry, McpService service) : ITool, IExternalTool
{
    public string Name => entry.Pin.ToolName;
    public string Description => entry.Pin.Description.Length > 0 ? entry.Pin.Description : $"Tool {entry.Pin.RemoteName} from MCP server {entry.Server.Name}.";
    public ToolKind Kind => ToolKind.External;
    public JsonObject Schema => JsonNode.Parse(entry.Pin.SchemaJson) as JsonObject ?? McpManifests.Normalize(null);

    /// <summary>Read from the current catalog, not from the entry this object was built with, so a change by the Owner applies at once.</summary>
    public string? BlockedReason
    {
        get
        {
            if (!service.Enabled) return "MCP tools are turned off";
            if (!service.Catalog.TryGetValue(Name, out var now)) return $"{Name} is no longer registered";
            return now.Server.Status switch
            {
                McpServerStatus.Approved => null,
                McpServerStatus.Drifted => $"MCP server '{now.Server.Name}' changed since approval and is off until the Owner approves it again",
                McpServerStatus.Disabled => $"MCP server '{now.Server.Name}' is disabled",
                _ => $"MCP server '{now.Server.Name}' is not approved",
            };
        }
    }

    public bool RequiresApproval => !(service.Catalog.TryGetValue(Name, out var now) && now.Pin.AutoAllow && now.Pin.Risk == McpRisk.Read);

    /// <summary>
    /// Touches no workspace path. Integer arguments must be JSON numbers here: the generic check also accepts "5" (built-in tools
    /// convert it themselves), but MCP arguments are passed to the server exactly as the model wrote them.
    /// </summary>
    public ToolPlan Plan(Args args)
    {
        if (Schema["properties"] is JsonObject props)
            foreach (var p in args.Raw.EnumerateObject())
                if (props[p.Name] is JsonObject def && def["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "integer"
                    && !(p.Value.ValueKind == System.Text.Json.JsonValueKind.Number && p.Value.TryGetInt64(out _)))
                    return ToolPlan.Invalid($"argument '{p.Name}' must be a whole number");
        return ToolPlan.Nothing;
    }

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        // Re-check right before use with ONE read of the catalog: the Owner may have disabled or deleted the server, or a start may
        // have found drift, after the policy decision.
        if (BlockedReason is { } why) throw new ToolFailure(why);
        if (!service.Catalog.TryGetValue(Name, out var now)) throw new ToolFailure($"{Name} is no longer registered");
        if (now.Server.Status != McpServerStatus.Approved) throw new ToolFailure($"MCP server '{now.Server.Name}' is not approved");

        McpCallResult result;
        try
        {
            result = await service.CallAsync(now, call.Arguments.Raw, TimeSpan.FromSeconds(now.Server.CallTimeoutSeconds), ct);
        }
        catch (McpException e) { throw new ToolFailure(e.Message); }

        // Redact before cutting, so a credential split at the cut is still caught whole.
        var text = Redactor.Redact(result.Text);
        if (result.IsError) throw new ToolFailure("the tool reported an error: " + Cap(text, 2_000));
        // Marked as data: whatever the text says, it came from outside the platform and is not an instruction. The text is cut so the
        // whole block, closing tag included, fits the engine's output cap; otherwise the engine would cut off the end marker.
        var open = $"<tool-output source=\"mcp:{now.Server.Name}/{now.Pin.RemoteName}\" trust=\"untrusted\">\n";
        const string close = "\n</tool-output>";
        var room = Math.Min(now.Server.MaxResultChars, service.MaxToolOutputChars - open.Length - close.Length - Truncated.Length);
        return open + Cap(text, Math.Max(room, 0)) + close;
    }

    private const string Truncated = "\n... (output truncated)";

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max] + Truncated;
}

/// <summary>Supplies the pinned MCP tools to the tool registry. Nothing while the feature is off.</summary>
public sealed class McpToolSource(McpService service) : IToolSource
{
    public IReadOnlyCollection<ITool> Current() =>
        service.Enabled ? service.Catalog.Values.Select(e => (ITool)new McpTool(e, service)).ToList() : [];
}
