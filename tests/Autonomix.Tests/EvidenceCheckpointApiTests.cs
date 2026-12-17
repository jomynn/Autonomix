using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>What the routes say about the checkpoint, and that reading never writes.</summary>
public class EvidenceCheckpointApiTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _f;
    public EvidenceCheckpointApiTests(ApiFixture f) => _f = f;

    private string CpFile => Path.Combine(_f.DataDir, "evidence.checkpoint");

    private static async Task<JsonElement> GetAsync(HttpClient c, string url)
    {
        var r = await c.GetAsync(url);
        Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode}");
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<(long Count, long Max)> EvidenceAsync()
    {
        await using var db = await _f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        return (await db.Evidence.LongCountAsync(), await db.Evidence.Select(x => x.Id).DefaultIfEmpty().MaxAsync());
    }

    private List<string> Listing() => Directory.EnumerateFileSystemEntries(_f.DataDir, "*", SearchOption.TopDirectoryOnly)
        .Where(p => !p.EndsWith(".log") && !IsSqliteInternal(p)).Select(p => Path.GetFileName(p) + ":" + (File.Exists(p) ? new FileInfo(p).Length : -1)).Order().ToList();

    // SQLite creates, resets and grows its own -wal/-shm files on its own schedule (CI saw them appear between two listings), so they are left out. The database file, the checkpoint and the other files are compared by size, and the evidence rows separately.
    private static bool IsSqliteInternal(string p) => p.EndsWith("-wal") || p.EndsWith("-shm");

    [Fact]
    public async Task Checking_through_a_read_token_the_status_route_and_the_project_list_writes_no_file_and_no_row()
    {
        using var owner = _f.Client();
        var token = (await owner.PostAsJsonAsync("/api/access-tokens", new { name = "cp" + Guid.NewGuid().ToString("N")[..6], scopes = new[] { "read" }, expiresInDays = 1 }));
        var secret = JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()!;
        using var reader = _f.Client(auth: false);
        reader.DefaultRequestHeaders.Authorization = new("Bearer", secret);

        // A token's first use in a period updates its own "last used" time: existing token bookkeeping, not evidence. Get that out of the way.
        await GetAsync(reader, "/api/evidence/verify");

        var checkpoint = File.ReadAllBytes(CpFile);
        var stamp = File.GetLastWriteTimeUtc(CpFile);
        var rows = await EvidenceAsync();
        var files = Listing();

        foreach (var c in new[] { reader, owner })
        {
            Assert.True((await GetAsync(c, "/api/evidence/verify")).GetProperty("ok").GetBoolean());
            await GetAsync(c, "/api/status");
            await GetAsync(c, "/api/projects");
            await GetAsync(c, "/api/evidence?take=5");
        }

        Assert.Equal(checkpoint, File.ReadAllBytes(CpFile));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(CpFile));
        Assert.Equal(rows, await EvidenceAsync());
        Assert.Equal(files, Listing());
    }

    [Fact]
    public async Task A_failed_a_missing_and_an_unreadable_checkpoint_all_make_ok_false_on_the_evidence_route_and_in_the_status()
    {
        using var owner = _f.Client();
        var good = File.ReadAllBytes(CpFile);
        try
        {
            var head = (await EvidenceAsync()).Max;
            async Task ExpectAsync(string status)
            {
                var v = await GetAsync(owner, "/api/evidence/verify");
                Assert.False(v.GetProperty("ok").GetBoolean(), status);
                Assert.Equal(status, v.GetProperty("checkpoint").GetProperty("status").GetString());
                Assert.False(string.IsNullOrEmpty(v.GetProperty("reason").GetString()));
                var s = await GetAsync(owner, "/api/status");
                Assert.False(s.GetProperty("evidenceChain").GetProperty("ok").GetBoolean(), "/api/status for " + status);
                Assert.Equal(status, s.GetProperty("evidenceChain").GetProperty("checkpoint").GetProperty("status").GetString());
            }

            File.Delete(CpFile);
            await ExpectAsync("missing");

            File.WriteAllText(CpFile, "not json");
            await ExpectAsync("unreadable");

            File.WriteAllText(CpFile, JsonSerializer.Serialize(new { format = 1, id = head, hash = new string('0', 64), count = head, at = DateTime.UtcNow, baseline = false, note = (string?)null, failure = (object?)null }));
            await ExpectAsync("failed");

            File.WriteAllBytes(CpFile, good);
            var ok = await GetAsync(owner, "/api/evidence/verify");
            Assert.True(ok.GetProperty("ok").GetBoolean());
        }
        finally { File.WriteAllBytes(CpFile, good); }
    }
}
