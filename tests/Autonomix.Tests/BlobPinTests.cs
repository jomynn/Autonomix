using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Fix 1, point 5: the JSON columns and the direct reads. Guards where they pass on the code before the change.</summary>
public class BlobTokenPinTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public BlobTokenPinTests(ApiFixture f) => _f = f;

    private async Task<(string Id, string Secret)> TokenAsync()
    {
        using var owner = _f.Client();
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name = "t" + Guid.NewGuid().ToString("N")[..6], scopes = new[] { "read" }, expiresInDays = 7 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (j.GetProperty("token").GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!);
    }

    private async Task<HttpStatusCode> CallAsync(string secret)
    {
        using var c = _f.Client(auth: false);
        c.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        return (await c.GetAsync("/api/agents")).StatusCode;
    }

    private async Task Sql(string sql)
    {
        await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public async Task Guard_a_blob_in_ScopesJson_authorises_nothing()
    {
        var (id, secret) = await TokenAsync();
        Assert.Equal(HttpStatusCode.OK, await CallAsync(secret));   // control
        await Sql($"UPDATE \"AccessToken\" SET \"ScopesJson\" = CAST(\"ScopesJson\" AS BLOB) WHERE \"Id\" = '{id}'");
        var code = await CallAsync(secret);
        Assert.NotEqual(HttpStatusCode.OK, code);
    }

    [Fact]
    public async Task A_blob_in_RevokedAt_or_ExpiresAt_does_not_leave_a_token_usable()
    {
        var (id, secret) = await TokenAsync();
        await Sql($"UPDATE \"AccessToken\" SET \"RevokedAt\" = CAST('2026-12-17 00:00:00' AS BLOB) WHERE \"Id\" = '{id}'");
        Assert.NotEqual(HttpStatusCode.OK, await CallAsync(secret));
        var (id2, secret2) = await TokenAsync();
        await Sql($"UPDATE \"AccessToken\" SET \"ExpiresAt\" = CAST('2099-01-01 00:00:00' AS BLOB) WHERE \"Id\" = '{id2}'");
        Assert.NotEqual(HttpStatusCode.OK, await CallAsync(secret2));
    }
}

public class BlobJsonPinTests
{
    private const string Verify = "py-unittest";

