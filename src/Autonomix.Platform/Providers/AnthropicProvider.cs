using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autonomix.Platform.Providers;

/// <summary>Anthropic Messages API with streaming. The key is sent in the x-api-key header, never in the URL.</summary>
public sealed class AnthropicProvider(HttpClient http, string baseUrl, string? apiKey, int maxTokens = AnthropicProvider.DefaultMaxTokens) : IChatBackend
{
    public const string ApiVersion = "2023-06-01";
    /// <summary>4096 fits every Claude model; raise MaxOutputTokens per provider for models that allow more.</summary>
    public const int DefaultMaxTokens = 4096;

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/v1/messages")
        {
            Content = new StringContent(BuildBody(request, maxTokens).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.TryAddWithoutValidation("x-api-key", apiKey);

        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new ProviderException("Anthropic is not reachable: " + e.Message, e); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException($"Anthropic returned {(int)resp.StatusCode}: {Trim(await resp.Content.ReadAsStringAsync(ct))}");

            var text = new StringBuilder();
            var blocks = new SortedDictionary<int, (string Id, string Name, StringBuilder Json)>();
            int? pt = null, ctok = null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:")) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(data); }
                catch (JsonException e) { throw new ProviderException("Anthropic sent an event that is not JSON", e); }

                switch (node?["type"]?.GetValue<string>())
                {
                    case "error":
                        throw new ProviderException("Anthropic error: " + Trim(node["error"]?.ToJsonString() ?? data));
                    case "message_start":
                        pt = node["message"]?["usage"]?["input_tokens"]?.GetValue<int>();
                        break;
                    case "message_delta":
                        ctok = node["usage"]?["output_tokens"]?.GetValue<int>() ?? ctok;
                        if (node["delta"]?["stop_reason"]?.GetValue<string>() == "max_tokens")
                            throw new OutputLimitException($"the reply was cut off at the output limit ({maxTokens} tokens); raise MaxOutputTokens for this provider or ask for a shorter answer");
                        break;
                    case "content_block_start":
                        if (node["content_block"] is { } cb && cb["type"]?.GetValue<string>() == "tool_use")
                            blocks[node["index"]?.GetValue<int>() ?? 0] = (cb["id"]?.GetValue<string>() ?? "", cb["name"]?.GetValue<string>() ?? "", new StringBuilder());
                        break;
                    case "content_block_delta":
                        var d = node["delta"];
                        var idx = node["index"]?.GetValue<int>() ?? 0;
                        if (d?["type"]?.GetValue<string>() == "text_delta" && d["text"]?.GetValue<string>() is { Length: > 0 } piece)
                        {
                            text.Append(piece);
                            if (onDelta != null) await onDelta(piece);
                        }
                        else if (d?["type"]?.GetValue<string>() == "input_json_delta" && blocks.TryGetValue(idx, out var b))
                            b.Json.Append(d["partial_json"]?.GetValue<string>() ?? "");
                        break;
                }
            }

            var calls = new List<ToolCallRequest>();
            foreach (var (_, b) in blocks)
            {
                if (b.Name.Length == 0) continue;
                var raw = b.Json.Length > 0 ? b.Json.ToString() : "{}";
                try { calls.Add(new ToolCallRequest(b.Name, JsonDocument.Parse(raw).RootElement.Clone())); }
                catch (JsonException) { throw new ProviderException($"tool call '{b.Name}' had arguments that are not JSON"); }
            }
            return new ChatResult(text.ToString(), calls, pt, ctok);
        }
    }

    internal static JsonObject BuildBody(ChatRequest r, int maxTokens = DefaultMaxTokens)
    {
        var system = new StringBuilder();
        var messages = new JsonArray();
        var ids = new Queue<string>();
        var n = 0;
        JsonArray? pendingResults = null;

        void FlushResults()
        {
            if (pendingResults == null) return;
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = pendingResults });
            pendingResults = null;
        }

        foreach (var m in r.Messages)
        {
            if (m.Role == "system") { if (system.Length > 0) system.Append("\n\n"); system.Append(m.Content); continue; }
            if (m.Role == "tool")
            {
                // All results for one assistant turn go into a single user message, in order.
                pendingResults ??= new JsonArray();
                pendingResults.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = ids.Count > 0 ? ids.Dequeue() : "unknown",
                    ["content"] = m.Content,
                });
                continue;
            }
            FlushResults();
            if (m.Role == "assistant")
            {
                var blocks = new JsonArray();
                if (m.Content.Length > 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
                foreach (var c in m.ToolCalls ?? [])
                {
                    var id = "toolu_" + n++;
                    ids.Enqueue(id);
                    blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = c.Name, ["input"] = JsonNode.Parse(c.Arguments.GetRawText()) });
                }
                if (blocks.Count == 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "(no content)" });
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
            else messages.Add(new JsonObject { ["role"] = "user", ["content"] = m.Content });
        }
        FlushResults();

        var body = new JsonObject
        {
            ["model"] = r.Model, ["max_tokens"] = maxTokens, ["temperature"] = 0, ["stream"] = true, ["messages"] = messages,
        };
        if (system.Length > 0) body["system"] = system.ToString();
        if (r.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var t in r.Tools)
                tools.Add(new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.Parameters.DeepClone() });
            body["tools"] = tools;
        }
        return body;
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
