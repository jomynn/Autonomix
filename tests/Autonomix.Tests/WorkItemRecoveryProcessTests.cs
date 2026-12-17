using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Developer;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

/// <summary>N-2 with a real process: the platform is killed (SIGKILL) while a developer run is waiting for its model, then started again.</summary>
public class WorkItemRecoveryProcessTests
{
    [Fact]
    public async Task A_work_item_left_Developing_by_a_kill_is_given_back_to_the_Owner_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autonomix-kill-" + Guid.NewGuid().ToString("N"));
        // A "model" that accepts the request and never answers, so the run stays in progress until the process is killed.
        var hang = new TcpListener(IPAddress.Loopback, 0); hang.Start();
        var armed = false;
        var accepted = new TaskCompletionSource();
        var held = new List<TcpClient>();
        _ = Task.Run(async () => { while (true) { var c = await hang.AcceptTcpClientAsync(); lock (held) { held.Add(c); if (armed) accepted.TrySetResult(); } } });
        var model = $"http://127.0.0.1:{((IPEndPoint)hang.LocalEndpoint).Port}";
        try
        {
            string id;
            using (var first = await ChildHost.StartAsync(dir, "--Autonomix:Ollama:BaseUrl", model))
            {
                Assert.False(first.Process.HasExited, first.Output);
                using var http = Client(first, dir);
                var profile = (await Json(http.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
                var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(dir, "repos"));
                var project = (await Json(http.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = repo, baseRef = "main", verifyProfile = profile }))).GetProperty("id").GetString()!;
                id = (await Json(http.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "Fix add", prompt = "fix it", writeRoots = new[] { "src" } }))).GetProperty("id").GetString()!;
                lock (held) armed = true;                                    // /api/status above also probes the model: only count the run's request
                await Json(http.PostAsync($"/api/work-items/{id}/start", null));
                await accepted.Task.WaitAsync(TimeSpan.FromSeconds(60));   // the agent is now waiting for the model
                Assert.Equal("Developing", (await Json(http.GetAsync($"/api/work-items/{id}"))).GetProperty("status").GetString());

                first.Process.Kill(entireProcessTree: true);                // SIGKILL: no shutdown code runs
                Assert.True(await first.WaitForExitAsync(), "the child did not die");
            }
            lock (held) foreach (var c in held) c.Dispose();

            string noteAfterFirstRestart;
            long recordsAfterFirstRestart;
            using (var second = await ChildHost.StartAsync(dir, "--Autonomix:Ollama:BaseUrl", model))
            {
                Assert.False(second.Process.HasExited, second.Output + Dump(dir));
                using var http = Client(second, dir);
                var wi = await Json(http.GetAsync($"/api/work-items/{id}"));
                Assert.True("Failed" == wi.GetProperty("status").GetString(), second.Output + Dump(dir));
                noteAfterFirstRestart = wi.GetProperty("note").GetString()!;
                Assert.Contains("platform stopped", noteAfterFirstRestart);
                recordsAfterFirstRestart = await RecordsAsync(http, id);
                Assert.Equal(1, recordsAfterFirstRestart);
                second.Kill();
            }

            using (var third = await ChildHost.StartAsync(dir, "--Autonomix:Ollama:BaseUrl", model))
            {
                using var http = Client(third, dir);
                var wi = await Json(http.GetAsync($"/api/work-items/{id}"));
                Assert.Equal(("Failed", noteAfterFirstRestart), (wi.GetProperty("status").GetString(), wi.GetProperty("note").GetString()));
                Assert.Equal(1, await RecordsAsync(http, id));              // a second recovery adds no second record
            }
        }
        finally { hang.Stop(); try { Directory.Delete(dir, true); } catch { } }
    }

    private static string Dump(string dir)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open(); var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 'task', Id, Status, Kind FROM Tasks UNION ALL SELECT 'wi', Id, Status, DeveloperTaskId FROM WorkItem";
        using var r = cmd.ExecuteReader(); var sb = new System.Text.StringBuilder("\n");
        while (r.Read()) sb.AppendLine($"{r.GetString(0)} {r.GetString(1)} {r.GetString(2)} {r.GetValue(3)}");
        return sb.ToString();
    }

    private static HttpClient Client(ChildHost h, string dir)
    {
        var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{h.Port}") };
        c.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dir, ApiApp.TokenFileName)).Trim());
        return c;
    }

    private static async Task<JsonElement> Json(Task<HttpResponseMessage> call)
    {
        var r = await call; var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<long> RecordsAsync(HttpClient http, string id) =>
        (await Json(http.GetAsync("/api/evidence?take=500"))).EnumerateArray()
            .Count(e => e.GetProperty("type").GetString() == WorkItemService.RecoveredEvidenceType && e.GetProperty("dataJson").GetString()!.Contains(id));
}
