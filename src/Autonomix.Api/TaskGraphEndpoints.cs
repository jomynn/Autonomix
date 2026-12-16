using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;

namespace Autonomix.Api;

public sealed record NodeDto(NodeType? NodeType, string Name, string? Description = null, string? ParentNodeId = null, int Priority = 0);
public sealed record NodeUpdateDto(string? Name = null, string? Description = null, int? Priority = null, bool? Deferred = null);
public sealed record DependencyDto(string PredecessorNodeId, string SuccessorNodeId);
public sealed record BlockerDto(BlockerCategory? Category, BlockerSeverity? Severity, string Description, string ResolutionCriteria);
public sealed record ResolveDto(string Note, long[]? EvidenceIds = null);
public sealed record EvidenceLinkDto(long EvidenceId);
public sealed record LinkNodeDto(string NodeId);
public sealed record ConfirmMergedDto(string? Commit = null);

/// <summary>
/// The task graph's routes (AR-TG-01). Reads are open to read-scope access tokens; every write needs the Owner token, because
/// <see cref="Security.RequiredScope"/> grants no scope for these paths.
/// </summary>
public static class TaskGraphEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/projects/{id}/graph", (string id, TaskGraphStore g, CancellationToken ct) => g.ViewAsync(id, ct));
        api.MapGet("/projects/{id}/blockers", (string id, string? nodeId, BlockerStatus? status, TaskGraphStore g, CancellationToken ct) =>
            g.BlockersAsync(id, nodeId, status, ct));
        api.MapGet("/nodes/{id}/impact", async (string id, TaskGraphStore g, CancellationToken ct) =>
        {
            var impact = await g.ImpactAsync(id, ct);
            return new { impact.Direct, impact.Downstream, impact.CannotFinish, wouldUnlock = await g.UnlockedByAsync(id, ct) };
        });

        api.MapPost("/projects/{id}/nodes", (string id, NodeDto d, TaskGraphStore g, CancellationToken ct) =>
            g.AddNodeAsync(id, d.ParentNodeId, d.NodeType ?? throw new TaskGraphException("nodeType is required"), d.Name, d.Description ?? "", d.Priority, ct));
        api.MapPut("/nodes/{id}", (string id, NodeUpdateDto d, TaskGraphStore g, CancellationToken ct) =>
            g.UpdateNodeAsync(id, d.Name, d.Description, d.Priority, d.Deferred, ct));

        api.MapPost("/dependencies", (DependencyDto d, TaskGraphStore g, CancellationToken ct) =>
            g.AddDependencyAsync(d.PredecessorNodeId ?? throw new TaskGraphException("predecessorNodeId is required"),
                d.SuccessorNodeId ?? throw new TaskGraphException("successorNodeId is required"), ct));
        api.MapDelete("/dependencies/{id}", (string id, TaskGraphStore g, CancellationToken ct) => g.RemoveDependencyAsync(id, ct));

        api.MapPost("/nodes/{id}/blockers", (string id, BlockerDto d, TaskGraphStore g, CancellationToken ct) =>
            g.OpenBlockerAsync(id, d.Category ?? throw new TaskGraphException("category is required"),
                d.Severity ?? throw new TaskGraphException("severity is required"), d.Description, d.ResolutionCriteria, ct));
        api.MapPost("/blockers/{id}/resolve", (string id, ResolveDto d, TaskGraphStore g, CancellationToken ct) =>
            g.ResolveBlockerAsync(id, d.Note, d.EvidenceIds, ct));
        api.MapPost("/blockers/{id}/evidence", (string id, EvidenceLinkDto d, TaskGraphStore g, CancellationToken ct) =>
            g.AttachEvidenceAsync(id, d.EvidenceId, ct));

        api.MapPut("/work-items/{id}/node", (string id, LinkNodeDto d, WorkItemService w, CancellationToken ct) =>
            w.LinkNodeAsync(id, d.NodeId ?? throw new WorkItemException("nodeId is required"), ct));
        api.MapPost("/work-items/{id}/confirm-merged", (string id, ConfirmMergedDto d, WorkItemService w, CancellationToken ct) =>
            w.ConfirmMergedAsync(id, d.Commit, "owner", ct));
    }
}
