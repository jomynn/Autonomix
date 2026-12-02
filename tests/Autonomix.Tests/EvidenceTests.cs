using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Autonomix.Tests;

public class EvidenceTests
{
    [Fact]
    public async Task Chain_verifies_after_appends()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 5; i++) await ev.AppendAsync(EvidenceKind.Observed, "t", "task1", new { i });
        var c = await ev.VerifyChainAsync();
        Assert.True(c.Ok);
        Assert.Equal(5, c.Records);
    }

    [Fact]
    public async Task Edited_record_is_detected()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 4; i++) await ev.AppendAsync(EvidenceKind.Executed, "t", null, new { i });
        var f = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await f.CreateDbContextAsync())
            await db.Database.ExecuteSqlAsync($"UPDATE Evidence SET DataJson = {"{\"i\":99}"} WHERE Id = 2");
        var c = await ev.VerifyChainAsync();
        Assert.False(c.Ok);
        Assert.Equal(2, c.FirstBadId);
    }

    [Fact]
    public async Task Deleted_record_is_detected()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        for (var i = 0; i < 4; i++) await ev.AppendAsync(EvidenceKind.Executed, "t", null, new { i });
        var f = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await f.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM Evidence WHERE Id = 3");
        var c = await ev.VerifyChainAsync();
        Assert.False(c.Ok);
        Assert.Equal(4, c.FirstBadId);
    }

    [Fact]
    public async Task Concurrent_appends_keep_one_valid_chain()
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => ev.AppendAsync(EvidenceKind.Observed, "t", null, new { i })));
        var c = await ev.VerifyChainAsync();
        Assert.True(c.Ok);
        Assert.Equal(40, c.Records);
    }

    [Theory]
    [InlineData("key sk-abcdefghijklmnopqrstuvwxyz123456 end")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIabc\n-----END RSA PRIVATE KEY-----")]
    [InlineData("password=hunter2hunter2")]
    [InlineData("\"api_key\": \"abcdef123456\"")]
    [InlineData("token AKIAABCDEFGHIJKLMNOP")]
    public async Task Secrets_are_redacted_before_storage(string text)
    {
        using var h = new TestHost();
        var ev = h.Get<EvidenceService>();
        var rec = await ev.AppendAsync(EvidenceKind.Observed, "t", null, new { text });
        Assert.Contains(Redactor.Mask, rec.DataJson);
        Assert.DoesNotContain("hunter2hunter2", rec.DataJson);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz123456", rec.DataJson);
        Assert.DoesNotContain("MIIabc", rec.DataJson);
        Assert.DoesNotContain("AKIAABCDEFGHIJKLMNOP", rec.DataJson);
    }

    [Fact]
    public async Task Timestamps_read_back_are_marked_UTC_so_the_API_writes_a_Z_and_the_chain_still_verifies()
    {
        using var h = new TestHost();
        await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "x", null, new { a = 1 });
        await h.Get<EvidenceService>().AppendAsync(EvidenceKind.Observed, "y", null, new { a = 2 });
        await using var db = await h.Get<Microsoft.EntityFrameworkCore.IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var rec = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(db.Evidence);
        Assert.Equal(DateTimeKind.Utc, rec.At.Kind);
        Assert.EndsWith("Z", System.Text.Json.JsonSerializer.Serialize(rec.At).Trim('"'));
        var task = new AgentTask { StartedAt = DateTime.UtcNow };
        db.Tasks.Add(task); await db.SaveChangesAsync();
        await using var db2 = await h.Get<Microsoft.EntityFrameworkCore.IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var back = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(db2.Tasks);
        Assert.Equal(DateTimeKind.Utc, back.StartedAt!.Value.Kind);      // nullable columns too
        Assert.Null(back.FinishedAt);
        Assert.True((await h.Get<EvidenceService>().VerifyChainAsync()).Ok);
    }
}
