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

    /// <summary>
    /// Returns an error message for the model, or null when the arguments fit the schema. Checks the top level only: argument names
    /// (unknown ones are always refused), required arguments and simple types. Schemas from MCP servers may use more of JSON Schema
    /// than this checks; the server validates the rest.
    /// </summary>
    public static string? Validate(JsonObject schema, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return "arguments must be a JSON object";
        var props = schema["properties"] as JsonObject ?? new JsonObject();
        foreach (var p in args.EnumerateObject())
            if (!props.ContainsKey(p.Name)) return $"unknown argument '{p.Name}'";
        if (schema["required"] is JsonArray required)
            foreach (var r in required)
                if (r is JsonValue v && v.TryGetValue<string>(out var name) && !args.TryGetProperty(name, out _)) return $"missing argument '{name}'";

        foreach (var p in args.EnumerateObject())
        {
            if (props[p.Name] is not JsonObject def) continue;
            // A type list (["string","null"]) or no type at all is left to the tool.
            if (def["type"] is not JsonValue tv || !tv.TryGetValue<string>(out var type)) continue;
            var k = p.Value.ValueKind;
            switch (type)
            {
                case "string":
                    if (k != JsonValueKind.String) return $"argument '{p.Name}' must be a string";
                    var max = def["maxLength"] is JsonValue mv && mv.TryGetValue<int>(out var m) ? m : 0;
                    if (max > 0 && p.Value.GetString()!.Length > max) return $"argument '{p.Name}' is longer than {max} characters";
                    break;
                case "integer":
                    if (!(k == JsonValueKind.Number && p.Value.TryGetInt32(out _))
                        && !(k == JsonValueKind.String && int.TryParse(p.Value.GetString(), out _)))
                        return $"argument '{p.Name}' must be an integer";
                    break;
                case "number":
                    if (k != JsonValueKind.Number) return $"argument '{p.Name}' must be a number";
                    break;
                case "boolean":
                    if (k is not (JsonValueKind.True or JsonValueKind.False)) return $"argument '{p.Name}' must be true or false";
                    break;
                case "array":
                    if (k != JsonValueKind.Array) return $"argument '{p.Name}' must be an array";
                    break;
                case "object":
                    if (k != JsonValueKind.Object) return $"argument '{p.Name}' must be an object";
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
