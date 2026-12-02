using System.Net;
using System.Text;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Kickoff;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

/// <summary>Document review before kickoff: the scoped cloud gate, the round loop, quote checking and the Owner's part. No real cloud calls.</summary>
public class DocReviewTests
{
    private const string Canary = "CANARY-DOC-TEXT-51c2";

    // ---------------------------------------------------------------- the scoped cloud gate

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

    private static AutonomixOptions CloudOpts(bool allowCloud, params string[] scopes) => new()
    {
        AllowCloud = allowCloud, CloudScopes = scopes.ToList(),
        Providers = [new() { Name = "oa", BaseUrl = "https://api.example.com/v1", Cloud = true, ApiKeyEnv = "AX_DOC_KEY" }],
    };

    private static ChatRequest Req(string? purpose) => new("@oa/m", [new("user", "hi")], [], purpose);

    [Fact]
    public async Task Scope_lets_document_review_through_while_agents_and_unknown_purposes_stay_refused()
    {
        Environment.SetEnvironmentVariable("AX_DOC_KEY", "k-test-123456");
        using var h = new TestHost();
        var f = new Factory(_ => Sse("ok"));
        var router = new ProviderRouter(null!, f, Options.Create(CloudOpts(false, CloudPurpose.DocumentReview)), h.Get<EvidenceService>());

        Assert.Equal("ok", (await router.ChatAsync(Req(CloudPurpose.DocumentReview), null, default)).Content);
        Assert.Equal(1, f.Calls);

        var agent = await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(Req(null), null, default));
        Assert.Contains("AllowCloud is off", agent.Message);
        Assert.Contains("only for: document-review", agent.Message);
        await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(Req("chat"), null, default));
        await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(Req("Document-Review"), null, default));
        Assert.Equal(1, f.Calls);

        var ev = string.Join("\n", (await h.Get<EvidenceService>().ListAsync(null, 100)).Select(r => r.Type + " " + r.DataJson));
        Assert.Contains("\"purpose\":\"document-review\"", ev);
    }

    [Fact]
    public async Task Without_the_scope_document_review_is_refused_too()
    {
        Environment.SetEnvironmentVariable("AX_DOC_KEY", "k-test-123456");
        using var h = new TestHost();
        var f = new Factory(_ => Sse("ok"));
        var router = new ProviderRouter(null!, f, Options.Create(CloudOpts(false)), h.Get<EvidenceService>());
        var e = await Assert.ThrowsAsync<ProviderException>(() => router.ChatAsync(Req(CloudPurpose.DocumentReview), null, default));
        Assert.Equal("provider 'oa' is a cloud provider and AllowCloud is off", e.Message);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task An_agent_cannot_be_saved_with_a_cloud_model_when_only_the_review_scope_is_on()
    {
        using var h = new TestHost(o => { var c = CloudOpts(false, CloudPurpose.DocumentReview); o.Providers = c.Providers; o.CloudScopes = c.CloudScopes; });
        var e = await Assert.ThrowsAsync<AgentValidationException>(() => h.Get<AgentService>().CreateAsync(
            new AgentInput("cloudy", AgentRole.General, "@oa/m", "x", Grants.None, 4, 4, 60, 30)));
        Assert.Contains("AllowCloud is off", e.Message);
    }

    [Fact]
    public async Task Gpt5_style_providers_can_omit_temperature()
    {
        string? body = null;
        var f = new Factory(r => { body = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult(); return Sse("ok"); });
        var p = new OpenAiCompatibleProvider(f.CreateClient("x"), "https://api.example.com/v1", "k", omitTemperature: true);
        await p.ChatAsync(new ChatRequest("gpt-5", [new("user", "hi")], []), null, default);
        Assert.DoesNotContain("temperature", body);
        var q = new OpenAiCompatibleProvider(f.CreateClient("x"), "https://api.example.com/v1", "k");
        await q.ChatAsync(new ChatRequest("m", [new("user", "hi")], []), null, default);
        Assert.Contains("\"temperature\":0", body);
    }

    [Theory]
    [InlineData("GET", "/api/kickoff")]
    [InlineData("GET", "/api/kickoff/abc")]
    [InlineData("GET", "/api/Kickoff/abc/export")]
    [InlineData("POST", "/api/kickoff")]
    [InlineData("POST", "/api/kickoff/abc/approve")]
    public void Kickoff_is_owner_only_even_for_reading(string method, string path) =>
        Assert.Null(Security.RequiredScope(method, new PathString(path)));

    // ---------------------------------------------------------------- the loop, with a scripted fake

    /// <summary>Answers by role: the system prompt says whether the platform is asking the drafter, the reviewer or for the summary.</summary>
    private sealed class Script : IModelProvider
    {
        public List<ChatRequest> Requests { get; } = new();
        public Func<int, string> Draft = _ => Docs(("overview.md", $"# Overview\nThe tool converts invoices to CSV files. {Canary}\nUsers are the finance team.\n"));
        public Func<int, string> Review = _ => """{"questions":[]}""";
        public Func<int, string> Summary = _ => "## Overview\nInvoices.\n\n## Readiness\nReady for kickoff";
        public int Drafts, Reviews, Summaries;
        public TaskCompletionSource? Gate;

        public Task<ProviderStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(new ProviderStatus(true, "fake", null, []));

        public async Task<ChatResult> ChatAsync(ChatRequest r, Func<string, Task>? onDelta, CancellationToken ct)
        {
            Requests.Add(r);
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            var sys = r.Messages[0].Content;
            var text = sys.Contains("You review project kickoff") ? Review(++Reviews)
                : sys.Contains("overview of a kickoff") ? Summary(++Summaries)
                : Draft(++Drafts);
            return new ChatResult(text, [], 1, 1);
        }
    }

    private static string Docs(params (string name, string content)[] d) =>
        JsonSerializer.Serialize(new { documents = d.Select(x => new { name = x.name, content = x.content }) });

    private static string Questions(params object[] q) => JsonSerializer.Serialize(new { questions = q });
    private static object Answered(string q, string doc, string quote) => new { question = q, status = "answered", document = doc, quote, answer = "yes" };
    private static object Gap(string q) => new { question = q, status = "drafter_gap", gap = "missing" };
    private static object Owner(string q) => new { question = q, status = "owner_decision" };

    private static TestHost Host(Script s, int maxRounds = 3) => new(o =>
    {
        o.DocumentReview = new DocumentReviewOptions { DrafterModel = "drafter-model", ReviewerModel = "reviewer-model", MaxRounds = maxRounds };
    }, x => x.AddSingleton<IModelProvider>(s));

    private static async Task<DocReview> Run(TestHost h, DocReviewInput input)
    {
        var svc = h.Get<DocReviewService>();
        var r = await svc.CreateAsync(input);
        await svc.RunAsync(r.Id, default);
        return (await svc.GetAsync(r.Id))!;
    }

    [Fact]
    public async Task Full_loop_from_brief_to_approval()
    {
        var s = new Script();
        s.Draft = n => n switch
        {
            1 => Docs(("overview.md", $"# Overview\nThe tool converts invoices to CSV files. {Canary}\nUsers are the finance team.\nBudget: [OWNER DECISION NEEDED: What is the budget?]\n")),
            2 => Docs(("overview.md", $"# Overview\nThe tool converts invoices to CSV files. {Canary}\nUsers are the finance team.\nTests run with pytest on every change.\nBudget: [OWNER DECISION NEEDED: What is the budget?]\n")),
            _ => Docs(("overview.md", $"# Overview\nThe tool converts invoices to CSV files. {Canary}\nUsers are the finance team.\nTests run with pytest on every change.\nBudget: 10,000 USD.\n")),
        };
        s.Review = n => n switch
        {
            1 => Questions(Answered("Who are the users?", "overview.md", "Users are the **finance team**"),
                           Answered("How is it deployed?", "overview.md", "It is deployed to Kubernetes every night"),   // invented quote
                           Gap("How is it tested?"), Owner("What is the budget?")),
            2 => Questions(Answered("Who are the users?", "overview.md", "Users are the finance team."),
                           Answered("How is it tested?", "overview.md", "Tests run with pytest on every change"), Owner("What is the budget?")),
            _ => Questions(Answered("Who are the users?", "overview.md", "Users are the finance team."),
                           Answered("How is it tested?", "overview.md", "Tests run with pytest on every change"),
                           Answered("What is the budget?", "overview.md", "Budget: 10,000 USD")),
        };
        using var h = Host(s);
        var svc = h.Get<DocReviewService>();
        var r = await Run(h, new("Invoices", "Convert invoices to CSV.", null));

        Assert.Equal(DocReviewStatus.NeedsOwner, r.Status);
        Assert.Equal(2, r.Round);
        var qs = await svc.QuestionsAsync(r.Id);
        var r1 = qs.Where(q => q.Round == 1).ToList();
        Assert.Equal(QuestionStatus.Answered, r1.Single(q => q.Text == "Who are the users?").Status);          // emphasis ignored
        var invented = r1.Single(q => q.Text == "How is it deployed?");
        Assert.Equal(QuestionStatus.DrafterGap, invented.Status);
        Assert.True(invented.QuoteRejected);
        Assert.Null(invented.Quote);
        var owner = qs.Single(q => q.Round == 2 && q.Status == QuestionStatus.OwnerDecision);
        Assert.Equal(2, s.Drafts);                                                                               // draft + one fill only

        // the drafter was never asked to answer the owner's question
        Assert.All(s.Requests.Where(x => x.Messages[0].Content.Contains("You write project kickoff")),
            x => Assert.DoesNotContain("Owner's answer", x.Messages[1].Content));

        r = await svc.AnswerAsync(r.Id, [new(owner.Id, "10,000 USD")], finish: false);
        Assert.Equal(DocReviewStatus.Running, r.Status);
        await svc.RunAsync(r.Id, default);
        r = (await svc.GetAsync(r.Id))!;
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Equal(3, r.Round);
        Assert.Contains("Owner's answer: 10,000 USD", s.Requests.Last(x => x.Messages[1].Content.Contains("Owner's answer")).Messages[1].Content);
        Assert.Contains("Ready for kickoff", r.Summary);

        var docs = await svc.AllVersionsAsync(r.Id);
        Assert.Equal([DocSource.Drafted, DocSource.Revised, DocSource.OwnerAnswers], docs.Select(d => d.Source).ToArray());

        r = await svc.ApproveAsync(r.Id);
        Assert.Equal(DocReviewStatus.Approved, r.Status);
        var md = await svc.ExportAsync(r.Id);
        Assert.Contains("| 3 | What is the budget? | Answered |", md);
        Assert.Contains("### overview.md", md);

        // every call carried the document-review purpose and offered no tools
        Assert.All(s.Requests, x => { Assert.Equal(CloudPurpose.DocumentReview, x.Purpose); Assert.Empty(x.Tools); });
        // evidence never holds document text
        var ev = string.Join("\n", (await h.Get<EvidenceService>().ListAsync(null, 500)).Select(e => e.DataJson));
        Assert.DoesNotContain(Canary, ev);
        Assert.Contains("docreview.approved", string.Join(" ", (await h.Get<EvidenceService>().ListAsync(null, 500)).Select(e => e.Type)));
    }

    [Fact]
    public async Task Rounds_stop_at_the_limit_even_when_gaps_remain()
    {
        var s = new Script { Review = _ => Questions(Gap("Still unclear?")) };
        s.Draft = n => Docs(("overview.md", $"# Overview v{n}\nSomething changed {n}.\n"));
        using var h = Host(s, maxRounds: 2);
        var r = await Run(h, new("Limit", "brief", null));
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Equal(2, r.Round);
        Assert.Equal(2, s.Reviews);
        Assert.Equal(2, s.Drafts);                 // draft, then one fill between the two reviews
        Assert.Contains("| 1 | Still unclear? | Open: gap |", await h.Get<DocReviewService>().ExportAsync(r.Id));
    }

    [Fact]
    public async Task A_fill_that_changes_nothing_ends_the_rounds_early()
    {
        var doc = Docs(("overview.md", "# Overview\nSame text every time.\n"));
        var s = new Script { Draft = _ => doc, Review = _ => Questions(Gap("Unclear?")) };
        using var h = Host(s, maxRounds: 5);
        var r = await Run(h, new("Early", "brief", null));
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Equal(1, s.Reviews);
        Assert.Equal(2, s.Drafts);
    }

    [Fact]
    public async Task Imported_documents_skip_drafting_and_names_cannot_escape()
    {
        var s = new Script { Review = _ => Questions(Answered("What is it?", "passwd.md", "a tool that converts invoices")) };
        using var h = Host(s);
        var r = await Run(h, new("Imported", null, [new("../../etc/passwd", "This is a tool that converts invoices.")]));
        Assert.Equal(0, s.Drafts);
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Equal("passwd.md", (await h.Get<DocReviewService>().CurrentDocumentsAsync(r.Id)).Single().Name);
    }

    [Fact]
    public async Task Bad_json_twice_fails_and_retry_continues_from_the_same_step()
    {
        var s = new Script { Review = n => n <= 2 ? "I think the documents are fine." : Questions(Answered("Users?", "overview.md", "Users are the finance team")) };
        using var h = Host(s);
        var svc = h.Get<DocReviewService>();
        var r = await Run(h, new("Json", "brief", null));
        Assert.Equal(DocReviewStatus.Failed, r.Status);
        Assert.Contains("reviewer model did not reply with valid JSON", r.Error);
        Assert.Equal(DocReviewPhase.Review, r.Phase);

        await svc.RetryAsync(r.Id);
        await svc.RunAsync(r.Id, default);
        r = (await svc.GetAsync(r.Id))!;
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Equal(1, s.Drafts);
    }

    [Fact]
    public void Json_inside_a_code_fence_is_accepted() =>
        Assert.NotNull(DocReviewService.ParseJsonReply<Dictionary<string, object>>("```json\n{\"questions\":[]}\n```"));

    [Fact]
    public async Task Owner_can_summarise_without_answering_and_open_questions_are_listed()
    {
        var s = new Script { Review = _ => Questions(Owner("Which date do we launch?")) };
        using var h = Host(s);
        var svc = h.Get<DocReviewService>();
        var r = await Run(h, new("Open", "brief", null));
        Assert.Equal(DocReviewStatus.NeedsOwner, r.Status);
        await Assert.ThrowsAsync<DocReviewException>(() => svc.AnswerAsync(r.Id, [], finish: true));
        await svc.SummariseNowAsync(r.Id);
        await svc.RunAsync(r.Id, default);
        r = (await svc.GetAsync(r.Id))!;
        Assert.Equal(DocReviewStatus.Ready, r.Status);
        Assert.Contains("Open: needs your decision", await svc.ExportAsync(r.Id));
    }

    [Fact]
    public async Task Cancel_stops_a_running_step()
    {
        var s = new Script { Gate = new TaskCompletionSource() };
        using var h = Host(s);
        var svc = h.Get<DocReviewService>();
        var r = await svc.CreateAsync(new("Cancel", "brief", null));
        var run = svc.RunAsync(r.Id, default);
        while (s.Requests.Count == 0) await Task.Delay(10);
        await svc.CancelAsync(r.Id);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        r = (await svc.GetAsync(r.Id))!;
        Assert.Equal(DocReviewStatus.Cancelled, r.Status);
        Assert.All(await svc.StepsAsync(r.Id), x => Assert.NotNull(x.FinishedAt));
    }

    [Fact]
    public async Task Creating_a_review_with_a_cloud_model_is_refused_unless_the_scope_is_on()
    {
        using var off = new TestHost(o => o.Providers = CloudOpts(false).Providers);
        var e = await Assert.ThrowsAsync<DocReviewException>(() => off.Get<DocReviewService>().CreateAsync(new("x", "brief", null, "@oa/gpt-5", "@oa/gpt-5")));
        Assert.Contains("drafter model", e.Message);

        using var on = new TestHost(o => { o.Providers = CloudOpts(false).Providers; o.CloudScopes = [CloudPurpose.DocumentReview]; });
        var r = await on.Get<DocReviewService>().CreateAsync(new("x", "brief", null, "@oa/gpt-5", "@oa/gpt-5"));
        Assert.Equal(DocReviewStatus.Running, r.Status);
    }

    [Theory]
    [InlineData("Requirements", "requirements.md")]
    [InlineData("Scope & Non-Goals.MD", "scope-non-goals.md")]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("..\\..\\secret.md", "secret.md")]
    public void Document_names_are_normalised(string raw, string expected) => Assert.Equal(expected, DocReviewService.NormaliseName(raw));

    [Fact]
    public async Task Limits_on_size_and_input_are_enforced()
    {
        using var h = Host(new Script());
        var svc = h.Get<DocReviewService>();
        await Assert.ThrowsAsync<DocReviewException>(() => svc.CreateAsync(new("", "brief", null)));
        await Assert.ThrowsAsync<DocReviewException>(() => svc.CreateAsync(new("t", null, null)));
        await Assert.ThrowsAsync<DocReviewException>(() => svc.CreateAsync(new("t", null, [new("a.md", "x"), new("A.md", "y")])));
        await Assert.ThrowsAsync<DocReviewException>(() => svc.CreateAsync(new("t", null, [new("a.md", new string('x', 60_001))])));
        await Assert.ThrowsAsync<DocReviewException>(() => svc.CreateAsync(new("t", "b", null, MaxRounds: 9)));
    }
}
