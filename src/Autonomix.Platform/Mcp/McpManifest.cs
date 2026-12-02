using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autonomix.Platform.Agents;

namespace Autonomix.Platform.Mcp;

/// <summary>A tool as the server describes it in tools/list.</summary>
public sealed record McpToolInfo(string Name, string Description, JsonObject InputSchema);

/// <summary>A tool list ready for the Owner to approve: what each tool will be called, and the hash that pins the whole list.</summary>
public sealed record McpManifest(string Sha, IReadOnlyList<McpManifestTool> Tools);
public sealed record McpManifestTool(string RemoteName, string ToolName, string Description, JsonObject Schema);

public sealed class McpException(string message) : Exception(message);

public static partial class McpManifests
{
    public const int MaxTools = 64;
    public const int MaxDescriptionChars = 2_000;
    public const int MaxSchemaChars = 16_000;
    /// <summary>Tool names reach every provider; OpenAI, Anthropic and Gemini all accept ^[a-zA-Z0-9_-]{1,64}$.</summary>
    public const int MaxToolNameChars = 64;

    [GeneratedRegex(@"[^A-Za-z0-9_\-]")] private static partial Regex Unsafe();

    /// <summary>
    /// SHA-256 over the tools sorted by name: each name, description and input schema in canonical JSON (keys sorted).
    /// Any change to what the model is told, including a reworded description, changes the hash.
    /// </summary>
    public static string Sha(IEnumerable<McpToolInfo> tools)
    {
        var arr = new JsonArray();
        foreach (var t in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
            arr.Add(new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = Canonical(t.InputSchema) });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(arr.ToJsonString())));
    }

    /// <summary>Builds the manifest the Owner approves. Refuses lists that are too big, oversized tools and names that clash after cleaning.</summary>
    public static McpManifest Build(string serverName, IReadOnlyList<McpToolInfo> tools)
    {
        if (tools.Count == 0) throw new McpException("the server lists no tools");
        if (tools.Count > MaxTools) throw new McpException($"the server lists {tools.Count} tools; at most {MaxTools} are accepted");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<McpManifestTool>();
        foreach (var t in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (t.Description.Length > MaxDescriptionChars) throw new McpException($"tool '{Short(t.Name)}' has a description over {MaxDescriptionChars} characters");
            var schema = Normalize(t.InputSchema);
            if (schema.ToJsonString().Length > MaxSchemaChars) throw new McpException($"tool '{Short(t.Name)}' has an input schema over {MaxSchemaChars} characters");
            var name = ToolName(serverName, t.Name);
            if (!seen.Add(name)) throw new McpException($"two tools map to the same name '{name}'");
            list.Add(new McpManifestTool(t.Name, name, t.Description, schema));
        }
        return new McpManifest(Sha(tools), list);
    }

    public static string ToolName(string serverName, string remoteName)
    {
        var clean = Unsafe().Replace(remoteName, "_");
        var name = $"{ToolNames.McpPrefix}{serverName}__{clean}";
        if (clean.Length == 0 || name.Length > MaxToolNameChars)
            throw new McpException($"tool '{Short(remoteName)}' cannot be given a name of at most {MaxToolNameChars} characters");
        return name;
    }

    /// <summary>
    /// The schema agents see: always an object with properties and required, and unknown arguments refused
    /// (<see cref="Tools.ArgSchema.Validate"/> refuses them whatever the schema says).
    /// </summary>
    public static JsonObject Normalize(JsonObject? schema)
    {
        var s = (JsonObject?)schema?.DeepClone() ?? new JsonObject();
        s["type"] = "object";
        if (s["properties"] is not JsonObject) s["properties"] = new JsonObject();
        if (s["required"] is not JsonArray) s["required"] = new JsonArray();
        s["additionalProperties"] = false;
        s.Remove("$schema");
        return s;
    }

    private static JsonNode? Canonical(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Canonical).ToArray()),
        null => null,
        _ => JsonNode.Parse(n.ToJsonString()),
    };

    private static string Short(string s) => s.Length <= 60 ? s : s[..60] + "…";
}
