using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autonomix.Developer;
using Autonomix.Platform;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Api;

/// <summary>
/// The live-event hub. It has no methods a client can call; clients only receive events. Each connection is registered with the access token it was
/// authenticated with (none for the Owner), so a revocation can close every connection of that token.
/// </summary>
public sealed class EventsHub(HubConnections connections) : Hub
{
    public override Task OnConnectedAsync() { connections.Add(Context); return base.OnConnectedAsync(); }
    public override Task OnDisconnectedAsync(Exception? exception) { connections.Remove(Context.ConnectionId); return base.OnDisconnectedAsync(exception); }
}

/// <summary>
/// Which hub connection belongs to which access token. Not a second source of truth for revocation: the durable state is AccessToken.RevokedAt and
/// <see cref="AccessTokenService"/> decides; this only (1) closes the connections of a token when its revocation starts, and (2) leaves them out of
/// event delivery while the close is still in flight. Only connection ids and token ids are kept, never a secret or hash.
/// </summary>
public sealed class HubConnections
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? TokenId, DateTime ExpiresAt, HubCallerContext Context)> _connections = new();
    private readonly IServiceProvider _services;
    private AccessTokenService? _tokensCache;

    // Resolved on first use: the token service needs the evidence service, which needs the event publisher, which needs this class.
    private readonly TimeProvider _time;
    public HubConnections(IServiceProvider services, TimeProvider time) { _services = services; _time = time; }
    private AccessTokenService _tokens => _tokensCache ??= _services.GetRequiredService<AccessTokenService>();

    /// <summary>Called once when the program is built: closes a token's connections the moment its revocation starts.</summary>
    public void Attach() => _tokens.Revoking += Terminate;

    public void Add(HubCallerContext context)
    {
        // TryGetValue: with long polling the Items dictionary throws on a missing key instead of returning null (the Owner has no token).
        string? tokenId = null; var expires = DateTime.MaxValue;
        if (context.GetHttpContext()?.Items is { } items && items.TryGetValue("accessToken", out var found) && found is AccessToken pat) { tokenId = pat.Id; expires = pat.ExpiresAt; }
        _connections[context.ConnectionId] = (tokenId, expires, context);
        if (tokenId != null && (_tokens.IsBlocked(tokenId) || TokenClock.Expired(expires, TokenClock.Now(_time)))) context.Abort();      // revoked while it was connecting
    }

    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    public int CountFor(string tokenId) => _connections.Values.Count(c => c.TokenId == tokenId);

    public void Terminate(string tokenId)
    {
        foreach (var c in _connections.Values.Where(c => c.TokenId == tokenId))
            try { c.Context.Abort(); } catch { }
    }

    /// <summary>Closes one connection that does not take its events; no more are handed to it. A browser connects again by itself.</summary>
    public void Drop(string connectionId)
    {
        if (_connections.TryRemove(connectionId, out var c)) try { c.Context.Abort(); } catch { }
    }

    /// <summary>Connections that may receive events now: the Owner's and those of tokens that are not being revoked.</summary>
    public IReadOnlyList<string> Deliverable() => _connections.Keys.Where(Deliverable).ToList();

    /// <summary>The check made immediately before an event is handed to SignalR for one connection.</summary>
    public bool Deliverable(string connectionId) =>
        _connections.TryGetValue(connectionId, out var c) && (c.TokenId == null || (!_tokens.IsBlocked(c.TokenId) && !TokenClock.Expired(c.ExpiresAt, TokenClock.Now(_time))));
}

/// <summary>Pushes platform events to the Owner's browser and live access-token clients. Payloads come from services that already redact.</summary>
public sealed class HubEventPublisher(IHubContext<EventsHub> hub, HubConnections connections) : IEventPublisher
{
    /// <summary>Test hook: runs for each connection right before its check and hand-off. Null in the program.</summary>
    public static Func<string, Task>? BeforeHandOff { get; set; }

    /// <summary>How long one connection may take to accept an event. After that it is closed, so a client that stopped reading holds nobody up.</summary>
    public static TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// One hand-off per connection, each preceded by its own block and expiry check. No hand-off waits for another connection. Anything already handed to SignalR may still arrive:
    /// that window (between the last application check and the transport) is the documented limit.
    /// </summary>
    public async Task PublishAsync(string name, object payload)
    {
        var sends = new List<Task>();
        foreach (var id in connections.Deliverable())
        {
            if (BeforeHandOff != null) await BeforeHandOff(id);
            if (!connections.Deliverable(id)) continue;
            sends.Add(SendAsync(id, name, payload));
        }
        await Task.WhenAll(sends);
    }

