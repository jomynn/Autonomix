using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Config;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// Fix 1 (audit P1-3): a BLOB never yields a usable date, boolean, number or GUID. BlobGuard decides by storage class, as it does for text.
/// Source: <c>BlobGuardReader</c> (every typed getter and <c>GetFieldValue&lt;T&gt;</c>).
/// </summary>
public class BlobTypedReadTests
{
    private const string Verify = "py-unittest";

    private static TestHost Host() => new(o =>
    {
        o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
        o.RunProfiles.Add(new RunProfile { Id = Verify, Image = "python:3.13-alpine", TimeoutSeconds = 60, MemoryMb = 256, Command = ["python", "-m", "unittest"] });
    }, s => { s.AddSingleton<IModelProvider>(new FakeProvider()); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);

    private static Task<AutonomixDb> Db(TestHost h) => h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
    private static async Task Sql(TestHost h, string sql) { await using var db = await Db(h); await db.Database.ExecuteSqlRawAsync(sql); }

    // ---------- the reader ----------

    [Theory]
    [InlineData("DateTime", "2026-12-17 00:00:00")]
    [InlineData("DateTimeOffset", "2026-12-17 00:00:00+00:00")]
    [InlineData("Boolean", "1")]
    [InlineData("Int32", "7")]
    [InlineData("Int64", "7")]
    [InlineData("Double", "1.5")]
    [InlineData("Decimal", "1.5")]
    [InlineData("Guid", "6f9619ff-8b86-d011-b42d-00c04fc964ff")]
    [InlineData("NullableDateTime", "2026-12-17 00:00:00")]
    [InlineData("NullableBoolean", "1")]
    public async Task A_blob_is_never_read_as_a_typed_value(string type, string text)
    {
        using var h = Host();
        await using var db = await Db(h);
        var sql = $"SELECT CAST('{text}' AS BLOB) AS \"Value\"";
        // Control: the same text, stored as text, reads as the type. Then as a BLOB it must not.
        async Task<object?> Read(string s) => type switch
        {
            "DateTime" => (await db.Database.SqlQueryRaw<DateTime>(s).ToListAsync()).Single(),
            "DateTimeOffset" => (await db.Database.SqlQueryRaw<DateTimeOffset>(s).ToListAsync()).Single(),
            "Boolean" => (await db.Database.SqlQueryRaw<bool>(s).ToListAsync()).Single(),
            "Int32" => (await db.Database.SqlQueryRaw<int>(s).ToListAsync()).Single(),
            "Int64" => (await db.Database.SqlQueryRaw<long>(s).ToListAsync()).Single(),
            "Double" => (await db.Database.SqlQueryRaw<double>(s).ToListAsync()).Single(),
            "Decimal" => (await db.Database.SqlQueryRaw<decimal>(s).ToListAsync()).Single(),
            "Guid" => (await db.Database.SqlQueryRaw<Guid>(s).ToListAsync()).Single(),
            "NullableDateTime" => (await db.Database.SqlQueryRaw<DateTime?>(s).ToListAsync()).Single(),
            _ => (await db.Database.SqlQueryRaw<bool?>(s).ToListAsync()).Single(),
        };
        Assert.NotNull(await Read(sql.Replace("CAST('" + text + "' AS BLOB)", "'" + text + "'")));
        await Assert.ThrowsAsync<InvalidCastException>(() => Read(sql));
    }

    [Fact]
    public async Task Bytes_and_text_reads_of_a_blob_are_as_before()
    {
        using var h = Host();
        await using var db = await Db(h);
        Assert.Equal(BlobGuardInterceptor.Value, (await db.Database.SqlQueryRaw<string>("SELECT CAST('x' AS BLOB) AS \"Value\"").ToListAsync()).Single());
        Assert.Equal(new byte[] { (byte)'x' }, (await db.Database.SqlQueryRaw<byte[]>("SELECT CAST('x' AS BLOB) AS \"Value\"").ToListAsync()).Single());
        Assert.Null((await db.Database.SqlQueryRaw<DateTime?>("SELECT NULL AS \"Value\"").ToListAsync()).Single());
    }

    // ---------- the graph ----------

    private sealed record Built(TestHost H, WorkItemService Svc, Project P, string Task, string Next, string ItemId) : IDisposable
    {
        public void Dispose() => H.Dispose();
    }

    private static async Task<Built> BuildAsync()
    {
        var h = Host();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("calc", repo, "main", Verify);
        var store = h.Get<TaskGraphStore>();
        var module = await store.AddNodeAsync(project.Id, null, NodeType.Module, "m");
        var task = await store.AddNodeAsync(project.Id, module.Id, NodeType.Task, "t");
        var next = await store.AddNodeAsync(project.Id, module.Id, NodeType.Task, "next");
        await store.AddDependencyAsync(task.Id, next.Id);
        var wi = await svc.CreateWorkItemAsync(project.Id, "Do t", "p", ["src"], nodeId: task.Id);
        await Sql(h, $"UPDATE \"WorkItem\" SET \"CompletedAt\" = '2026-12-17 00:00:00', \"CompletionMethod\" = 'VerifiedMerge', \"CompletedCommit\" = 'abcdef1', \"Status\" = 'ReadyForOwner', \"OwnerDecision\" = 'accepted' WHERE \"Id\" = '{wi.Id}'");
        return new Built(h, svc, project, task.Id, next.Id, wi.Id);
    }

    [Fact]
    public async Task A_completion_stored_with_a_blob_date_is_not_verified_and_unlocks_nothing_while_the_rest_stays_readable()
    {
        using var b = await BuildAsync();
        var store = b.H.Get<TaskGraphStore>();
        var good = await store.ViewAsync(b.P.Id);
        Assert.Equal(CompletionMethod.VerifiedMerge, good.Nodes.Single(n => n.Node.Id == b.Task).Completion);   // control: as text it is done
        Assert.True(good.Nodes.Single(n => n.Node.Id == b.Next).CanStart);

        await Sql(b.H, $"UPDATE \"WorkItem\" SET \"CompletedAt\" = CAST(\"CompletedAt\" AS BLOB) WHERE \"Id\" = '{b.ItemId}'");

        var view = await store.ViewAsync(b.P.Id);   // the project stays readable
        var task = view.Nodes.Single(n => n.Node.Id == b.Task);
        var next = view.Nodes.Single(n => n.Node.Id == b.Next);
        Assert.NotEqual(CompletionMethod.VerifiedMerge, task.Completion);
        Assert.False(task.UnlockEligible);
        Assert.NotEqual(NodeStatus.Done, task.Status);
        Assert.False(next.CanStart);
        Assert.NotEqual(NodeStatus.Available, next.Status);
        Assert.False(view.Complete);
        Assert.Equal(3, view.Nodes.Count);   // module and both tasks, nothing dropped
    }

    [Theory]
    [InlineData("VerificationPassed")]
    [InlineData("AuditPassed")]
    public async Task A_blob_boolean_does_not_read_as_true(string column)
    {
        using var b = await BuildAsync();
        await Sql(b.H, $"UPDATE \"WorkItem\" SET \"{column}\" = CAST('1' AS BLOB) WHERE \"Id\" = '{b.ItemId}'");
        await Assert.ThrowsAsync<InvalidCastException>(() => b.Svc.GetAsync(b.ItemId));
    }

    [Fact]
    public async Task The_Map_marks_a_work_item_with_a_blob_boolean_unreadable_and_goes_on()
    {
        using var b = await BuildAsync();
        await Sql(b.H, $"UPDATE \"WorkItem\" SET \"CompletedAt\" = NULL, \"VerificationPassed\" = CAST('1' AS BLOB) WHERE \"Id\" = '{b.ItemId}'");
        var view = await b.H.Get<TaskGraphStore>().ViewAsync(b.P.Id);
        Assert.False(view.Complete);
        Assert.NotEqual(NodeStatus.Done, view.Nodes.Single(n => n.Node.Id == b.Task).Status);
        Assert.Equal(3, view.Nodes.Count);
    }

    // ---------- pins from the audit: already correct ----------

    [Fact]
    public async Task Guard_a_blob_in_GrantsJson_gives_no_grants()
    {
        using var h = Host();
        var (agent, _) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(["read_file"], [], []));
        Assert.Equal(["read_file"], agent.GetGrants().Tools);
        await Sql(h, $"UPDATE \"Agents\" SET \"GrantsJson\" = CAST(\"GrantsJson\" AS BLOB) WHERE \"Id\" = '{agent.Id}'");
        await using var db = await Db(h);
        var read = await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.Id);
        // Either no grants or a refusal to read them; never the grants the bytes spell.
        var tools = Record.Exception(() => read.GetGrants()) == null ? read.GetGrants().Tools : [];
        Assert.Empty(tools);
    }

    [Fact]
    public async Task Guard_a_blob_in_OwnerDecision_is_not_accepted()
    {
        using var b = await BuildAsync();
        await Sql(b.H, $"UPDATE \"WorkItem\" SET \"CompletedAt\" = NULL, \"OwnerDecision\" = CAST('accepted' AS BLOB) WHERE \"Id\" = '{b.ItemId}'");
        var wi = (await b.Svc.GetAsync(b.ItemId))!;
        Assert.NotEqual("accepted", wi.OwnerDecision);
    }

    [Fact]
    public async Task Startup_marking_of_interrupted_kickoff_reviews_skips_a_damaged_review_and_still_marks_the_others()
    {
        using var h = Host();
        string bad, good;
        await using (var db = await Db(h))
        {
            var a = new Autonomix.Platform.Kickoff.DocReview { Title = "a", CreatedAt = DateTime.UtcNow.AddDays(-2) };
            var b = new Autonomix.Platform.Kickoff.DocReview { Title = "b" };
            db.AddRange(a, b); await db.SaveChangesAsync(); bad = a.Id; good = b.Id;
        }
        await Sql(h, $"UPDATE \"DocReview\" SET \"Round\" = CAST('1' AS BLOB) WHERE \"Id\" = '{bad}'");
        var skipped = new List<string>();
        var svc = h.Get<Autonomix.Platform.Kickoff.DocReviewService>();
        var mark = typeof(Autonomix.Platform.Kickoff.DocReviewService).GetMethod("MarkInterruptedAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)mark.Invoke(svc, [CancellationToken.None, (Action<string, Exception>)((w, e) => skipped.Add(w))])!;
        Assert.Contains(skipped, w => w.Contains(bad));
        Assert.DoesNotContain(skipped, w => w.Contains(good));
        await Task.CompletedTask;
        await using var check = await Db(h);
        Assert.Equal(Autonomix.Platform.Kickoff.DocReviewStatus.Failed, (await check.Set<Autonomix.Platform.Kickoff.DocReview>().AsNoTracking().SingleAsync(r => r.Id == good)).Status);
    }
}
