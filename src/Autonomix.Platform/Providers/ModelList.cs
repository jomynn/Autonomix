using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autonomix.Platform.Providers;

public static class ModelList
{
    /// <summary>Reads an OpenAI-style model list ({"data":[{"id":...}]}). Returns null for anything that is not that shape.</summary>
    public static List<string>? Parse(string text)
    {
        JsonNode? json;
        try { json = JsonNode.Parse(text); }
        catch (JsonException) { return null; }
        if (json is not JsonObject o || o["data"] is not JsonArray data) return null;
        var ids = new List<string>();
        foreach (var m in data)
            if (m is JsonObject mo && mo["id"] is JsonValue v && v.TryGetValue<string>(out var id)) ids.Add(id);
        return ids;
    }
}
