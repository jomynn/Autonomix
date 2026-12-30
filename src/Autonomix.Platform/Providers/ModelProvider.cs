using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autonomix.Platform.Providers;

public sealed record ToolCallRequest(string Name, JsonElement Arguments);

public sealed record ChatMessage(
    string Role,
    string Content,
    IReadOnlyList<ToolCallRequest>? ToolCalls = null,
    string? ToolName = null);

public sealed record ToolSpec(string Name, string Description, JsonObject Parameters);

/// <param name="Purpose">Set only by platform features that the Owner allowed to use a cloud provider (see AutonomixOptions.CloudScopes).
/// Agent runs never set it.</param>
/// <param name="LocalOnly">Refuse the call unless every model it could reach, fallbacks included, is local. AllowCloud does not lift it.</param>
public sealed record ChatRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolSpec> Tools,
    string? Purpose = null,
    bool LocalOnly = false);

/// <param name="Provider">Who answered: "ollama", or the name of the configured provider. After a failover this is not the one that was asked.
/// Null when the backend did not say; it is then recorded as unknown, never guessed.</param>
/// <param name="Model">The model that answered, written as an agent's model is ("name" or "@provider/name").</param>
public sealed record ChatResult(string Content, IReadOnlyList<ToolCallRequest> ToolCalls, int? PromptTokens, int? CompletionTokens,
    string? Provider = null, string? Model = null);

public sealed record ProviderStatus(bool Reachable, string? Version, string? Error, IReadOnlyList<LocalModel> Models);

public sealed record LocalModel(string Name, long SizeBytes, bool Remote);

public class ProviderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A provider that needs a key has none: not set in its environment variable, none stored. Nothing is broken; a key is just missing.</summary>
public sealed class NoApiKeyException(string message) : ProviderException(message);

/// <summary>The reply stopped at the output limit. A request/size problem, not an outage, so it never triggers failover.</summary>
public sealed class OutputLimitException(string message) : ProviderException(message);

/// <summary>A model backend. The MVP has one implementation, Ollama on this machine.</summary>
public interface IModelProvider
{
    Task<ProviderStatus> GetStatusAsync(CancellationToken ct);

    /// <summary>Runs one chat turn. <paramref name="onDelta"/> receives text as it streams.</summary>
    Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct);
}
