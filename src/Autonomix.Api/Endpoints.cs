using Autonomix.Developer;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Mcp;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Workspaces;
using Autonomix.Platform.Wiki;
using Microsoft.Extensions.Options;

namespace Autonomix.Api;

public sealed record ScheduleDto(string Name, string AgentId, string Prompt, int IntervalMinutes, bool Enabled = true)
{
    public Autonomix.Platform.Schedules.ScheduleInput ToInput() => new(Name, AgentId, Prompt, IntervalMinutes, Enabled);
}

public sealed record AgentDto(string Name, AgentRole Role, string Model, string Instructions, Grants Grants,
    int MaxIterations = 12, int MaxToolCalls = 40, int MaxDurationSeconds = 600, int ToolTimeoutSeconds = 60)
{
    public AgentInput ToInput() => new(Name, Role, Model, Instructions, Grants, MaxIterations, MaxToolCalls, MaxDurationSeconds, ToolTimeoutSeconds);
}
public sealed record SandboxDto(string Name);
public sealed record ChatTaskDto(string AgentId, string WorkspaceId, string Prompt, string? SessionId, string[]? WriteRoots);
public sealed record DecideDto(bool Approve);
public sealed record ModelCheckDto(string Model);
public sealed record ProjectDto(string Name, string RepoPath, string BaseRef, string VerifyProfile);
public sealed record WorkItemDto(string ProjectId, string Title, string Prompt, string[] WriteRoots, string? DeveloperAgentId = null, string? ReviewerAgentId = null, string? TeamId = null, string? NodeId = null);
public sealed record TeamDto(string Name, string? Description, string DeveloperAgentId, string[] ReviewerAgentIds)
{
    public TeamInput ToInput() => new(Name, Description ?? "", DeveloperAgentId, ReviewerAgentIds ?? []);
}
public sealed record OwnerDecisionDto(bool Accept, string? Note);
public sealed record AccessTokenDto(string Name, string[] Scopes, int ExpiresInDays);
public sealed record ProviderKeyDto(string Key);
public sealed record PublishDto(string ToolName, string Description, string AgentId, bool Enabled = true, int MaxInputChars = 2_000)
{
    public Autonomix.Platform.Gateway.PublishInput ToInput() => new(ToolName ?? "", Description ?? "", AgentId ?? "", Enabled, MaxInputChars);
}
public sealed record GatewayTestDto(string Message);
public sealed record McpServerDto(string Name, string? Description, string Image, string[]? Command, Dictionary<string, string>? Env,
    McpTransport Transport = McpTransport.Stdio, int MemoryMb = 256, double Cpus = 0.5, int CallTimeoutSeconds = 30, int MaxResultChars = 12_000)
{
    public McpServerInput ToInput() => new(Name, Description, Image, Command, Env, Transport, MemoryMb, Cpus, CallTimeoutSeconds, MaxResultChars);
}
public sealed record McpApproveDto(string ManifestSha, string ImageId);
public sealed record McpToolDto(McpRisk Risk, bool AutoAllow);
public sealed record WikiPageDto(string Path, string Title, string? Summary, string? Content, int? BaseVersion);
public sealed record WikiRestoreDto(int Version);

/// <summary>
/// REST surface for the Owner. Approvals and Owner decisions exist only here: no agent tool can reach them.
/// Chat tasks may only target sandbox workspaces; developer and review tasks are created by the work item workflow.
/// </summary>
public static class Endpoints
{
    /// <summary>Reads an OpenAI-style model list. Returns null for anything that is not that shape.</summary>
    public static List<string>? ParseModelList(string text) => Autonomix.Platform.Providers.ModelList.Parse(text);

    private static object GatewayView(Autonomix.Platform.Gateway.PublishedAgent p) => new
    {
        p.Id, p.ToolName, p.Description, p.AgentId, p.Enabled, p.MaxInputChars, p.CreatedAt, p.UpdatedAt,
        definition = McpGatewayEndpoint.ToolJson(p),
    };

