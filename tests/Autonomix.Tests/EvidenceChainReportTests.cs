using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Tests;

/// <summary>The chain walk goes on after a gap and says what it found on both sides of it.</summary>
public class EvidenceChainReportTests
{
    private static async Task SqlAsync(TestHost h, string sql)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
    }

    [Fact]
    public async Task A_gap_is_reported_and_the_records_after_it_are_still_checked_and_found_consistent()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 10; i++) await ev.AppendAsync(EvidenceKind.Observed, "t", null, new { i });
        await SqlAsync(h, "DELETE FROM \"Evidence\" WHERE \"Id\" = 5");

        var c = await ev.VerifyChainAsync();

        Assert.False(c.Ok);
        Assert.Equal(6, c.FirstBadId);
        Assert.Contains(c.Problems!, p => p.Id == 6 && p.Reason.StartsWith("gap or reorder: expected id 5"));
        Assert.Equal(9, c.Records);          // it walked to the end, not only to the gap
        Assert.True(c.LaterRecordsConsistent);   // records 7 to 10 follow each other and match their hashes
    }

    [Fact]
    public async Task A_record_after_a_gap_that_was_altered_is_reported_and_the_later_records_are_not_called_consistent()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 10; i++) await ev.AppendAsync(EvidenceKind.Observed, "t", null, new { i });
        await SqlAsync(h, "DELETE FROM \"Evidence\" WHERE \"Id\" = 3");
        await SqlAsync(h, "UPDATE \"Evidence\" SET \"DataJson\" = '{{\"i\":99}}' WHERE \"Id\" = 8");

        var c = await ev.VerifyChainAsync();

        Assert.False(c.Ok);
        Assert.Contains(c.Problems!, p => p.Id == 8 && p.Reason.Contains("does not match its hash"));
        Assert.False(c.LaterRecordsConsistent);
    }

    [Fact]
    public async Task A_healthy_log_has_no_problems_and_says_nothing_about_later_records()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 3; i++) await ev.AppendAsync(EvidenceKind.Observed, "t", null, new { i });
        var c = await ev.VerifyChainAsync();
        Assert.True(c.Ok);
        Assert.Empty(c.Problems!);
        Assert.Null(c.LaterRecordsConsistent);
        Assert.Equal("ok", c.Checkpoint!.Status);
    }
}
