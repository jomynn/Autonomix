using Autonomix.Platform;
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

    public void Dispose()
    {
        Services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(DataDir, true); } catch { /* temp folder; ignore */ }
    }
}