    private async Task SendAsync(string id, string name, object payload)
    {
        try { await hub.Clients.Client(id).SendAsync(name, payload).WaitAsync(SendTimeout); }
        catch (TimeoutException) { connections.Drop(id); }
        catch { /* one closed connection must not stop the others */ }
    }
}

public static class ApiApp
{
    public const string TokenFileName = "owner-token";

    /// <summary><paramref name="services"/> runs after every registration, so a test can replace the model provider; the program passes nothing.</summary>
    public static WebApplication Build(string[] args, Action<AutonomixOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.Configure<AutonomixOptions>(builder.Configuration.GetSection(AutonomixOptions.Section));

        // Resolve folders once so the options every service sees are final.
        var opts = new AutonomixOptions();
        builder.Configuration.GetSection(AutonomixOptions.Section).Bind(opts);
        if (string.IsNullOrWhiteSpace(opts.DataDir)) opts.DataDir = Path.Combine(builder.Environment.ContentRootPath, "data");
        opts.DataDir = Path.GetFullPath(opts.DataDir);
        // Precedence, highest first: environment variable / command line, the Owner's saved file, appsettings, built-in default.
        var envAndCli = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build();
        var ownerState = OwnerConfigStore.Load(opts, envAndCli);
        if (opts.AllowedRepositoryRoots.Count == 0) opts.AllowedRepositoryRoots.Add(Path.Combine(opts.DataDir, "repos"));
        opts.AllowedRepositoryRoots = opts.AllowedRepositoryRoots.Select(Path.GetFullPath).ToList();
        if (string.IsNullOrWhiteSpace(opts.Workspace.DefaultRoot)) opts.Workspace.DefaultRoot = opts.AllowedRepositoryRoots[0];
        opts.Workspace.DefaultRoot = Path.GetFullPath(opts.Workspace.DefaultRoot);
        configure?.Invoke(opts);
        ownerState.MarkStartup(opts);
        builder.Services.AddSingleton(ownerState);
        builder.Services.AddSingleton<OwnerConfigService>();
        builder.Services.AddSingleton<Autonomix.Developer.WorkspaceManager>();
        builder.Services.AddSingleton(Options.Create(opts));
        OllamaGuard.RequireLoopback(opts.Ollama.BaseUrl);

        RequireLoopbackUrls(builder.Configuration["Urls"] ?? builder.Configuration["urls"] ?? "http://127.0.0.1:5199",
            opts.ContainerListen && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true");

        // The lock comes before anything that writes to the data folder (the Owner token below, the database, recovery). A refused instance
        // changes nothing. The host owns the lock from here on and releases it when it is disposed.
        var instanceLock = InstanceLock.Acquire(opts.DataDir);
        HighWaterFile.RemoveStaleTemps(opts.DataDir);
        CheckpointFile.RemoveStaleTemps(opts.DataDir);   // under the lock, so no writer can still be using one
        try
        {
            builder.Services.AddSingleton(_ => instanceLock);

            builder.Services.AddSingleton<MonitorService>();

            builder.Services.ConfigureHttpJsonOptions(o =>
            {
                o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });
            builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
            builder.Services.AddSingleton<HubConnections>();
            builder.Services.AddSingleton<IEventPublisher, HubEventPublisher>();

            var registry = new ModelRegistry();
            registry.AddAssembly(DeveloperServices.Assembly);
            builder.Services.AddAutonomixCore(registry);
            builder.Services.AddAutonomixDeveloper();
            builder.Services.AddSingleton(new OwnerToken(opts.DataDir));
            builder.Services.AddSingleton<ApiProbe>();
            builder.Services.AddSingleton<InsightsService>();
            services?.Invoke(builder.Services);

            var app = builder.Build();
            app.Services.GetRequiredService<HubConnections>().Attach();
            Security.Use(app);
            Endpoints.Map(app);
            SettingsEndpoints.Map(app);
            McpGatewayEndpoint.Map(app);
            // Resolving it once makes the container the owner, so disposing the host releases the lock.
            app.Services.GetRequiredService<InstanceLock>();
            return app;
        }
        catch { instanceLock.Dispose(); throw; }
    }

    public static async Task InitialiseAsync(WebApplication app)
    {
        var opts = app.Services.GetRequiredService<IOptions<AutonomixOptions>>().Value;
        Directory.CreateDirectory(opts.DataDir);
        foreach (var r in opts.AllowedRepositoryRoots) Directory.CreateDirectory(r);
        var dbFile = Path.Combine(opts.DataDir, "autonomix.db");
        var wasCurrent = SchemaVersion.Inspect(dbFile).Version >= SchemaVersion.Current;   // an upgrade is not a recovery: the catch-up below runs only after a stop
        await DbBootstrap.EnsureCreatedAsync(app.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>());
        // Under the instance lock, before anything writes evidence: a stop between a commit and the checkpoint / high-water writes left the files behind
        // the database's tail. Move them forward, only if the log agrees with the tail and the chain from the old checkpoint links up (see CatchUpAnchorsAsync).
        try
        {
            var caught = wasCurrent ? await app.Services.GetRequiredService<Autonomix.Platform.Evidence.EvidenceService>().CatchUpAnchorsAsync() : 0;
            if (caught > 0) app.Logger.LogWarning("The evidence checkpoint files were behind the database's tail (the platform stopped between a commit and the file writes); they were moved forward by {Count} record(s)", caught);
        }
        catch (Exception e) { app.Logger.LogError(e, "the evidence checkpoint files could not be caught up; the check reports where they stand"); }
        await app.Services.GetRequiredService<AgentService>().SeedDefaultsAsync();
        // Under the instance lock, after the schema upgrade and before the task engine starts: a work item with no run behind it is
        // given back to the Owner. A failure here is logged and retried at the next start; it must not stop the platform.
        try
        {
            var moved = await app.Services.GetRequiredService<Autonomix.Developer.WorkItemService>().RecoverAfterRestartAsync();
            if (moved > 0) app.Logger.LogWarning("{Count} work item(s) were left running by a stop of the platform and were marked Failed", moved);
        }
        catch (Exception e) { app.Logger.LogError(e, "work items could not be recovered after the restart; they will be checked again at the next start"); }
        // Under the same lock: containers this folder started and left behind by a kill or a crash. Only ones that carry this folder's label.
        try
        {
            var gone = await app.Services.GetRequiredService<Autonomix.Platform.Execution.ContainerRunner>().RemoveLeftoversAsync(default);
            if (gone.Count > 0) app.Logger.LogWarning("{Count} container(s) left by an earlier stop of this data folder were removed", gone.Count);
        }
        catch (Exception e) { app.Logger.LogError(e, "leftover containers could not be checked; they will be checked again at the next start"); }
        app.Logger.LogInformation("Autonomix data folder: {Dir}", opts.DataDir);
        app.Logger.LogInformation("Owner token file: {File} (paste its contents into the UI; it is never shown in a page)",
            Path.Combine(opts.DataDir, TokenFileName));
    }

    public static void RequireLoopbackUrls(string urls, bool allowAllInterfaces = false)
    {
        foreach (var u in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (allowAllInterfaces && Uri.TryCreate(u.Replace("*", "x").Replace("+", "x"), UriKind.Absolute, out var any)
                && (u.Contains("//+:") || u.Contains("//*:") || any.Host is "0.0.0.0" or "[::]" or "::")) continue;
            if (!Uri.TryCreate(u.Replace("*", "x").Replace("+", "x"), UriKind.Absolute, out var uri) ||
                !(uri.Host is "127.0.0.1" or "localhost" or "[::1]" or "::1"))
                throw new InvalidOperationException($"The API only listens on loopback addresses; '{u}' is not allowed.");
        }
    }
}

/// <summary>The Owner's credential. A random value in a 0600 file inside the data folder (never inside a workspace).</summary>
public sealed class OwnerToken
{
    private readonly byte[] _hash;
    public string FilePath { get; }

    public OwnerToken(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        FilePath = Path.Combine(dataDir, ApiApp.TokenFileName);
        if (!File.Exists(FilePath))
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            File.WriteAllText(FilePath, token);
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _hash = SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(FilePath).Trim()));
    }

    public bool Matches(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented.Trim())), _hash);
    }
}
