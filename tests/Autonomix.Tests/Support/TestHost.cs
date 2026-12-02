using Autonomix.Platform;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Config;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests.Support;

/// <summary>A throw-away platform instance on a temporary data folder.</summary>
public sealed class TestHost : IDisposable
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "autonomix-test-" + Guid.NewGuid().ToString("N"));
    public ServiceProvider Services { get; }
    public AutonomixOptions Options { get; }

    public TestHost(Action<AutonomixOptions>? configure = null, Action<IServiceCollection>? extra = null, params System.Reflection.Assembly[] moduleAssemblies)
    {
        Options = new AutonomixOptions { DataDir = DataDir };
        configure?.Invoke(Options);
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
        var reg = new ModelRegistry();
        foreach (var a in moduleAssemblies) reg.AddAssembly(a);
        s.AddAutonomixCore(reg);
        extra?.Invoke(s);
        Services = s.BuildServiceProvider();
        DbBootstrap.EnsureCreatedAsync(Services.GetRequiredService<IDbContextFactory<AutonomixDb>>()).GetAwaiter().GetResult();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Starts the background task engine (a plain ServiceProvider does not start hosted services).</summary>
    public async Task<TaskEngine> StartEngineAsync()
    {
        var engine = Get<TaskEngine>();
        await engine.StartAsync(CancellationToken.None);
        _engine = engine;
        return engine;
    }

    private TaskEngine? _engine;

    public async Task<(AgentProfile Agent, Workspace Ws)> AddAgentAndWorkspaceAsync(
        AgentRole role = AgentRole.General, int maxIterations = 6, int maxToolCalls = 10, int maxSeconds = 30,
        Grants? grants = null, bool readOnly = false, WorkspaceKind kind = WorkspaceKind.Sandbox, string? root = null)
    {
        var f = Get<IDbContextFactory<AutonomixDb>>();
        await using var db = await f.CreateDbContextAsync();
        var a = new AgentProfile { Name = "a" + Guid.NewGuid().ToString("N")[..6], Role = role, Model = "fake", Instructions = "be brief",
            MaxIterations = maxIterations, MaxToolCalls = maxToolCalls, MaxDurationSeconds = maxSeconds };
        a.SetGrants(grants ?? Grants.None);
        var dir = root ?? Path.Combine(DataDir, "ws-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var w = new Workspace { Name = "w", RootPath = dir, Kind = kind, ReadOnly = readOnly };
        db.Agents.Add(a); db.Workspaces.Add(w);
        await db.SaveChangesAsync();
        return (a, w);
    }

    public async Task<AgentTask> WaitFinalAsync(string taskId, int seconds = 20)
    {
        var svc = Get<TaskService>();
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var t = await svc.GetAsync(taskId);
            if (t != null && t.IsFinal) return t;
            await Task.Delay(50);
        }
        throw new TimeoutException("task did not finish: " + taskId);
    }

    public async Task WaitStatusAsync(string taskId, AgentTaskStatus status, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if ((await Get<TaskService>().GetAsync(taskId))?.Status == status) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"task {taskId} never reached {status}");
    }

    public void Dispose()
    {
        try { _engine?.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        Services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(DataDir, true); } catch { /* temp folder; ignore */ }
    }
}
