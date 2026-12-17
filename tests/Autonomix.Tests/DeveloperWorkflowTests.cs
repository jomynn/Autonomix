using System.Text.Json;
using Autonomix.Developer;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Autonomix.Tests;

[Collection("docker")]
public partial class DeveloperWorkflowTests
{
    private const string Verify = "py-unittest";

    private static TestHost Host(FakeProvider p) => new(o =>
    {
        o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
        o.RunProfiles.Add(new RunProfile
        {
            Id = Verify, Image = DockerFactAttribute.Image, TimeoutSeconds = 60, MemoryMb = 256,
            Command = ["python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v"],
        });
    }, s => { s.AddSingleton<IModelProvider>(p); s.AddAutonomixDeveloper(); }, DeveloperServices.Assembly);

    private sealed record Setup(TestHost H, WorkItemService Svc, Project Project, string Repo, string BaseSha);

    private static async Task<Setup> SetupAsync(FakeProvider p)
    {
        var h = Host(p);
        await h.StartEngineAsync();
        await h.Get<AgentService>().SeedDefaultsAsync();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("calc", repo, "main", Verify);
        return new Setup(h, svc, project, repo, await RepoFixture.GitAsync(repo, "rev-parse", "main"));
    }

    private static async Task<WorkItem> WaitStatusAsync(WorkItemService svc, string id, params WorkItemStatus[] want)
    {
        var until = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < until)
        {
            var w = (await svc.GetAsync(id))!;
            if (want.Contains(w.Status)) return w;
            await Task.Delay(100);
        }
        var last = (await svc.GetAsync(id))!;
        throw new TimeoutException($"work item stuck in {last.Status}: {last.Note}");
    }

    private static readonly string Task1 = "Fix add() in src/calc.py so the tests pass. Do not change the tests.";

    private static FakeProvider Dev(FakeProvider p) => p
        .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a + b" })
        .Call("run_profile", new { profile = Verify })
        .Say("I changed add() to return a + b and ran the tests.");

    // ---- the accepted diff hash, with the audit gate off (real git, no container) ----

    [Fact]
    public async Task Accepting_records_the_diff_hash_rejecting_clears_it_and_an_unreadable_worktree_does_not_block_accept()
    {
        using var h = Host(new FakeProvider());
        h.Get<IOptions<AutonomixOptions>>().Value.Audit.Required = false;
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var svc = h.Get<WorkItemService>();
        var project = await svc.CreateProjectAsync("calc", repo, "main", Verify);
        var wi = await svc.CreateWorkItemAsync(project.Id, "Fix add", Task1, ["src"]);
        await File.WriteAllTextAsync(Path.Combine(wi.WorktreePath, "src", "calc.py"), RepoFixture.FixedCalc);
        await using (var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync())
        {
            (await db.Set<WorkItem>().SingleAsync()).Status = WorkItemStatus.ReadyForOwner;
            await db.SaveChangesAsync();
        }

        var accepted = await svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        Assert.Equal((await svc.DiffAsync(accepted, default)).Sha, accepted.AcceptedDiffSha);
        Assert.Null((await svc.RecordOwnerDecisionAsync(wi.Id, false, "", "owner")).AcceptedDiffSha);

        Directory.Delete(wi.WorktreePath, recursive: true);
        var blind = await svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner");
        Assert.Equal(("accepted", null), (blind.OwnerDecision, blind.AcceptedDiffSha));
    }

    // ---- the full happy path (real git, real container) ----

    [DockerFact]
    public async Task Developer_fixes_bug_platform_verifies_reviewer_passes_and_the_Owner_decides()
    {
        var p = Dev(new FakeProvider())
            .Call("get_diff", new { })
            .Call("submit_review", new { verdict = "pass", summary = "Minimal, correct fix.", findings = "" })
            .Say("Review submitted.")
            .Say("{\"verdict\":\"pass\",\"findings\":[]}");          // the local audit's security review
        var s = await SetupAsync(p);
        using var _ = s.H;

        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        Assert.True(Directory.Exists(wi.WorktreePath));
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);

        Assert.True(done.Status == WorkItemStatus.ReadyForOwner, $"{done.Status}: {done.Note}");
        Assert.True(done.VerificationPassed);
        Assert.Equal("pass", done.ReviewVerdict);
        Assert.Equal(done.VerifiedDiffSha, done.ReviewedDiffSha);
        var report = JsonSerializer.Deserialize<VerificationReport>(done.VerificationJson!, JsonOpts.Default)!;
        Assert.Equal(new[] { "src/calc.py" }, report.ChangedFiles);
        Assert.Equal((2, 0, 0, 2), (report.Passed, report.Failed, report.Skipped, report.Total));

        // the worktree has the fix; the Owner's branch and the tests are untouched
        Assert.Equal(RepoFixture.FixedCalc, File.ReadAllText(Path.Combine(wi.WorktreePath, "src", "calc.py")));
        Assert.Equal(RepoFixture.Tests, File.ReadAllText(Path.Combine(wi.WorktreePath, "tests", "test_calc.py")));
        Assert.Equal(s.BaseSha, await RepoFixture.GitAsync(s.Repo, "rev-parse", "main"));
        Assert.Equal(RepoFixture.BuggyCalc, File.ReadAllText(Path.Combine(s.Repo, "src", "calc.py")));
        Assert.Equal(wi.Branch, (await RepoFixture.GitAsync(s.Repo, "branch", "--list", "autonomix/*")).TrimStart('*', '+', ' '));
        Assert.Equal(s.BaseSha, await RepoFixture.GitAsync(wi.WorktreePath, "rev-parse", "HEAD"));   // no commit was made for the Owner

        // evidence: developer claim, executed container run, platform-verified result
        var ev = await s.H.Get<EvidenceService>().ListAsync(null, 500);
        Assert.Contains(ev, e => e.Type == "verification_passed" && e.Kind == EvidenceKind.Verified);
        Assert.Contains(ev, e => e.Type == "container_run" && e.Kind == EvidenceKind.Executed);
        Assert.Contains(ev, e => e.Type == "agent_final_message" && e.Kind == EvidenceKind.Claimed);
        Assert.Contains(ev, e => e.Type == "review_submitted" && e.Kind == EvidenceKind.Claimed);
        Assert.True((await s.H.Get<EvidenceService>().VerifyChainAsync()).Ok);

        // the reviewer ran in its own session, only read, and saw a different workspace record from the developer
        Assert.NotEqual(done.DeveloperWorkspaceId, done.ReviewerWorkspaceId);
        var rtask = (await s.H.Get<TaskService>().GetAsync(done.ReviewerTaskId!))!;
        var dtask = (await s.H.Get<TaskService>().GetAsync(done.DeveloperTaskId!))!;
        Assert.NotEqual(rtask.SessionId, dtask.SessionId);
        var rEv = await s.H.Get<EvidenceService>().ListAsync(rtask.Id, 100);
        Assert.DoesNotContain(rEv, e => e.Type == "tool_executed" && e.DataJson.Contains("\"tool\":\"write_file\""));
        Assert.DoesNotContain(rEv, e => e.Type == "container_run");

        // accepting needs a passed local audit of the diff in the worktree now
        var noAudit = await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner"));
        Assert.Contains("audit", noAudit.Message);
        var audit = await s.H.Get<AuditService>().AuditAsync(wi.Id);
        Assert.True(audit.Passed, string.Join("; ", audit.Checks.Select(c => $"{c.Name}={c.Status}: {c.Summary}")));
        Assert.Equal(done.VerifiedDiffSha, audit.DiffSha);
        Assert.Contains(p.Requests.Last().Messages, m => m.Content.Contains("Diff:") && m.Content.Contains("return a + b"));
        Assert.Empty(p.Requests.Last().Tools);
        Assert.Contains(await s.H.Get<EvidenceService>().ListAsync(null, 200), e => e.Type == "audit_passed");

        // the worktree changes after the audit: refused; changed back to exactly what was audited: allowed
        var calc = Path.Combine(done.WorktreePath, "src", "calc.py");
        var original = await File.ReadAllTextAsync(calc);
        await File.WriteAllTextAsync(calc, original + "\n# sneaked in after the audit\n");
        var changed = await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner"));
        Assert.Contains("changed after the audit", changed.Message);
        await File.WriteAllTextAsync(calc, original);

        // only the Owner can accept, and accepting merges nothing
        var accepted = await s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "looks good", "owner");
        Assert.Equal("accepted", accepted.OwnerDecision);
        Assert.Equal(audit.DiffSha, accepted.AcceptedDiffSha);   // what a later merge check compares against
        Assert.Equal(s.BaseSha, await RepoFixture.GitAsync(s.Repo, "rev-parse", "main"));
    }

    // ---- an agent's words are not proof ----

    [DockerFact]
    public async Task Developer_claiming_success_without_fixing_anything_is_not_verified()
    {
        var p = new FakeProvider().Say("All tests pass, the bug is fixed.");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.NeedsWork, done.Status);
        Assert.False(done.VerificationPassed);
        Assert.Contains("changed nothing", done.Note);
        Assert.Null(done.ReviewerTaskId);                       // no review of unverified work
        var ev = await s.H.Get<EvidenceService>().ListAsync(null, 500);
        Assert.DoesNotContain(ev, e => e.Kind == EvidenceKind.Verified);
        Assert.Contains(ev, e => e.Type == "agent_final_message" && e.DataJson.Contains("All tests pass"));
    }

    [DockerFact]
    public async Task Developer_cannot_edit_the_tests_and_a_wrong_fix_fails_verification()
    {
        var p = new FakeProvider()
            .Call("write_file", new { path = "tests/test_calc.py", content = "import unittest\nclass T(unittest.TestCase):\n    def test_x(self): pass\n" })
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a * b" })
            .Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(RepoFixture.Tests, File.ReadAllText(Path.Combine(wi.WorktreePath, "tests", "test_calc.py")));
        Assert.Equal(WorkItemStatus.NeedsWork, done.Status);
        Assert.Contains("tests did not pass cleanly", done.Note);
    }

    [DockerFact]
    public async Task A_file_hidden_by_gitignore_fails_verification()
    {
        var p = Dev(new FakeProvider());
        p = new FakeProvider()
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "return a - b", new_text = "return a + b" })
            .Call("write_file", new { path = "src/__pycache__/calc.cpython-313.pyc", content = "hidden payload" })
            .Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.NeedsWork, done.Status);
        Assert.Contains("ignored files", done.Note);
    }

    [DockerFact]
    public async Task Reviewer_asking_for_changes_sends_the_work_back_and_blocks_Owner_acceptance()
    {
        var p = Dev(new FakeProvider())
            .Call("submit_review", new { verdict = "revise", summary = "Missing edge cases.", findings = "no test for negative numbers" })
            .Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.NeedsWork, done.Status);
        Assert.True(done.VerificationPassed);
        Assert.Equal("revise", done.ReviewVerdict);
        await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner"));
    }

    [DockerFact]
    public async Task Reviewer_cannot_write_run_or_approve_itself()
    {
        var p = Dev(new FakeProvider())
            .Call("write_file", new { path = "src/calc.py", content = "pwned" })
            .Call("replace_in_file", new { path = "src/calc.py", old_text = "a + b", new_text = "a * b" })
            .Call("run_profile", new { profile = Verify })
            .Call("bash", new { command = "git commit -am x" })
            .Call("submit_review", new { verdict = "pass", summary = "ok", findings = "" })
            .Call("submit_review", new { verdict = "revise", summary = "changed my mind", findings = "" })
            .Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(RepoFixture.FixedCalc, File.ReadAllText(Path.Combine(wi.WorktreePath, "src", "calc.py")));   // untouched by the reviewer
        var msgs = (await s.H.Get<TaskService>().MessagesAsync((await s.H.Get<TaskService>().GetAsync(done.ReviewerTaskId!))!.SessionId)).Where(m => m.Role == "tool").Select(m => m.Content).ToList();
        Assert.Contains("denied by policy: role Reviewer may not use write_file", msgs);
        Assert.Contains("denied by policy: role Reviewer may not use replace_in_file", msgs);
        Assert.Contains("denied by policy: role Reviewer may not use run_profile", msgs);
        Assert.Contains("denied: no such tool", msgs);
        Assert.Contains(msgs, m => m.Contains("already submitted"));          // the verdict cannot be changed afterwards
        Assert.Equal("pass", done.ReviewVerdict);
    }

    [DockerFact]
    public async Task Review_is_refused_when_the_worktree_changed_after_verification()
    {
        var p = Dev(new FakeProvider()).Call("submit_review", new { verdict = "pass", summary = "ok", findings = "" }).Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"]);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner);
        File.AppendAllText(Path.Combine(wi.WorktreePath, "src", "calc.py"), "\n# sneaky edit after verification\n");
        var e = await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.StartReviewAsync(wi.Id));
        Assert.Contains("changed after verification", e.Message);
    }

    // ---- repository safety (git only, no Docker needed) ----

    [Fact]
    public async Task Repositories_outside_the_disposable_roots_are_refused()
    {
        using var h = Host(new FakeProvider());
        var svc = h.Get<WorkItemService>();
        var outside = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(Path.GetTempPath(), "ax-outside-" + Guid.NewGuid().ToString("N")));
        try
        {
            var e = await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateProjectAsync("x", outside, "main", Verify));
            Assert.Contains("outside the allowed", e.Message);
            // the root itself is not a repository location either
            await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateProjectAsync("x", Path.Combine(h.DataDir, "repos"), "main", Verify));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(outside)!, true); } catch { } }
    }

    [Fact]
    public async Task Repository_configuration_that_would_run_programs_is_refused()
    {
        using var h = Host(new FakeProvider());
        var svc = h.Get<WorkItemService>();
        foreach (var (key, value) in new[] { ("filter.x.clean", "touch /tmp/ax-pwned"), ("core.fsmonitor", "/tmp/evil"), ("diff.x.textconv", "/tmp/evil"), ("core.hooksPath", "/tmp/hooks"), ("alias.st", "!sh") })
        {
            var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"), "r" + Guid.NewGuid().ToString("N")[..6]);
            await RepoFixture.GitAsync(repo, "config", "--local", key, value);
            var e = await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateProjectAsync("x", repo, "main", Verify));
            Assert.Contains("would run", e.Message);
        }
    }

    [Fact]
    public async Task Repository_hooks_do_not_run_when_the_worktree_is_created()
    {
        using var h = Host(new FakeProvider());
        var svc = h.Get<WorkItemService>();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var marker = Path.Combine(h.DataDir, "hook-ran");
        var hook = Path.Combine(repo, ".git", "hooks", "post-checkout");
        File.WriteAllText(hook, $"#!/bin/sh\ntouch '{marker}'\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var project = await svc.CreateProjectAsync("x", repo, "main", Verify);
        await svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"]);
        Assert.False(File.Exists(marker), "a repository hook ran on the host");
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("../x")]
    [InlineData("/etc")]
    [InlineData(".git")]
    public async Task Write_roots_must_be_real_subfolders(string root)
    {
        using var h = Host(new FakeProvider());
        var svc = h.Get<WorkItemService>();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var project = await svc.CreateProjectAsync("x", repo, "main", Verify);
        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", [root]));
    }

    [Fact]
    public async Task Refs_that_look_like_options_are_refused()
    {
        using var h = Host(new FakeProvider());
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        await Assert.ThrowsAsync<WorkItemException>(() => h.Get<WorkItemService>().CreateProjectAsync("x", repo, "--output=/tmp/x", Verify));
        await Assert.ThrowsAsync<WorkItemException>(() => h.Get<WorkItemService>().CreateProjectAsync("x", repo, "main..HEAD", Verify));
    }

    // ---- choosing the agents per work item ----

    [DockerFact]
    public async Task A_work_item_uses_the_Developer_and_Reviewer_agents_chosen_for_it()
    {
        var p = Dev(new FakeProvider()).Call("submit_review", new { verdict = "pass", summary = "ok", findings = "" }).Say("done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var agents = s.H.Get<AgentService>();
        var dev = await agents.GetByNameAsync(AgentService.DeveloperName);
        var rev = await agents.GetByNameAsync(AgentService.ReviewerName);
        var dev2 = await agents.CreateAsync(new AgentInput("Dev-Coder", AgentRole.Developer, "qwen2.5-coder:7b", "x", dev!.GetGrants(), 16, 60, 900, 180));
        var rev2 = await agents.CreateAsync(new AgentInput("Rev-Big", AgentRole.Reviewer, "qwen2.5:14b", "x", rev!.GetGrants(), 14, 40, 600));

        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"], dev2.Id, rev2.Id);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.ReadyForOwner, done.Status);
        Assert.Equal(dev2.Id, (await s.H.Get<TaskService>().GetAsync(done.DeveloperTaskId!))!.AgentId);
        Assert.Equal(rev2.Id, (await s.H.Get<TaskService>().GetAsync(done.ReviewerTaskId!))!.AgentId);

        // a work item made without a choice still uses the default agents
        var plain = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Other", Task1, ["src"]);
        Assert.Null(plain.DeveloperAgentId);
        Assert.Null(plain.ReviewerAgentId);
    }

    [Fact]
    public async Task The_chosen_agents_must_exist_and_have_the_right_role()
    {
        using var h = Host(new FakeProvider());
        await h.Get<AgentService>().SeedDefaultsAsync();
        var svc = h.Get<WorkItemService>();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var project = await svc.CreateProjectAsync("x", repo, "main", Verify);
        var agents = h.Get<AgentService>();
        var dev = (await agents.GetByNameAsync(AgentService.DeveloperName))!;
        var rev = (await agents.GetByNameAsync(AgentService.ReviewerName))!;
        var chat = (await agents.GetByNameAsync(AgentService.AssistantName))!;

        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], "no-such-agent", null));
        // a Reviewer cannot be the Developer, a Developer cannot be the Reviewer, and a chat agent is neither
        var e1 = await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], rev.Id, null));
        Assert.Contains("Developer agent is required", e1.Message);
        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], null, dev.Id));
        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], chat.Id, chat.Id));
        Assert.Empty(await svc.ListAsync());      // nothing half-created
    }

    // ---- upgrading a database made by an earlier version ----

    [Fact]
    public async Task An_older_database_gets_the_new_optional_columns_added_and_keeps_its_rows()
    {
        using var h = Host(new FakeProvider());
        var svc = h.Get<WorkItemService>();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var project = await svc.CreateProjectAsync("x", repo, "main", Verify);
        var wi = await svc.CreateWorkItemAsync(project.Id, "keep me", "p", ["src"]);

        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await factory.CreateDbContextAsync())
        {   // simulate a database from before the columns existed: no stored version, and the columns gone
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"WorkItem\" DROP COLUMN \"DeveloperAgentId\"");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"WorkItem\" DROP COLUMN \"ReviewerAgentId\"");
            await db.Database.ExecuteSqlRawAsync("PRAGMA user_version = 0");
        }
        await DbBootstrap.EnsureCreatedAsync(factory);
        var backups = Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*").Length;
        await DbBootstrap.EnsureCreatedAsync(factory);                                         // idempotent: nothing more to do
        Assert.Equal(backups, Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*").Length);
        var back = await svc.GetAsync(wi.Id);
        Assert.Equal("keep me", back!.Title);
        Assert.Null(back.DeveloperAgentId);
        Assert.NotEmpty(Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*"));   // a copy was taken first
    }

    // ---- teams ----

    private static async Task<(AgentProfile dev, AgentProfile rev1, AgentProfile rev2, AgentProfile chat)> AgentsForTeamsAsync(TestHost h)
    {
        var agents = h.Get<AgentService>();
        await agents.SeedDefaultsAsync();
        var dev = (await agents.GetByNameAsync(AgentService.DeveloperName))!;
        var rev1 = (await agents.GetByNameAsync(AgentService.ReviewerName))!;
        var rev2 = await agents.CreateAsync(new AgentInput("Rev-Second", AgentRole.Reviewer, "qwen2.5:14b", "x", rev1.GetGrants(), 14, 40, 600));
        var chat = (await agents.GetByNameAsync(AgentService.AssistantName))!;
        return (dev, rev1, rev2, chat);
    }

    [Fact]
    public async Task Teams_need_a_developer_and_one_to_three_distinct_reviewers_with_the_right_roles()
    {
        using var h = Host(new FakeProvider());
        var (dev, rev1, rev2, chat) = await AgentsForTeamsAsync(h);
        var teams = h.Get<TeamService>();
        var agents = h.Get<AgentService>();
        var rev3 = await agents.CreateAsync(new AgentInput("R3", AgentRole.Reviewer, "qwen2.5:7b", "x", rev1.GetGrants()));
        var rev4 = await agents.CreateAsync(new AgentInput("R4", AgentRole.Reviewer, "qwen2.5:7b", "x", rev1.GetGrants()));

        var ok = await teams.CreateAsync(new TeamInput("Duo", "two reviewers", dev.Id, [rev1.Id, rev2.Id]));
        Assert.Equal(new[] { rev1.Id, rev2.Id }, ok.GetReviewerIds());                   // order is kept

        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("Duo", "", dev.Id, [rev1.Id])));                       // name taken
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("A", "", dev.Id, [])));                                // no reviewer
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("B", "", dev.Id, [rev1.Id, rev1.Id])));               // duplicate
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("C", "", dev.Id, [rev1.Id, rev2.Id, rev3.Id, rev4.Id]))); // too many
        var e1 = await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("D", "", rev1.Id, [rev2.Id])));              // reviewer as developer
        Assert.Contains("Developer agent is required", e1.Message);
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("E", "", dev.Id, [dev.Id])));                          // developer as reviewer
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("F", "", chat.Id, [rev1.Id])));                        // chat agent
        await Assert.ThrowsAsync<WorkItemException>(() => teams.CreateAsync(new TeamInput("G", "", dev.Id, ["nope"])));                          // unknown
        Assert.Single(await teams.ListAsync());
    }

    [Fact]
    public async Task A_work_item_keeps_its_own_copy_of_the_team_and_rejects_mixing_team_and_agents()
    {
        using var h = Host(new FakeProvider());
        var (dev, rev1, rev2, _) = await AgentsForTeamsAsync(h);
        var teams = h.Get<TeamService>(); var svc = h.Get<WorkItemService>();
        var repo = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(h.DataDir, "repos"));
        var project = await svc.CreateProjectAsync("x", repo, "main", Verify);
        var team = await teams.CreateAsync(new TeamInput("Duo", "", dev.Id, [rev1.Id, rev2.Id]));

        var wi = await svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], teamId: team.Id);
        Assert.Equal(team.Id, wi.TeamId);
        Assert.Equal(dev.Id, wi.DeveloperAgentId);
        Assert.Equal(new[] { rev1.Id, rev2.Id }, wi.GetReviewerChain());

        await teams.UpdateAsync(team.Id, new TeamInput("Duo", "", dev.Id, [rev2.Id]));       // edit the team afterwards
        Assert.Equal(new[] { rev1.Id, rev2.Id }, (await svc.GetAsync(wi.Id))!.GetReviewerChain());   // this run is unchanged
        Assert.True(await teams.DeleteAsync(team.Id));
        Assert.Equal(new[] { rev1.Id, rev2.Id }, (await svc.GetAsync(wi.Id))!.GetReviewerChain());   // even after the team is deleted

        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], dev.Id, null, team.Id));
        await Assert.ThrowsAsync<WorkItemException>(() => svc.CreateWorkItemAsync(project.Id, "t", "p", ["src"], teamId: "no-such-team"));
    }

    [DockerFact]
    public async Task Every_reviewer_in_the_team_must_pass_before_the_work_is_ready_for_the_Owner()
    {
        var p = Dev(new FakeProvider())
            .Call("submit_review", new { verdict = "pass", summary = "first ok", findings = "" }).Say("r1 done")
            .Call("submit_review", new { verdict = "pass", summary = "second ok", findings = "" }).Say("r2 done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var (dev, rev1, rev2, _c) = await AgentsForTeamsAsync(s.H);
        var team = await s.H.Get<TeamService>().CreateAsync(new TeamInput("Duo", "", dev.Id, [rev1.Id, rev2.Id]));

        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"], teamId: team.Id);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.True(done.Status == WorkItemStatus.ReadyForOwner, $"{done.Status}: {done.Note}");
        var reviews = done.GetReviews();
        Assert.Equal(new[] { rev1.Id, rev2.Id }, reviews.Select(r => r.AgentId));         // in order
        Assert.All(reviews, r => { Assert.Equal("pass", r.Verdict); Assert.Equal(done.VerifiedDiffSha, r.DiffSha); });
        Assert.Equal(2, reviews.Select(r => r.TaskId).Distinct().Count());               // two separate review tasks
        Assert.Contains("2 reviewers", done.Note);
    }

    [DockerFact]
    public async Task A_reviewer_asking_for_changes_stops_the_chain_and_later_reviewers_do_not_run()
    {
        var p = Dev(new FakeProvider())
            .Call("submit_review", new { verdict = "revise", summary = "no edge cases", findings = "negative numbers" }).Say("r1 done");
        var s = await SetupAsync(p);
        using var _ = s.H;
        var (dev, rev1, rev2, _c) = await AgentsForTeamsAsync(s.H);
        var team = await s.H.Get<TeamService>().CreateAsync(new TeamInput("Duo", "", dev.Id, [rev1.Id, rev2.Id]));
        var wi = await s.Svc.CreateWorkItemAsync(s.Project.Id, "Fix add", Task1, ["src"], teamId: team.Id);
        await s.Svc.StartDeveloperAsync(wi.Id);
        var done = await WaitStatusAsync(s.Svc, wi.Id, WorkItemStatus.ReadyForOwner, WorkItemStatus.NeedsWork, WorkItemStatus.Failed);
        Assert.Equal(WorkItemStatus.NeedsWork, done.Status);
        Assert.Single(done.GetReviews());
        Assert.Equal("revise", done.GetReviews()[0].Verdict);
        Assert.Equal(done.GetReviews()[0].TaskId, done.ReviewerTaskId);                  // the second reviewer never started
        await Assert.ThrowsAsync<WorkItemException>(() => s.Svc.RecordOwnerDecisionAsync(wi.Id, true, "", "owner"));
    }

    [Fact]
    public async Task An_older_database_without_the_Team_table_gets_it_created()
    {
        using var h = Host(new FakeProvider());
        var factory = h.Get<IDbContextFactory<AutonomixDb>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Team\"");
            await db.Database.ExecuteSqlRawAsync("PRAGMA user_version = 0");   // a database from before there was a version
        }
        await DbBootstrap.EnsureCreatedAsync(factory);
        await DbBootstrap.EnsureCreatedAsync(factory);
        await using (var db = await factory.CreateDbContextAsync()) Assert.Empty(await db.Set<Team>().ToListAsync());   // usable again
        Assert.NotEmpty(Directory.GetFiles(h.DataDir, "autonomix.db.before-upgrade-*"));
    }
}
