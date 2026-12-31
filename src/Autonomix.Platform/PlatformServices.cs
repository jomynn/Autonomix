using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Schedules;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Execution;
using Autonomix.Platform.Policy;
using Autonomix.Platform.Approvals;
using Autonomix.Platform.Workspaces;
using Autonomix.Platform.Mcp;
using Autonomix.Platform.Wiki;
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
            o.UseSqlite(opts.InspectOnly ? SchemaVersion.ReadOnlyConnectionString(db) : $"Data Source={db};Default Timeout=30;Pooling=True");
            o.AddInterceptors(new BlobGuardInterceptor());
            o.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, RegistryModelCacheKeyFactory>();
        });
        s.TryAddSingleton<IEventPublisher, NullEventPublisher>();
        s.AddHttpClient<OllamaProvider>();
        // Redirects are never followed: .NET strips Authorization on a cross-host redirect but would forward a custom key header
        // such as x-api-key. A 3xx from a provider is treated as an error.
        s.AddHttpClient("provider").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        s.AddSingleton<IModelProvider, ProviderRouter>();
        s.AddSingleton<EvidenceCheckpointStore>();
        s.AddSingleton<EvidenceService>();
        s.TryAddSingleton(TimeProvider.System);
        s.AddSingleton<Autonomix.Platform.AccessTokens.LiveRequests>();
        s.AddSingleton<Autonomix.Platform.AccessTokens.AccessTokenService>();
        s.AddSingleton<IProviderKeyStore, ProviderKeyStore>();
        s.AddSingleton<AgentService>();
        s.AddSingleton<TaskQueue>();
        s.AddSingleton<TaskService>();
        s.AddSingleton<AgentRuntime>();
        s.AddSingleton<WorkspaceService>();
        s.AddSingleton<PolicyEngine>();
        s.AddSingleton<ApprovalService>();
        s.AddSingleton<ITool, ListFilesTool>();
        s.AddSingleton<ITool, ReadFileTool>();
        s.AddSingleton<ITool, SearchFilesTool>();
        s.AddSingleton<ITool, WriteFileTool>();
        s.AddSingleton<ITool, ReplaceInFileTool>();
        s.AddSingleton<ContainerRunner>();
        s.AddSingleton<ITool, RunProfileTool>();
        s.AddSingleton<ITool, HandOffTool>();
        // Agent wiki: registered always, inert unless Autonomix:Wiki:Enabled is true.
        s.AddSingleton<WikiService>();
        s.AddSingleton<ITool, WikiReadTool>();
        s.AddSingleton<ITool, WikiSearchTool>();
        s.AddSingleton<ITool, WikiWriteTool>();
        s.AddSingleton<Backup.BackupService>();
        s.AddHostedService<Backup.BackupRunner>();       // inert unless Autonomix:Backup:EveryHours is above 0
        s.AddSingleton<ScheduleService>();
        s.AddHostedService<ScheduleRunner>();
        // MCP: registered always, inert unless Autonomix:Mcp:Enabled is true.
        s.TryAddSingleton<IMcpSessionFactory, DockerMcpSessionFactory>();
        s.AddSingleton<McpService>();
        s.AddSingleton<IToolSource, McpToolSource>();
        // MCP gateway (clients call Owner-published agents): registered always, inert unless Autonomix:McpGateway:Enabled is true.
        s.AddSingleton<Autonomix.Platform.Gateway.McpGatewayService>();
        s.AddSingleton<ToolRegistry>();
        s.AddSingleton<IToolExecutor, ToolExecutor>();
        s.AddSingleton<Kickoff.DocReviewService>();
        s.AddHostedService<Kickoff.DocReviewRunner>();
        s.AddSingleton<TaskEngine>();
        s.AddHostedService(sp => sp.GetRequiredService<TaskEngine>());
        return s;
    }
}
