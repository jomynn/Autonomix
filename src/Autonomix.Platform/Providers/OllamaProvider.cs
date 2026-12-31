using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.Config;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Providers;

/// <summary>
/// Ollama over HTTP on this machine. Cloud-served models are refused: the server marks them with a remote host,
/// and names ending in ":cloud" are refused before any request is made.
/// </summary>
public sealed class OllamaProvider : IModelProvider
{
    private readonly HttpClient _http;
    private readonly OllamaOptions _opts;

    public OllamaProvider(HttpClient http, IOptions<AutonomixOptions> opts)
    {
        _opts = opts.Value.Ollama;
        OllamaGuard.RequireLoopback(_opts.BaseUrl);
        _http = http;
        _http.BaseAddress = new Uri(_opts.BaseUrl);
        _http.Timeout = Timeout.InfiniteTimeSpan; // every call is bounded by its own token
    }

    public async Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var version = JsonNode.Parse(await _http.GetStringAsync("/api/version", cts.Token))?["version"]?.GetValue<string>();
            var models = await ListModelsAsync(cts.Token);
            return new ProviderStatus(true, version, null, models);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new ProviderStatus(false, null, e.Message, []);
        }
    }

    public async Task<List<LocalModel>> ListModelsAsync(CancellationToken ct)
    {
        var tags = JsonNode.Parse(await _http.GetStringAsync("/api/tags", ct));
        var list = new List<LocalModel>();
        foreach (var m in tags?["models"]?.AsArray() ?? [])
        {
            var name = m?["name"]?.GetValue<string>() ?? "";
            var remote = m?["remote_host"] != null || m?["remote_model"] != null || OllamaGuard.LooksRemote(name);
            list.Add(new LocalModel(name, m?["size"]?.GetValue<long>() ?? 0, remote));
        }
        return list;
    }

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        if (OllamaGuard.LooksRemote(request.Model))
            throw new ProviderException($"model '{request.Model}' is cloud-hosted; only local models are allowed");

        var body = BuildBody(request);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new ProviderException("Ollama is not reachable: " + e.Message, e); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                throw new ProviderException($"Ollama returned {(int)resp.StatusCode}: {Trim(text)}");
            }

            var content = new StringBuilder();
            var calls = new List<ToolCallRequest>();
            int? pt = null, ct2 = null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException e) { throw new ProviderException("Ollama sent a line that is not JSON", e); }

                if (node?["error"]?.GetValue<string>() is { } err) throw new ProviderException("Ollama error: " + Trim(err));

                // Ollama can serve a remote model under any local name; the reply then says where it came from.
                if (node?["remote_host"] is JsonValue remote && remote.TryGetValue<string>(out var at) && at.Length > 0)
                    throw new ProviderException($"model '{request.Model}' was answered by a remote host, not by this machine; only local models are allowed");

                var msg = node?["message"];
                if (msg?["content"]?.GetValue<string>() is { Length: > 0 } piece)
                {
                    content.Append(piece);
                    if (onDelta != null) await onDelta(piece);
                }
                foreach (var tc in msg?["tool_calls"]?.AsArray() ?? [])
                {
                    var fn = tc?["function"];
                    var name = fn?["name"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(name)) continue;
                    calls.Add(new ToolCallRequest(name, NormaliseArgs(fn?["arguments"])));
                }
                if (node?["done"]?.GetValue<bool>() == true)
                {
                    pt = node["prompt_eval_count"]?.GetValue<int>();
                    ct2 = node["eval_count"]?.GetValue<int>();
                }
            }
            return new ChatResult(content.ToString(), calls, pt, ct2);
        }
    }

    private JsonObject BuildBody(ChatRequest r)
    {
        var messages = new JsonArray();
        foreach (var m in r.Messages)
        {
            var o = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
            if (m.ToolCalls is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var c in m.ToolCalls)
                    arr.Add(new JsonObject { ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = JsonNode.Parse(c.Arguments.GetRawText()) } });
                o["tool_calls"] = arr;
            }
            if (m.Role == "tool" && m.ToolName != null) o["tool_name"] = m.ToolName;
            messages.Add(o);
        }

        var body = new JsonObject
        {
            ["model"] = r.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["keep_alive"] = _opts.KeepAlive,
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_ctx"] = _opts.NumCtx },
        };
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

    /// <summary>Some models return arguments as a JSON string instead of an object.</summary>
    private static JsonElement NormaliseArgs(JsonNode? args)
    {
        if (args is JsonValue v && v.TryGetValue<string>(out var s))
        {
            try { return JsonDocument.Parse(s).RootElement.Clone(); } catch (JsonException) { }
        }
        var raw = args?.ToJsonString() ?? "{}";
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
