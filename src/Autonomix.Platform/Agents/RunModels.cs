using System.Text.Json;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Platform.Agents;

public sealed record ModelUse(string Provider, string Model);

/// <param name="Used">Distinct, in the order they first answered. More than one after a failover.</param>
/// <param name="Asked">The agent's model when the run started.</param>
/// <param name="Recorded">False when an answer's record does not say who gave it.</param>
public sealed record RunModel(IReadOnlyList<ModelUse> Used, string? Asked, bool Recorded)
{
    public static readonly RunModel None = new([], null, true);
}

/// <summary>Which models an agent run really used, read from its evidence records. The agent's own setting may have changed since.</summary>
public static class RunModels
{
    public static async Task<Dictionary<string, RunModel>> ReadAsync(AutonomixDb db, IReadOnlyCollection<string> taskIds, CancellationToken ct = default)
    {
        var rows = await db.Evidence.AsNoTracking().Where(e => e.TaskId != null && taskIds.Contains(e.TaskId) && (e.Type == "model_turn" || e.Type == "task_started"))
            .OrderBy(e => e.Id).Select(e => new { e.TaskId, e.Type, e.DataJson }).ToListAsync(ct);
        var found = taskIds.Distinct().ToDictionary(id => id, _ => RunModel.None);
        foreach (var run in rows.GroupBy(r => r.TaskId!))
        {
            string? asked = null;
            var used = new List<ModelUse>();
            var recorded = true;
            foreach (var r in run)
            {
                var (provider, model) = Read(r.DataJson);
                if (r.Type == "task_started") asked = model;
                // Before the provider was stored, "model" was the one that was asked, and another may have answered.
                else if (provider == null || model == null) recorded = false;
                else if (!used.Contains(new ModelUse(provider, model))) used.Add(new ModelUse(provider, model));
            }
            found[run.Key] = new RunModel(used, asked, recorded);
        }
        return found;
    }

    private static (string? Provider, string? Model) Read(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            string? Text(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (Text("provider"), Text("model")) : (null, null);
        }
        catch (JsonException) { return (null, null); }
    }
}
