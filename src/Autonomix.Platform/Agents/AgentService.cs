using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Agents;

public sealed record AgentInput(
    string Name, AgentRole Role, string Model, string Instructions, Grants Grants,
    int MaxIterations = 12, int MaxToolCalls = 40, int MaxDurationSeconds = 600, int ToolTimeoutSeconds = 60);

public sealed class AgentValidationException(string message) : Exception(message);

public sealed class AgentService
{
    public const string AssistantName = "Assistant";
    public const string DeveloperName = "Developer";
    public const string ReviewerName = "Reviewer";

    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly EvidenceService _evidence;
    private readonly AutonomixOptions _opts;

    private readonly Tools.IToolSource[] _sources;

    public AgentService(IDbContextFactory<AutonomixDb> factory, EvidenceService evidence, IOptions<AutonomixOptions> opts,
        IEnumerable<Tools.IToolSource>? sources = null)
    {
        _factory = factory;
        _evidence = evidence;
        _opts = opts.Value;
        _sources = sources?.ToArray() ?? [];
    }

    public async Task<List<AgentProfile>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Agents.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
    }

    public async Task<AgentProfile?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    public async Task<AgentProfile?> GetByNameAsync(string name, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Name == name, ct);
    }

    /// <param name="alreadyHeld">On update, the agent's current grants. A tool it already holds is kept even while it is unavailable
    /// (an MCP server off, drifted or deleted, MCP turned off, or the wiki turned off), so unrelated edits still save; the policy engine
    /// refuses the call itself. Only a newly added MCP or wiki grant must name a tool that is available now.</param>
    /// <param name="roleModel">False only for the default agents: with a default model in the cloud the program must still start, and the run is refused.</param>
    public void Validate(AgentInput i, IReadOnlyCollection<string>? alreadyHeld = null, bool roleModel = true)
    {
        if (string.IsNullOrWhiteSpace(i.Name) || i.Name.Length > 60) throw new AgentValidationException("name must be 1-60 characters");
        if (!Enum.IsDefined(i.Role) || i.Role == AgentRole.Unrecognized) throw new AgentValidationException("unknown role");
        if (string.IsNullOrWhiteSpace(i.Model)) throw new AgentValidationException("model is required");
        ModelRef mr;
        try { mr = ModelRef.Parse(i.Model); }
        catch (ProviderException e) { throw new AgentValidationException(e.Message); }
        if (mr.Provider == null)
        {
            if (OllamaGuard.LooksRemote(i.Model)) throw new AgentValidationException("Ollama-hosted cloud models are not allowed; configure a provider instead");
        }
        else
        {
            try { ProviderPolicy.Resolve(_opts, mr.Provider, resolveNames: false, model: mr.Model); }
            catch (ProviderException e) { throw new AgentValidationException(e.Message); }
        }
        if (roleModel && ProviderPolicy.WhyRoleMayNotUse(_opts, i.Role, i.Model) is { } why) throw new AgentValidationException(why);
        if (i.Instructions.Length > 8000) throw new AgentValidationException("instructions are limited to 8000 characters");
        if (i.MaxIterations is < 1 or > 50) throw new AgentValidationException("maxIterations must be 1-50");
        if (i.MaxToolCalls is < 0 or > 200) throw new AgentValidationException("maxToolCalls must be 0-200");
        if (i.MaxDurationSeconds is < 5 or > 3600) throw new AgentValidationException("maxDurationSeconds must be 5-3600");
        if (i.ToolTimeoutSeconds is < 1 or > 600) throw new AgentValidationException("toolTimeoutSeconds must be 1-600");

        foreach (var t in i.Grants.Tools)
        {
            if (ToolNames.IsMcpName(t))
            {
                if (!ToolNames.RoleMayUse(i.Role, t, ToolKind.External)) throw new AgentValidationException($"role {i.Role} may not hold tool '{t}'");
                if (alreadyHeld?.Contains(t) == true) continue;
                // A new grant must name a tool the Owner has pinned from an approved server. The policy engine re-checks on every call.
                var tool = _sources.SelectMany(s => s.Current()).FirstOrDefault(x => x.Name == t);
                if (tool is not Tools.IExternalTool ext || ext.BlockedReason != null) throw new AgentValidationException($"unknown or unavailable MCP tool '{t}'");
                if (!ToolNames.RoleMayUse(i.Role, t, tool.Kind)) throw new AgentValidationException($"role {i.Role} may not hold tool '{t}'");
                continue;
            }
            if (!ToolNames.Kinds.ContainsKey(t)) throw new AgentValidationException($"unknown tool '{t}'");
            if (ToolNames.IsWikiTool(t) && !_opts.Wiki.Enabled && alreadyHeld?.Contains(t) != true)
                throw new AgentValidationException($"tool '{t}' cannot be granted while the agent wiki is turned off");
            if (!ToolNames.RoleMayUse(i.Role, t)) throw new AgentValidationException($"role {i.Role} may not hold tool '{t}'");
        }
        foreach (var t in i.Grants.ApprovalRequired)
            if (!i.Grants.Tools.Contains(t)) throw new AgentValidationException($"approval rule for '{t}' which is not granted");
        foreach (var p in i.Grants.RunProfiles)
            if (!_opts.RunProfiles.Any(rp => rp.Id == p)) throw new AgentValidationException($"unknown run profile '{p}'");
        if (i.Grants.RunProfiles.Length > 0 && !i.Grants.Tools.Contains(ToolNames.RunProfile))
            throw new AgentValidationException("run profiles are granted but tool run_profile is not");
    }

    public Task<AgentProfile> CreateAsync(AgentInput i, CancellationToken ct = default) => CreateAsync(i, true, ct);

    private async Task<AgentProfile> CreateAsync(AgentInput i, bool roleModel, CancellationToken ct)
    {
        Validate(i, roleModel: roleModel);
        var a = new AgentProfile();
        Apply(a, i);
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (await db.Agents.AnyAsync(x => x.Name == i.Name, ct)) throw new AgentValidationException("an agent with this name exists");
        db.Agents.Add(a);
        // The agent and its record are one save: an agent with grants is never stored without the record of them.
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "agent_created", null, new { a.Id, a.Name, a.Role, a.Model, grants = i.Grants }, ct);
        return a;
    }

    public async Task<AgentProfile?> UpdateAsync(string id, AgentInput i, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var a = await db.Agents.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a == null) { Validate(i); return null; }
        Validate(i, a.GetGrants().Tools);
        if (a.Role != i.Role) throw new AgentValidationException("role cannot be changed after creation");
        if (await db.Agents.AnyAsync(x => x.Name == i.Name && x.Id != id, ct)) throw new AgentValidationException("an agent with this name exists");
        Apply(a, i);
        // A change of grants (for example removing a tool from those that need approval) is stored with its record, or not at all.
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "agent_updated", null, new { a.Id, a.Name, a.Model, grants = i.Grants }, ct);
        return a;
    }

    private static void Apply(AgentProfile a, AgentInput i)
    {
        a.Name = i.Name.Trim();
        a.Role = i.Role;
        a.Model = i.Model.Trim();
        a.Instructions = i.Instructions;
        a.SetGrants(i.Grants);
        a.MaxIterations = i.MaxIterations;
        a.MaxToolCalls = i.MaxToolCalls;
        a.MaxDurationSeconds = i.MaxDurationSeconds;
        a.ToolTimeoutSeconds = i.ToolTimeoutSeconds;
    }

    /// <summary>Creates the three default agents on first start. Existing agents are never changed.</summary>
    public async Task SeedDefaultsAsync(CancellationToken ct = default)
    {
        var model = _opts.Ollama.DefaultModel;
        var profile = _opts.RunProfiles.FirstOrDefault()?.Id;
        var runProfiles = profile == null ? Array.Empty<string>() : new[] { profile };
        var runTools = profile == null ? Array.Empty<string>() : new[] { ToolNames.RunProfile };

        var seeds = new[]
        {
            new AgentInput(AssistantName, AgentRole.General, model,
                "You are a helpful local assistant. Use the file tools to inspect the workspace when it helps. " +
                "Writing a file needs the Owner's approval, so say what you want to write and why.",
                new Grants([ToolNames.ListFiles, ToolNames.ReadFile, ToolNames.SearchFiles, ToolNames.WriteFile],
                    [], [ToolNames.WriteFile])),
            new AgentInput(DeveloperName, AgentRole.Developer, model,
                "You are a careful software developer working in a git worktree. Change only what the task needs, " +
                "and only in the folders you are allowed to write. Run the test profile to check your work. " +
                "Report exactly what you changed and what the test run returned. If you did not run something, say so.",
                new Grants([ToolNames.ListFiles, ToolNames.ReadFile, ToolNames.SearchFiles, ToolNames.ReplaceInFile,
                    ToolNames.WriteFile, .. runTools], runProfiles, []),
                MaxIterations: 16, MaxToolCalls: 60, MaxDurationSeconds: 900, ToolTimeoutSeconds: 180),
            new AgentInput(ReviewerName, AgentRole.Reviewer, model,
                "You are an independent code reviewer. You can only read. Check the diff against the task, look for " +
                "missed cases, and compare the developer's claims with the platform's verification result. " +
                "Finish by calling submit_review exactly once with verdict pass or revise and specific findings.",
                new Grants([ToolNames.ListFiles, ToolNames.ReadFile, ToolNames.SearchFiles, ToolNames.GetDiff,
                    ToolNames.GetVerification, ToolNames.SubmitReview], [], []),
                MaxIterations: 14, MaxToolCalls: 40, MaxDurationSeconds: 600),
        };

        foreach (var s in seeds)
        {
            // Only whether the name exists: a damaged value in some other column of that row must not stop startup.
            await using (var db = await _factory.CreateDbContextAsync(ct))
                if (await db.Agents.AnyAsync(a => a.Name == s.Name, ct)) continue;
            await CreateAsync(s, false, ct);
        }
    }
}
