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
public sealed class ProviderRouter(OllamaProvider ollama, IHttpClientFactory http, IOptions<AutonomixOptions> opts, EvidenceService evidence) : IModelProvider
{
    public Task<ProviderStatus> GetStatusAsync(CancellationToken ct) => ollama.GetStatusAsync(ct);

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        return await ChatAsync(request, onDelta, ct, depth: 0);
    }

    private async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct, int depth)
    {
        var r = ModelRef.Parse(request.Model);
        if (r.Provider == null) return await ollama.ChatAsync(request, onDelta, ct);
        var cfg0 = ProviderPolicy.Resolve(opts.Value, r.Provider, model: r.Model);
        try { return await CallAsync(request, r, onDelta, ct); }
        catch (ProviderException) when (cfg0.Fallback.Length > 0 && depth < 2 && !ct.IsCancellationRequested)
        {
            await evidence.AppendAsync(EvidenceKind.Observed, "provider.failover", null, new { from = cfg0.Name, to = cfg0.Fallback }, ct);
            return await ChatAsync(request with { Model = cfg0.Fallback }, onDelta, ct, depth + 1);
        }
    }

    private async Task<ChatResult> CallAsync(ChatRequest request, ModelRef r, Func<string, Task>? onDelta, CancellationToken ct)
    {

        var cfg = ProviderPolicy.Resolve(opts.Value, r.Provider!, model: r.Model);
        string? key = null;
        if (!string.IsNullOrEmpty(cfg.ApiKeyEnv))
        {
            key = Environment.GetEnvironmentVariable(cfg.ApiKeyEnv);
            if (string.IsNullOrEmpty(key)) throw new ProviderException($"environment variable {cfg.ApiKeyEnv} for provider '{cfg.Name}' is not set");
        }

        if (cfg.Cloud)
            await evidence.AppendAsync(EvidenceKind.Executed, "provider.cloud_call", null,
                new { provider = cfg.Name, kind = cfg.Kind, model = r.Model, messages = request.Messages.Count, tools = request.Tools.Count }, ct);

        var client = http.CreateClient("provider");
        client.Timeout = Timeout.InfiniteTimeSpan;
        var baseUrl = ProviderPolicy.EffectiveBaseUrl(cfg);
        IChatBackend inner = cfg.Kind switch
        {
            "anthropic" => new AnthropicProvider(client, baseUrl, key),
            "gemini" => new GeminiProvider(client, baseUrl, key),
            _ => new OpenAiCompatibleProvider(client, baseUrl, key),
        };
        try { return await inner.ChatAsync(request with { Model = r.Model }, onDelta, ct); }
        catch (ProviderException e) when (key != null && (e.Message.Contains(key, StringComparison.Ordinal) || e.InnerException?.Message.Contains(key, StringComparison.Ordinal) == true))
        {
            // A vendor can echo the key in an error body. The exception text ends up in task errors and logs, so remove it here.
            throw new ProviderException(e.Message.Replace(key, "[REDACTED]", StringComparison.Ordinal));
        }
    }
}
