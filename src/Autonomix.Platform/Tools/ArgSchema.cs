using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autonomix.Platform.Tools;

/// <summary>Builds the small JSON schemas the models see, and validates arguments against the same schema.</summary>
public static class ArgSchema
{
    public static JsonObject Object(params (string Name, string Type, string Description, bool Required, int MaxLength)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var p in props)
        {
            var o = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Type == "string" && p.MaxLength > 0) o["maxLength"] = p.MaxLength;
            properties[p.Name] = o;
            if (p.Required) required.Add(p.Name);
        }
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
    }

    /// <summary>Returns an error message for the model, or null when the arguments fit the schema.</summary>
    public static string? Validate(JsonObject schema, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return "arguments must be a JSON object";
        var props = (JsonObject)schema["properties"]!;
        foreach (var p in args.EnumerateObject())
            if (!props.ContainsKey(p.Name)) return $"unknown argument '{p.Name}'";
        foreach (var r in (JsonArray)schema["required"]!)
            if (!args.TryGetProperty(r!.GetValue<string>(), out _)) return $"missing argument '{r}'";

        foreach (var p in args.EnumerateObject())
        {
            var def = (JsonObject)props[p.Name]!;
            var type = def["type"]!.GetValue<string>();
            switch (type)
            {
                case "string":
                    if (p.Value.ValueKind != JsonValueKind.String) return $"argument '{p.Name}' must be a string";
                    var max = def["maxLength"]?.GetValue<int>() ?? 0;
                    if (max > 0 && p.Value.GetString()!.Length > max) return $"argument '{p.Name}' is longer than {max} characters";
                    break;
                case "integer":
                    if (!(p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out _))
                        && !(p.Value.ValueKind == JsonValueKind.String && int.TryParse(p.Value.GetString(), out _)))
                        return $"argument '{p.Name}' must be an integer";
                    break;
            }
        }
        return null;
    }
}

/// <summary>Typed access to arguments that already passed <see cref="ArgSchema.Validate"/>.</summary>
public readonly struct Args(JsonElement e)
{
    public JsonElement Raw => e;
    public string? Str(string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;
    public int? Int(string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.Parse(v.GetString()!);
    }
}
