using System.Text.Json;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.Mcp;

/// <summary>Only Stdio is accepted. Http is named so the stored value and the refusal are explicit; it needs its own Owner decision.</summary>
public enum McpTransport { Stdio, Http }

/// <summary>
/// Pending: registered, no tool visible. Approved: its pinned tools can be granted and called. Drifted: the server's tool list or image
/// changed after approval, so every tool is hidden until the Owner approves again. Disabled: turned off by the Owner.
/// </summary>
public enum McpServerStatus { Pending, Approved, Drifted, Disabled }

/// <summary>What the Owner says a tool does. Only Read tools may be allowed to run without approval.</summary>
public enum McpRisk { Read, Write, External }

/// <summary>One registered MCP server. It runs as a container with no network and no workspace, started on first use.</summary>
[Index(nameof(Name), IsUnique = true)]
public sealed class McpServer : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Slug, also the middle of every tool name: mcp__&lt;name&gt;__&lt;tool&gt;.</summary>
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public McpTransport Transport { get; set; } = McpTransport.Stdio;
    /// <summary>Local image reference. Never pulled.</summary>
    public string Image { get; set; } = "";
    public string CommandJson { get; set; } = "[]";
    /// <summary>Fixed environment inside the container. Values that look like credentials are refused; host variables are never forwarded.</summary>
    public string EnvJson { get; set; } = "{}";
    public int MemoryMb { get; set; } = 256;
    public double Cpus { get; set; } = 0.5;
    public int CallTimeoutSeconds { get; set; } = 30;
    public int MaxResultChars { get; set; } = 12_000;
    /// <summary>A stored value nothing wrote reads as disabled.</summary>
    [StrictText(McpServerStatus.Disabled)]
    public McpServerStatus Status { get; set; } = McpServerStatus.Pending;
    /// <summary>Image id and tool-list hash pinned when the Owner approved. Either one changing marks the server Drifted.</summary>
    public string? ImageId { get; set; }
    public string? ManifestSha { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? StatusReason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public string[] GetCommand() => JsonSerializer.Deserialize<string[]>(CommandJson, JsonOpts.Default) ?? [];
    public Dictionary<string, string> GetEnv() => JsonSerializer.Deserialize<Dictionary<string, string>>(EnvJson, JsonOpts.Default) ?? new();
}

/// <summary>One tool from a server's approved tool list. Agents see this pinned copy, never what the server says now.</summary>
[Index(nameof(ToolName), IsUnique = true)]
[Index(nameof(ServerId))]
public sealed class McpToolPin : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ServerId { get; set; } = "";
    /// <summary>The tool's name on the server.</summary>
    public string RemoteName { get; set; } = "";
    /// <summary>mcp__&lt;server&gt;__&lt;tool&gt;, unique, the name agents are granted.</summary>
    public string ToolName { get; set; } = "";
    public string Description { get; set; } = "";
    public string SchemaJson { get; set; } = "{}";
    /// <summary>A stored value nothing wrote reads as the highest risk.</summary>
    [StrictText(McpRisk.External)]
    public McpRisk Risk { get; set; } = McpRisk.External;
    /// <summary>False: every call waits for the Owner. Can only be true for Read tools.</summary>
    public bool AutoAllow { get; set; }
}
