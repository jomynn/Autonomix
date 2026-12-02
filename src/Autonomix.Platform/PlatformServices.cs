using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Autonomix.Platform;

public static class PlatformServices
{
    /// <summary>Registers persistence, evidence and agent configuration. Other modules add themselves in the API host.</summary>
    public static IServiceCollection AddAutonomixCore(this IServiceCollection s, ModelRegistry registry)
    {
        registry.AddAssembly(typeof(IEntity).Assembly);
        s.AddSingleton(registry);
        s.AddDbContextFactory<AutonomixDb>((sp, o) =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AutonomixOptions>>().Value;
            Directory.CreateDirectory(opts.DataDir);
            var db = Path.Combine(opts.DataDir, "autonomix.db");
            o.UseSqlite($"Data Source={db};Default Timeout=30;Pooling=True");
        });
        s.TryAddSingleton<IEventPublisher, NullEventPublisher>();
        s.AddSingleton<EvidenceService>();
        s.AddSingleton<AgentService>();
        return s;
    }
}
