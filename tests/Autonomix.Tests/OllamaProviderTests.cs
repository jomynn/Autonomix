using System.Net;
using System.Text;
using Autonomix.Platform.Config;
using Autonomix.Platform.Providers;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

public class OllamaProviderTests
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Content != null) Bodies.Add(await r.Content.ReadAsStringAsync(ct));
            return f(r);
        }
    }

    private static OllamaProvider Make(Stub s, string url = "http://127.0.0.1:11434") =>
        new(new HttpClient(s), Options.Create(new AutonomixOptions { Ollama = { BaseUrl = url } }));

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson") };

    [Fact]
    public async Task Streams_text_and_collects_native_tool_calls()
    {
        var stub = new Stub(_ => Ok(
            "{\"message\":{\"role\":\"assistant\",\"content\":\"Hel\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"lo\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}}]},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"\"},\"done\":true,\"prompt_eval_count\":11,\"eval_count\":7}\n"));
        var p = Make(stub);
        var seen = new List<string>();
        var r = await p.ChatAsync(new ChatRequest("qwen2.5:7b", [new("user", "hi")], []), s => { seen.Add(s); return Task.CompletedTask; }, default);
        Assert.Equal("Hello", r.Content);
        Assert.Equal(new[] { "Hel", "lo" }, seen);
        Assert.Equal("read_file", Assert.Single(r.ToolCalls).Name);
        Assert.Equal("a.txt", r.ToolCalls[0].Arguments.GetProperty("path").GetString());
        Assert.Equal(11, r.PromptTokens);
        Assert.Contains("\"num_ctx\":8192", stub.Bodies[0]);
    }

    [Fact]
    public async Task String_arguments_are_parsed_into_objects()
    {
        var stub = new Stub(_ => Ok("{\"message\":{\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"x\",\"arguments\":\"{\\\"k\\\":1}\"}}]},\"done\":true}\n"));
        var r = await Make(stub).ChatAsync(new ChatRequest("m", [new("user", "hi")], []), null, default);
        Assert.Equal(1, r.ToolCalls[0].Arguments.GetProperty("k").GetInt32());
    }

    [Fact]
    public async Task Cloud_model_is_refused_before_any_request()
    {
        var stub = new Stub(_ => Ok("{}"));
        await Assert.ThrowsAsync<ProviderException>(() => Make(stub).ChatAsync(new ChatRequest("glm-5.2:cloud", [new("user", "hi")], []), null, default));
        Assert.Empty(stub.Bodies);
    }

    [Theory]
    [InlineData("http://example.com:11434")]
    [InlineData("http://10.0.0.5:11434")]
    [InlineData("https://api.openai.com")]
    public void Non_loopback_address_is_refused(string url) =>
        Assert.Throws<InvalidOperationException>(() => Make(new Stub(_ => Ok("{}")), url));

    [Theory]
    [InlineData("http://127.0.0.1:11434")]
    [InlineData("http://localhost:11434")]
    [InlineData("http://[::1]:11434")]
    public void Loopback_addresses_are_accepted(string url) => Make(new Stub(_ => Ok("{}")), url);

    [Fact]
    public async Task Server_error_becomes_a_provider_exception()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") });
        var e = await Assert.ThrowsAsync<ProviderException>(() => Make(stub).ChatAsync(new ChatRequest("m", [new("user", "hi")], []), null, default));
        Assert.Contains("500", e.Message);
    }

    [Fact]
    public async Task Models_served_remotely_are_flagged()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/api/version" ? Ok("{\"version\":\"0.1\"}")
            : Ok("{\"models\":[{\"name\":\"qwen2.5:7b\",\"size\":5},{\"name\":\"big:latest\",\"size\":0,\"remote_host\":\"https://x\"}]}"));
        var s = await Make(stub).GetStatusAsync(default);
        Assert.True(s.Reachable);
        Assert.False(s.Models.Single(m => m.Name == "qwen2.5:7b").Remote);
        Assert.True(s.Models.Single(m => m.Name == "big:latest").Remote);
    }
}
