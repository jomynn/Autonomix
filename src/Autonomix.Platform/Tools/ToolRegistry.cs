using Autonomix.Platform.Agents;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;

namespace Autonomix.Platform.Tools;

/// <summary>Tools that appear and disappear at run time (MCP servers being approved or disabled). Read on every lookup.</summary>
public interface IToolSource
{
    IReadOnlyCollection<ITool> Current();
}

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools;
    private readonly IToolSource[] _sources;

    public ToolRegistry(IEnumerable<ITool> tools, IEnumerable<IToolSource> sources)
    {
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _sources = sources.ToArray();
    }

    /// <summary>Built-in tools win: a source can never replace one, and only mcp__ names are taken from sources.</summary>
    public ITool? Find(string name) =>
        _tools.GetValueOrDefault(name)
        ?? (ToolNames.IsMcpName(name) ? _sources.SelectMany(s => s.Current()).FirstOrDefault(t => t.Name == name) : null);

    public IReadOnlyCollection<ITool> All => _tools.Values.Concat(Dynamic()).ToList();

    private IEnumerable<ITool> Dynamic() =>
        _sources.SelectMany(s => s.Current()).Where(t => ToolNames.IsMcpName(t.Name) && !_tools.ContainsKey(t.Name));

    /// <summary>The tools a model is told about: granted and allowed by the role. The policy engine re-checks every call.</summary>
    public IReadOnlyList<ToolSpec> SpecsFor(AgentProfile agent)
    {
        var granted = agent.GetGrants().Tools;
        return All
            .Where(t => granted.Contains(t.Name) && ToolNames.RoleMayUse(agent.Role, t.Name, t.Kind))
            .Where(t => t is not IExternalTool e || e.BlockedReason == null)
            .Where(t => t is not IOptionalTool o || o.Available)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new ToolSpec(t.Name, t.Description, t.Schema))
            .ToList();
    }
}