    public static void Map(WebApplication app)
    {
        app.UseExceptionHandler(b => b.Run(async ctx =>
        {
            var e = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            // The key store's "damaged" refusal carries a code, so the UI offers a reset for that case and no other.
            var code = (e as Autonomix.Platform.Providers.ProviderKeyStoreException)?.Code;
            var (status, msg) = e switch
            {
                Autonomix.Platform.AccessTokens.AccessTokenException or AgentValidationException or TaskValidationException or WorkItemException or Autonomix.Developer.TaskGraph.TaskGraphException or McpException or WikiException or Autonomix.Platform.Gateway.McpGatewayException or Autonomix.Platform.Providers.ProviderKeyStoreException or Autonomix.Platform.Kickoff.DocReviewException or Autonomix.Platform.Schedules.ScheduleException or ArgumentException => (400, e.Message),
                Autonomix.Platform.Evidence.ChangeNotStoredException => (500, e.Message),   // the message tells the Owner it is NOT stored
                UnauthorizedAccessException => (403, e.Message),
                FileNotFoundException or DirectoryNotFoundException => (404, "not found"),
                _ => (500, "internal error"),
            };
            if (status == 500) app.Logger.LogError(e, "unhandled");
            ctx.Response.StatusCode = status;
            await ctx.Response.WriteAsJsonAsync(new { error = msg, code });
        }));

        app.MapHub<EventsHub>("/hub");
        var api = app.MapGroup("/api");

        api.MapGet("/monitor", (MonitorService m, CancellationToken ct) => m.SnapshotAsync(ct));

        api.MapGet("/health", () => new { ok = true });

        api.MapGet("/status", async (IModelProvider models, EvidenceService ev, IOptions<AutonomixOptions> o, ApiProbe probe, CancellationToken ct) =>
        {
            var m = await models.GetStatusAsync(ct);
            var chain = await ev.VerifyChainAsync(ct);
            return new { ollama = m, docker = await probe.DockerAsync(ct), evidenceChain = chain, runProfiles = o.Value.RunProfiles.Select(p => p.Id) };
        });

        // Probes whether a local model makes real (native) tool calls. Models that print the call as text cannot drive the tools,
        // and the platform will never treat such text as a tool call or as a review verdict.
        api.MapPost("/models/check", async (ModelCheckDto d, IModelProvider models, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(d.Model)) throw new ArgumentException("model is required");
            var spec = new ToolSpec("read_file", "Reads a text file in the workspace.", new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "object",
                ["properties"] = new System.Text.Json.Nodes.JsonObject { ["path"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" } },
                ["required"] = new System.Text.Json.Nodes.JsonArray("path"),
            });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(120));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var r = await models.ChatAsync(new ChatRequest(d.Model.Trim(),
                    [new ChatMessage("user", "Read the file README.md by calling the read_file tool. Do not answer in text.")], [spec]), null, cts.Token);
                var native = r.ToolCalls.Any(c => c.Name == "read_file");
                return Results.Ok(new { ok = native, native, ms = sw.ElapsedMilliseconds, preview = native ? null : r.Content.Length > 160 ? r.Content[..160] : r.Content,
                    note = native ? "makes native tool calls" : "did not make a native tool call: it cannot drive the tools (the platform ignores tool calls written as text)" });
            }
            catch (ProviderException e) { return Results.Ok(new { ok = false, native = false, ms = sw.ElapsedMilliseconds, preview = (string?)null, note = e.Message }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Ok(new { ok = false, native = false, ms = sw.ElapsedMilliseconds, preview = (string?)null, note = "timed out after 120 s" }); }
        });

