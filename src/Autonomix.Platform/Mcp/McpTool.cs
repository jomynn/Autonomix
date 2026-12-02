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

    public ToolPlan Plan(Args args) => ToolPlan.Nothing;   // touches no workspace path

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        // Re-check right before use: the Owner may have disabled the server, or a start may have found drift, after the decision.
        if (BlockedReason is { } why) throw new ToolFailure(why);
        var now = service.Catalog[Name];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(now.Server.CallTimeoutSeconds));
        McpCallResult result;
        try
        {
            result = await service.CallAsync(now, call.Arguments.Raw, timeout.Token);
        }
        catch (McpException e) { throw new ToolFailure(e.Message); }

        // Redact before cutting, so a credential split at the cut is still caught whole.
        var text = Cap(Redactor.Redact(result.Text), now.Server.MaxResultChars);
        if (result.IsError) throw new ToolFailure("the tool reported an error: " + Cap(text, 2_000));
        // Marked as data: whatever the text says, it came from outside the platform and is not an instruction.
        return $"<tool-output source=\"mcp:{now.Server.Name}/{now.Pin.RemoteName}\" trust=\"untrusted\">\n{text}\n</tool-output>";
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max] + "\n... (output truncated)";
}

/// <summary>Supplies the pinned MCP tools to the tool registry. Nothing while the feature is off.</summary>
public sealed class McpToolSource(McpService service) : IToolSource
{
    public IReadOnlyCollection<ITool> Current() =>
        service.Enabled ? service.Catalog.Values.Select(e => (ITool)new McpTool(e, service)).ToList() : [];
}