    private static TestHost Host() => new(o =>
    {
        o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
        o.RunProfiles.Add(new RunProfile { Id = Verify, Image = "python:3.13-alpine", TimeoutSeconds = 60, MemoryMb = 256, Command = ["python", "-m", "unittest"] });
    }, s => { s.AddSingleton<IModelProvider>(new FakeProvider()); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);

    private static async Task<(TestHost H, WorkItemService Svc, WorkItem Wi)> ItemAsync()
    {
        var h = Host();
        await h.Get<Autonomix.Platform.Agents.AgentService>().SeedDefaultsAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var p = await svc.CreateProjectAsync("calc", repo, "main", Verify);
        return (h, svc, await svc.CreateWorkItemAsync(p.Id, "t", "p", ["src"]));
    }

    private static async Task Sql(TestHost h, string sql)
    {
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public async Task Guard_a_blob_in_VerificationJson_does_not_start_a_review()
    {
        var (h, svc, wi) = await ItemAsync(); using var _ = h;
        var sha = (await svc.DiffAsync(wi, default)).Sha;
        await Sql(h, $"UPDATE \"WorkItem\" SET \"Status\" = 'Verifying', \"VerificationPassed\" = 1, \"VerifiedDiffSha\" = '{sha}', \"VerificationJson\" = CAST('x' AS BLOB) WHERE \"Id\" = '{wi.Id}'");
        await Assert.ThrowsAnyAsync<JsonException>(() => svc.StartReviewAsync(wi.Id));
        Assert.NotEqual(WorkItemStatus.Reviewing, (await svc.GetAsync(wi.Id))!.Status);
    }

    [Fact]
    public async Task Guard_a_blob_in_ReviewsJson_does_not_make_the_item_ready()
    {
        var (h, svc, wi) = await ItemAsync(); using var _ = h;
        var sha = (await svc.DiffAsync(wi, default)).Sha;
        await Sql(h, $"UPDATE \"WorkItem\" SET \"Status\" = 'Reviewing', \"VerificationPassed\" = 1, \"VerifiedDiffSha\" = '{sha}', \"ReviewsJson\" = CAST('[]' AS BLOB) WHERE \"Id\" = '{wi.Id}'");
        var finalise = typeof(WorkItemService).GetMethod("FinaliseAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await Assert.ThrowsAnyAsync<JsonException>(() => (Task)finalise.Invoke(svc, [wi.Id, CancellationToken.None])!);
        Assert.Equal(WorkItemStatus.Reviewing, (await svc.GetAsync(wi.Id))!.Status);
    }

    [Fact]
    public async Task Guard_a_blob_in_WriteRootsJson_makes_nothing_writable_and_starts_no_run()
    {
        var (h, svc, wi) = await ItemAsync(); using var _ = h;
        await Sql(h, $"UPDATE \"WorkItem\" SET \"WriteRootsJson\" = CAST('[\"src\"]' AS BLOB) WHERE \"Id\" = '{wi.Id}'");
        await Assert.ThrowsAnyAsync<JsonException>(() => svc.StartDeveloperAsync(wi.Id));
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        Assert.Equal(0, await db.Tasks.CountAsync());
    }

    [Fact]
    public async Task Guard_a_blob_in_ReviewerChainJson_cannot_be_resolved_into_reviewers()
    {
        var (h, svc, wi) = await ItemAsync(); using var _ = h;
        var sha = (await svc.DiffAsync(wi, default)).Sha;
        await Sql(h, $"UPDATE \"WorkItem\" SET \"Status\" = 'Verifying', \"VerificationPassed\" = 1, \"VerifiedDiffSha\" = '{sha}', \"VerificationJson\" = 'x', \"ReviewerChainJson\" = CAST('[]' AS BLOB) WHERE \"Id\" = '{wi.Id}'");
        await Assert.ThrowsAnyAsync<JsonException>(() => svc.StartReviewAsync(wi.Id));
    }
}

/// <summary>The checkpoint baseline reads the database by hand, around the BLOB guard.</summary>
public class BlobBaselineTests
{
    private static (string Dir, SqliteConnection Conn) Db(string hashSql)
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-blobbase-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var conn = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE TABLE \"Evidence\" (\"Id\" INTEGER PRIMARY KEY, \"Hash\" TEXT NOT NULL); INSERT INTO \"Evidence\" VALUES (1, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'), (2, {hashSql});";
        cmd.ExecuteNonQuery();
        return (dir, conn);
    }

    private static void Apply(SqliteConnection c) { using var t = c.BeginTransaction(); CheckpointBaseline.Apply(c, t); t.Commit(); }

    [Fact]
    public void Head_with_a_text_hash_takes_the_baseline_and_with_a_blob_hash_refuses()
    {
        var (dir, c) = Db("'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'");
        try
        {
            Apply(c);
            Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", CheckpointFile.Read(CheckpointFile.PathIn(dir)).Data!.Hash);   // control
        }
        finally { c.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }

        var (dir2, c2) = Db("CAST('bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' AS BLOB)");
        try
        {
            Assert.Throws<InvalidCastException>(() => Apply(c2));
            Assert.False(File.Exists(CheckpointFile.PathIn(dir2)));   // nothing was taken
        }
        finally { c2.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(dir2, true); }
    }

    [Fact]
    public void Guard_HashAt_a_blob_hash_is_no_such_record_and_latches_the_failure()
    {
        var (dir, c) = Db("'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'");
        try
        {
            using (var cmd = c.CreateCommand()) { cmd.CommandText = "UPDATE \"Evidence\" SET \"Hash\" = CAST(\"Hash\" AS BLOB) WHERE \"Id\" = 1"; cmd.ExecuteNonQuery(); }
            CheckpointFile.Write(CheckpointFile.PathIn(dir), CheckpointFile.New(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 1, baseline: false, note: null), flush: true);
            Apply(c);
            var read = CheckpointFile.Read(CheckpointFile.PathIn(dir)).Data!;
            Assert.NotNull(read.Failure);
            Assert.Equal(1, read.Id);   // the checkpoint did not move
        }
        finally { c.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }
}
