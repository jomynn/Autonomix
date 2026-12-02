using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.Config;
using Autonomix.Platform.Providers;

namespace Autonomix.Tests;

// These run against stubbed servers only. They prove how requests are built and replies parsed, not that the live services accept them.
public class CloudProviderTests
{
    private sealed class Stub(string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string? Sent;
        public Dictionary<string, string> Headers = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Request = r;
            Sent = await r.Content!.ReadAsStringAsync(ct);
            foreach (var h in r.Headers) Headers[h.Key.ToLowerInvariant()] = string.Join(",", h.Value);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    private static readonly ToolSpec ReadFile = new("read_file", "Reads a file.", new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = 100 } },
        ["required"] = new JsonArray("path"),
        ["additionalProperties"] = false,
    });

    private static ChatRequest Conversation(string model) => new(model,
    [
        new("system", "be brief"),
        new("user", "read a.txt"),
        new("assistant", "", [new ToolCallRequest("read_file", JsonDocument.Parse("{\"path\":\"a.txt\"}").RootElement.Clone())]),
        new("tool", "hello", ToolName: "read_file"),
    ], [ReadFile]);

    // ---- Anthropic ----

    [Fact]
    public async Task Anthropic_request_maps_system_tools_and_tool_results_and_keeps_the_key_out_of_the_url()
    {
        var stub = new Stub("data: {\"type\":\"message_stop\"}\n\n");
        var p = new AnthropicProvider(new HttpClient(stub), "https://api.anthropic.com", "sekret");
        await p.ChatAsync(Conversation("claude-x"), null, default);

        Assert.Equal("https://api.anthropic.com/v1/messages", stub.Request!.RequestUri!.ToString());
        Assert.Equal("sekret", stub.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", stub.Headers["anthropic-version"]);
        Assert.DoesNotContain("sekret", stub.Request.RequestUri.ToString());
        var b = JsonNode.Parse(stub.Sent!)!;
        Assert.Equal("be brief", b["system"]!.GetValue<string>());
        Assert.Equal("claude-x", b["model"]!.GetValue<string>());
        Assert.True(b["max_tokens"]!.GetValue<int>() > 0);
        Assert.Equal("read_file", b["tools"]![0]!["name"]!.GetValue<string>());
        Assert.NotNull(b["tools"]![0]!["input_schema"]);
        var msgs = b["messages"]!.AsArray();
        Assert.Equal(3, msgs.Count);                                         // system is not a message
        var useId = msgs[1]!["content"]![0]!["id"]!.GetValue<string>();
        Assert.Equal("tool_use", msgs[1]!["content"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("user", msgs[2]!["role"]!.GetValue<string>());
        Assert.Equal(useId, msgs[2]!["content"]![0]!["tool_use_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Anthropic_stream_collects_text_tool_calls_and_usage()
    {
        var sse =
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":12}}}\n\n" +
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Sure\"}}\n\n" +
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"read_file\"}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"pa\"}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"th\\\":\\\"a.txt\\\"}\"}}\n\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{},\"usage\":{\"output_tokens\":9}}\n\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
        var seen = new List<string>();
        var r = await new AnthropicProvider(new HttpClient(new Stub(sse)), "https://api.anthropic.com", "k")
            .ChatAsync(new ChatRequest("m", [new("user", "x")], []), s => { seen.Add(s); return Task.CompletedTask; }, default);
        Assert.Equal("Sure", r.Content);
        Assert.Equal(new[] { "Sure" }, seen);
        Assert.Equal("a.txt", Assert.Single(r.ToolCalls).Arguments.GetProperty("path").GetString());
        Assert.Equal((12, 9), (r.PromptTokens, r.CompletionTokens));
    }

    [Fact]
    public async Task Anthropic_error_event_becomes_a_provider_exception()
    {
        var sse = "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n";
        await Assert.ThrowsAsync<ProviderException>(() =>
            new AnthropicProvider(new HttpClient(new Stub(sse)), "https://api.anthropic.com", "k").ChatAsync(new ChatRequest("m", [new("user", "x")], []), null, default));
    }

    // ---- Gemini ----

    [Fact]
    public async Task Gemini_request_maps_roles_tools_and_results_and_keeps_the_key_out_of_the_url()
    {
        var stub = new Stub("data: {\"candidates\":[]}\n\n");
        var p = new GeminiProvider(new HttpClient(stub), "https://generativelanguage.googleapis.com/v1beta", "sekret");
        await p.ChatAsync(Conversation("gemini-x"), null, default);

        var url = stub.Request!.RequestUri!.ToString();
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-x:streamGenerateContent?alt=sse", url);
        Assert.DoesNotContain("sekret", url);
        Assert.Equal("sekret", stub.Headers["x-goog-api-key"]);
        var b = JsonNode.Parse(stub.Sent!)!;
        Assert.Equal("be brief", b["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        var contents = b["contents"]!.AsArray();
        Assert.Equal(new[] { "user", "model", "user" }, contents.Select(c => c!["role"]!.GetValue<string>()).ToArray());
        Assert.Equal("read_file", contents[1]!["parts"]![0]!["functionCall"]!["name"]!.GetValue<string>());
        Assert.Equal("hello", contents[2]!["parts"]![0]!["functionResponse"]!["response"]!["content"]!.GetValue<string>());
        var schema = b["tools"]![0]!["functionDeclarations"]![0]!["parameters"]!;
        Assert.Null(schema["additionalProperties"]);                          // keyword Gemini rejects is removed
        Assert.Equal("object", schema["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gemini_stream_collects_text_function_calls_and_usage()
    {
        var sse =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hi \"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"there\"},{\"functionCall\":{\"name\":\"read_file\",\"args\":{\"path\":\"a.txt\"}}}]}}],\"usageMetadata\":{\"promptTokenCount\":7,\"candidatesTokenCount\":3}}\n\n";
        var r = await new GeminiProvider(new HttpClient(new Stub(sse)), "https://generativelanguage.googleapis.com/v1beta", "k")
            .ChatAsync(new ChatRequest("gemini-x", [new("user", "x")], []), null, default);
        Assert.Equal("Hi there", r.Content);
        Assert.Equal("a.txt", Assert.Single(r.ToolCalls).Arguments.GetProperty("path").GetString());
        Assert.Equal((7, 3), (r.PromptTokens, r.CompletionTokens));
    }

    [Theory]
    [InlineData("gemini-x/../../v1/other")]
    [InlineData("gemini x")]
    [InlineData("a?key=1")]
    [InlineData("a:generateContent")]
    public async Task Gemini_refuses_model_names_that_could_change_the_url(string model)
    {
        var stub = new Stub("");
        await Assert.ThrowsAsync<ProviderException>(() =>
            new GeminiProvider(new HttpClient(stub), "https://generativelanguage.googleapis.com/v1beta", "k").ChatAsync(new ChatRequest(model, [new("user", "x")], []), null, default));
        Assert.Null(stub.Request);                                            // nothing was sent
    }

    // ---- policy ----

    [Fact]
    public void Vendor_kinds_default_to_https_cloud_addresses_and_obey_the_cloud_gate()
    {
        var o = new AutonomixOptions { Providers = { new ProviderConfig { Name = "claude", Kind = "anthropic", Cloud = true, ApiKeyEnv = "K" } } };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "claude"));          // AllowCloud off
        o.AllowCloud = true;
        Assert.Equal("https://api.anthropic.com", ProviderPolicy.EffectiveBaseUrl(ProviderPolicy.Resolve(o, "claude")));
        o.Providers[0].Cloud = false;                                                         // vendor address marked local: refused
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "claude"));
    }

    [Fact]
    public void Unknown_kind_and_missing_openai_base_url_are_refused()
    {
        var o = new AutonomixOptions { AllowCloud = true, Providers = { new ProviderConfig { Name = "x", Kind = "bedrock", BaseUrl = "https://a.example", Cloud = true } } };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "x"));
        o.Providers[0].Kind = "openai"; o.Providers[0].BaseUrl = "";
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "x"));
    }
}
