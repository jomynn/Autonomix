using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autonomix.Platform.Providers;

/// <summary>Chat completions over the OpenAI-style streaming API. The API key comes from an environment variable.</summary>
public sealed class OpenAiCompatibleProvider(HttpClient http, string baseUrl, string? apiKey, bool omitTemperature = false) : IChatBackend
{
    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(BuildBody(request, omitTemperature).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);

        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new ProviderException("provider is not reachable: " + e.Message, e); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException($"provider returned {(int)resp.StatusCode}: {Trim(await resp.Content.ReadAsStringAsync(ct))}");

            var content = new StringBuilder();
            var names = new SortedDictionary<int, string>();
            var args = new SortedDictionary<int, StringBuilder>();
            int? pt = null, ctok = null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:")) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;
                JsonNode? node;
                try { node = JsonNode.Parse(data); }
                catch (JsonException e) { throw new ProviderException("provider sent an event that is not JSON", e); }

                if (node?["error"] is { } err) throw new ProviderException("provider error: " + Trim(err.ToJsonString()));
                if (node?["usage"] is { } u)
                {
                    pt = u["prompt_tokens"]?.GetValue<int>();
                    ctok = u["completion_tokens"]?.GetValue<int>();
                }
                var choice = node?["choices"]?.AsArray().FirstOrDefault();
                if (choice?["finish_reason"]?.GetValue<string>() == "length")
                    throw new OutputLimitException("the reply was cut off at the provider's output limit");
                var delta = choice?["delta"];
                if (delta?["content"]?.GetValue<string>() is { Length: > 0 } piece)
                {
                    content.Append(piece);
                    if (onDelta != null) await onDelta(piece);
                }
                foreach (var tc in delta?["tool_calls"]?.AsArray() ?? [])
                {
                    var i = tc?["index"]?.GetValue<int>() ?? 0;
                    if (tc?["function"]?["name"]?.GetValue<string>() is { Length: > 0 } n) names[i] = n;
                    if (!args.ContainsKey(i)) args[i] = new StringBuilder();
                    if (tc?["function"]?["arguments"]?.GetValue<string>() is { } a) args[i].Append(a);
                }
            }

            var calls = new List<ToolCallRequest>();
            foreach (var (i, name) in names)
            {
                var raw = args.TryGetValue(i, out var sb) && sb.Length > 0 ? sb.ToString() : "{}";
                JsonElement parsed;
                try { parsed = JsonDocument.Parse(raw).RootElement.Clone(); }
                catch (JsonException) { throw new ProviderException($"tool call '{name}' had arguments that are not JSON"); }
                calls.Add(new ToolCallRequest(name, parsed));
            }
            return new ChatResult(content.ToString(), calls, pt, ctok);
        }
    }

    private static JsonObject BuildBody(ChatRequest r, bool omitTemperature)
    {
        var messages = new JsonArray();
        var pendingIds = new Queue<string>();
        var n = 0;
        foreach (var m in r.Messages)
        {
            var o = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
            if (m.ToolCalls is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var c in m.ToolCalls)
                {
                    var id = "call_" + n++;
                    pendingIds.Enqueue(id);
                    arr.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.GetRawText() },
                    });
                }
                o["tool_calls"] = arr;
            }
            if (m.Role == "tool" && pendingIds.Count > 0) o["tool_call_id"] = pendingIds.Dequeue();
            messages.Add(o);
        }

        var body = new JsonObject
        {
            ["model"] = r.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (!omitTemperature) body["temperature"] = 0;
        if (r.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var t in r.Tools)
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone() },
                });
            body["tools"] = tools;
        }
        return body;
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
