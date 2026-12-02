using Autonomix.Platform.Persistence;

namespace Autonomix.Platform.Wiki;

/// <summary>
/// One page of an agent's wiki: markdown notes the agent keeps between tasks. A page belongs to exactly one agent, and the wiki tools
/// only ever reach the calling agent's own pages. Title and summary are single lines without angle brackets, because the index of them
/// is put in the agent's prompt.
/// </summary>
public sealed class WikiPage : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AgentId { get; set; } = "";
    /// <summary>Lower-case, slash-separated, for example "projects/autonomix". Unique per agent.</summary>
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Content { get; set; } = "";
    /// <summary>SHA-256 of the content as stored (after redaction).</summary>
    public string Sha { get; set; } = "";
    /// <summary>Title, summary and content together: what counts against the wiki budget.</summary>
    public int Chars { get; set; }
    /// <summary>Starts at 1 and goes up by one on every change. A write must name the version it replaces.</summary>
    public int Version { get; set; } = 1;
    /// <summary>"owner", or "task:&lt;id&gt;" for a write by the agent.</summary>
    public string UpdatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>An earlier version of a page, kept so the Owner can see what an agent changed and put it back.</summary>
public sealed class WikiRevision : IEntity
{
    public long Id { get; set; }
    public string PageId { get; set; } = "";
    public int Version { get; set; }
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Content { get; set; } = "";
    public string Sha { get; set; } = "";
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public sealed class WikiException(string message) : Exception(message);
