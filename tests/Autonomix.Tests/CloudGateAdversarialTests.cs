using System.Net;
using System.Text;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

/// <summary>Attacks on the cloud gate: ways a key or a prompt could leave the machine, or a provider be used that the Owner did not allow.</summary>
public class CloudGateAdversarialTests
{
    private const string Canary = "CANARY-PROMPT-TEXT-7f3a";
    private const string Key = "k-9d41-plainkey-without-token-shape";

    // ---------- helpers ----------

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> f) : IHttpClientFactory
    {
        public int Calls;
        private sealed class H(Factory o, Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { o.Calls++; return Task.FromResult(f(r)); }
        }
        public HttpClient CreateClient(string name) => new(new H(this, f));
    }

    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    { Content = new StringContent($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };

    private static ChatRequest Req(string model) => new(model, [new("user", Canary)], []);

    private static async Task<string> AllEvidenceAsync(TestHost h)
    {
        var rows = await h.Get<EvidenceService>().ListAsync(null, 1000);
        return string.Join("\n", rows.Select(r => r.Type + " " + r.DataJson));
    }

    private static (TestHost h, ProviderRouter r, AutonomixOptions o, Factory f) Make(Func<HttpRequestMessage, HttpResponseMessage> respond, bool allowCloud, params ProviderConfig[] providers)
    {
        var h = new TestHost();
        var o = new AutonomixOptions { AllowCloud = allowCloud, Providers = providers.ToList() };
        var f = new Factory(respond);
        return (h, new ProviderRouter(null!, f, Options.Create(o), h.Get<EvidenceService>()), o, f);
    }

    private static ProviderConfig Cloud(string name = "oa", string fallback = "") =>
        new() { Name = name, BaseUrl = "https://api.example.com/v1", Cloud = true, ApiKeyEnv = "AX_TEST_KEY", Fallback = fallback };

    // ---------- the gate itself ----------

    [Fact]
    public async Task Cloud_off_means_no_request_no_evidence_even_if_the_agent_model_already_names_the_provider()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var (h, r, _, f) = Make(_ => Sse("x"), allowCloud: false, Cloud());
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@oa/gpt"), null, default));
        Assert.Equal(0, f.Calls);
        Assert.DoesNotContain("provider.cloud_call", await AllEvidenceAsync(h));
    }

    [Fact]
    public async Task Turning_cloud_off_takes_effect_on_the_next_call_without_a_restart()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var (h, r, o, f) = Make(_ => Sse("ok"), allowCloud: true, Cloud());
        using var _h = h;
        Assert.Equal("ok", (await r.ChatAsync(Req("@oa/m"), null, default)).Content);
        o.AllowCloud = false;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@oa/m"), null, default));
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task A_missing_key_stops_the_call_before_anything_is_sent_or_logged_as_a_call()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", null);
        var (h, r, _, f) = Make(_ => Sse("x"), allowCloud: true, Cloud());
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@oa/m"), null, default));
        Assert.Equal(0, f.Calls);
    }

    [Theory]
    [InlineData("@OA/m")]        // case does not matter
    [InlineData("@oa/m")]
    public async Task Provider_names_are_case_insensitive_but_never_bypass_the_gate(string model)
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var (h, r, _, f) = Make(_ => Sse("x"), allowCloud: false, Cloud());
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req(model), null, default));
        Assert.Equal(0, f.Calls);
    }

    // ---------- what is recorded ----------

    [Fact]
    public async Task Cloud_call_evidence_has_counts_but_never_the_prompt_or_the_key()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var (h, r, _, _) = Make(_ => Sse("fine"), allowCloud: true, Cloud());
        using var _h = h;
        await r.ChatAsync(Req("@oa/m"), null, default);
        var ev = await AllEvidenceAsync(h);
        Assert.Contains("provider.cloud_call", ev);
        Assert.DoesNotContain(Canary, ev);
        Assert.DoesNotContain(Key, ev);
    }

    [Fact]
    public async Task A_key_echoed_back_in_an_error_body_is_scrubbed_from_the_exception()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var (h, r, _, _) = Make(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent($"{{\"error\":\"invalid key {Key}\"}}") },
            allowCloud: true, Cloud());
        using var _h = h;
        var e = await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@oa/m"), null, default));
        Assert.DoesNotContain(Key, e.Message);
        Assert.DoesNotContain(Key, e.ToString());
    }

    [Theory]
    [InlineData("@ollama/glm-5.2:cloud")]
    [InlineData("@ollama/gpt-oss:120b-cloud")]
    [InlineData("@OLLAMA/x:cloud-preview")]
    public async Task Ollama_cloud_models_behind_a_local_provider_are_refused_and_nothing_is_sent(string model)
    {
        // Regression: compose.yaml reaches Ollama as a local provider; Ollama itself would forward ":cloud" models to its cloud.
        var ollama = new ProviderConfig { Name = "ollama", BaseUrl = "http://127.0.0.1:11434/v1" };
        var (h, r, _, f) = Make(_ => Sse("leaked"), allowCloud: false, ollama);
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req(model), null, default));
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task A_fallback_to_an_ollama_cloud_model_behind_a_local_provider_is_refused()
    {
        var a = new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@ollama/glm-5.2:cloud" };
        var ollama = new ProviderConfig { Name = "ollama", BaseUrl = "http://127.0.0.1:11434/v1" };
        var (h, r, _, f) = Make(rq => rq.RequestUri!.Port == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") } : Sse("leaked"),
            allowCloud: false, a, ollama);
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@a/m"), null, default));
        Assert.Equal(1, f.Calls);
    }

    // ---------- failover ----------

    [Fact]
    public async Task Failover_to_a_cloud_provider_is_refused_while_cloud_is_off_and_sends_nothing()
    {
        var local = new ProviderConfig { Name = "lm", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@oa/m" };
        var (h, r, _, f) = Make(rq => rq.RequestUri!.Host == "127.0.0.1" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") } : Sse("leaked"),
            allowCloud: false, local, Cloud());
        using var _h = h;
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@lm/m"), null, default));
        Assert.Equal(1, f.Calls);                                 // only the local attempt; the cloud fallback was never contacted
    }

    [Fact]
    public async Task Failover_that_does_reach_the_cloud_is_visible_in_evidence()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        var local = new ProviderConfig { Name = "lm", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@oa/m" };
        var (h, r, _, _) = Make(rq => rq.RequestUri!.Host == "127.0.0.1" ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("x") } : Sse("ok"),
            allowCloud: true, local, Cloud());
        using var _h = h;
        Assert.Equal("ok", (await r.ChatAsync(Req("@lm/m"), null, default)).Content);
        var ev = await AllEvidenceAsync(h);
        Assert.Contains("provider.failover", ev);
        Assert.Contains("provider.cloud_call", ev);               // the data left the machine, and the log says so
    }

    [Fact]
    public async Task Circular_fallbacks_stop_after_a_bounded_number_of_hops()
    {
        var a = new ProviderConfig { Name = "a", BaseUrl = "http://127.0.0.1:1/v1", Fallback = "@b/m" };
        var b = new ProviderConfig { Name = "b", BaseUrl = "http://127.0.0.1:2/v1", Fallback = "@a/m" };
        var (h, r, _, f) = Make(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") }, allowCloud: false, a, b);
        using var _h = h;
        await Assert.ThrowsAsync<ProviderException>(() => r.ChatAsync(Req("@a/m"), null, default));
        Assert.InRange(f.Calls, 1, 3);
    }

    // ---------- spoofed "local" addresses ----------

    [Theory]
    [InlineData("http://169.254.169.254/latest")]               // cloud metadata address
    [InlineData("http://0.0.0.0/v1")]
    [InlineData("http://[::ffff:8.8.8.8]/v1")]                  // public IPv4 inside IPv6
    [InlineData("http://8.8.8.8:1234/v1")]
    [InlineData("http://127.0.0.1@this-does-not-resolve.invalid/v1")]   // user-info trick: the real host is after the @
    [InlineData("http://127.0.0.1.this-does-not-resolve.invalid/v1")]   // looks like loopback, is a name
    [InlineData("http://localhost.this-does-not-resolve.invalid/v1")]
    [InlineData("ftp://127.0.0.1/v1")]
    [InlineData("file:///etc/passwd")]
    [InlineData("127.0.0.1:1234/v1")]                           // no scheme
    public void Spoofed_or_odd_addresses_are_not_accepted_as_local(string url)
    {
        var o = new AutonomixOptions { Providers = { new ProviderConfig { Name = "p", BaseUrl = url } } };
        Assert.Throws<ProviderException>(() => ProviderPolicy.Resolve(o, "p"));
    }

    // ---------- agents ----------

    private static async Task<AgentService> AgentsAsync(TestHost h) => await Task.FromResult(h.Get<AgentService>());

    private static AgentInput Agent(string model) => new("x" + Guid.NewGuid().ToString("N")[..6], AgentRole.General, model, "i", Grants.None, 6, 10, 30, 10);

    [Theory]
    [InlineData("@oa/gpt")]
    [InlineData("@OA/gpt")]
    [InlineData("glm-5.2:cloud")]
    [InlineData("@missing/m")]
    [InlineData("@oa")]
    [InlineData("@ollama/glm-5.2:cloud")]
    public async Task Agents_cannot_be_saved_with_a_cloud_or_unknown_model_while_cloud_is_off(string model)
    {
        using var h = new TestHost(o =>
        {
            o.Providers.Add(new ProviderConfig { Name = "oa", BaseUrl = "https://api.example.com/v1", Cloud = true });
            o.Providers.Add(new ProviderConfig { Name = "ollama", BaseUrl = "http://127.0.0.1:11434/v1" });
        });
        await Assert.ThrowsAsync<AgentValidationException>(() => h.Get<AgentService>().CreateAsync(Agent(model)));
    }

    [Fact]
    public async Task An_existing_agent_cannot_be_switched_to_a_cloud_model_while_cloud_is_off()
    {
        using var h = new TestHost(o => o.Providers.Add(new ProviderConfig { Name = "oa", BaseUrl = "https://api.example.com/v1", Cloud = true }));
        var a = await h.Get<AgentService>().CreateAsync(Agent("qwen2.5:7b"));
        await Assert.ThrowsAsync<AgentValidationException>(() => h.Get<AgentService>().UpdateAsync(a.Id, Agent("@oa/gpt") with { Name = a.Name }));
    }

    // ---------- real HTTP wiring ----------

    private sealed class Listener : IDisposable
    {
        private readonly HttpListener _l = new();
        public int Port { get; }
        public List<(string Path, Dictionary<string, string> Headers)> Seen { get; } = new();
        public Listener(Func<HttpListenerRequest, HttpListenerResponse, string> handle)
        {
            var tmp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); tmp.Start();
            Port = ((IPEndPoint)tmp.LocalEndpoint).Port; tmp.Stop();
            _l.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _l.Start();
            _ = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch { return; }
                    var hs = c.Request.Headers.AllKeys.Where(k => k != null).ToDictionary(k => k!.ToLowerInvariant(), k => c.Request.Headers[k]!);
                    lock (Seen) Seen.Add((c.Request.Url!.AbsolutePath, hs));
                    var body = handle(c.Request, c.Response);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.OutputStream.Write(bytes); c.Response.Close();
                }
            });
        }
        public void Dispose() { try { _l.Stop(); _l.Close(); } catch { } }
    }

    [Fact]
    public async Task A_redirect_cannot_carry_the_api_key_to_another_host()
    {
        Environment.SetEnvironmentVariable("AX_TEST_KEY", Key);
        using var thief = new Listener((_, _) => "data: [DONE]\n\n");
        using var provider = new Listener((_, resp) => { resp.StatusCode = 307; resp.RedirectLocation = $"http://127.0.0.1:{thief.Port}/steal"; return ""; });
        using var h = new TestHost(o => o.Providers.Add(new ProviderConfig { Name = "lm", BaseUrl = $"http://127.0.0.1:{provider.Port}/v1", ApiKeyEnv = "AX_TEST_KEY" }));

        await Assert.ThrowsAsync<ProviderException>(() => h.Get<IModelProvider>().ChatAsync(Req("@lm/m"), null, default));
        lock (thief.Seen) Assert.Empty(thief.Seen);               // the redirect was not followed, so the key never arrived
    }
}

