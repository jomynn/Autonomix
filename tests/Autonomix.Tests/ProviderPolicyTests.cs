using System.Net;
using System.Text;
using Autonomix.Platform.Config;
using Autonomix.Platform.Providers;

namespace Autonomix.Tests;

public class ProviderPolicyTests
{
    private static AutonomixOptions Opts(bool allowCloud, params ProviderConfig[] p) =>
        new() { AllowCloud = allowCloud, Providers = p.ToList() };

    [Fact]
    public void Parses_model_refs()
    {
        Assert.Equal(new ModelRef(null, "qwen2.5:7b"), ModelRef.Parse("qwen2.5:7b"));
        Assert.Equal(new ModelRef("lms", "a/b"), ModelRef.Parse("@lms/a/b"));
        Assert.Throws<ProviderException>(() => ModelRef.Parse("@nomodel"));
        Assert.Throws<ProviderException>(() => ModelRef.Parse("@x/"));
    }

    [Fact]
    public void Cloud_is_refused_unless_allowed_and_https()
    {
        var c = new ProviderConfig { Name = "oa", BaseUrl = "https://api.openai.com/v1", Cloud = true };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false, c), "oa"));
        Assert.Equal("oa", ProviderPolicy.Resolve(Opts(true, c), "oa").Name);
        c.BaseUrl = "http://api.openai.com/v1";
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(true, c), "oa"));
    }

    [Fact]
    public void Disabled_and_unknown_providers_are_refused()
    {
        var c = new ProviderConfig { Name = "lms", BaseUrl = "http://127.0.0.1:1234/v1", Enabled = false };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false, c), "lms"));
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false), "nope"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:1234/v1", true)]
    [InlineData("http://192.168.1.20:8000/v1", true)]
    [InlineData("http://10.0.0.5/v1", true)]
    [InlineData("http://172.20.0.1/v1", true)]
    [InlineData("http://8.8.8.8/v1", false)]
    [InlineData("http://api.example.com/v1", false)]
    [InlineData("http://localhost:1234/v1", true)]                       // resolves to loopback
    [InlineData("http://this-name-does-not-resolve.invalid/v1", false)]  // unresolvable is refused
    public void Local_providers_must_be_on_private_addresses(string url, bool ok)
    {
        var c = new ProviderConfig { Name = "p", BaseUrl = url };
        if (ok) Assert.Equal("p", ProviderPolicy.Resolve(Opts(false, c), "p").Name);
        else Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false, c), "p"));
    }

    [Fact]
    public void Host_names_are_checked_per_call_not_when_saving()
    {
        var c = new ProviderConfig { Name = "p", BaseUrl = "http://this-name-does-not-resolve.invalid/v1" };
        Assert.Equal("p", ProviderPolicy.Resolve(Opts(false, c), "p", resolveNames: false).Name);   // saving an agent: no DNS
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false, c), "p"));         // calling: refused
        c.BaseUrl = "http://8.8.8.8/v1";                                                              // IP literals are still checked when saving
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(Opts(false, c), "p", resolveNames: false));
    }

    private sealed class Stub(string body) : HttpMessageHandler
    {
        public string? Auth, Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Auth = r.Headers.Authorization?.ToString();
            Sent = await r.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    [Fact]
    public async Task OpenAi_stream_collects_text_tool_calls_and_usage()
    {
        var sse =
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"pa\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"th\\\":\\\"a.txt\\\"}\"}}]}}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":4}}\n\n" +
            "data: [DONE]\n\n";
        var stub = new Stub(sse);
        var p = new OpenAiCompatibleProvider(new HttpClient(stub), "http://127.0.0.1:1234/v1", "sekret");
        var r = await p.ChatAsync(new ChatRequest("m", [new("user", "hi")], []), null, default);
        Assert.Equal("Hi", r.Content);
        Assert.Equal("a.txt", Assert.Single(r.ToolCalls).Arguments.GetProperty("path").GetString());
        Assert.Equal((9, 4), (r.PromptTokens, r.CompletionTokens));
        Assert.Equal("Bearer sekret", stub.Auth);
    }
}

public class ProviderRouterTests
{
    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> f) : IHttpClientFactory
    {
        private sealed class H(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
        }
        public HttpClient CreateClient(string name) => new(new H(f));
    }

    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    { Content = new StringContent($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task Falls_back_when_primary_fails_and_refuses_a_disabled_fallback()
    {
        var o = new AutonomixOptions
        {
            Providers =
            {
                new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@b/m2" },
                new ProviderConfig { Name = "b", BaseUrl = "http://127.0.0.1:2/v1" },
            },
        };
        using var host = new Autonomix.Tests.Support.TestHost();
        var ev = host.Get<Autonomix.Platform.Evidence.EvidenceService>();
        var router = new ProviderRouter(null!, new Factory(r => r.RequestUri!.Port == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") } : Sse("ok")),
            Microsoft.Extensions.Options.Options.Create(o), ev);
        var res = await router.ChatAsync(new ChatRequest("@a/m1", [new("user", "x")], []), null, default);
        Assert.Equal("ok", res.Content);

        o.Providers[1].Enabled = false;
        await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(new ChatRequest("@a/m1", [new("user", "x")], []), null, default));
    }
}
