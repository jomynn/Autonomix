using Autonomix.Platform.Agents;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Developer;

public sealed record TeamInput(string Name, string Description, string DeveloperAgentId, string[] ReviewerAgentIds);

/// <summary>
/// Teams are saved line-ups: one Developer-role agent and an ordered list of 1 to <see cref="MaxReviewers"/> Reviewer-role agents.
/// The platform's own steps are not part of a team and cannot be removed: verification always follows development, and the Owner always decides last.
/// </summary>
public sealed class TeamService
{
    public const int MaxReviewers = 3;
    private readonly IDbContextFactory<AutonomixDb> _factory;
    private readonly AgentService _agents;
    private readonly EvidenceService _evidence;

    public TeamService(IDbContextFactory<AutonomixDb> factory, AgentService agents, EvidenceService evidence)
    { _factory = factory; _agents = agents; _evidence = evidence; }

    public async Task<List<Team>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<Team>().AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);
    }

    public async Task<Team?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Set<Team>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    public async Task ValidateAsync(TeamInput i, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(i.Name) || i.Name.Trim().Length > 60) throw new WorkItemException("team name must be 1-60 characters");
        if ((i.Description ?? "").Length > 500) throw new WorkItemException("description is limited to 500 characters");
        var dev = await _agents.GetAsync(i.DeveloperAgentId ?? "", ct) ?? throw new WorkItemException("unknown developer agent");
        if (dev.Role != AgentRole.Developer) throw new WorkItemException($"agent '{dev.Name}' has role {dev.Role}; a Developer agent is required as the team's developer");
        var ids = i.ReviewerAgentIds ?? [];
        if (ids.Length < 1) throw new WorkItemException("a team needs at least one reviewer");
        if (ids.Length > MaxReviewers) throw new WorkItemException($"a team can have at most {MaxReviewers} reviewers");
        if (ids.Distinct().Count() != ids.Length) throw new WorkItemException("the same reviewer cannot be listed twice");
        foreach (var id in ids)
        {
            var r = await _agents.GetAsync(id, ct) ?? throw new WorkItemException("unknown reviewer agent");
            if (r.Role != AgentRole.Reviewer) throw new WorkItemException($"agent '{r.Name}' has role {r.Role}; a Reviewer agent is required in the review steps");
        }
    }

    public async Task<Team> CreateAsync(TeamInput i, CancellationToken ct = default)
    {
        await ValidateAsync(i, ct);
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (await db.Set<Team>().AnyAsync(t => t.Name == i.Name.Trim(), ct)) throw new WorkItemException("a team with this name exists");
        var t = new Team { Name = i.Name.Trim(), Description = i.Description ?? "", DeveloperAgentId = i.DeveloperAgentId };
        t.SetReviewerIds(i.ReviewerAgentIds);
        db.Set<Team>().Add(t);
        await db.SaveChangesAsync(ct);
        await _evidence.AppendAsync(EvidenceKind.Observed, "team_created", null, new { t.Id, t.Name, t.DeveloperAgentId, reviewers = i.ReviewerAgentIds }, ct);
        return t;
    }

    public async Task<Team?> UpdateAsync(string id, TeamInput i, CancellationToken ct = default)
    {
        await ValidateAsync(i, ct);
        await using var db = await _factory.CreateDbContextAsync(ct);
        var t = await db.Set<Team>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t == null) return null;
        if (await db.Set<Team>().AnyAsync(x => x.Name == i.Name.Trim() && x.Id != id, ct)) throw new WorkItemException("a team with this name exists");
        t.Name = i.Name.Trim(); t.Description = i.Description ?? ""; t.DeveloperAgentId = i.DeveloperAgentId; t.SetReviewerIds(i.ReviewerAgentIds);
        await db.SaveChangesAsync(ct);
        await _evidence.AppendAsync(EvidenceKind.Observed, "team_updated", null, new { t.Id, t.Name, t.DeveloperAgentId, reviewers = i.ReviewerAgentIds }, ct);
        return t;
    }

    /// <summary>Removes the saved line-up only. Work items made from it keep their own copy of the members.</summary>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var t = await db.Set<Team>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t == null) return false;
        db.Set<Team>().Remove(t);
        await db.SaveChangesAsync(ct);
        await _evidence.AppendAsync(EvidenceKind.Observed, "team_deleted", null, new { t.Id, t.Name }, ct);
        return true;
    }
}
