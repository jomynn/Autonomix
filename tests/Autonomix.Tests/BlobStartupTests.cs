using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Tests.Support;
using Microsoft.Data.Sqlite;

namespace Autonomix.Tests;

/// <summary>Fix 1, point 3: one row holding a BLOB where a number or a date belongs must not stop startup, recovery or the Map.</summary>
public class BlobStartupTests
{
    private static void Exec(string dir, string sql)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    private static async Task<JsonElement> Json(Task<HttpResponseMessage> call)
    {
        var r = await call; var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task The_platform_starts_recovers_and_serves_the_Map_with_blobs_in_a_seeded_agent_and_a_stuck_work_item()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-blobstart-" + Guid.NewGuid().ToString("N"));
        try
        {
            string project, bad, good, node;
            using (var first = await ChildHost.StartAsync(dir))
            {
                Assert.False(first.Process.HasExited, first.Output);
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{first.Port}") };
                http.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dir, ApiApp.TokenFileName)).Trim());
                var profile = (await Json(http.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
                var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(dir, "repos"));
                project = (await Json(http.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = repo, baseRef = "main", verifyProfile = profile }))).GetProperty("id").GetString()!;
                node = (await Json(http.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Module", name = "m" }))).GetProperty("id").GetString()!;
                bad = (await Json(http.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "bad", prompt = "p", writeRoots = new[] { "src" } }))).GetProperty("id").GetString()!;
                good = (await Json(http.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "good", prompt = "p", writeRoots = new[] { "src" } }))).GetProperty("id").GetString()!;
                first.Kill();
            }
            Exec(dir, $"UPDATE \"Agents\" SET \"MaxIterations\" = CAST('12' AS BLOB) WHERE \"Name\" = 'Developer'");
            Exec(dir, $"UPDATE \"WorkItem\" SET \"Status\" = 'Developing', \"VerificationPassed\" = CAST('1' AS BLOB), \"CreatedAt\" = '2020-01-01 00:00:00' WHERE \"Id\" = '{bad}'");
            Exec(dir, $"UPDATE \"WorkItem\" SET \"Status\" = 'Developing' WHERE \"Id\" = '{good}'");

            using var second = await ChildHost.StartAsync(dir);
            Assert.False(second.Process.HasExited, second.Output);
            using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{second.Port}") };
            http2.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dir, ApiApp.TokenFileName)).Trim());
            Assert.Equal("Failed", (await Json(http2.GetAsync($"/api/work-items/{good}"))).GetProperty("status").GetString());   // recovered despite the bad one before it
            Assert.Contains(bad, second.Output);                                                                              // the bad one is named in the log
            await Json(http2.GetAsync($"/api/projects/{project}/map"));                                                       // the Map still answers
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
