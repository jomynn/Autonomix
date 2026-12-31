using System.Text.Json;
using Autonomix.Platform.Providers;

namespace Autonomix.Tests.Support;

/// <summary>Scripted model: each call to ChatAsync runs the next step. The last step repeats.</summary>
public sealed class FakeProvider : IModelProvider
{
    private readonly List<Func<ChatRequest, CancellationToken, Task<ChatResult>>> _steps = new();
    private int _i;
    public const string Name = "fake";
    public List<ChatRequest> Requests { get; } = new();

    public FakeProvider Say(string text) => Step((_, _) => Task.FromResult(new ChatResult(text, [], 1, 1)));

    public FakeProvider Call(string tool, object args, string content = "") =>
        Step((_, _) => Task.FromResult(new ChatResult(content,
            [new ToolCallRequest(tool, JsonSerializer.SerializeToElement(args))], 1, 1)));

    public FakeProvider Block() => Step(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; });

    public FakeProvider Step(Func<ChatRequest, CancellationToken, Task<ChatResult>> f) { _steps.Add(f); return this; }

    public Task<ProviderStatus> GetStatusAsync(CancellationToken ct) =>
        Task.FromResult(new ProviderStatus(true, "fake", null, [new LocalModel("fake", 0, false)]));

    public async Task<ChatResult> ChatAsync(ChatRequest request, Func<string, Task>? onDelta, CancellationToken ct)
    {
        Requests.Add(request);
        var step = _steps[Math.Min(_i++, _steps.Count - 1)];
        var r = await step(request, ct);
        if (onDelta != null && r.Content.Length > 0) await onDelta(r.Content);
        return r.Provider == null ? r with { Provider = Name, Model = request.Model } : r;
    }
}
