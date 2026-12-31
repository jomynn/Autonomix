using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Autonomix.Platform.Kickoff;

public sealed record DocInput(string Name, string Content);
public sealed record DocReviewInput(string Title, string? Brief, DocInput[]? Documents, string? DrafterModel = null, string? ReviewerModel = null, int? MaxRounds = null);
public sealed record OwnerAnswerInput(long QuestionId, string Answer);

public sealed class DocReviewException(string message) : Exception(message);

/// <summary>
/// Document review before kickoff. A drafter model writes or revises Markdown documents; a reviewer model lists the questions a team
/// needs answered and says, for each, whether the documents answer it (with a quote), whether the drafter can close the gap, or
/// whether only the Owner can decide. Rounds repeat automatically up to a limit. Owner decisions are never filled in by a model.
///
/// Safety: model calls carry <see cref="CloudPurpose.DocumentReview"/>, the only purpose the Owner may allow cloud providers for.
/// They send no tools, so neither model can reach files, the repository or commands. Evidence records sizes and counts, never text.
/// </summary>
public sealed class DocReviewService
{
    private readonly IDbContextFactory<AutonomixDb> _db;
    private readonly IModelProvider _models;
    private readonly EvidenceService _evidence;
    private readonly IEventPublisher _events;
    private readonly AutonomixOptions _opts;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    public DocReviewService(IDbContextFactory<AutonomixDb> db, IModelProvider models, EvidenceService evidence, IEventPublisher events, IOptions<AutonomixOptions> opts)
    {
        _db = db; _models = models; _evidence = evidence; _events = events; _opts = opts.Value;
    }

    internal ChannelReader<string> Queue => _queue.Reader;
    private DocumentReviewOptions Limits => _opts.DocumentReview;

    // ------------------------------------------------------------------ Owner actions

