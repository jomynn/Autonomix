using Autonomix.Platform.Config;
using Autonomix.Platform.Kickoff;
using Autonomix.Platform.Providers;
using Microsoft.Extensions.Options;

namespace Autonomix.Api;

public sealed record DocReviewDto(string Title, string? Brief, DocInput[]? Documents, string? DrafterModel, string? ReviewerModel, int? MaxRounds)
{
    public DocReviewInput ToInput() => new(Title, Brief, Documents, DrafterModel, ReviewerModel, MaxRounds);
}
public sealed record OwnerAnswersDto(OwnerAnswerInput[] Answers, bool Finish = false);

/// <summary>
/// Document review before kickoff. Owner token only (<see cref="Security.RequiredScope"/> never grants /api/kickoff to an access token):
/// the documents may be confidential and every step may send them to a cloud provider the Owner allowed for this purpose.
/// </summary>
public static class KickoffEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var k = api.MapGroup("/kickoff");

        k.MapGet("/config", (IOptions<AutonomixOptions> o, IProviderKeyStore keys) =>
        {
            var v = o.Value;
            var stored = keys.List().Select(x => x.Provider).ToHashSet();
            return new
            {
                cloudAllowed = v.AllowCloud || ProviderPolicy.CloudAllowedFor(v, CloudPurpose.DocumentReview),
                v.DocumentReview.DrafterModel, v.DocumentReview.ReviewerModel, v.DocumentReview.MaxRounds,
                v.DocumentReview.MaxDocuments, v.DocumentReview.MaxDocumentChars, v.DocumentReview.MaxTotalChars,
                providers = v.Providers.Where(p => p.Enabled).Select(p => new
                {
                    p.Name, p.Kind, p.Cloud,
                    keySet = (p.ApiKeyEnv.Length > 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(p.ApiKeyEnv))) || stored.Contains(p.Name),
                }),
            };
        });

        k.MapGet("", async (DocReviewService s, CancellationToken ct) =>
        {
            var list = await s.ListAsync(ct);
            var result = new List<object>();
            foreach (var r in list)
            {
                var qs = (await s.QuestionsAsync(r.Id, ct)).Where(q => q.Round == r.Round).ToList();
                var docs = await s.CurrentDocumentsAsync(r.Id, ct);
                result.Add(new { r.Id, r.Title, r.Status, r.Phase, r.Round, r.MaxRounds, r.CreatedAt, r.UpdatedAt, r.ApprovedAt, r.Error, documents = docs.Count, counts = Counts(qs) });
            }
            return result;
        });

        k.MapPost("", async (DocReviewDto d, DocReviewService s, CancellationToken ct) => View(await s.CreateAsync(d.ToInput(), ct)));

        k.MapGet("/{id}", async (string id, DocReviewService s, CancellationToken ct) =>
        {
            var r = await s.GetAsync(id, ct);
            if (r == null) return Results.NotFound(new { error = "no such review" });
            var versions = await s.AllVersionsAsync(id, ct);
            var current = versions.GroupBy(v => v.Name).Select(g => g.OrderByDescending(v => v.Version).First()).OrderBy(v => v.Name, StringComparer.Ordinal);
            var questions = await s.QuestionsAsync(id, ct);
            return Results.Ok(new
            {
                review = View(r),
                documents = current.Select(d => new
                {
                    d.Name, d.Version, d.Source, d.Round, d.CreatedAt, d.Content,
                    versions = versions.Where(v => v.Name == d.Name).Select(v => new { v.Version, v.Source, v.Round, v.CreatedAt, chars = v.Content.Length }),
                }),
                questions = questions.Select(q => new { q.Id, q.Round, q.Number, q.Text, q.Status, q.Document, q.Quote, q.Answer, q.Gap, q.QuoteRejected, q.OwnerAnswer }),
                rounds = questions.GroupBy(q => q.Round).OrderBy(g => g.Key).Select(g => new { round = g.Key, counts = Counts(g.ToList()) }),
                steps = (await s.StepsAsync(id, ct)).Select(x => new { x.Round, x.Phase, x.Model, x.StartedAt, x.FinishedAt, x.Ok, x.Outcome }),
            });
        });

        k.MapGet("/{id}/documents/{name}/{version:int}", async (string id, string name, int version, DocReviewService s, CancellationToken ct) =>
        {
            var d = (await s.AllVersionsAsync(id, ct)).FirstOrDefault(v => v.Name == name && v.Version == version);
            return d == null ? Results.NotFound(new { error = "no such document version" }) : Results.Ok(new { d.Name, d.Version, d.Source, d.Round, d.Content });
        });

        k.MapGet("/{id}/export", async (string id, DocReviewService s, CancellationToken ct) =>
        {
            var r = await s.GetAsync(id, ct);
            if (r == null) return Results.NotFound(new { error = "no such review" });
            var file = DocReviewService.NormaliseName(r.Title + "-kickoff-review");
            return Results.File(System.Text.Encoding.UTF8.GetBytes(await s.ExportAsync(id, ct)), "text/markdown; charset=utf-8", file);
        });

        k.MapPost("/{id}/answers", async (string id, OwnerAnswersDto d, DocReviewService s, CancellationToken ct) => View(await s.AnswerAsync(id, d.Answers ?? [], d.Finish, ct)));
        k.MapPost("/{id}/summarise", async (string id, DocReviewService s, CancellationToken ct) => View(await s.SummariseNowAsync(id, ct)));
        k.MapPost("/{id}/retry", async (string id, DocReviewService s, CancellationToken ct) => View(await s.RetryAsync(id, ct)));
        k.MapPost("/{id}/cancel", async (string id, DocReviewService s, CancellationToken ct) => View(await s.CancelAsync(id, ct)));
        k.MapPost("/{id}/approve", async (string id, DocReviewService s, CancellationToken ct) => View(await s.ApproveAsync(id, ct)));
        k.MapDelete("/{id}", async (string id, DocReviewService s, CancellationToken ct) => { await s.DeleteAsync(id, ct); return Results.NoContent(); });
    }

    private static object Counts(IReadOnlyCollection<DocReviewQuestion> qs) => new
    {
        total = qs.Count,
        answered = qs.Count(q => q.Status == QuestionStatus.Answered),
        gaps = qs.Count(q => q.Status == QuestionStatus.DrafterGap),
        owner = qs.Count(q => q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer == null),
        ownerAnswered = qs.Count(q => q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer != null),
    };

    private static object View(DocReview r) => new
    {
        r.Id, r.Title, r.Brief, r.DrafterModel, r.ReviewerModel, r.Status, r.Phase, r.Round, r.MaxRounds, r.Summary, r.Error, r.CreatedAt, r.UpdatedAt, r.ApprovedAt,
    };
}
