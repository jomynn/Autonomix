using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Tools;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Wiki;

/// <summary>
/// Shared by the wiki tools. The page set is always the calling agent's own (from the call context, never from the arguments), so
/// no argument can reach another agent's wiki.
/// </summary>
public abstract class WikiToolBase(WikiService wiki) : ITool, IOptionalTool
{
    protected WikiService Wiki => wiki;
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ToolKind Kind { get; }
    public abstract JsonObject Schema { get; }
    public bool Available => wiki.Enabled;

    public ToolPlan Plan(Args a)
    {
        try
        {
            if (a.Raw.TryGetProperty("path", out _)) WikiService.NormalizePath(a.Str("path"));
            return ToolPlan.Nothing;
        }
        catch (WikiException e) { return ToolPlan.Invalid(e.Message); }
    }

    public async Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        try
        {
            wiki.EnsureEnabled();
            return await RunWikiAsync(call, ct);
        }
        catch (WikiException e) { throw new ToolFailure(e.Message); }
    }

    protected abstract Task<string> RunWikiAsync(AuthorizedCall call, CancellationToken ct);
}

public sealed class WikiReadTool(WikiService wiki, IOptions<AutonomixOptions> opts) : WikiToolBase(wiki)
{
    private readonly int _window = Math.Clamp(opts.Value.Engine.MaxToolOutputChars - 600, 1_000, 10_000);

    public override string Name => ToolNames.WikiRead;
    public override string Description => "Read a page of your wiki (your long-term notes). Long pages come in parts; pass offset to continue.";
    public override ToolKind Kind => ToolKind.Read;
    public override JsonObject Schema { get; } = ArgSchema.Object(
        ("path", "string", "Page path, for example 'projects/autonomix'", true, WikiService.MaxPathChars),
        ("offset", "integer", "Character to start at, from the previous part's note; 0 for the start", false, 0));

    protected override async Task<string> RunWikiAsync(AuthorizedCall call, CancellationToken ct)
    {
        var page = await Wiki.GetAsync(call.Context.Agent.Id, call.Arguments.Str("path")!, ct)
            ?? throw new WikiException("no such page; the index in your instructions lists the pages, or use wiki_search");
        var offset = Math.Clamp(call.Arguments.Int("offset") ?? 0, 0, page.Content.Length);
        var end = Math.Min(page.Content.Length, offset + _window);
        var part = page.Content[offset..end];
        var more = end < page.Content.Length ? $"\n... (page continues; call wiki_read with offset={end})" : "";
        // The page is data the agent (or the Owner) wrote earlier, so it is marked untrusted, and a closing tag inside it cannot end the block.
        return $"<wiki-page path=\"{page.Path}\" version=\"{page.Version}\" updated=\"{page.UpdatedAt:yyyy-MM-dd HH:mm}Z\" by=\"{page.UpdatedBy}\" trust=\"untrusted\">\n"
            + (offset == 0 ? $"# {page.Title}\n{page.Summary}\n\n" : $"(from character {offset} of {page.Content.Length})\n")
            + Escape(part) + more + "\n</wiki-page>";
    }

    internal static string Escape(string s) => s.Replace("</wiki-page", "<\\/wiki-page", StringComparison.OrdinalIgnoreCase);
}

public sealed class WikiSearchTool(WikiService wiki) : WikiToolBase(wiki)
{
    public override string Name => ToolNames.WikiSearch;
    public override string Description => "Find text (literal, case-insensitive) in your wiki pages. Returns page paths and matching lines.";
    public override ToolKind Kind => ToolKind.Read;
    public override JsonObject Schema { get; } = ArgSchema.Object(("query", "string", "Text to look for", true, 200));

    protected override async Task<string> RunWikiAsync(AuthorizedCall call, CancellationToken ct)
    {
        var hits = await Wiki.SearchAsync(call.Context.Agent.Id, call.Arguments.Str("query") ?? "", ct);
        if (hits.Count == 0) return "no matches";
        var text = string.Join("\n", hits) + (hits.Count >= WikiService.MaxSearchHits ? "\n... (stopped at 30 matches)" : "");
        return "<wiki-search trust=\"untrusted\">\n" + WikiReadTool.Escape(text).Replace("</wiki-search", "<\\/wiki-search", StringComparison.OrdinalIgnoreCase) + "\n</wiki-search>";
    }
}

public sealed class WikiWriteTool(WikiService wiki) : WikiToolBase(wiki)
{
    public override string Name => ToolNames.WikiWrite;
    public override string Description =>
        "Create or replace a page of your wiki with the full title, summary and content you give. " +
        "To replace a page, pass base_version from wiki_read. The whole wiki has a size budget; keep pages short and merge related notes.";
    public override ToolKind Kind => ToolKind.Memory;
    public override JsonObject Schema { get; } = ArgSchema.Object(
        ("path", "string", "Page path: lower-case words joined by '-', up to 4 parts with '/', for example 'projects/autonomix'", true, WikiService.MaxPathChars),
        ("title", "string", "Page title, one line", true, WikiService.MaxTitleChars),
        ("summary", "string", "One line saying what the page holds; it is shown in your wiki index", true, WikiService.MaxSummaryChars),
        ("content", "string", "Complete page content in markdown", true, wiki.Options.MaxPageChars),
        ("base_version", "integer", "Version of the page you are replacing, from wiki_read; leave out to create a new page", false, 0));

    protected override async Task<string> RunWikiAsync(AuthorizedCall call, CancellationToken ct)
    {
        var a = call.Arguments;
        var r = await Wiki.WriteAsync(call.Context.Agent.Id,
            new WikiPageInput(a.Str("path")!, a.Str("title") ?? "", a.Str("summary") ?? "", a.Str("content") ?? ""),
            a.Int("base_version"), "task:" + call.Context.Task.Id, call.Context.Task.Id, ct);
        return $"saved page {r.Page.Path} as version {r.Page.Version} ({r.Page.Chars} characters; the wiki now uses {r.UsedChars} of {Wiki.Options.MaxTotalChars})"
            + (r.Redacted ? ". Values that looked like secrets were replaced with [REDACTED]; never store secrets in the wiki" : "");
    }
}
