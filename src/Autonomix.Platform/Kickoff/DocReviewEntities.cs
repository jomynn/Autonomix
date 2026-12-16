using Autonomix.Platform.Persistence;

namespace Autonomix.Platform.Kickoff;

/// <summary>Running: the platform is working on the next step. NeedsOwner: questions only the Owner can answer. Ready: summary written, waiting for approval.</summary>
public enum DocReviewStatus { Running, NeedsOwner, Ready, Approved, Failed, Cancelled, Unrecognized }

/// <summary>The step a review is on (or will resume at after a failure).</summary>
public enum DocReviewPhase { Draft, Review, Fill, OwnerFill, Summary, Done }

public enum DocSource { Imported, Drafted, Revised, OwnerAnswers }

/// <summary>
/// Answered: the documents answer it and the quote was found in them. DrafterGap: missing or unclear, the drafter may fix it.
/// OwnerDecision: only the Owner can answer it; the drafter never does.
/// </summary>
public enum QuestionStatus { Answered, DrafterGap, OwnerDecision }

/// <summary>One document review before a project kickoff.</summary>
public sealed class DocReview : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Brief { get; set; } = "";
    public string DrafterModel { get; set; } = "";
    public string ReviewerModel { get; set; } = "";
    [StrictText(DocReviewStatus.Unrecognized)]
    public DocReviewStatus Status { get; set; } = DocReviewStatus.Running;
    public DocReviewPhase Phase { get; set; } = DocReviewPhase.Review;
    /// <summary>Review rounds completed.</summary>
    public int Round { get; set; }
    public int MaxRounds { get; set; } = 3;
    /// <summary>The model's overview and readiness verdict. The question table is built by the platform from checked data.</summary>
    public string Summary { get; set; } = "";
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ApprovedAt { get; set; }
}

/// <summary>A version of one document. The newest version of each name is the current document; older ones are kept for comparison.</summary>
public sealed class DocReviewDocument : IEntity
{
    public long Id { get; set; }
    public string ReviewId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public string Content { get; set; } = "";
    public DocSource Source { get; set; }
    /// <summary>Review round after which this version was written (0 = before the first review).</summary>
    public int Round { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DocReviewQuestion : IEntity
{
    public long Id { get; set; }
    public string ReviewId { get; set; } = "";
    public int Round { get; set; }
    public int Number { get; set; }
    public string Text { get; set; } = "";
    public QuestionStatus Status { get; set; }
    public string? Document { get; set; }
    /// <summary>Exact text from the document that answers the question. Only kept when it was found in the document.</summary>
    public string? Quote { get; set; }
    public string? Answer { get; set; }
    public string? Gap { get; set; }
    /// <summary>The reviewer said "answered" but its quote was not in the documents, so the platform moved it back to a gap.</summary>
    public bool QuoteRejected { get; set; }
    public string? OwnerAnswer { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One model call in a review, for the timeline. Never holds document text.</summary>
public sealed class DocReviewStep : IEntity
{
    public long Id { get; set; }
    public string ReviewId { get; set; } = "";
    public int Round { get; set; }
    public DocReviewPhase Phase { get; set; }
    public string Model { get; set; } = "";
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }
    public bool? Ok { get; set; }
    public string Outcome { get; set; } = "";
}
