using Autonomix.Developer;
using Autonomix.Platform.Config;

namespace Autonomix.Api;

public sealed record WorkspaceDto(string DefaultRoot, string Strategy, string ExecutionMode);
public sealed record ConfigDto(int Revision, List<string>? AllowedRepositoryRoots, WorkspaceDto? Workspace, bool Confirm = false);

/// <summary>
/// Owner configuration. Every route here is Owner-token only (see Security.RequiredScope: an access token gets 403, even to read).
/// No agent tool is given the services behind them.
/// </summary>
public static class SettingsEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/settings");

        g.MapGet("/configuration", (OwnerConfigService c) => View(c));

        g.MapPost("/configuration/validate", async (ConfigDto d, OwnerConfigService c, WorkItemService w, CancellationToken ct) =>
        {
            var report = c.Validate(ToProposal(d));
            await AddProjectWarningsAsync(report, w, ct);
            return Results.Ok(report);
        });

        g.MapPut("/configuration", async (ConfigDto d, OwnerConfigService c, WorkItemService w, CancellationToken ct) =>
        {
            try
            {
                var proposal = ToProposal(d);
                var o = await c.SaveAsync(proposal, d.Revision, d.Confirm, ct);
                var code = o.Status == "invalid" ? 422 : o.Status == "confirmation-required" ? 409 : 200;
                await AddProjectWarningsAsync(o.Report, w, ct);
                return Results.Json(new { status = o.Status, revision = o.Revision, restartRequired = o.RestartRequired, report = o.Report, configuration = View(c) }, statusCode: code);
            }
            catch (ConfigSaveException e) { return Results.Json(new { error = e.Message, code = "save_failed" }, statusCode: 500); }
            catch (ConfigConflictException e) { return Results.Json(new { error = e.Message, code = "revision_conflict" }, statusCode: 409); }
        });

        // Project registration from a source repository: a disposable clone is made and registered, never the source.
        g.MapPost("/projects/prepare", async (ProjectRegistrationRequest? r, WorkspaceManager m, ILoggerFactory logs, CancellationToken ct) =>
            await Guarded(r, logs, async () => Results.Ok(await m.PrepareAsync(r!, ct))));
        g.MapPost("/projects/register", async (ProjectRegistrationRequest? r, WorkspaceManager m, ILoggerFactory logs, CancellationToken ct) =>
            await Guarded(r, logs, async () =>
            {
                var rep = await m.RegisterAsync(r!, ct);
                return Results.Json(rep, statusCode: rep.Outcome switch { "registered" => 200, "confirmation-required" => 409, "registered-incomplete" => 500, _ => 422 });
            }));
    }

    /// <summary>An unexpected failure still comes back as a step report the page can show, and is logged in full.</summary>
    private static async Task<IResult> Guarded(ProjectRegistrationRequest? r, ILoggerFactory logs, Func<Task<IResult>> run)
    {
        RegistrationReport Failed(string why) => new(false, "failed", [new RegistrationStep("Request", "fail", why)], null, null, null, null, false, null);
        if (r is null || r.Name is null || r.SourcePath is null || r.VerifyProfile is null) return Results.Json(Failed("name, sourcePath and verifyProfile are required"), statusCode: 422);
        try { return await run(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            logs.CreateLogger("Autonomix.Settings").LogError(e, "Project registration failed unexpectedly");
            return Results.Json(Failed("unexpected error (" + e.GetType().Name + "); see the server log"), statusCode: 500);
        }
    }

    private static ConfigProposal ToProposal(ConfigDto d) => new(d.AllowedRepositoryRoots?.Select(r => r ?? "").ToList(),
        d.Workspace is { } w ? new WorkspaceOptions { DefaultRoot = w.DefaultRoot ?? "", Strategy = w.Strategy ?? "", ExecutionMode = w.ExecutionMode ?? "" } : null);

    /// <summary>Removing a root that an existing project's repository lives in would stop that project working: say so before it happens.</summary>
    private static async Task AddProjectWarningsAsync(ValidationReport r, WorkItemService w, CancellationToken ct)
    {
        var rootsChange = r.Changes.FirstOrDefault(x => x.Field == OwnerConfigState.KeyRoots);
        if (rootsChange?.After is not IEnumerable<string> after) return;
        var canon = r.Roots.Where(x => x.Canonical != null).Select(x => x.Canonical!).ToList();
        foreach (var p in await w.ListProjectsAsync(ct))
            if (!canon.Any(root => PathRules.Inside(root, p.RepoPath) && !PathRules.Same(root, p.RepoPath)))
                r.Warnings.Add($"Project '{p.Name}' keeps its repository at {p.RepoPath}, which is outside the proposed roots; it will stop working after the restart.");
    }

    private static object View(OwnerConfigService c)
    {
        var s = c.State; var f = c.Snapshot(); var o = c.Effective;
        object Field(string key, object effective, object? saved) => new
        {
            effective, saved,
            source = s.Overrides.Contains(key) ? "environment" : s.FromOwner.Contains(key) ? "owner" : s.FromAppSettings.Contains(key) ? "appsettings" : "default",
            overridden = s.Overrides.Contains(key),
            editable = !s.Overrides.Contains(key),
            pendingRestart = c.PendingRestart(key),
        };
        var (at, ok) = c.LastValidation;
        return new
        {
            revision = f.Revision,
            restartRequired = c.RestartRequired(),
            dataDir = new { value = o.DataDir, editable = false, note = "Set at start (Autonomix__DataDir or --data). Changing it needs a restart and a new location is not managed here." },
            precedence = new[] { "1. Environment variable or command-line argument (cannot be changed here)", "2. Saved by the Owner here (owner-config.json in the data folder)", "3. appsettings.json", "4. Built-in default" },
            fields = new
            {
                allowedRepositoryRoots = Field(OwnerConfigState.KeyRoots, o.AllowedRepositoryRoots, f.AllowedRepositoryRoots),
                workspaceDefaultRoot = Field(OwnerConfigState.KeyDefaultRoot, o.Workspace.DefaultRoot, f.Workspace?.DefaultRoot),
                workspaceStrategy = Field(OwnerConfigState.KeyStrategy, o.Workspace.Strategy, f.Workspace?.Strategy),
                executionMode = Field(OwnerConfigState.KeyMode, o.Workspace.ExecutionMode, f.Workspace?.ExecutionMode),
            },
            options = new { strategies = WorkspaceOptions.Strategies, executionModes = WorkspaceOptions.ExecutionModes },
            status = new
            {
                file = s.FilePath, saved = f.SavedAt != null, savedAt = f.SavedAt, lastValidatedAt = at, lastValidationOk = ok,
                lastChangeAt = f.SavedAt, errors = s.LoadErrors,
            },
            projectSources = f.ProjectSources,
        };
    }
}