    public async Task<DocReview> CreateAsync(DocReviewInput input, CancellationToken ct = default)
    {
        var title = (input.Title ?? "").Trim();
        if (title.Length is 0 or > 200) throw new DocReviewException("give the review a title (up to 200 characters)");
        var brief = (input.Brief ?? "").Trim();
        if (brief.Length > 20_000) throw new DocReviewException("the brief is longer than 20,000 characters");
        var docs = (input.Documents ?? []).Where(d => !string.IsNullOrWhiteSpace(d.Content) || !string.IsNullOrWhiteSpace(d.Name)).ToList();
        if (brief.Length == 0 && docs.Count == 0) throw new DocReviewException("write a brief, add documents, or both");

        var normalised = new List<DocInput>();
        foreach (var d in docs)
        {
            var name = NormaliseName(d.Name);
            if (normalised.Any(x => x.Name == name)) throw new DocReviewException($"two documents are named '{name}'");
            if (string.IsNullOrWhiteSpace(d.Content)) throw new DocReviewException($"document '{name}' is empty");
            normalised.Add(new DocInput(name, d.Content.Replace("\r\n", "\n")));
        }
        CheckSizes(normalised.Select(d => d.Content).ToList());

        var drafter = (input.DrafterModel ?? "").Trim(); if (drafter.Length == 0) drafter = Limits.DrafterModel;
        var reviewer = (input.ReviewerModel ?? "").Trim(); if (reviewer.Length == 0) reviewer = Limits.ReviewerModel;
        CheckModel(drafter, "drafter");
        CheckModel(reviewer, "reviewer");
        var maxRounds = input.MaxRounds ?? Limits.MaxRounds;
        if (maxRounds is < 1 or > 5) throw new DocReviewException("rounds must be between 1 and 5");

        var r = new DocReview
        {
            Title = title, Brief = brief, DrafterModel = drafter, ReviewerModel = reviewer, MaxRounds = maxRounds,
            Phase = brief.Length > 0 ? DocReviewPhase.Draft : DocReviewPhase.Review,
        };
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            db.Add(r);
            foreach (var d in normalised)
                db.Add(new DocReviewDocument { ReviewId = r.Id, Name = d.Name, Version = 1, Content = d.Content, Source = DocSource.Imported });
            await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "docreview.created", null,
                new { reviewId = r.Id, imported = normalised.Count, briefChars = brief.Length, drafter, reviewer, maxRounds }, ct);
        }
        await EnqueueAsync(r.Id);
        return r;
    }

    /// <summary>Saves the Owner's answers. When every open Owner question is answered (or <paramref name="finish"/> is set), work resumes.</summary>
    public async Task<DocReview> AnswerAsync(string id, IReadOnlyList<OwnerAnswerInput> answers, bool finish, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var r = await db.Set<DocReview>().FindAsync([id], ct) ?? throw new FileNotFoundException();
        if (r.Status != DocReviewStatus.NeedsOwner) throw new DocReviewException("this review is not waiting for your answers");
        var open = await db.Set<DocReviewQuestion>().Where(q => q.ReviewId == id && q.Round == r.Round && q.Status == QuestionStatus.OwnerDecision).ToListAsync(ct);
        foreach (var a in answers)
        {
            var q = open.FirstOrDefault(x => x.Id == a.QuestionId) ?? throw new DocReviewException($"question {a.QuestionId} is not an open question of this review");
            var text = (a.Answer ?? "").Trim();
            if (text.Length > 4000) throw new DocReviewException("an answer is longer than 4,000 characters");
            q.OwnerAnswer = text.Length == 0 ? null : text;
        }
        var answered = open.Count(q => q.OwnerAnswer != null);
        var resume = finish || open.All(q => q.OwnerAnswer != null);
        if (resume)
        {
            if (answered == 0) throw new DocReviewException("answer at least one question, or choose 'Summarise as it is'");
            r.Status = DocReviewStatus.Running; r.Phase = DocReviewPhase.OwnerFill; r.Error = null; r.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await _evidence.AppendAsync(EvidenceKind.Observed, "docreview.owner_answers", null, new { reviewId = id, answered, open = open.Count - answered, resumed = resume }, ct);
        if (resume) await EnqueueAsync(id); else await PublishAsync(r);
        return r;
    }

    /// <summary>Writes the summary now, with any unanswered Owner questions listed as open.</summary>
    public Task<DocReview> SummariseNowAsync(string id, CancellationToken ct = default) =>
        TransitionAsync(id, r => r.Status == DocReviewStatus.NeedsOwner, "this review is not waiting for you", r => { r.Status = DocReviewStatus.Running; r.Phase = DocReviewPhase.Summary; }, true, ct);

    public Task<DocReview> RetryAsync(string id, CancellationToken ct = default) =>
        TransitionAsync(id, r => r.Status == DocReviewStatus.Failed, "only a failed review can be retried", r => { r.Status = DocReviewStatus.Running; r.Error = null; }, true, ct);

    public async Task<DocReview> CancelAsync(string id, CancellationToken ct = default)
    {
        var r = await TransitionAsync(id, r => r.Status is DocReviewStatus.Running or DocReviewStatus.NeedsOwner or DocReviewStatus.Failed or DocReviewStatus.Ready,
            "this review has already finished", r => r.Status = DocReviewStatus.Cancelled, false, ct);
        if (_running.TryGetValue(id, out var cts)) cts.Cancel();
        await _evidence.AppendAsync(EvidenceKind.Observed, "docreview.cancelled", null, new { reviewId = id }, ct);
        return r;
    }

    public async Task<DocReview> ApproveAsync(string id, CancellationToken ct = default)
    {
        // The Owner's approval and its record are one save: a review is never "Approved" without the record of it.
        await using var db = await _db.CreateDbContextAsync(ct);
        var r = await db.Set<DocReview>().FindAsync([id], ct) ?? throw new FileNotFoundException();
        if (r.Status != DocReviewStatus.Ready) throw new DocReviewException("only a review that is ready can be approved");
        var qs = await db.Set<DocReviewQuestion>().Where(q => q.ReviewId == id && q.Round == r.Round).ToListAsync(ct);
        r.Status = DocReviewStatus.Approved; r.ApprovedAt = DateTime.UtcNow; r.UpdatedAt = DateTime.UtcNow;
        await _evidence.SaveWithEvidenceAsync(db, EvidenceKind.Observed, "docreview.approved", null, new
        {
            reviewId = id, rounds = r.Round, answered = qs.Count(q => q.Status == QuestionStatus.Answered),
            ownerAnswered = qs.Count(q => q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer != null),
            open = qs.Count(q => q.Status == QuestionStatus.DrafterGap || q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer == null),
        }, ct);
        await PublishAsync(r);
        return r;
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var r = await db.Set<DocReview>().FindAsync([id], ct) ?? throw new FileNotFoundException();
        if (r.Status == DocReviewStatus.Running) throw new DocReviewException("cancel the review before deleting it");
        db.RemoveRange(db.Set<DocReviewDocument>().Where(x => x.ReviewId == id));
        db.RemoveRange(db.Set<DocReviewQuestion>().Where(x => x.ReviewId == id));
        db.RemoveRange(db.Set<DocReviewStep>().Where(x => x.ReviewId == id));
        db.Remove(r);
        await db.SaveChangesAsync(ct);
        await _evidence.AppendAsync(EvidenceKind.Observed, "docreview.deleted", null, new { reviewId = id }, ct);
    }

    private async Task<DocReview> TransitionAsync(string id, Func<DocReview, bool> allowed, string refusal, Action<DocReview> change, bool enqueue, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var r = await db.Set<DocReview>().FindAsync([id], ct) ?? throw new FileNotFoundException();
        if (!allowed(r)) throw new DocReviewException(refusal);
        change(r);
        r.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (enqueue) await EnqueueAsync(id); else await PublishAsync(r);
        return r;
    }

    // ------------------------------------------------------------------ reading

    public async Task<List<DocReview>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Set<DocReview>().OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
    }

    public async Task<DocReview?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Set<DocReview>().FindAsync([id], ct);
    }

    public async Task<List<DocReviewDocument>> AllVersionsAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Set<DocReviewDocument>().Where(d => d.ReviewId == id).OrderBy(d => d.Name).ThenBy(d => d.Version).ToListAsync(ct);
    }

    public async Task<List<DocReviewDocument>> CurrentDocumentsAsync(string id, CancellationToken ct = default) =>
        Current(await AllVersionsAsync(id, ct));

    public async Task<List<DocReviewQuestion>> QuestionsAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Set<DocReviewQuestion>().Where(q => q.ReviewId == id).OrderBy(q => q.Round).ThenBy(q => q.Number).ToListAsync(ct);
    }

    public async Task<List<DocReviewStep>> StepsAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Set<DocReviewStep>().Where(s => s.ReviewId == id).OrderBy(s => s.Id).ToListAsync(ct);
    }

    /// <summary>One Markdown file: the summary, the question table and every current document.</summary>
    public async Task<string> ExportAsync(string id, CancellationToken ct = default)
    {
        var r = await GetAsync(id, ct) ?? throw new FileNotFoundException();
        var docs = await CurrentDocumentsAsync(id, ct);
        var qs = (await QuestionsAsync(id, ct)).Where(q => q.Round == r.Round).ToList();
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(r.Title).AppendLine();
        sb.AppendLine($"Status: {r.Status}. Review rounds: {r.Round}. Drafter: {r.DrafterModel}. Reviewer: {r.ReviewerModel}.");
        if (r.ApprovedAt is { } at) sb.AppendLine($"Approved by the Owner: {at.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC.");
        sb.AppendLine();
        if (r.Summary.Length > 0) sb.AppendLine(r.Summary.Trim()).AppendLine();
        sb.AppendLine(QuestionTable(qs));
        sb.AppendLine("## Documents").AppendLine();
        foreach (var d in docs) sb.Append("### ").AppendLine(d.Name).AppendLine().AppendLine(d.Content.Trim()).AppendLine();
        return sb.ToString();
    }

    // ------------------------------------------------------------------ the engine

    private async Task EnqueueAsync(string id)
    {
        await _queue.Writer.WriteAsync(id);
        var r = await GetAsync(id);
        if (r != null) await PublishAsync(r);
    }

    private Task PublishAsync(DocReview r) =>
        _events.PublishAsync("docreview", new { r.Id, status = r.Status.ToString(), phase = r.Phase.ToString(), r.Round });

    /// <summary>
    /// Marks reviews that were mid-step when the platform stopped. Nothing restarts on its own: the Owner presses Retry.
    /// Each review and step is handled on its own: one that cannot be read or saved is reported to <paramref name="skipped"/> and left alone.
    /// </summary>
    internal async Task MarkInterruptedAsync(CancellationToken ct, Action<string, Exception>? skipped = null)
    {
        List<string> reviews; List<long> steps;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            reviews = await db.Set<DocReview>().Where(r => r.Status == DocReviewStatus.Running).Select(r => r.Id).ToListAsync(ct);
            steps = await db.Set<DocReviewStep>().Where(s => s.FinishedAt == null).Select(s => s.Id).ToListAsync(ct);
        }
        foreach (var id in reviews)
            try
            {
                await using var db = await _db.CreateDbContextAsync(ct);
                var r = await db.Set<DocReview>().FirstAsync(x => x.Id == id, ct);
                r.Status = DocReviewStatus.Failed; r.Error = "interrupted when Autonomix stopped; press Retry to continue";
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException) { skipped?.Invoke("kickoff review " + id, e); }
        foreach (var id in steps)
            try
            {
                await using var db = await _db.CreateDbContextAsync(ct);
                var s = await db.Set<DocReviewStep>().FirstAsync(x => x.Id == id, ct);
                s.FinishedAt = DateTime.UtcNow; s.Ok = false; s.Outcome = "interrupted";
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException) { skipped?.Invoke("kickoff review step " + id, e); }
    }

    /// <summary>Runs a review until it needs the Owner, is ready, fails or is cancelled.</summary>
    public async Task RunAsync(string id, CancellationToken stopping)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _running[id] = cts;
        try
        {
            for (var guard = 0; guard < 40; guard++)
            {
                var r = await GetAsync(id, cts.Token);
                if (r == null || r.Status != DocReviewStatus.Running) return;
                await PublishAsync(r);
                switch (r.Phase)
                {
                    case DocReviewPhase.Draft:
                        await DraftAsync(r, cts.Token);
                        await UpdateAsync(id, x => x.Phase = DocReviewPhase.Review, cts.Token);
                        break;
                    case DocReviewPhase.Review:
                    {
                        var qs = await ReviewAsync(r, cts.Token);
                        var gaps = qs.Count(q => q.Status == QuestionStatus.DrafterGap);
                        var owner = qs.Count(q => q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer == null);
                        await UpdateAsync(id, x => x.Phase = gaps > 0 && x.Round < x.MaxRounds ? DocReviewPhase.Fill : AfterGaps(x, owner), cts.Token);
                        break;
                    }
                    case DocReviewPhase.Fill:
                    {
                        var changed = await FillAsync(r, cts.Token);
                        if (changed > 0) { await UpdateAsync(id, x => x.Phase = DocReviewPhase.Review, cts.Token); break; }
                        var owner = (await QuestionsAsync(id, cts.Token)).Count(q => q.Round == r.Round && q.Status == QuestionStatus.OwnerDecision && q.OwnerAnswer == null);
                        await UpdateAsync(id, x => x.Phase = AfterGaps(x, owner), cts.Token);
                        break;
                    }
                    case DocReviewPhase.OwnerFill:
                        await OwnerFillAsync(r, cts.Token);
                        await UpdateAsync(id, x => x.Phase = DocReviewPhase.Review, cts.Token);
                        break;
                    case DocReviewPhase.Summary:
                        await SummaryAsync(r, cts.Token);
                        await UpdateAsync(id, x => { x.Phase = DocReviewPhase.Done; x.Status = DocReviewStatus.Ready; }, cts.Token);
                        break;
                    default:
                        return;
                }
            }
            await FailAsync(id, "stopped after too many steps");
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the Owner (or the review stopped being Running). On shutdown the review stays Running and is marked at the next start.
            if (!stopping.IsCancellationRequested) await CloseOpenStepsAsync(id, "cancelled by the Owner");
        }
        catch (Exception e) when (e is ProviderException or DocReviewException or JsonException or InvalidOperationException)
        {
            await CloseOpenStepsAsync(id, Trim(e.Message, 300));
            await FailAsync(id, e.Message);
        }
        finally
        {
            _running.TryRemove(id, out _);
            if (await GetAsync(id, CancellationToken.None) is { } done) await PublishAsync(done);
        }
    }

    /// <summary>After the drafter can do no more: wait for the Owner if only they can answer something, otherwise summarise.</summary>
    private static DocReviewPhase AfterGaps(DocReview x, int ownerQuestions)
    {
        if (ownerQuestions > 0) { x.Status = DocReviewStatus.NeedsOwner; return DocReviewPhase.OwnerFill; }
        return DocReviewPhase.Summary;
    }

    /// <summary>Applies a change only while the review is still running, so a cancel by the Owner is never overwritten.</summary>
    private async Task UpdateAsync(string id, Action<DocReview> change, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var r = await db.Set<DocReview>().FindAsync([id], ct);
        if (r == null || r.Status != DocReviewStatus.Running) throw new OperationCanceledException(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        change(r);
        r.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task FailAsync(string id, string error)
    {
        await using var db = await _db.CreateDbContextAsync();
        var r = await db.Set<DocReview>().FindAsync(id);
        if (r == null || r.Status != DocReviewStatus.Running) return;
        r.Status = DocReviewStatus.Failed; r.Error = Trim(error, 600); r.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await _evidence.AppendAsync(EvidenceKind.Observed, "docreview.failed", null, new { reviewId = id, phase = r.Phase.ToString(), round = r.Round });
    }

    private async Task CloseOpenStepsAsync(string id, string outcome)
    {
        await using var db = await _db.CreateDbContextAsync();
        foreach (var s in await db.Set<DocReviewStep>().Where(s => s.ReviewId == id && s.FinishedAt == null).ToListAsync())
        { s.FinishedAt = DateTime.UtcNow; s.Ok = false; s.Outcome = outcome; }
        await db.SaveChangesAsync();
    }

    // ------------------------------------------------------------------ steps

    private const string DrafterRules = """
        You write project kickoff documents in Markdown for a software team.
        Rules:
        - Never invent business decisions: scope boundaries, budget, dates, priorities, risk acceptance, people, commercial terms.
          Where such a decision is needed and you were not given it, write [OWNER DECISION NEEDED: <the question>] at that place.
        - Be concrete and consistent across documents. Use headings and short lists.
        - Use short lowercase file names ending in .md, for example overview.md, requirements.md.
        Reply with JSON only, no other text: {"documents":[{"name":"file-name.md","content":"...markdown..."}]}
        """;

    private async Task DraftAsync(DocReview r, CancellationToken ct)
    {
        var docs = await CurrentDocumentsAsync(r.Id, ct);
        var user = new StringBuilder("Brief from the project owner:\n\n").AppendLine(r.Brief).AppendLine();
        if (docs.Count == 0)
            user.AppendLine("Write the kickoff document set: 3 to 6 documents (for example overview, requirements, scope and non-goals, architecture, delivery plan, risks).");
        else
        {
            user.AppendLine("These documents already exist. Do not repeat or rewrite them. Write only the documents still missing for a complete kickoff set (there may be none: then reply {\"documents\":[]}).").AppendLine();
            AppendDocs(user, docs);
        }
        var reply = await AskJsonAsync<DocsReply>(r, DocReviewPhase.Draft, r.DrafterModel, DrafterRules, user.ToString(), ct);
        var existing = docs.Select(d => d.Name).ToHashSet();
        var fresh = (reply.Documents ?? []).Where(d => !existing.Contains(SafeName(d.Name))).ToList();
        var written = await ApplyAsync(r, fresh, DocSource.Drafted, ct);
        if (written == 0 && docs.Count == 0) throw new DocReviewException("the drafter returned no documents");
        await FinishStepAsync(r.Id, $"{written} document(s) drafted");
    }

    private const string ReviewerRules = """
        You review project kickoff documents before work starts. List the questions a team must have answered to start the work
        (10 to 30 questions covering goals, users, scope and non-goals, requirements, architecture, data, security, testing, delivery, risks and ownership).
        For each question choose one status:
        - "answered": the documents answer it. Give the document name, an exact quote copied character for character from that document
          (at most 300 characters) that answers it, and a one-sentence answer.
        - "drafter_gap": not answered, unclear or contradictory, and a writer could fix it from what the documents already say or from
          standard practice (missing detail, structure, inconsistency). Say what is missing in "gap".
        - "owner_decision": only the project owner can answer it (scope boundaries, budget, dates, priorities, risk acceptance, people,
          commercial terms). Never mark these as drafter_gap. Every [OWNER DECISION NEEDED: ...] marker is an owner_decision.
        Reply with JSON only, no other text:
        {"questions":[{"question":"...","status":"answered|drafter_gap|owner_decision","document":"name.md or null","quote":"exact text or null","answer":"one sentence or null","gap":"what is missing, or null"}]}
        """;

    private async Task<List<DocReviewQuestion>> ReviewAsync(DocReview r, CancellationToken ct)
    {
        var docs = await CurrentDocumentsAsync(r.Id, ct);
        if (docs.Count == 0) throw new DocReviewException("there are no documents to review");
        var round = r.Round + 1;
        var user = new StringBuilder();
        var previous = (await QuestionsAsync(r.Id, ct)).Where(q => q.Round == r.Round).ToList();
        if (previous.Count > 0)
        {
            user.AppendLine("Questions from the previous round. Keep the same wording where a question is still relevant, so progress can be compared:");
            foreach (var q in previous) user.Append("- ").AppendLine(q.Text);
            user.AppendLine();
        }
        AppendDocs(user, docs);
        var reply = await AskJsonAsync<ReviewReply>(r, DocReviewPhase.Review, r.ReviewerModel, ReviewerRules, user.ToString(), ct, round);
        var items = reply.Questions ?? [];
        if (items.Count == 0) throw new DocReviewException("the reviewer returned no questions");

        var ownerAnswers = previous.Where(q => q.OwnerAnswer != null).ToList();
        var list = new List<DocReviewQuestion>();
        foreach (var it in items.Take(60))
        {
            var text = Trim((it.Question ?? "").Trim(), 500);
            if (text.Length == 0) continue;
            var q = new DocReviewQuestion { ReviewId = r.Id, Round = round, Number = list.Count + 1, Text = text, Document = NullIfBlank(it.Document), Answer = NullIfBlank(it.Answer), Gap = NullIfBlank(it.Gap) };
            switch ((it.Status ?? "").Trim().ToLowerInvariant())
            {
                case "answered":
                    var found = FindQuote(docs, it.Document, it.Quote);
                    if (found != null) { q.Status = QuestionStatus.Answered; q.Document = found; q.Quote = Trim(it.Quote!.Trim(), 300); q.Gap = null; }
                    else
                    {
                        q.Status = QuestionStatus.DrafterGap; q.QuoteRejected = true;
                        q.Gap = "The reviewer said this is answered, but its quote is not in the documents, so the answer could not be confirmed.";
                    }
                    break;
                case "owner_decision":
                    q.Status = QuestionStatus.OwnerDecision; q.Answer = null;
                    break;
                default:
                    q.Status = QuestionStatus.DrafterGap; q.Answer = null;
                    break;
            }
            // An Owner answer given earlier stays attached to the same question if it comes back.
            if (q.Status == QuestionStatus.OwnerDecision && ownerAnswers.FirstOrDefault(o => Same(o.Text, q.Text)) is { } prior) q.OwnerAnswer = prior.OwnerAnswer;
            list.Add(q);
        }
        // Markers the drafter left are Owner questions even if the reviewer missed them.
        foreach (var d in docs)
            foreach (Match m in Marker.Matches(d.Content))
            {
                var mt = Trim(m.Groups[1].Value.Trim(), 500);
                if (mt.Length == 0 || list.Any(q => q.Status == QuestionStatus.OwnerDecision && (Same(q.Text, mt) || Norm(q.Text).Contains(Norm(mt), StringComparison.OrdinalIgnoreCase)))) continue;
                list.Add(new DocReviewQuestion { ReviewId = r.Id, Round = round, Number = list.Count + 1, Text = mt, Status = QuestionStatus.OwnerDecision, Document = d.Name, Gap = "Marked in the document as needing your decision." });
            }

        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            var cur = await db.Set<DocReview>().FindAsync([r.Id], ct);
            if (cur == null || cur.Status != DocReviewStatus.Running) throw new OperationCanceledException(new CancellationToken(true));
            db.AddRange(list);
            cur.Round = round; cur.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        var answered = list.Count(q => q.Status == QuestionStatus.Answered);
        var gaps = list.Count(q => q.Status == QuestionStatus.DrafterGap);
        var owner = list.Count(q => q.Status == QuestionStatus.OwnerDecision);
        var rejected = list.Count(q => q.QuoteRejected);
        await FinishStepAsync(r.Id, $"{list.Count} questions: {answered} answered, {gaps} for the drafter, {owner} for you" + (rejected > 0 ? $"; {rejected} quote(s) not found" : ""));
        await _evidence.AppendAsync(EvidenceKind.Observed, "docreview.round", null, new { reviewId = r.Id, round, questions = list.Count, answered, gaps, owner, quotesRejected = rejected }, ct);
        return list;
    }

    private async Task<int> FillAsync(DocReview r, CancellationToken ct)
    {
        var docs = await CurrentDocumentsAsync(r.Id, ct);
        var gaps = (await QuestionsAsync(r.Id, ct)).Where(q => q.Round == r.Round && q.Status == QuestionStatus.DrafterGap).ToList();
        if (gaps.Count == 0) return 0;
        var user = new StringBuilder("Revise the documents to close these gaps found by the reviewer. Change only what is needed.\n");
        user.AppendLine("Do not answer owner decisions: keep or add [OWNER DECISION NEEDED: ...] markers for them.");
        user.AppendLine("Return the FULL new content of each document you change. Leave unchanged documents out. You may add a new document if a gap needs one.").AppendLine();
        user.AppendLine("Gaps:");
        foreach (var g in gaps) user.Append("- ").Append(g.Text).Append(g.Gap != null ? " — " + g.Gap : "").AppendLine();
        user.AppendLine();
        AppendDocs(user, docs);
        var reply = await AskJsonAsync<DocsReply>(r, DocReviewPhase.Fill, r.DrafterModel, DrafterRules, user.ToString(), ct);
        var written = await ApplyAsync(r, reply.Documents ?? [], DocSource.Revised, ct);
        await FinishStepAsync(r.Id, written == 0 ? "no document changed" : $"{written} document(s) revised");
        return written;
    }

    private async Task OwnerFillAsync(DocReview r, CancellationToken ct)
    {
        var docs = await CurrentDocumentsAsync(r.Id, ct);
        var answered = (await QuestionsAsync(r.Id, ct)).Where(q => q.Round == r.Round && q.OwnerAnswer != null).ToList();
        var user = new StringBuilder("The project owner answered these questions. Write each answer into the right document, replacing any matching [OWNER DECISION NEEDED: ...] marker.\n");
        user.AppendLine("The owner's answers are final: use them as given and do not change their meaning. Return the FULL new content of each document you change.").AppendLine();
        foreach (var q in answered) user.Append("Question: ").AppendLine(q.Text).Append("Owner's answer: ").AppendLine(q.OwnerAnswer).AppendLine();
        AppendDocs(user, docs);
        var reply = await AskJsonAsync<DocsReply>(r, DocReviewPhase.OwnerFill, r.DrafterModel, DrafterRules, user.ToString(), ct);
        var written = await ApplyAsync(r, reply.Documents ?? [], DocSource.OwnerAnswers, ct);
        await FinishStepAsync(r.Id, $"{answered.Count} answer(s) written into {written} document(s)");
    }

    private const string SummaryRules = """
        You write the overview of a kickoff document review, in Markdown. Use only what the documents and the question list say.
        Write two sections and nothing else:
        "## Overview": one paragraph on what the project is and what the documents cover.
        "## Readiness": start with "Ready for kickoff" or "Not ready for kickoff", then up to five bullet points with the reasons,
        naming the open questions that matter most.
        The platform adds the full question table itself; do not repeat it.
        """;

    private async Task SummaryAsync(DocReview r, CancellationToken ct)
    {
        var docs = await CurrentDocumentsAsync(r.Id, ct);
        var qs = (await QuestionsAsync(r.Id, ct)).Where(q => q.Round == r.Round).ToList();
        var user = new StringBuilder("Question list (checked by the platform):\n\n").AppendLine(QuestionTable(qs)).AppendLine();
        AppendDocs(user, docs);
        var text = await AskAsync(r, DocReviewPhase.Summary, r.ReviewerModel, SummaryRules, user.ToString(), ct);
        text = StripFence(text).Trim();
        if (text.Length == 0) throw new DocReviewException("the reviewer returned an empty summary");
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            var cur = await db.Set<DocReview>().FindAsync([r.Id], ct);
            if (cur == null || cur.Status != DocReviewStatus.Running) throw new OperationCanceledException(new CancellationToken(true));
            cur.Summary = Trim(text, 20_000);
            await db.SaveChangesAsync(ct);
        }
        await FinishStepAsync(r.Id, "summary written");
    }

    // ------------------------------------------------------------------ model calls

    private sealed class DocsReply { public List<DocItem>? Documents { get; set; } }
    private sealed class DocItem { public string? Name { get; set; } public string? Content { get; set; } }
    private sealed class ReviewReply { public List<QuestionItem>? Questions { get; set; } }
    private sealed class QuestionItem
    {
        public string? Question { get; set; } public string? Status { get; set; } public string? Document { get; set; }
        public string? Quote { get; set; } public string? Answer { get; set; } public string? Gap { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private async Task<string> AskAsync(DocReview r, DocReviewPhase phase, string model, string system, string user, CancellationToken ct, int? round = null, List<ChatMessage>? extra = null)
    {
        if (extra == null)
        {
            await using var db = await _db.CreateDbContextAsync(ct);
            db.Add(new DocReviewStep { ReviewId = r.Id, Round = round ?? r.Round, Phase = phase, Model = model });
            await db.SaveChangesAsync(ct);
        }
        var messages = new List<ChatMessage> { new("system", system), new("user", user) };
        if (extra != null) messages.AddRange(extra);
        // No tools: the models only read the text they are given and return text.
        var res = await _models.ChatAsync(new ChatRequest(model, messages, [], CloudPurpose.DocumentReview), null, ct);
        return res.Content ?? "";
    }

    /// <summary>Asks for JSON. One retry if the reply is not JSON of the expected shape.</summary>
    private async Task<T> AskJsonAsync<T>(DocReview r, DocReviewPhase phase, string model, string system, string user, CancellationToken ct, int? round = null) where T : class
    {
        var text = await AskAsync(r, phase, model, system, user, ct, round);
        if (ParseJsonReply<T>(text) is { } ok) return ok;
        var again = await AskAsync(r, phase, model, system, user, ct, round,
            [new("assistant", Trim(text, 4000)), new("user", "That reply was not valid JSON in the required shape. Reply again with the JSON only.")]);
        var role = phase is DocReviewPhase.Review or DocReviewPhase.Summary ? "reviewer" : "drafter";
        return ParseJsonReply<T>(again) ?? throw new DocReviewException($"the {role} model did not reply with valid JSON (asked twice)");
    }

    public static T? ParseJsonReply<T>(string text) where T : class
    {
        var s = StripFence(text).Trim();
        var a = s.IndexOf('{'); var b = s.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try { return JsonSerializer.Deserialize<T>(s[a..(b + 1)], Json); }
        catch (JsonException) { return null; }
    }

    private async Task FinishStepAsync(string id, string outcome)
    {
        await using var db = await _db.CreateDbContextAsync();
        var s = await db.Set<DocReviewStep>().Where(x => x.ReviewId == id && x.FinishedAt == null).OrderByDescending(x => x.Id).FirstOrDefaultAsync();
        if (s == null) return;
        s.FinishedAt = DateTime.UtcNow; s.Ok = true; s.Outcome = outcome;
        await db.SaveChangesAsync();
    }

    // ------------------------------------------------------------------ documents

    private async Task<int> ApplyAsync(DocReview r, List<DocItem> items, DocSource source, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var all = await db.Set<DocReviewDocument>().Where(d => d.ReviewId == r.Id).ToListAsync(ct);
        var current = Current(all).ToDictionary(d => d.Name);
        var changes = new Dictionary<string, string>();
        foreach (var it in items)
        {
            var content = (it.Content ?? "").Replace("\r\n", "\n");
            if (string.IsNullOrWhiteSpace(content)) continue;
            string name;
            try { name = NormaliseName(it.Name ?? ""); } catch (DocReviewException) { continue; }
            if (current.TryGetValue(name, out var cur) && cur.Content.Trim() == content.Trim()) continue;
            changes[name] = content;
        }
        if (changes.Count == 0) return 0;
        var after = current.ToDictionary(kv => kv.Key, kv => kv.Value.Content);
        foreach (var (n, c) in changes) after[n] = c;
        CheckSizes(after.Values.ToList(), "the drafter's documents");
        foreach (var (n, c) in changes)
            db.Add(new DocReviewDocument
            {
                ReviewId = r.Id, Name = n, Content = c, Source = source, Round = r.Round,
                Version = (all.Where(d => d.Name == n).Select(d => (int?)d.Version).Max() ?? 0) + 1,
            });
        var rev = await db.Set<DocReview>().FindAsync([r.Id], ct);
        if (rev == null || rev.Status != DocReviewStatus.Running) throw new OperationCanceledException(new CancellationToken(true));
        await db.SaveChangesAsync(ct);
        return changes.Count;
    }

    private void CheckSizes(List<string> contents, string who = "the documents")
    {
        if (contents.Count > Limits.MaxDocuments) throw new DocReviewException($"{who} would be more than {Limits.MaxDocuments} documents");
        if (contents.Any(c => c.Length > Limits.MaxDocumentChars)) throw new DocReviewException($"a document in {who} is longer than {Limits.MaxDocumentChars:N0} characters");
        if (contents.Sum(c => c.Length) > Limits.MaxTotalChars) throw new DocReviewException($"{who} are longer than {Limits.MaxTotalChars:N0} characters in total");
    }

    private void CheckModel(string model, string role)
    {
        if (model.Length == 0) throw new DocReviewException($"choose a {role} model (or set Autonomix:DocumentReview:{(role == "drafter" ? "DrafterModel" : "ReviewerModel")})");
        try
        {
            var m = ModelRef.Parse(model);
            if (m.Provider != null) ProviderPolicy.Resolve(_opts, m.Provider, resolveNames: false, model: m.Model, purpose: CloudPurpose.DocumentReview);
            else if (OllamaGuard.LooksRemote(m.Model)) throw new ProviderException($"model '{m.Model}' is served from the cloud through Ollama; use a configured provider instead");
        }
        catch (ProviderException e) { throw new DocReviewException($"{role} model: {e.Message}"); }
    }

    internal static List<DocReviewDocument> Current(IEnumerable<DocReviewDocument> all) =>
        all.GroupBy(d => d.Name).Select(g => g.OrderByDescending(d => d.Version).First()).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();

    private static void AppendDocs(StringBuilder sb, IEnumerable<DocReviewDocument> docs)
    {
        sb.AppendLine("Documents:").AppendLine();
        foreach (var d in docs) sb.Append("=== ").Append(d.Name).AppendLine(" ===").AppendLine(d.Content.Trim()).AppendLine();
    }

    public static string NormaliseName(string raw)
    {
        var n = (raw ?? "").Trim().Replace('\\', '/');
        n = n[(n.LastIndexOf('/') + 1)..].ToLowerInvariant();
        n = Regex.Replace(n, "[^a-z0-9._-]+", "-").Trim('-', '.', '_');
        if (n.Length == 0) throw new DocReviewException("a document needs a name");
        if (!n.EndsWith(".md", StringComparison.Ordinal) && !n.EndsWith(".txt", StringComparison.Ordinal)) n += ".md";
        if (n.Length > 80) throw new DocReviewException($"document name '{n}' is longer than 80 characters");
        return n;
    }

    private static string SafeName(string? raw) { try { return NormaliseName(raw ?? ""); } catch (DocReviewException) { return ""; } }

    private static readonly Regex Marker = new(@"\[OWNER DECISION NEEDED:\s*([^\]]{1,500})\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The document that really contains the quote (the named one first), or null. Whitespace, Markdown emphasis and quote styles are ignored.</summary>
    internal static string? FindQuote(IReadOnlyList<DocReviewDocument> docs, string? named, string? quote)
    {
        var q = Norm(quote ?? "");
        if (q.Length < 8) return null;
        var name = SafeName(named);
        foreach (var d in docs.OrderBy(d => d.Name == name ? 0 : 1))
            if (Norm(d.Content).Contains(q, StringComparison.OrdinalIgnoreCase)) return d.Name;
        return null;
    }

    private static string Norm(string s)
    {
        s = s.Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u2013', '-').Replace('\u2014', '-');
        s = Regex.Replace(s, @"[*_`#>]", "");
        s = Regex.Replace(s, @"^\s*[-+]\s+", "", RegexOptions.Multiline);
        return Regex.Replace(s, @"\s+", " ").Trim().Trim('.', '"', '\'');
    }

    private static bool Same(string a, string b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);

    private static string StripFence(string s)
    {
        var t = s.Trim();
        var m = Regex.Match(t, @"^```[a-zA-Z]*\s*\n(.*)\n```\s*$", RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : t;
    }

    /// <summary>The question table, built from checked data (never from a model's own summary).</summary>
    public static string QuestionTable(IReadOnlyList<DocReviewQuestion> qs)
    {
        static string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Trim();
        var sb = new StringBuilder("## Questions and answers\n\n| # | Question | Status | Answer | Source |\n|---|---|---|---|---|\n");
        foreach (var q in qs)
        {
            var (status, answer, source) = q.Status switch
            {
                QuestionStatus.Answered => ("Answered", q.Answer ?? "", $"{q.Document}: \"{q.Quote}\""),
                QuestionStatus.OwnerDecision when q.OwnerAnswer != null => ("Your decision", q.OwnerAnswer, "Owner"),
                QuestionStatus.OwnerDecision => ("Open: needs your decision", q.Gap ?? "", q.Document ?? ""),
                _ => ("Open: gap", q.Gap ?? "", q.Document ?? ""),
            };
            sb.Append($"| {q.Number} | {Cell(q.Text)} | {status} | {Cell(answer)} | {Cell(source)} |\n");
        }
        return sb.ToString();
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim() == "null" ? null : Trim(s.Trim(), 1000);
    private static string Trim(string s, int max) => s.Length > max ? s[..max] + "…" : s;
}

/// <summary>Runs queued reviews one at a time.</summary>
public sealed class DocReviewRunner(DocReviewService svc, ILogger<DocReviewRunner> log) : BackgroundService
{
    /// <summary>Marks interrupted reviews before the host starts serving requests, so a new review is never mistaken for one.</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await svc.MarkInterruptedAsync(cancellationToken, (what, e) => log.LogError(e, "{What} could not be marked interrupted and was left as it is", what));
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var id in svc.Queue.ReadAllAsync(stoppingToken))
        {
            try { await svc.RunAsync(id, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { /* RunAsync records its own failures; keep the runner alive */ }
        }
    }
}
