using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Platform.Config;
using Autonomix.Tests.Support;
using Microsoft.AspNetCore.Builder;

namespace Autonomix.Tests;

/// <summary>
/// A measurement, not a test of behaviour: the demo bug, ten times, with the default model on a real local Ollama, a throw-away data folder and a
/// throw-away repository. It runs only when AMX_OLLAMA_MEASURE is set to a result file; it changes no prompt and no code.
/// </summary>
public class OllamaMeasurement
{
    [Fact]
    public async Task Demo_bug_ten_times_with_the_default_model()
    {
        var outFile = Environment.GetEnvironmentVariable("AMX_OLLAMA_MEASURE");
        if (string.IsNullOrEmpty(outFile)) return;
        var dataDir = Path.Combine(Path.GetTempPath(), "autonomix-ollama-" + Guid.NewGuid().ToString("N"));
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var app = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", dataDir, "--environment", "Production"],
            o => o.RunProfiles.Add(new RunProfile { Id = "py-unittest", Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 256,
                Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"] }));
        var lines = new List<string>();
        try
        {
            await ApiApp.InitialiseAsync(app); await app.StartAsync();
            using var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            c.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(dataDir, ApiApp.TokenFileName)).Trim());
            var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(dataDir, "repos"));
            var proj = await (await c.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = repo, baseRef = "main", verifyProfile = "py-unittest" })).Content.ReadFromJsonAsync<JsonElement>();
            var model = (await c.GetFromJsonAsync<JsonElement>("/api/status")).ToString();
            lines.Add("status: " + model[..Math.Min(400, model.Length)]);
            for (var i = 1; i <= 10; i++)
            {
                var sw = Stopwatch.StartNew();
                var wi = await (await c.PostAsJsonAsync("/api/work-items", new { projectId = proj.GetProperty("id").GetString(), title = "Fix add " + i,
                    prompt = "Fix add() in src/calc.py so the tests pass. Do not change the tests.", writeRoots = new[] { "src" } })).Content.ReadFromJsonAsync<JsonElement>();
                var id = wi.GetProperty("id").GetString();
                var start = await c.PostAsync($"/api/work-items/{id}/start", null);
                JsonElement last = default; var until = DateTime.UtcNow.AddMinutes(12);
                while (DateTime.UtcNow < until)
                {
                    last = await c.GetFromJsonAsync<JsonElement>("/api/work-items/" + id);
                    if (last.GetProperty("status").GetString() is "ReadyForOwner" or "NeedsWork" or "Failed") break;
                    await Task.Delay(1000);
                }
                var st = last.GetProperty("status").GetString();
                string G(string n) => last.TryGetProperty(n, out var v) ? v.ToString() : "";
                lines.Add($"{i}\t{st}\tsec={sw.Elapsed.TotalSeconds:F0}\tverification={G("verificationPassed")}\treview={G("reviewVerdict")}\tnote={G("note").Replace('\n', ' ')[..Math.Min(300, G("note").Length)]}");
                File.WriteAllLines(outFile, lines);
            }
        }
        finally { try { await app.StopAsync(); await app.DisposeAsync(); } catch { } File.WriteAllLines(outFile, lines); try { Directory.Delete(dataDir, true); } catch { } }
    }
}