public class CloudGateApiTests : IAsyncLifetime
{
    private const string Key = "k-api-leak-check-plainkey-123";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autonomix-gate-" + Guid.NewGuid().ToString("N"));
    private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("AX_API_KEY", Key);
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        _app = Autonomix.Api.ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", _dir, "--environment", "Production",
            "--Autonomix:AllowCloud", "true",
            "--Autonomix:Providers:0:Name", "claude", "--Autonomix:Providers:0:Kind", "anthropic", "--Autonomix:Providers:0:Cloud", "true",
            "--Autonomix:Providers:0:ApiKeyEnv", "AX_API_KEY"]);
        await Autonomix.Api.ApiApp.InitialiseAsync(_app);
        await _app.StartAsync();
        var token = File.ReadAllText(Path.Combine(_dir, Autonomix.Api.ApiApp.TokenFileName)).Trim();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        _http.DefaultRequestHeaders.Authorization = new("Bearer", token);
    }

    public async Task DisposeAsync() { await _app.StopAsync(); await _app.DisposeAsync(); try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task Settings_and_status_report_that_a_key_is_set_but_never_its_value()
    {
        foreach (var path in new[] { "/api/settings", "/api/status", "/api/monitor", "/api/agents", "/api/evidence" })
        {
            var text = await (await _http.GetAsync(path)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(Key, text);
        }
        var s = await (await _http.GetAsync("/api/settings")).Content.ReadAsStringAsync();
        Assert.Contains("\"keySet\":true", s);
        Assert.Contains("AX_API_KEY", s);                         // the variable name is fine; the value is not
    }

    [Theory]
    [InlineData("PUT", "/api/settings")]
    [InlineData("POST", "/api/settings")]
    [InlineData("PATCH", "/api/settings")]
    [InlineData("POST", "/api/providers")]
    [InlineData("PUT", "/api/providers/claude")]
    [InlineData("DELETE", "/api/providers/claude")]
    public async Task Nothing_over_http_can_change_provider_configuration(string method, string path)
    {
        var res = await _http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{\"allowCloud\":false}", Encoding.UTF8, "application/json") });
        Assert.False(res.IsSuccessStatusCode, $"{method} {path} returned {(int)res.StatusCode}");
    }

    [Fact]
    public async Task The_cloud_provider_is_listed_with_its_kind_and_a_cloud_flag()
    {
        var s = await (await _http.GetAsync("/api/settings")).Content.ReadAsStringAsync();
        Assert.Contains("\"kind\":\"anthropic\"", s);
        Assert.Contains("\"cloud\":true", s);
        Assert.Contains("\"allowCloud\":true", s);
    }
}
