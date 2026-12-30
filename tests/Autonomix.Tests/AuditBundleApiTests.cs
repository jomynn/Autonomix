using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Autonomix.Developer;
using Autonomix.Developer.Audit;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>ENH-005: GET /api/nodes/{id}/export over the real API, checked by the real command in another process.</summary>
public class AuditBundleApiTests
{
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private static async Task<(string Project, string Module, string Task, string Item)> BuildAsync(ApiFixture f, HttpClient c)
    {
        async Task<JsonElement> Ok(Task<HttpResponseMessage> call) { var r = await call; var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t).RootElement.Clone(); }
        var profile = (await Ok(c.GetAsync("/api/status"))).GetProperty("runProfiles")[0].GetString()!;
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(f.DataDir, "repos"), "bundle-" + Guid.NewGuid().ToString("N")[..6]);
        var project = Id(await Ok(c.PostAsJsonAsync("/api/projects", new { name = "bundle", repoPath = repo, baseRef = "main", verifyProfile = profile })));
        var module = Id(await Ok(c.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Module", name = "module" })));
        var task = Id(await Ok(c.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name = "task", parentNodeId = module })));
        var item = Id(await Ok(c.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "do it", prompt = "p", writeRoots = new[] { "src" }, nodeId = task })));
        return (project, module, task, item);
    }

    private static async Task<(int Exit, string Text)> CommandAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() };
        foreach (var a in args.Prepend(ChildHost.ApiDll())) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, text);
    }

    private static async Task WithHostAsync(Func<ApiFixture, HttpClient, Task> run)
    {
        var f = new ApiFixture();
        await f.InitializeAsync();
        try { using var c = f.Client(); await run(f, c); }
        finally { await f.DisposeAsync(); }
    }

    [Fact]
    public Task The_export_of_a_node_passes_the_offline_command_and_holds_its_work() => WithHostAsync(async (f, c) =>
    {
        var (_, module, task, item) = await BuildAsync(f, c);
        var ev = f.App.Services.GetRequiredService<EvidenceService>();
        var work = f.App.Services.GetRequiredService<WorkItemService>();
        await ev.AppendAsync(EvidenceKind.Observed, "schedule_created", null, new { id = "other work" });
        await work.SaveAuditAsync(item, new AuditReport("abc", false, [new AuditCheck("tests", "fail", "no", [])], "m", 1, DateTime.UtcNow), "audit_failed", null,
            new { id = item, diffSha = "abc", model = "m", checks = new[] { new { name = "tests", status = "fail" } } }, default);
        var before = (await ev.ListAsync(null, 500)).Count;

        foreach (var node in new[] { task, module })      // a parent's export holds what is under it
        {
            var r = await c.GetAsync($"/api/nodes/{node}/export");
            var bytes = await r.Content.ReadAsByteArrayAsync();
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            var b = JsonSerializer.Deserialize<AuditBundle>(bytes, AuditBundle.Json)!;
            Assert.Equal((AuditBundle.FormatName, 1, node), (b.Format, b.Version, b.Node.Id));
            Assert.Equal((item, "abc", false), (b.WorkItems.Single().Id, b.WorkItems.Single().Audit!.DiffSha, b.WorkItems.Single().Audit!.Passed));
            Assert.Contains(b.Chain.Records, x => x.Type == "schedule_created");
            Assert.DoesNotContain(b.Chain.NodeRecords, t => b.Chain.Records.Single(x => x.Id == t.Id).Type == "schedule_created");
            Assert.Contains(b.Chain.NodeRecords, t => b.Chain.Records.Single(x => x.Id == t.Id).Type == "audit_failed");
            Assert.Equal(b.Chain.LastId, b.Checkpoint.Id);

            var file = Path.Combine(Path.GetTempPath(), $"bundle-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllBytesAsync(file, bytes);
                var (exit, text) = await CommandAsync("--verify-bundle", file);
                Assert.True(exit == 0, text);
                await File.WriteAllBytesAsync(file, System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytes).Replace("audit_failed", "audit_passed")));
                (exit, text) = await CommandAsync("--verify-bundle", file);
                Assert.True(exit == 1, text);
            }
            finally { File.Delete(file); }
        }
        Assert.Equal(before, (await ev.ListAsync(null, 500)).Count);       // reading writes nothing
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/nodes/unknown/export")).StatusCode);
    });

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"diffSha\":\"d\",\"passed\":true,\"checks\":null,\"model\":\"m\",\"ms\":1,\"at\":\"2026-12-05T10:00:00Z\"}")]
    public Task A_stored_result_that_cannot_be_read_is_refused_with_the_reason(string audit) => WithHostAsync(async (f, c) =>
    {
        var (_, _, task, item) = await BuildAsync(f, c);
        await using (var db = await f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
        {
            (await db.Set<WorkItem>().SingleAsync(w => w.Id == item)).AuditJson = audit;
            await db.SaveChangesAsync();
        }
        var r = await c.GetAsync($"/api/nodes/{task}/export");
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains(item, await r.Content.ReadAsStringAsync());
    });

    [Fact]
    public Task A_path_or_token_of_this_machine_is_masked_and_its_record_is_not_reported_as_checked() => WithHostAsync(async (f, c) =>
    {
        var (_, _, task, item) = await BuildAsync(f, c);
        var ev = f.App.Services.GetRequiredService<EvidenceService>();
        await ev.AppendAsync(EvidenceKind.Observed, "verification_unavailable", null, new { id = item, error = $"cannot open {f.DataDir}/x and the token {f.Token}" });
        await using (var db = await f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
        {
            (await db.Set<WorkItem>().SingleAsync(w => w.Id == item)).Title = $"look in {f.DataDir}/repos";
            await db.SaveChangesAsync();
        }

        var text = await c.GetStringAsync($"/api/nodes/{task}/export");

        Assert.DoesNotContain(f.DataDir, text);
        Assert.DoesNotContain(f.Token, text);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('/') + "/", text);
        var r = AuditBundleVerifier.Verify(System.Text.Encoding.UTF8.GetBytes(text));
        Assert.True(r.Verdict == BundleVerdict.Incomplete, string.Join("; ", r.Problems));
        var held = r.Bundle!.Chain.Records.Single(x => x.Withheld);
        Assert.Equal("verification_unavailable", held.Type);
        Assert.Contains(r.NotChecked, n => n.Contains("#" + held.Id));
    });

    [Theory]
    [InlineData("a record was changed")]
    [InlineData("the checkpoint is gone")]
    [InlineData("the stored audit is not the recorded one")]
    public Task Nothing_is_exported_while_the_stored_evidence_does_not_hold(string what) => WithHostAsync(async (f, c) =>
    {
        var (_, _, task, item) = await BuildAsync(f, c);
        await using (var db = await f.App.Services.GetRequiredService<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
        {
            if (what.StartsWith("a record")) await db.Database.ExecuteSqlRawAsync("UPDATE \"Evidence\" SET \"DataJson\" = '[]' WHERE \"Id\" = 2");
            else if (what.StartsWith("the checkpoint")) File.Delete(Path.Combine(f.DataDir, CheckpointFile.Name));
            else
            {
                var w = await db.Set<WorkItem>().SingleAsync(x => x.Id == item);
                w.AuditJson = JsonSerializer.Serialize(new AuditReport("abc", true, [], "m", 1, DateTime.UtcNow), JsonOpts.Default);
                await db.SaveChangesAsync();
            }
        }
        var r = await c.GetAsync($"/api/nodes/{task}/export");
        Assert.True(r.StatusCode == HttpStatusCode.Conflict, $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        Assert.DoesNotContain("\"records\"", await r.Content.ReadAsStringAsync());
    });

    [Fact]
    public Task Exports_while_records_are_written_are_each_consistent() => WithHostAsync(async (f, c) =>
    {
        var (_, _, task, item) = await BuildAsync(f, c);
        var ev = f.App.Services.GetRequiredService<EvidenceService>();
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(async () => { for (var i = 0; !stop.IsCancellationRequested; i++) await ev.AppendAsync(EvidenceKind.Observed, i % 2 == 0 ? "audit_note" : "schedule_fired", null, new { id = item, i }); });
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var r = AuditBundleVerifier.Verify(await c.GetByteArrayAsync($"/api/nodes/{task}/export"));
                Assert.True(r.Verdict == BundleVerdict.Passed, string.Join("; ", r.Problems.Concat(r.NotChecked)));
            }
        }
        finally { stop.Cancel(); await writing; }
    });

    [DockerFact]
    public async Task A_whole_run_exports_and_verifies_with_its_verification_review_audit_and_decision()
    {
        var p = new FakeProvider()
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a + b" })
            .Say("Done.")
            .Call("submit_review", new { verdict = "pass", summary = "Correct.", findings = "" })
            .Say("Review submitted.")
            .Say("{\"verdict\":\"pass\",\"findings\":[]}");
        await using var h = await RuntimeHost.StartAsync(p);
        using var owner = h.Client();
        var project = Id(await h.OkAsync(owner.PostAsJsonAsync("/api/projects", new { name = "calc", repoPath = h.Repo, baseRef = "main", verifyProfile = RuntimeHost.Profile })));
        var node = Id(await h.OkAsync(owner.PostAsJsonAsync($"/api/projects/{project}/nodes", new { nodeType = "Task", name = "fix" })));
        var id = Id(await h.OkAsync(owner.PostAsJsonAsync("/api/work-items", new { projectId = project, title = "Fix add", prompt = "fix", writeRoots = new[] { "src" }, nodeId = node })));
        await h.OkAsync(owner.PostAsync($"/api/work-items/{id}/start", null));
        await h.WaitAsync(owner, id, "ReadyForOwner");
        await h.OkAsync(owner.PostAsync($"/api/work-items/{id}/audit", null));
        await h.OkAsync(owner.PostAsJsonAsync($"/api/work-items/{id}/owner-decision", new { accept = true, note = "ok" }));

        var r = AuditBundleVerifier.Verify(await owner.GetByteArrayAsync($"/api/nodes/{node}/export"));

        Assert.True(r.Verdict == BundleVerdict.Passed, string.Join("; ", r.Problems.Concat(r.NotChecked)));
        var w = r.Bundle!.WorkItems.Single();
        Assert.True(w.Verification!.Passed && w.Audit!.Passed && w.OwnerDecision == "accepted" && w.Reviews.Single().Verdict == "pass");
        Assert.True(w.DiffHashes is { Verified: { } v } d && d.Reviewed == v && d.Audited == v && d.Accepted == v);
        Assert.Contains(r.Bundle.Chain.NodeRecords, t => t.Via == "agent task");
    }

    [Fact]
    public Task A_read_token_cannot_export() => WithHostAsync(async (f, c) =>
    {
        var (_, _, task, _) = await BuildAsync(f, c);
        var made = await (await c.PostAsJsonAsync("/api/access-tokens", new { name = "r", scopes = new[] { "read" }, expiresInDays = 1 })).Content.ReadFromJsonAsync<JsonElement>();
        using var reader = f.Client(auth: false);
        reader.DefaultRequestHeaders.Authorization = new("Bearer", made.GetProperty("secret").GetString());
        foreach (var url in new[] { $"/api/nodes/{task}/export", $"/api/NODES/{task}/Export", $"/api/nodes/{task}/export/", $"/api/nodes/{task}/%65xport" })
            Assert.True((await reader.GetAsync(url)).StatusCode == HttpStatusCode.Forbidden, url);
    });
}
