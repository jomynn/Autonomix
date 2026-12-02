namespace Autonomix.Platform.Providers;

/// <summary>One wire protocol (OpenAI-style, Anthropic, Gemini). Chosen by the provider's Kind after the policy has approved the call.</summary>
public interface IChatBackend
{
    Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct);
}
