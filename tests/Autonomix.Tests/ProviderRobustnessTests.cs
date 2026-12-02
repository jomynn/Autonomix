using System.Net;
using System.Text;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

public class ProviderRobustnessTests
{
    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> f) : IHttpClientFactory
    {
        private sealed class H(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
        }
        public HttpClient CreateClient(string name) => new(new H(f));
    }

    /// <summary>Serves some bytes, then fails like a dropped connection.</summary>
    private sealed class BreakingStream(string head) : Stream
    {
        private readonly byte[] _head = Encoding.UTF8.GetBytes(head);
        private int _pos;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _head.Length) throw new IOException("connection reset by peer");
            var n = Math.Min(count, _head.Length - _pos);
            Array.Copy(_head, _pos, buffer, offset, n); _pos += n; return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Ok(string sse) => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Breaking(string head) => new(HttpStatusCode.OK) { Content = new StreamContent(new BreakingStream(head)) };
    private static string Text(string t) => $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{t}\"}}}}]}}\n\n";

    private static (TestHost, ProviderRouter) Router(Func<HttpRequestMessage, HttpResponseMessage> f)
    {
        var h = new TestHost();
        var o = new AutonomixOptions
        {
            Providers =
            {
                new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@b/m" },
                new ProviderConfig { Name = "b", BaseUrl = "http://127.0.0.1:2/v1" },
            },
        };
        return (h, new ProviderRouter(null!, new Factory(f), Options.Create(o), h.Get<EvidenceService>()));
    }

    [Fact]
    public async Task No_failover_once_text_has_been_streamed_so_two_answers_are_never_glued_together()
    {
        var (h, r) = Router(rq => rq.RequestUri!.Port == 1 ? Ok(Text("Here is the summa") + "data: {\"error\":{\"message\":\"boom\"}}\n\n") : Ok(Text("SECOND")));
        using var _h = h;
        var seen = new StringBuilder();
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(new ChatRequest("@a/m", [new("user", "x")], []), s => { seen.Append(s); return Task.CompletedTask; }, default));
        Assert.Equal("Here is the summa", seen.ToString());
    }

    [Fact]
    public async Task Failover_still_happens_when_nothing_was_streamed()
    {
        var (h, r) = Router(rq => rq.RequestUri!.Port == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") } : Ok(Text("ok")));
        using var _h = h;
        var seen = new StringBuilder();
        var res = await r.ChatAsync(new ChatRequest("@a/m", [new("user", "x")], []), s => { seen.Append(s); return Task.CompletedTask; }, default);
        Assert.Equal("ok", res.Content);
        Assert.Equal("ok", seen.ToString());
    }

    [Fact]
    public async Task A_connection_dropped_mid_stream_becomes_a_provider_error_and_can_fail_over()
    {
        var (h, r) = Router(rq => rq.RequestUri!.Port == 1 ? Breaking(": keep-alive\n\n") : Ok(Text("ok")));
        using var _h = h;
        Assert.Equal("ok", (await r.ChatAsync(new ChatRequest("@a/m", [new("user", "x")], []), null, default)).Content);
    }

    [Fact]
    public async Task A_connection_dropped_mid_stream_without_fallback_is_a_provider_exception_not_a_raw_io_error()
    {
        var h = new TestHost();
        using var _h = h;
        var o = new AutonomixOptions { Providers = { new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1" } } };
        var r = new ProviderRouter(null!, new Factory(_ => Breaking(Text("par"))), Options.Create(o), h.Get<EvidenceService>());
        var e = await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(new ChatRequest("@a/m", [new("user", "x")], []), null, default));
        Assert.Contains("connection", e.Message);
    }

    [Fact]
    public async Task Anthropic_reply_cut_at_max_tokens_is_reported_as_such()
    {
        var sse =
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"write_file\"}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"path\\\":\\\"a\"}}\n\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"max_tokens\"},\"usage\":{\"output_tokens\":100}}\n\n";
        var p = new AnthropicProvider(new HttpClient(new FactoryHandler(_ => Ok(sse))), "https://api.anthropic.com", "k", maxTokens: 100);
        var e = await Assert.ThrowsAsync<OutputLimitException>(() => p.ChatAsync(new ChatRequest("m", [new("user", "x")], []), null, default));
        Assert.Contains("output limit (100 tokens)", e.Message);
    }

    [Fact]
    public async Task Anthropic_output_limit_is_configurable()
    {
        string? sent = null;
        var p = new AnthropicProvider(new HttpClient(new FactoryHandler(r => { sent = r.Content!.ReadAsStringAsync().Result; return Ok("data: {\"type\":\"message_stop\"}\n\n"); })),
            "https://api.anthropic.com", "k", maxTokens: 123);
        await p.ChatAsync(new ChatRequest("m", [new("user", "x")], []), null, default);
        Assert.Equal(123, System.Text.Json.Nodes.JsonNode.Parse(sent!)!["max_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task OpenAi_and_Gemini_replies_cut_at_the_limit_are_reported()
    {
        var oa = new OpenAiCompatibleProvider(new HttpClient(new FactoryHandler(_ => Ok("data: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":\"length\"}]}\n\n"))), "http://127.0.0.1:1/v1", null);
        await Assert.ThrowsAsync<OutputLimitException>(() => oa.ChatAsync(new ChatRequest("m", [new("user", "x")], []), null, default));
        var ge = new GeminiProvider(new HttpClient(new FactoryHandler(_ => Ok("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"x\"}]},\"finishReason\":\"MAX_TOKENS\"}]}\n\n"))), "https://g.example/v1beta", "k");
        await Assert.ThrowsAsync<OutputLimitException>(() => ge.ChatAsync(new ChatRequest("g", [new("user", "x")], []), null, default));
    }

    [Fact]
    public async Task Status_reports_the_default_models_provider_and_never_contacts_a_cloud_provider()
    {
        var calls = new List<string>();
        var h = new TestHost();
        using var _h = h;
        var o = new AutonomixOptions
        {
            Ollama = { DefaultModel = "@lm/qwen" },
            Providers =
            {
                new ProviderConfig { Name = "lm", BaseUrl = "http://127.0.0.1:1/v1" },
                new ProviderConfig { Name = "oa", BaseUrl = "https://api.example.com/v1", Cloud = true },
            },
        };
        var r = new ProviderRouter(null!, new Factory(rq => { calls.Add(rq.RequestUri!.ToString()); return Ok("{\"data\":[{\"id\":\"qwen\"}]}"); }),
            Options.Create(o), h.Get<EvidenceService>());

        var st = await r.GetStatusAsync(default);
        Assert.True(st.Reachable);
        Assert.Equal("@lm/qwen", Assert.Single(st.Models).Name);          // routes back to the same provider when picked
        Assert.Equal("http://127.0.0.1:1/v1/models", Assert.Single(calls));

        o.AllowCloud = true; o.Ollama.DefaultModel = "@oa/gpt";
        calls.Clear();
        Assert.True((await r.GetStatusAsync(default)).Reachable);
        Assert.Empty(calls);                                       // cloud is never probed

        o.Ollama.DefaultModel = "@missing/x";
        Assert.False((await r.GetStatusAsync(default)).Reachable);
    }

    [Fact]
    public async Task Status_probe_sends_the_providers_key()
    {
        Environment.SetEnvironmentVariable("AX_STATUS_KEY", "status-key-1");
        string? auth = null;
        var h = new TestHost();
        using var _h = h;
        var o = new AutonomixOptions { Ollama = { DefaultModel = "@vllm/llama" }, Providers = { new ProviderConfig { Name = "vllm", BaseUrl = "http://127.0.0.1:1/v1", ApiKeyEnv = "AX_STATUS_KEY" } } };
        var r = new ProviderRouter(null!, new Factory(rq => { auth = rq.Headers.Authorization?.ToString(); return auth == "Bearer status-key-1" ? Ok("{\"data\":[]}") : new HttpResponseMessage(HttpStatusCode.Unauthorized); }),
            Options.Create(o), h.Get<EvidenceService>());
        Assert.True((await r.GetStatusAsync(default)).Reachable);
        Assert.Equal("Bearer status-key-1", auth);
    }

    [Fact]
    public async Task A_reply_cut_at_the_output_limit_does_not_fail_over()
    {
        var calls = 0;
        var h = new TestHost();
        using var _h = h;
        var o = new AutonomixOptions
        {
            Providers =
            {
                new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@b/m" },
                new ProviderConfig { Name = "b", BaseUrl = "http://127.0.0.1:2/v1" },
            },
        };
        var r = new ProviderRouter(null!, new Factory(rq =>
        {
            calls++;
            return Ok("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"pa\"}}]},\"finish_reason\":\"length\"}]}\n\n");
        }), Options.Create(o), h.Get<EvidenceService>());
        await Assert.ThrowsAsync<OutputLimitException>(() => r.ChatAsync(new ChatRequest("@a/m", [new("user", "x")], []), null, default));
        Assert.Equal(1, calls);
        var ev = await h.Get<EvidenceService>().ListAsync(null, 100);
        Assert.DoesNotContain(ev, e => e.Type == "provider.failover");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Anthropic_output_limit_must_be_positive(int limit)
    {
        var o = new AutonomixOptions { AllowCloud = true, Providers = { new ProviderConfig { Name = "c", Kind = "anthropic", Cloud = true, MaxOutputTokens = limit } } };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "c"));
    }

    [Fact]
    public void Anthropic_output_limit_defaults_to_4096_which_fits_every_claude_model() =>
        Assert.Equal(4096, new ProviderConfig().MaxOutputTokens);

    private sealed class FactoryHandler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
    }
}

public class DetectParsingTests
{
    [Theory]
    [InlineData("{\"data\":[{\"id\":\"a\"},{\"id\":\"b\"}]}", "a,b")]
    [InlineData("{\"data\":[]}", "")]
    [InlineData("{\"data\":[{\"id\":5},{\"id\":\"ok\"},{\"x\":1},\"str\",null]}", "ok")]   // odd entries are skipped
    public void Reads_model_ids(string json, string expected) =>
        Assert.Equal(expected, string.Join(",", Autonomix.Api.Endpoints.ParseModelList(json)!));

    [Theory]
    [InlineData("{\"data\":{\"items\":[]}}")]    // data is not an array
    [InlineData("[1,2,3]")]
    [InlineData("<html>not json</html>")]
    [InlineData("\"just a string\"")]
    [InlineData("")]
    public void Anything_else_is_not_a_model_server(string text) => Assert.Null(Autonomix.Api.Endpoints.ParseModelList(text));
}
