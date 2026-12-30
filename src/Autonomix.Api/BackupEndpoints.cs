using Autonomix.Platform.Backup;

namespace Autonomix.Api;

/// <summary>Backups, for the Owner token only, even to list (<see cref="Security.RequiredScope"/>). There is no route that restores, reads or deletes one.</summary>
public static class BackupEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/backup", (BackupService b) => Guard(() => Task.FromResult(b.List())));
        // Goes on if the page is closed meanwhile; it stops only with the program.
        api.MapPost("/backup", (BackupService b, IHostApplicationLifetime life) => Guard(() => b.MakeAsync("owner", life.ApplicationStopping)));
    }

    private static async Task<IResult> Guard<T>(Func<Task<T>> run)
    {
        try { return Results.Ok(await run()); }
        catch (BackupException e) { return Results.Json(new { error = e.Message }, statusCode: StatusCodes.Status409Conflict); }
    }
}