        // Finds local OpenAI-compatible servers on their usual loopback ports. Detection only; nothing is added automatically.
        api.MapGet("/providers/detect", async (IHttpClientFactory f, CancellationToken ct) =>
        {
            var probes = new[] { ("LM Studio", "http://127.0.0.1:1234/v1"), ("llama.cpp", "http://127.0.0.1:8080/v1"), ("vLLM", "http://127.0.0.1:8000/v1") };
            var found = new List<object>();
            foreach (var (name, url) in probes)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(2));
                    // Anything else on these common ports (a dev server, another API) is skipped rather than failing the whole request.
                    var models = ParseModelList(await f.CreateClient("provider").GetStringAsync(url + "/models", cts.Token));
                    if (models != null) found.Add(new { name, baseUrl = url, models });
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
            }
            return found;
        });

        api.MapGet("/insights", async (InsightsService m, int? hours, CancellationToken ct) => await m.BuildAsync(hours ?? 168, ct));

        api.MapGet("/settings", (IProviderKeyStore keys, IOptions<AutonomixOptions> o, ILoggerFactory logs) =>
        {
            var v = o.Value;
            // For each configuration entry, the router's own rule (ProviderRouter.KeyFor), so the page and the calls cannot disagree.
            // Any failure is shown on the page, never a 500 for the whole page.
            (bool set, string? error) KeyState(ProviderConfig p)
            {
                try { return (ProviderRouter.KeyFor(p, keys) != null || p.ApiKeyEnv.Length == 0, null); }
                catch (NoApiKeyException) { return (false, null); }      // simply not set: "NOT SET" says it, not an error
                catch (ProviderException e) { return (false, e.Message); }
                catch (Exception e)
                {
                    // Not a key problem but a defect: logged in full, and shown on the page rather than failing it.
                    logs.CreateLogger("Autonomix.Settings").LogError(e, "Checking the stored key for provider {Provider} failed unexpectedly", p.Name);
                    return (false, "the stored key could not be checked (" + e.GetType().Name + "); see the server log");
                }
            }
            return new
            {
                editable = false,
                note = "Settings are owner configuration (appsettings / environment). Agents cannot change them.",
                v.DataDir, v.Ollama, v.AllowedRepositoryRoots, v.Engine, v.AllowCloud, v.CloudScopes, v.DocumentReview, v.Wiki,
                providers = v.Providers.Select(x => (x, k: KeyState(x))).Select(t => new { t.x.Name, t.x.Kind, baseUrl = Autonomix.Platform.Providers.ProviderPolicy.EffectiveBaseUrl(t.x), t.x.Cloud, t.x.Enabled, t.x.Fallback, keyFrom = t.x.ApiKeyEnv, keySet = t.k.set, storedKeyError = t.k.error }),
                runProfiles = v.RunProfiles.Select(p => new { p.Id, p.Description, p.Image, p.ImageId, p.Command, p.TimeoutSeconds, p.MemoryMb, p.Cpus, p.PidsLimit, p.Network }),
            };
        });

        // schedules (Owner only: agents cannot create or change them)
        // ---- access tokens and provider keys: Owner token only (Security.RequiredScope never grants these paths to a token)
        api.MapGet("/access-tokens", async (Autonomix.Platform.AccessTokens.AccessTokenService s, TimeProvider time, CancellationToken ct) =>
        {
            var tokens = await s.ListAsync(ct);
            var missing = await s.MissingRecordsAsync(tokens, ct);
            return new { scopes = Autonomix.Platform.AccessTokens.AccessScopes.Offered, maxActive = Autonomix.Platform.AccessTokens.AccessTokenService.MaxActive,
                  maxDays = Autonomix.Platform.AccessTokens.AccessTokenService.MaxDays, tokens = tokens.Select(t => TokenView(t, time, missing.Contains(t.Id))) };
        });
        api.MapPost("/access-tokens", async (AccessTokenDto d, Autonomix.Platform.AccessTokens.AccessTokenService s, TimeProvider time, CancellationToken ct) =>
        {
            var c = await s.CreateAsync(d.Name, d.Scopes ?? [], d.ExpiresInDays, ct);
            return new { token = TokenView(c.Token, time), secret = c.Secret };
        });
        // Every use of an access token, every MCP gateway call and every pre-merge audit, newest first.
        api.MapGet("/access-tokens/activity", async (EvidenceService ev, int? take, CancellationToken ct) => await ev.ListActivityAsync(take ?? 200, ct));
        api.MapDelete("/access-tokens/{id}", async (string id, Autonomix.Platform.AccessTokens.AccessTokenService s, TimeProvider time, CancellationToken ct) =>
        {
            var r = await s.RevokeAsync(id, ct);
            if (r.RecordWritten) return Results.Ok(TokenView(r.Token, time));
            // REVOKED, durable; only the evidence record is missing. Said plainly, with the token's own fields as before.
            var fields = System.Text.Json.JsonSerializer.SerializeToElement(TokenView(r.Token, time), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            var body = fields.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
            body["evidenceRecorded"] = false; body["warning"] = r.RecordProblem;
            return Results.Ok(body);
        });

        api.MapGet("/provider-keys", (IOptions<AutonomixOptions> o, IProviderKeyStore keys) =>
        {
            // The providers are always listed, even when the key files have a problem: it is reported next to them, so the Owner
            // still sees which keys come from environment variables and can remove a single stored key.
            Dictionary<string, StoredKeyInfo> stored;
            ProviderKeyStoreException? problem;
            try { stored = keys.List().ToDictionary(k => k.Provider); problem = keys.Problem(); }
            catch (ProviderKeyStoreException x) { stored = new(); problem = x; }
            var rows = o.Value.Providers.Where(p => p.Cloud || p.ApiKeyEnv.Length > 0 || stored.ContainsKey(p.Name)).Select(p =>
            {
                var envSet = p.ApiKeyEnv.Length > 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(p.ApiKeyEnv));
                stored.TryGetValue(p.Name, out var st);
                return new { provider = p.Name, p.Kind, p.Cloud, p.Enabled, apiKeyEnv = p.ApiKeyEnv, envSet, stored = st != null, hint = st?.Hint, updatedAt = st?.UpdatedAt,
                             source = envSet ? "environment" : st != null ? "stored" : "none" };
            }).ToList();
            return new { keys = rows, problem = problem == null ? null : new { message = problem.Message, code = problem.Code } };
        });
        api.MapPut("/provider-keys/{name}", async (string name, ProviderKeyDto d, IOptions<AutonomixOptions> o, IProviderKeyStore keys, EvidenceService ev, CancellationToken ct) =>
        {
            if (!o.Value.Providers.Any(p => p.Name == name)) return Results.NotFound(new { error = $"no provider named '{name}' is configured" });
            var key = (d.Key ?? "").Trim();
            if (key.Length is < 8 or > 4096 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
                return Results.BadRequest(new { error = "the key must be 8 to 4096 characters with no spaces or line breaks" });
            keys.Set(name, key);
            await ev.AppendAsync(EvidenceKind.Executed, "provider_key.set", null, new { provider = name, hint = ProviderKeyStore.HintOf(key) }, ct);
            return Results.Ok(new { provider = name, hint = ProviderKeyStore.HintOf(key) });
        });
        // Recovery from damaged key files without touching the data folder: both files are moved aside as backups, never deleted.
        api.MapPost("/provider-keys/reset", async (IProviderKeyStore keys, EvidenceService ev, CancellationToken ct) =>
        {
            var moved = keys.Reset();
            await ev.AppendAsync(EvidenceKind.Executed, "provider_key.reset", null, new { backups = moved.Select(Path.GetFileName) }, ct);
            return Results.Ok(new { backups = moved.Select(Path.GetFileName) });
        });
        api.MapDelete("/provider-keys/{name}", async (string name, IProviderKeyStore keys, EvidenceService ev, CancellationToken ct) =>
        {
            if (!keys.Remove(name)) return Results.NotFound(new { error = "no stored key for that provider" });
            await ev.AppendAsync(EvidenceKind.Executed, "provider_key.removed", null, new { provider = name }, ct);
            return Results.Ok(new { provider = name });
        });

        api.MapGet("/schedules", async (Autonomix.Platform.Schedules.ScheduleService s, CancellationToken ct) => await s.ListAsync(ct));
        api.MapPost("/schedules", async (ScheduleDto d, Autonomix.Platform.Schedules.ScheduleService s, CancellationToken ct) => await s.CreateAsync(d.ToInput(), ct));
        api.MapPut("/schedules/{id}", async (string id, ScheduleDto d, Autonomix.Platform.Schedules.ScheduleService s, CancellationToken ct) =>
            await s.UpdateAsync(id, d.ToInput(), ct) is { } x ? Results.Ok(x) : Results.NotFound());
        api.MapDelete("/schedules/{id}", async (string id, Autonomix.Platform.Schedules.ScheduleService s, CancellationToken ct) =>
            await s.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());
        api.MapPost("/schedules/{id}/run", async (string id, Autonomix.Platform.Schedules.ScheduleService s, CancellationToken ct) =>
            Results.Ok(new { started = await s.RunAsync(id, DateTime.UtcNow, onlyIfIdle: true, ct) }));

        // agents
        api.MapGet("/agents", async (AgentService s, CancellationToken ct) => (await s.ListAsync(ct)).Select(AgentView));
        api.MapPost("/agents", async (AgentDto d, AgentService s, CancellationToken ct) => AgentView(await s.CreateAsync(d.ToInput(), ct)));
        api.MapPut("/agents/{id}", async (string id, AgentDto d, AgentService s, CancellationToken ct) =>
            await s.UpdateAsync(id, d.ToInput(), ct) is { } a ? Results.Ok(AgentView(a)) : Results.NotFound());
        api.MapGet("/tools", (McpService mcp, IOptions<AutonomixOptions> o) => ToolNames.Kinds
            .Where(k => !ToolNames.IsWikiTool(k.Key) || o.Value.Wiki.Enabled)   // not offered for granting while the wiki is off
            .Select(k => new
        {
            name = k.Key, kind = k.Value.ToString(),
            // Which roles may hold the tool. Shown so the UI can guide drag-and-drop; the server still enforces it on save and on every call.
            roles = Enum.GetValues<AgentRole>().Where(r => ToolNames.RoleMayUse(r, k.Key)).Select(r => r.ToString()),
        }).Concat(mcp.Catalog.Values.Where(e => e.Server.Status == McpServerStatus.Approved).OrderBy(e => e.Pin.ToolName).Select(e => new
        {
            name = e.Pin.ToolName, kind = ToolKind.External.ToString(),
            roles = Enum.GetValues<AgentRole>().Where(r => ToolNames.RoleMayUse(r, e.Pin.ToolName, ToolKind.External)).Select(r => r.ToString()),
        })));

        // MCP servers: registered, probed and approved by the Owner only. Every route refuses while Autonomix:Mcp:Enabled is false.
        // ---- MCP gateway: the Owner publishes agents that local MCP clients may call at POST /mcp (see McpGatewayEndpoint)
        api.MapGet("/mcp-gateway", async (Autonomix.Platform.Gateway.McpGatewayService g, HttpContext ctx, CancellationToken ct) => new
        {
            enabled = g.Enabled,
            endpoint = $"http://{ctx.Request.Host}/mcp",
            limits = g.Options,
            tools = (await g.ListAsync(ct)).Select(GatewayView),
        });
        api.MapPost("/mcp-gateway/tools", async (PublishDto d, Autonomix.Platform.Gateway.McpGatewayService g, CancellationToken ct) => GatewayView(await g.PublishAsync(d.ToInput(), ct)));
        api.MapPut("/mcp-gateway/tools/{id}", async (string id, PublishDto d, Autonomix.Platform.Gateway.McpGatewayService g, CancellationToken ct) => GatewayView(await g.UpdateAsync(id, d.ToInput(), ct)));
        api.MapDelete("/mcp-gateway/tools/{id}", async (string id, Autonomix.Platform.Gateway.McpGatewayService g, CancellationToken ct) => { await g.DeleteAsync(id, ct); return Results.NoContent(); });
        // The Owner tries a published tool exactly as a client would call it (same model call, same limits, recorded as caller "owner").
        api.MapPost("/mcp-gateway/tools/{name}/test", async (string name, GatewayTestDto d, Autonomix.Platform.Gateway.McpGatewayService g, CancellationToken ct) =>
        {
            try { return Results.Ok(new { ok = true, text = await g.CallAsync(name, d.Message, new(null, null), ct) }); }
            catch (Autonomix.Platform.Gateway.McpGatewayException e) { return Results.Ok(new { ok = false, text = e.Message }); }
        });

        api.MapGet("/mcp/servers", async (McpService m, CancellationToken ct) => (await m.ListAsync(ct)).Select(McpView));
        api.MapPost("/mcp/servers", async (McpServerDto d, McpService m, CancellationToken ct) => McpView(new McpServerView(await m.CreateAsync(d.ToInput(), ct), [])));
        api.MapPost("/mcp/servers/{id}/probe", async (string id, McpService m, CancellationToken ct) =>
        {
            var p = await m.ProbeAsync(id, ct);
            return new
            {
                p.ImageId, manifestSha = p.Manifest.Sha,
                tools = p.Manifest.Tools.Select(t => new { t.RemoteName, t.ToolName, t.Description, schema = t.Schema }),
            };
        });
        api.MapPost("/mcp/servers/{id}/approve", async (string id, McpApproveDto d, McpService m, CancellationToken ct) => McpView(await m.ApproveAsync(id, d.ManifestSha, d.ImageId, ct)));
        api.MapPost("/mcp/servers/{id}/disable", async (string id, McpService m, CancellationToken ct) =>
            await m.DisableAsync(id, ct) is { } s ? Results.Ok(McpView(new McpServerView(s, []))) : Results.NotFound());
        api.MapDelete("/mcp/servers/{id}", async (string id, McpService m, CancellationToken ct) =>
            await m.DeleteAsync(id, ct) ? Results.Ok(new { deleted = true }) : Results.NotFound());
        api.MapPut("/mcp/tools/{id}", async (string id, McpToolDto d, McpService m, CancellationToken ct) =>
            await m.UpdateToolAsync(id, d.Risk, d.AutoAllow, ct) is { } p ? Results.Ok(p) : Results.NotFound());

        // Agent wiki (long-term memory). The Owner can read, edit, delete and restore any page. Every route refuses while
        // Autonomix:Wiki:Enabled is false.
        api.MapGet("/agents/{id}/wiki", async (string id, WikiService w, AgentService agents, CancellationToken ct) =>
        {
            w.EnsureEnabled();
            if (await agents.GetAsync(id, ct) == null) return Results.NotFound();
            var idx = await w.IndexAsync(id, ct);
            return Results.Ok(new { idx.UsedChars, idx.MaxChars, idx.MaxPages, maxPageChars = w.Options.MaxPageChars, pages = idx.Pages.Select(WikiPageView) });
        });
        api.MapPut("/agents/{id}/wiki", async (string id, WikiPageDto d, WikiService w, CancellationToken ct) =>
        {
            var r = await w.WriteAsync(id, new WikiPageInput(d.Path, d.Title, d.Summary ?? "", d.Content ?? ""), d.BaseVersion, "owner", null, ct);
            return new { page = WikiPageView(r.Page), r.Redacted, r.UsedChars };
        });
        api.MapGet("/wiki/pages/{pageId}", async (string pageId, WikiService w, CancellationToken ct) =>
        {
            w.EnsureEnabled();
            if (await w.GetByIdAsync(pageId, ct) is not { } p) return Results.NotFound();
            var revs = await w.RevisionsAsync(pageId, ct);
            return Results.Ok(new
            {
                page = WikiPageView(p), p.Content,
                revisions = revs.Select(r => new { r.Version, r.Title, r.UpdatedBy, r.UpdatedAt, chars = r.Title.Length + r.Summary.Length + r.Content.Length, r.Sha }),
            });
        });
        api.MapGet("/wiki/pages/{pageId}/revisions/{version:int}", async (string pageId, int version, WikiService w, CancellationToken ct) =>
        {
            w.EnsureEnabled();
            return (await w.RevisionsAsync(pageId, ct)).FirstOrDefault(r => r.Version == version) is { } r ? Results.Ok(r) : Results.NotFound();
        });
        api.MapPost("/wiki/pages/{pageId}/restore", async (string pageId, WikiRestoreDto d, WikiService w, CancellationToken ct) =>
            await w.RestoreAsync(pageId, d.Version, "owner", ct) is { } r ? Results.Ok(new { page = WikiPageView(r.Page), r.UsedChars }) : Results.NotFound());
        api.MapDelete("/wiki/pages/{pageId}", async (string pageId, WikiService w, CancellationToken ct) =>
            await w.DeleteAsync(pageId, "owner", ct) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        // workspaces (sandboxes are Owner-created; worktrees come with work items)
        api.MapGet("/workspaces", async (Autonomix.Platform.Workspaces.WorkspaceService s, CancellationToken ct) => await s.ListAsync(ct));
        api.MapPost("/workspaces", async (SandboxDto d, Autonomix.Platform.Workspaces.WorkspaceService s, CancellationToken ct) => await s.CreateSandboxAsync(d.Name, ct));
        api.MapGet("/workspaces/{id}/files", async (string id, string? path, Autonomix.Platform.Workspaces.WorkspaceService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } ws ? Results.Ok(s.List(ws, path)) : Results.NotFound());
        api.MapGet("/workspaces/{id}/file", async (string id, string path, Autonomix.Platform.Workspaces.WorkspaceService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } ws ? Results.Ok(s.View(ws, path)) : Results.NotFound());

        // tasks and sessions
        api.MapPost("/tasks", async (ChatTaskDto d, TaskService t, Autonomix.Platform.Workspaces.WorkspaceService w, CancellationToken ct) =>
        {
            var ws = await w.GetAsync(d.WorkspaceId, ct) ?? throw new TaskValidationException("unknown workspace");
            if (ws.Kind != WorkspaceKind.Sandbox)
                throw new TaskValidationException("chat tasks run in sandbox workspaces only; repository work goes through work items");
            return await t.CreateAsync(new CreateTaskRequest(d.AgentId, d.WorkspaceId, d.Prompt, d.SessionId, TaskKind.Chat, d.WriteRoots), ct);
        });
        api.MapGet("/tasks", async (TaskService t, AgentTaskStatus? status, string? sessionId, int? take, CancellationToken ct) =>
            await t.ListAsync(Math.Clamp(take ?? 50, 1, 200), status, sessionId, ct));
        api.MapGet("/tasks/{id}", async (string id, TaskService t, CancellationToken ct) => await t.GetAsync(id, ct) is { } x ? Results.Ok(x) : Results.NotFound());
        api.MapPost("/tasks/{id}/cancel", async (string id, TaskService t, CancellationToken ct) => new { cancelled = await t.CancelAsync(id, ct) });
        api.MapGet("/sessions", async (TaskService t, string? agentId, CancellationToken ct) => await t.SessionsAsync(agentId, 50, ct));
        api.MapGet("/sessions/{id}/messages", async (string id, TaskService t, CancellationToken ct) => await t.MessagesAsync(id, null, ct));

        // approvals: decided here and nowhere else
        api.MapGet("/approvals", async (ApprovalService a, ApprovalStatus? status, CancellationToken ct) => await a.ListAsync(status, 100, ct));
        api.MapPost("/approvals/{id}/decide", async (string id, DecideDto d, ApprovalService a, CancellationToken ct) =>
            new { decided = await a.DecideAsync(id, d.Approve, "owner", ct) });

        // evidence
        api.MapGet("/evidence", async (EvidenceService e, string? taskId, int? take, long? before, CancellationToken ct) =>
            await e.ListAsync(taskId, Math.Clamp(take ?? 100, 1, 500), before, ct));
        api.MapGet("/evidence/verify", async (EvidenceService e, CancellationToken ct) => await e.VerifyChainAsync(ct));

        // teams (saved line-ups of agents; the verify and Owner steps are fixed and not part of a team)
        api.MapGet("/teams", async (TeamService t, CancellationToken ct) => (await t.ListAsync(ct)).Select(TeamView));
        api.MapPost("/teams", async (TeamDto d, TeamService t, CancellationToken ct) => TeamView(await t.CreateAsync(d.ToInput(), ct)));
        api.MapPut("/teams/{id}", async (string id, TeamDto d, TeamService t, CancellationToken ct) =>
            await t.UpdateAsync(id, d.ToInput(), ct) is { } x ? Results.Ok(TeamView(x)) : Results.NotFound());
        api.MapDelete("/teams/{id}", async (string id, TeamService t, CancellationToken ct) => await t.DeleteAsync(id, ct) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        // developer plane
        api.MapGet("/projects", async (WorkItemService w, CancellationToken ct) => await w.ListProjectsAsync(ct));
        api.MapPost("/projects", async (ProjectDto d, WorkItemService w, CancellationToken ct) =>
            await w.CreateProjectAsync(d.Name, d.RepoPath, d.BaseRef, d.VerifyProfile, ct));
        api.MapGet("/work-items", async (WorkItemService w, string? projectId, CancellationToken ct) => await w.ListAsync(projectId, ct));
        api.MapPost("/work-items", async (WorkItemDto d, HttpContext http, WorkItemService w, CancellationToken ct) =>
        {
            // Creating work items is open to tasks:create tokens; placing one in the task graph is the Owner's decision.
            if (!string.IsNullOrWhiteSpace(d.NodeId) && http.Items.ContainsKey("accessToken"))
                return Results.Json(new { error = "linking a work item to a task needs the Owner token" }, statusCode: 403);
            return Results.Ok(await w.CreateWorkItemAsync(d.ProjectId, d.Title, d.Prompt, d.WriteRoots ?? [], d.DeveloperAgentId, d.ReviewerAgentId, d.TeamId, d.NodeId, ct));
        });
        api.MapGet("/work-items/{id}", async (string id, WorkItemService w, CancellationToken ct) => await w.GetAsync(id, ct) is { } x ? Results.Ok(x) : Results.NotFound());
        api.MapGet("/work-items/{id}/diff", async (string id, WorkItemService w, CancellationToken ct) =>
            await w.GetAsync(id, ct) is { } x ? Results.Ok(await w.DiffAsync(x, ct)) : Results.NotFound());
        api.MapPost("/work-items/{id}/start", async (string id, HttpContext http, WorkItemService w, CancellationToken ct) => await w.StartDeveloperAsync(id, ct, Asker(http)));
        api.MapPost("/work-items/{id}/verify", async (string id, HttpContext http, WorkItemService w, CancellationToken ct) => await w.VerifyAsync(id, ct, Asker(http)));
        api.MapPost("/work-items/{id}/audit", async (string id, HttpContext http, AuditService a, CancellationToken ct) => await a.AuditAsync(id, ct, RequestedBy(http)));
        api.MapPost("/work-items/{id}/review", async (string id, HttpContext http, WorkItemService w, CancellationToken ct) => await w.StartReviewAsync(id, ct, Asker(http)));
        api.MapPost("/work-items/{id}/owner-decision", async (string id, OwnerDecisionDto d, WorkItemService w, CancellationToken ct) =>
            await w.RecordOwnerDecisionAsync(id, d.Accept, d.Note ?? "", "owner", ct));

        // An unknown API path is an error, not the web page (the UI fallback below used to answer it with HTML). Routing still
        // answers a wrong method on a real endpoint with 405; only an empty 404 under /api is given a JSON body.
        KickoffEndpoints.Map(api);
        TaskGraphEndpoints.Map(api);
        MapEndpoints.Map(api);
        AuditEndpoints.Map(api);
        BackupEndpoints.Map(api);

        app.Use(async (ctx, next) =>
        {
            await next();
            // Only when no endpoint matched: an endpoint's own NotFound (an unknown work item, say) keeps its meaning.
            if (ctx.Response.StatusCode == 404 && !ctx.Response.HasStarted && ctx.GetEndpoint() == null && ctx.Request.Path.StartsWithSegments("/api"))
                await ctx.Response.WriteAsJsonAsync(new { error = "no such API endpoint: " + ctx.Request.Path });
        });

        // the built web UI, if present (it never contains the token). Every other path serves the app, which routes it.
        var web = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        if (Directory.Exists(web))
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.MapFallbackToFile("{*path:nonfile:regex(^(?!(api|hub|mcp)(/|$)))}", "index.html");
        }
    }

    /// <summary>
    /// Who made this request, for a record: "owner", or the access token by id and name (names are not unique). Not written as
    /// "token:…", which the redactor would take for a credential and mask. Redacted here, as the evidence
    /// is on writing, so that the work item and the record hold the same text.
    /// </summary>
    private static string RequestedBy(HttpContext http) =>
        http.Items["accessToken"] is Autonomix.Platform.AccessTokens.AccessToken t ? Autonomix.Platform.Evidence.Redactor.Redact($"access-token {t.Id} {t.Name}") : "owner";

    private static RunBy Asker(HttpContext http) => http.Items.ContainsKey("accessToken") ? RunBy.Token : RunBy.Owner;

    private static object TokenView(Autonomix.Platform.AccessTokens.AccessToken t, TimeProvider time, bool recordMissing = false) => new
    {
        t.Id, t.Name, t.Prefix, scopes = t.GetScopes(), t.CreatedAt, t.ExpiresAt, t.LastUsedAt, t.RevokedAt,
        status = t.RevokedAt != null ? "revoked" : Autonomix.Platform.AccessTokens.TokenClock.Expired(t.ExpiresAt, Autonomix.Platform.AccessTokens.TokenClock.Now(time)) ? "expired" : "active",
        revocationRecordMissing = recordMissing,      // revoked, but the evidence record could not be written: revoking again writes it
    };
    private static object TeamView(Team t) => new { t.Id, t.Name, t.Description, t.DeveloperAgentId, reviewerAgentIds = t.GetReviewerIds(), t.CreatedAt };

    private static object WikiPageView(WikiPage p) => new { p.Id, p.AgentId, p.Path, p.Title, p.Summary, p.Chars, p.Version, p.Sha, p.UpdatedBy, p.UpdatedAt, p.CreatedAt };

    private static object McpView(McpServerView v) => new
    {
        v.Server.Id, v.Server.Name, v.Server.Description, transport = v.Server.Transport.ToString(), v.Server.Image,
        command = v.Server.GetCommand(),
        envNames = v.Server.GetEnv().Keys.Order(),            // values are not sent back
        v.Server.MemoryMb, v.Server.Cpus, v.Server.CallTimeoutSeconds, v.Server.MaxResultChars,
        status = v.Server.Status.ToString(), v.Server.StatusReason, v.Server.ImageId, v.Server.ManifestSha, v.Server.ApprovedAt, v.Server.CreatedAt,
        tools = v.Tools.Select(p => new { p.Id, p.ToolName, p.RemoteName, p.Description, risk = p.Risk.ToString(), p.AutoAllow }),
    };

    private static object AgentView(AgentProfile a) => new
    {
        a.Id, a.Name, a.Role, a.Model, a.Instructions, grants = a.GetGrants(),
        a.MaxIterations, a.MaxToolCalls, a.MaxDurationSeconds, a.ToolTimeoutSeconds, a.CreatedAt,
    };
}
