using Autonomix.Platform.Persistence;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Developer;

public static class DeveloperServices
{
    /// <summary>The assembly whose entities must be added to the platform's <see cref="ModelRegistry"/>.</summary>
    public static System.Reflection.Assembly Assembly => typeof(WorkItem).Assembly;

    /// <summary>Adds the developer plane's services. The host must also add <see cref="Assembly"/> to the model registry.</summary>
    public static IServiceCollection AddAutonomixDeveloper(this IServiceCollection s)
    {
        s.AddSingleton<GitService>();
        s.AddSingleton<TeamService>();
        s.AddSingleton<WorkItemService>();
        s.AddSingleton<TaskGraph.TaskGraphStore>();
        s.AddSingleton<Map.MapService>();
        s.AddSingleton<AuditService>();
        s.AddSingleton<Audit.AuditBundleService>();
        s.AddSingleton<Audit.AuditReader>();
        s.AddSingleton<ITaskListener>(sp => sp.GetRequiredService<WorkItemService>());
        s.AddSingleton<ITool, GetDiffTool>();
        s.AddSingleton<ITool, GetVerificationTool>();
        s.AddSingleton<ITool, SubmitReviewTool>();
        return s;
    }
}
