using Autonomix.Platform.Persistence;

namespace Autonomix.Platform.Agents;

/// <summary>
/// <see cref="External"/> is a tool served by an outside MCP server (see Mcp/). It is never in <see cref="ToolNames.Kinds"/>.
/// <see cref="Memory"/> writes the calling agent's own wiki (see Wiki/), never the workspace.
/// </summary>
public enum ToolKind { Read, Write, Execute, Review, Delegate, External, Memory }

public static class ToolNames
{
    public const string ListFiles = "list_files";
    public const string ReadFile = "read_file";
    public const string SearchFiles = "search_files";
    public const string WriteFile = "write_file";
    public const string ReplaceInFile = "replace_in_file";
    public const string RunProfile = "run_profile";
    public const string GetDiff = "get_diff";
    public const string GetVerification = "get_verification";
    public const string SubmitReview = "submit_review";
    public const string HandOff = "hand_off";
    public const string WikiRead = "wiki_read";
    public const string WikiSearch = "wiki_search";
    public const string WikiWrite = "wiki_write";

    public static readonly IReadOnlyDictionary<string, ToolKind> Kinds = new Dictionary<string, ToolKind>
    {
        [ListFiles] = ToolKind.Read,
        [ReadFile] = ToolKind.Read,
        [SearchFiles] = ToolKind.Read,
        [GetDiff] = ToolKind.Read,
        [GetVerification] = ToolKind.Read,
        [WriteFile] = ToolKind.Write,
        [ReplaceInFile] = ToolKind.Write,
        [RunProfile] = ToolKind.Execute,
        [SubmitReview] = ToolKind.Review,
        [HandOff] = ToolKind.Delegate,
        [WikiRead] = ToolKind.Read,
        [WikiSearch] = ToolKind.Read,
        [WikiWrite] = ToolKind.Memory,
    };

    /// <summary>The agent wiki tools. They only exist for agents while Autonomix:Wiki:Enabled is true.</summary>
    public static bool IsWikiTool(string tool) => tool is WikiRead or WikiSearch or WikiWrite;

    /// <summary>Prefix of every tool served by an MCP server: mcp__&lt;server&gt;__&lt;tool&gt;. No built-in tool uses it.</summary>
    public const string McpPrefix = "mcp__";

    public static bool IsMcpName(string tool) => tool.StartsWith(McpPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Role ceilings. They are checked when an agent is saved and again on every tool call,
    /// so a stored grant can never exceed what the role allows.
    /// </summary>
    public static bool RoleMayUse(AgentRole role, string tool) =>
        Kinds.TryGetValue(tool, out var kind) && KindAllowed(role, kind);

    /// <summary>
    /// The same ceiling for a tool that is not built in. Only MCP tools (kind External, mcp__ name) qualify; a built-in name
    /// always uses its fixed kind from <see cref="Kinds"/>, whatever the tool object claims.
    /// </summary>
    public static bool RoleMayUse(AgentRole role, string tool, ToolKind kind) =>
        Kinds.ContainsKey(tool)
            ? RoleMayUse(role, tool)
            : kind == ToolKind.External && IsMcpName(tool) && KindAllowed(role, ToolKind.External);

    private static bool KindAllowed(AgentRole role, ToolKind kind) => role switch
    {
        AgentRole.Reviewer => kind is ToolKind.Read or ToolKind.Review,
        AgentRole.Developer => kind is not ToolKind.Review and not ToolKind.Delegate,
        AgentRole.General => kind is not ToolKind.Review,
        _ => false,
    };
}
