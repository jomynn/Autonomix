using Autonomix.Developer.Audit;

namespace Autonomix.Api;

/// <summary>
/// What an audit:read token reaches, all GET: the audits, one work item's audits, and the bundle of a node. Such a token gets 403 everywhere
/// else (<see cref="Security.RequiredScope"/>). Starting an audit is <c>POST /work-items/{id}/audit</c>, and accepting stays the Owner's.
/// </summary>
public static class AuditEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/audits", (int? take, int? skip, AuditReader r, OwnerToken owner, CancellationToken ct) => r.ListAsync(take, skip, owner.Matches, ct));
        api.MapGet("/audits/{workItemId}", async (string workItemId, AuditReader r, OwnerToken owner, CancellationToken ct) =>
            await r.GetAsync(workItemId, owner.Matches, ct) is { } a ? Results.Ok(a) : Results.NotFound(new { error = "this work item has no audit" }));
        api.MapGet("/nodes/{id}/export", async (string id, AuditBundleService s, OwnerToken owner, CancellationToken ct) =>
        {
            try { return Results.Json(await s.ExportAsync(id, owner.Matches, ct), AuditBundle.Json); }
            catch (AuditBundleException e) { return Results.Json(new { error = e.Message }, statusCode: StatusCodes.Status409Conflict); }
        });
    }
}
