using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;

namespace Autonomix.Platform.Tools;

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools;

    public ToolRegistry(IEnumerable<ITool> tools) => _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public ITool? Find(string name) => _tools.GetValueOrDefault(name);
    public IReadOnlyCollection<ITool> All => _tools.Values;

    /// <summary>The tools a model is told about: granted and allowed by the role. The policy engine re-checks every call.</summary>
    public IReadOnlyList<ToolSpec> SpecsFor(AgentProfile agent)
    {
        var granted = agent.GetGrants().Tools;
        return _tools.Values
            .Where(t => granted.Contains(t.Name) && Agents.ToolNames.RoleMayUse(agent.Role, t.Name))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new ToolSpec(t.Name, t.Description, t.Schema))
            .ToList();
    }
}
