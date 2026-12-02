using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Autonomix.Platform.Providers;

/// <summary>Gemini generateContent with streaming. The key is sent in the x-goog-api-key header, never in the URL.</summary>
public sealed partial class GeminiProvider(HttpClient http, string baseUrl, string? apiKey) : IChatBackend
{
    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex ModelNamePattern();

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        // The model name becomes part of the URL path, so only plain names are accepted.
        var model = request.Model.StartsWith("models/") ? request.Model[7..] : request.Model;
        if (!ModelNamePattern().IsMatch(model)) throw new ProviderException("model name contains characters that are not allowed");

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/models/{model}:streamGenerateContent?alt=sse")
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new ProviderException("Gemini is not reachable: " + e.Message, e); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new ProviderException($"Gemini returned {(int)resp.StatusCode}: {Trim(await resp.Content.ReadAsStringAsync(ct))}");

            var text = new StringBuilder();
            var calls = new List<ToolCallRequest>();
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
                catch (JsonException e) { throw new ProviderException("Gemini sent an event that is not JSON", e); }

                if (node?["error"] is { } err) throw new ProviderException("Gemini error: " + Trim(err.ToJsonString()));
                if (node?["usageMetadata"] is { } u)
                {
                    pt = u["promptTokenCount"]?.GetValue<int>() ?? pt;
                    ctok = u["candidatesTokenCount"]?.GetValue<int>() ?? ctok;
                }
                var candidate = node?["candidates"]?.AsArray().FirstOrDefault();
                if (candidate?["finishReason"]?.GetValue<string>() == "MAX_TOKENS")
                    throw new OutputLimitException("the reply was cut off at the provider's output limit");
                foreach (var part in candidate?["content"]?["parts"]?.AsArray() ?? [])
                {
                    if (part?["text"]?.GetValue<string>() is { Length: > 0 } piece)
                    {
                        text.Append(piece);
                        if (onDelta != null) await onDelta(piece);
                    }
                    else if (part?["functionCall"] is { } fc && fc["name"]?.GetValue<string>() is { Length: > 0 } name)
                        calls.Add(new ToolCallRequest(name, JsonDocument.Parse(fc["args"]?.ToJsonString() ?? "{}").RootElement.Clone()));
                }
            }
            return new ChatResult(text.ToString(), calls, pt, ctok);
        }
    }

    internal static JsonObject BuildBody(ChatRequest r)
    {
        var system = new StringBuilder();
        var contents = new JsonArray();
        JsonArray? pendingResults = null;

        void FlushResults()
        {
            if (pendingResults == null) return;
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = pendingResults });
            pendingResults = null;
        }

        foreach (var m in r.Messages)
        {
            if (m.Role == "system") { if (system.Length > 0) system.Append("\n\n"); system.Append(m.Content); continue; }
            if (m.Role == "tool")
            {
                pendingResults ??= new JsonArray();
                pendingResults.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject { ["name"] = m.ToolName ?? "tool", ["response"] = new JsonObject { ["content"] = m.Content } },
                });
                continue;
            }
            FlushResults();
            var parts = new JsonArray();
            if (m.Content.Length > 0) parts.Add(new JsonObject { ["text"] = m.Content });
            if (m.Role == "assistant")
                foreach (var c in m.ToolCalls ?? [])
                    parts.Add(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = c.Name, ["args"] = JsonNode.Parse(c.Arguments.GetRawText()) } });
            if (parts.Count == 0) parts.Add(new JsonObject { ["text"] = "(no content)" });
            contents.Add(new JsonObject { ["role"] = m.Role == "assistant" ? "model" : "user", ["parts"] = parts });
        }
        FlushResults();

        var body = new JsonObject { ["contents"] = contents, ["generationConfig"] = new JsonObject { ["temperature"] = 0 } };
        if (system.Length > 0) body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system.ToString() }) };
        if (r.Tools.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var t in r.Tools)
                decls.Add(new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = Sanitise(t.Parameters.DeepClone()) });
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = decls });
        }
        return body;
    }

    /// <summary>Gemini accepts an OpenAPI subset of JSON Schema: drop the keywords it rejects.</summary>
    internal static JsonNode Sanitise(JsonNode n)
    {
        if (n is JsonObject o)
        {
            o.Remove("additionalProperties");
            o.Remove("$schema");
            foreach (var (_, v) in o.ToList()) if (v != null) Sanitise(v);
        }
        else if (n is JsonArray a) foreach (var v in a) if (v != null) Sanitise(v);
        return n;
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
