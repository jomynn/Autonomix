using Autonomix.Developer.Map;

namespace Autonomix.Api;

/// <summary>
/// The NEXORA Map's routes. All are GET, so a read-scope access token may use them, and none of them writes. Impact and chain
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
    }
}
