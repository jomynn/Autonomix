using Autonomix.Developer.Audit;
using Autonomix.Developer.Map;

namespace Autonomix.Api;

/// <summary>
/// The NEXORA Map's routes. All are GET and none of them writes. A read-scope access token may use them, except the export. Impact and chain
/// verification are the existing routes <c>/nodes/{id}/impact</c> and <c>/evidence/verify</c>.
/// </summary>
public static class MapEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/projects/{id}/map", (string id, MapService m, CancellationToken ct) => m.ViewAsync(id, ct));
        api.MapGet("/nodes/{id}", (string id, int? take, string? before, MapService m, CancellationToken ct) => m.NodeAsync(id, take, before, ct));
        api.MapGet("/nodes/{id}/evidence", (string id, bool? includeChildren, long? before, int? take, MapService m, CancellationToken ct) =>
            m.EvidenceAsync(id, includeChildren ?? false, before, take, ct));
        // The node and everything under it as one file that --verify-bundle checks offline. Not for a read token (see Security.RequiredScope).
        api.MapGet("/nodes/{id}/export", async (string id, AuditBundleService s, OwnerToken owner, CancellationToken ct) =>
        {
            try { return Results.Json(await s.ExportAsync(id, owner.Matches, ct), AuditBundle.Json); }
            catch (AuditBundleException e) { return Results.Json(new { error = e.Message }, statusCode: StatusCodes.Status409Conflict); }
        });
    }
}
