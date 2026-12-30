using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Providers;

/// <summary>
/// The IModelProvider the rest of the platform sees. Plain model names go to Ollama; "@name/model" goes to a
/// configured provider after <see cref="ProviderPolicy"/> approves it. Every call to a cloud provider is recorded
/// in the evidence log (provider, model, message and tool counts; never message content or keys).
/// </summary>
public sealed class ProviderRouter(OllamaProvider ollama, IHttpClientFactory http, IOptions<AutonomixOptions> opts, EvidenceService evidence, IProviderKeyStore? keys = null) : IModelProvider
{
    /// <summary>The name recorded for the built-in Ollama, whose models are written without a provider.</summary>
    public const string BuiltIn = "ollama";

    /// <summary>
    /// Status of the default model's provider. When the default is "@name/model" (as in the Docker setup), the built-in Ollama
    /// address is not used, so it is not what should be reported. Cloud providers are never contacted for a status check.
    /// </summary>
    public async Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
    {
        ModelRef d;
        try { d = ModelRef.Parse(opts.Value.Ollama.DefaultModel); } catch (ProviderException e) { return new ProviderStatus(false, null, e.Message, []); }
        if (d.Provider == null) return await ollama.GetStatusAsync(ct);

        ProviderConfig cfg;
        try { cfg = ProviderPolicy.Resolve(opts.Value, d.Provider, model: d.Model); }
        catch (ProviderException e) { return new ProviderStatus(false, null, e.Message, []); }
        if (cfg.Cloud || cfg.Kind != "openai") return new ProviderStatus(true, $"{cfg.Name} ({cfg.Kind}, not probed)", null, []);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            string? key;
            try { key = KeyFor(cfg, keys); }
            catch (ProviderException e) { return new ProviderStatus(false, null, e.Message, []); }
            using var req = new HttpRequestMessage(HttpMethod.Get, ProviderPolicy.EffectiveBaseUrl(cfg).TrimEnd('/') + "/models");
            if (key != null) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            using var resp = await http.CreateClient("provider").SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return new ProviderStatus(false, null, $"provider '{cfg.Name}' answered {(int)resp.StatusCode} to the model list request", []);
            var ids = ModelList.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            // Names carry the provider prefix, so a model picked from this list routes back to the same provider.
            return ids == null
                ? new ProviderStatus(false, null, $"provider '{cfg.Name}' did not return a model list", [])
                : new ProviderStatus(true, cfg.Name, null, ids.Select(i => new LocalModel($"@{cfg.Name}/{i}", 0, OllamaGuard.LooksRemote(i))).ToList());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return new ProviderStatus(false, null, $"provider '{cfg.Name}' is not reachable: {e.Message}", []);
        }
    }

    /// <summary>
    /// The key a call to this provider sends, or null for none. Chat calls, the status check and the Settings page all use this one
    /// rule. The environment variable wins, then a key stored in Governance → Access. A stored key is always used: if it cannot be read,
    /// the call stops with the reason (the Owner stored it because the server needs it; remove it to go without a key). A provider
    /// with nothing stored and no environment variable named goes out without a key.
    /// </summary>
    public static string? KeyFor(ProviderConfig cfg, IProviderKeyStore? keys)
    {
        var key = cfg.ApiKeyEnv.Length > 0 ? Environment.GetEnvironmentVariable(cfg.ApiKeyEnv) : null;
        if (!string.IsNullOrEmpty(key)) return key;
        key = keys?.Get(cfg.Name);
        if (!string.IsNullOrEmpty(key)) return key;
        if (cfg.ApiKeyEnv.Length > 0)
            throw new NoApiKeyException($"no API key for provider '{cfg.Name}': set the environment variable {cfg.ApiKeyEnv} or add a key in {ProviderKeyStoreException.Page}");
        return null;
    }

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        // Checked for the whole chain before anything is sent, so a local model that is down cannot end in a cloud call.
        if (request.LocalOnly && ProviderPolicy.WhyNotLocal(opts.Value, request.Model) is { } why)
            throw new ProviderException($"only a local model may be used here, and '{request.Model}' is not one: {why}");
        return await ChatAsync(request, onDelta, ct, depth: 0);
    }

    private async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct, int depth)
    {
        var r = ModelRef.Parse(request.Model);
        if (r.Provider == null) return (await ollama.ChatAsync(request, onDelta, ct)) with { Provider = BuiltIn, Model = r.Model };
        var cfg0 = ProviderPolicy.Resolve(opts.Value, r.Provider, model: r.Model, purpose: request.Purpose);
        // Fail over only if nothing has been streamed yet: otherwise the viewer would see the start of one model's
        // answer followed by a second model's answer.
        var streamed = false;
        Func<string, Task>? tracked = onDelta == null ? null : piece => { streamed = true; return onDelta(piece); };
        try { return await CallAsync(request, r, tracked, ct); }
        catch (ProviderException e) when (e is not OutputLimitException && cfg0.Fallback.Length > 0 && depth < 2 && !streamed && !ct.IsCancellationRequested)
        {
            await evidence.AppendAsync(EvidenceKind.Observed, "provider.failover", null, new { from = cfg0.Name, to = cfg0.Fallback }, ct);
            return await ChatAsync(request with { Model = cfg0.Fallback }, onDelta, ct, depth + 1);
        }
    }

    private async Task<ChatResult> CallAsync(ChatRequest request, ModelRef r, Func<string, Task>? onDelta, CancellationToken ct)
    {

        var cfg = ProviderPolicy.Resolve(opts.Value, r.Provider!, model: r.Model, purpose: request.Purpose);
        var key = KeyFor(cfg, keys);

        if (cfg.Cloud)
            await evidence.AppendAsync(EvidenceKind.Executed, "provider.cloud_call", null,
                new { provider = cfg.Name, kind = cfg.Kind, model = r.Model, purpose = request.Purpose ?? "agent", messages = request.Messages.Count, tools = request.Tools.Count }, ct);

        var client = http.CreateClient("provider");
        client.Timeout = Timeout.InfiniteTimeSpan;
        var baseUrl = ProviderPolicy.EffectiveBaseUrl(cfg);
        IChatBackend inner = cfg.Kind switch
        {
            "anthropic" => new AnthropicProvider(client, baseUrl, key, cfg.MaxOutputTokens),
            "gemini" => new GeminiProvider(client, baseUrl, key),
            _ => new OpenAiCompatibleProvider(client, baseUrl, key, cfg.OmitTemperature),
        };
        try
        {
            try { return (await inner.ChatAsync(request with { Model = r.Model }, onDelta, ct)) with { Provider = cfg.Name, Model = $"@{cfg.Name}/{r.Model}" }; }
            // A connection that drops while the reply is streaming surfaces from the read loop, not from SendAsync.
            // Turning it into a ProviderException lets failover and key scrubbing handle it like any other provider failure.
            catch (Exception e) when (e is IOException or HttpRequestException && !ct.IsCancellationRequested)
            {
                throw new ProviderException("the connection to the provider failed while reading the reply: " + e.Message, e);
            }
        }
        catch (ProviderException e) when (key != null && (e.Message.Contains(key, StringComparison.Ordinal) || e.InnerException?.Message.Contains(key, StringComparison.Ordinal) == true))
        {
            // A vendor can echo the key in an error body. The exception text ends up in task errors and logs, so remove it here.
            var clean = e.Message.Replace(key, "[REDACTED]", StringComparison.Ordinal);
            throw e is OutputLimitException ? new OutputLimitException(clean) : new ProviderException(clean);
        }
    }
}
