using Autonomix.Developer;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Workspaces;
using Autonomix.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>Registering a project from a source repository: a disposable clone is made and registered, never the source.</summary>
public sealed class WorkspaceManagerTests : IDisposable
{
    private const string Profile = "py-unittest";
    private readonly TestHost _h;
    private readonly string _sources;            // where "the Owner's own" source repositories live: outside every allowed root
    private string Repos => Path.Combine(PathGuard.Canonicalize(_h.DataDir), "repos");
    private WorkspaceManager Manager => _h.Get<WorkspaceManager>();

    public WorkspaceManagerTests()
    {
        _h = new TestHost(o =>
        {
            o.AllowedRepositoryRoots.Add(Path.Combine(o.DataDir, "repos"));
            o.Workspace.DefaultRoot = Path.Combine(o.DataDir, "repos");
            o.RunProfiles.Add(new RunProfile { Id = Profile, Image = "x", Command = ["true"] });
        }, s =>
        {
            s.AddSingleton<IModelProvider>(new FakeProvider());
            s.AddAutonomixDeveloper();
            s.AddSingleton(sp => new OwnerConfigState { FilePath = Path.Combine(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AutonomixOptions>>().Value.DataDir, OwnerConfigStore.FileName) });
            s.AddSingleton<OwnerConfigService>();
            s.AddSingleton<WorkspaceManager>();
        }, DeveloperServices.Assembly);
        Directory.CreateDirectory(Path.Combine(_h.DataDir, "repos"));
        _sources = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "autonomix-src-" + Guid.NewGuid().ToString("N"))).FullName;
        _sources = PathGuard.Canonicalize(_sources);
    }

    public void Dispose()
    {
        _h.Dispose();
        try { Directory.Delete(_sources, true); } catch { }
    }

    private Task<string> SourceRepoAsync(string name = "ThaiLabHub.Source") => RepoFixture.CreateDisposableRepoAsync(_sources, name);

    private static ProjectRegistrationRequest Req(string source, bool confirm = true, string name = "lims", string? ws = null, bool useExisting = false, string? baseline = null) =>
        new(name, source, ws, null, baseline, Profile, ["src"], useExisting, confirm);

    [Fact]
    public async Task Preparing_checks_everything_and_creates_nothing()
    {
        var src = await SourceRepoAsync();
        var rep = await Manager.PrepareAsync(Req(src, confirm: false));
        Assert.True(rep.Ok, string.Join("\n", rep.Steps.Select(s => $"{s.Name}: {s.Status} {s.Detail}")));
        Assert.Equal("ready", rep.Outcome);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
        Assert.Empty(await _h.Get<WorkItemService>().ListProjectsAsync());
    }

    [Fact]
    public async Task Without_the_Owners_confirmation_nothing_is_cloned()
    {
        var src = await SourceRepoAsync();
        var rep = await Manager.RegisterAsync(Req(src, confirm: false));
        Assert.Equal("confirmation-required", rep.Outcome);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }

    [Fact]
    public async Task The_clone_is_made_inside_the_root_at_the_baseline_and_the_source_is_untouched()
    {
        var src = await SourceRepoAsync();
        var baseSha = await RepoFixture.GitAsync(src, "rev-parse", "main");
        var fingerprintBefore = await _h.Get<GitService>().FingerprintAsync(src);
        var indexBefore = File.ReadAllBytes(Path.Combine(src, ".git", "index"));
        var filesBefore = Directory.GetFileSystemEntries(src, "*", SearchOption.AllDirectories).Where(f => !f.Contains("/.git/")).Order().ToArray();

        var rep = await Manager.RegisterAsync(Req(src));
        Assert.True(rep.Ok, string.Join("\n", rep.Steps.Select(s => $"{s.Name}: {s.Status} {s.Detail}")));
        Assert.Equal("registered", rep.Outcome);

        // inside the configured root, distinct from the source, same baseline
        Assert.StartsWith(Repos + "/", rep.ClonePath);
        Assert.NotEqual(src, rep.ClonePath);
        Assert.Equal(baseSha, rep.BaselineCommit);
        Assert.Equal(baseSha, await RepoFixture.GitAsync(rep.ClonePath!, "rev-parse", "HEAD"));
        Assert.Equal("main", await RepoFixture.GitAsync(rep.ClonePath!, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("", await RepoFixture.GitAsync(rep.ClonePath!, "remote"));                              // nothing points back at the source
        Assert.False(File.Exists(Path.Combine(rep.ClonePath!, ".git", "objects", "info", "alternates")));    // own object store
        Assert.True(File.Exists(Path.Combine(rep.ClonePath!, "src", "calc.py")));

        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(src, ".git", "index")));        // not even the index was refreshed
        Assert.Equal(0, _h.Get<OwnerConfigService>().Snapshot().Revision);                      // a source record is not a settings change
        // the source is byte-for-byte what it was
        Assert.Equal(fingerprintBefore, await _h.Get<GitService>().FingerprintAsync(src));
        Assert.Equal(filesBefore, Directory.GetFileSystemEntries(src, "*", SearchOption.AllDirectories).Where(f => !f.Contains("/.git/")).Order().ToArray());

        // the registered project uses the clone, never the source
        var p = Assert.Single(await _h.Get<WorkItemService>().ListProjectsAsync());
        Assert.Equal(rep.ClonePath, p.RepoPath);
        Assert.NotEqual(src, p.RepoPath);

        // the source is remembered as a reference, and recorded in evidence
        var saved = _h.Get<OwnerConfigService>().Snapshot().ProjectSources.Single();
        Assert.Equal(src, saved.SourcePath); Assert.Equal(rep.ClonePath, saved.ClonePath);
        Assert.Contains(await _h.Get<EvidenceService>().ListAsync(null, 50), e => e.Type == "project_registered_from_source" && e.DataJson.Contains(baseSha));
        Assert.True((await _h.Get<EvidenceService>().VerifyChainAsync()).Ok);
    }

    [Fact]
    public async Task Uncommitted_work_in_the_source_is_reported_and_not_copied()
    {
        var src = await SourceRepoAsync();
        File.WriteAllText(Path.Combine(src, "wip.txt"), "not committed");
        var rep = await Manager.RegisterAsync(Req(src));
        Assert.True(rep.Ok);
        Assert.Contains(rep.Steps, s => s.Name == "Source status" && s.Status == "warn");
        Assert.False(File.Exists(Path.Combine(rep.ClonePath!, "wip.txt")));
        Assert.True(File.Exists(Path.Combine(src, "wip.txt")));                      // and the source still has it
    }

    [Fact]
    public async Task A_given_baseline_commit_is_used_and_one_off_the_branch_is_refused()
    {
        var src = await SourceRepoAsync();
        var first = await RepoFixture.GitAsync(src, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(src, "second.txt"), "2");
        await RepoFixture.GitAsync(src, "add", "-A"); await RepoFixture.GitAsync(src, "commit", "-q", "-m", "second");

        var rep = await Manager.RegisterAsync(Req(src, baseline: first));
        Assert.True(rep.Ok, string.Join("\n", rep.Steps.Select(s => $"{s.Name}: {s.Status} {s.Detail}")));
        Assert.Equal(first, await RepoFixture.GitAsync(rep.ClonePath!, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(rep.ClonePath!, "second.txt")));

        await RepoFixture.GitAsync(src, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(src, "side.txt"), "s");
        await RepoFixture.GitAsync(src, "add", "-A"); await RepoFixture.GitAsync(src, "commit", "-q", "-m", "side");
        var side = await RepoFixture.GitAsync(src, "rev-parse", "HEAD");
        await RepoFixture.GitAsync(src, "checkout", "-q", "main");
        var bad = await Manager.RegisterAsync(Req(src, name: "other", baseline: side));
        Assert.False(bad.Ok);
        Assert.Contains("not on branch", bad.Steps.Last().Detail);
    }

    [Fact]
    public async Task An_existing_clone_is_never_overwritten_and_is_reused_only_when_confirmed_and_isolated()
    {
        var src = await SourceRepoAsync();
        var first = await Manager.RegisterAsync(Req(src));
        Assert.True(first.Ok);
        var marker = Path.Combine(first.ClonePath!, "owner-marker.txt");
        File.WriteAllText(marker, "keep me");
        await RepoFixture.GitAsync(first.ClonePath!, "add", "-A");
        await RepoFixture.GitAsync(first.ClonePath!, "commit", "-q", "-m", "work in the clone");

        var again = await Manager.RegisterAsync(Req(src));                           // same name, same folder
        Assert.False(again.Ok);
        Assert.Contains("never overwritten", again.Steps.Last().Detail);
        Assert.Equal("keep me", File.ReadAllText(marker));

        // reuse is refused when the clone is no longer at the baseline
        var reuse = await Manager.RegisterAsync(Req(src, useExisting: true));
        Assert.False(reuse.Ok);
        Assert.Contains("not at the baseline", reuse.Steps.Last().Detail);
        Assert.Equal("keep me", File.ReadAllText(marker));
    }

    [Fact]
    public async Task A_clone_that_borrows_from_or_points_at_the_source_is_not_accepted_as_isolated()
    {
        var src = await SourceRepoAsync();
        var clone = Path.Combine(Repos, "linked");
        await RepoFixture.GitAsync(Repos, "-c", "protocol.file.allow=always", "clone", "-q", "--shared", src, clone);          // objects/info/alternates -> source
        var rep = await Manager.RegisterAsync(Req(src, name: "linked", useExisting: true));
        Assert.False(rep.Ok);
        Assert.Contains("alternates", rep.Steps.Last().Detail);

        await RepoFixture.GitAsync(Repos, "-c", "protocol.file.allow=always", "clone", "-q", src, Path.Combine(Repos, "withremote"));   // origin -> source
        var rep2 = await Manager.RegisterAsync(Req(src, name: "withremote", useExisting: true));
        Assert.False(rep2.Ok);
        Assert.Contains("remote", rep2.Steps.Last().Detail);
        Assert.Empty(await _h.Get<WorkItemService>().ListProjectsAsync());
    }

    [Fact]
    public async Task A_source_inside_an_allowed_root_or_the_data_folder_is_refused_because_agents_could_write_there()
    {
        var inside = await RepoFixture.CreateDisposableRepoAsync(Repos, "already-in-root");
        var rep = await Manager.RegisterAsync(Req(inside, name: "x"));
        Assert.False(rep.Ok);
        Assert.Contains("inside an allowed repository root", rep.Steps.Last().Detail);

        var inData = await RepoFixture.CreateDisposableRepoAsync(Path.Combine(_h.DataDir, "elsewhere"), "in-data");
        Assert.False((await Manager.RegisterAsync(Req(inData, name: "y"))).Ok);
        Assert.Empty(await _h.Get<WorkItemService>().ListProjectsAsync());
    }

    [Fact]
    public async Task Source_and_workspace_must_be_separate_and_the_workspace_must_be_an_allowed_root()
    {
        var src = await SourceRepoAsync();

        // a workspace that is the source's own parent folder (it contains the source)
        var r1 = await Manager.RegisterAsync(Req(src, ws: _sources, name: "a"));
        Assert.False(r1.Ok);
        Assert.Contains("source repository", r1.Steps.Last().Detail);

        // a workspace at the source itself
        var r2 = await Manager.RegisterAsync(Req(src, ws: src, name: "b"));
        Assert.False(r2.Ok);

        // an unconfigured folder
        var other = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "autonomix-unlisted-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var r3 = await Manager.RegisterAsync(Req(src, ws: other, name: "c"));
            Assert.False(r3.Ok);
            Assert.Contains("not inside an allowed repository root", r3.Steps.Last().Detail);
        }
        finally { Directory.Delete(other, true); }
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }

    [Theory]
    [InlineData("relative/repo")]
    [InlineData("/does/not/exist/anywhere")]
    [InlineData("/tmp/../etc")]
    public async Task Bad_source_paths_are_refused(string path)
    {
        var rep = await Manager.RegisterAsync(Req(path));
        Assert.False(rep.Ok);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }

    [Fact]
    public async Task A_source_that_is_a_symbolic_link_and_a_folder_that_is_not_a_repository_are_refused()
    {
        var src = await SourceRepoAsync();
        var link = Path.Combine(_sources, "link-to-source");
        Directory.CreateSymbolicLink(link, src);
        Assert.False((await Manager.RegisterAsync(Req(link, name: "l"))).Ok);

        var plain = Directory.CreateDirectory(Path.Combine(_sources, "not-a-repo")).FullName;
        var rep = await Manager.RegisterAsync(Req(plain, name: "p"));
        Assert.False(rep.Ok);
        Assert.Contains(".git", rep.Steps.Last().Detail);
    }

    [Fact]
    public async Task A_source_whose_configuration_would_run_programs_is_refused()
    {
        var src = await SourceRepoAsync();
        await RepoFixture.GitAsync(src, "config", "filter.x.clean", "evil-command");
        var rep = await Manager.RegisterAsync(Req(src));
        Assert.False(rep.Ok);
        Assert.Contains("filter", rep.Steps.Last().Detail);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }

    [Fact]
    public async Task An_unknown_profile_and_unsafe_write_roots_are_refused_before_anything_is_touched()
    {
        var src = await SourceRepoAsync();
        Assert.False((await Manager.RegisterAsync(Req(src) with { VerifyProfile = "nope" })).Ok);
        Assert.False((await Manager.RegisterAsync(Req(src) with { WriteRoots = ["../escape"] })).Ok);
        Assert.False((await Manager.RegisterAsync(Req(src) with { WriteRoots = ["/etc"] })).Ok);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }

    [Fact]
    public async Task A_developer_work_item_writes_only_to_its_own_worktree_and_the_reviewer_is_read_only()
    {
        var src = await SourceRepoAsync();
        await _h.Get<AgentService>().SeedDefaultsAsync();
        var rep = await Manager.RegisterAsync(Req(src));
        Assert.True(rep.Ok);
        var fingerprint = await _h.Get<GitService>().FingerprintAsync(src);

        var wi = await _h.Get<WorkItemService>().CreateWorkItemAsync(rep.ProjectId!, "task", "fix it", ["src"]);
        var ws = _h.Get<Autonomix.Platform.Workspaces.WorkspaceService>();
        var dev = (await ws.GetAsync(wi.DeveloperWorkspaceId))!;
        var rev = (await ws.GetAsync(wi.ReviewerWorkspaceId))!;
        Assert.False(dev.ReadOnly); Assert.True(rev.ReadOnly);
        Assert.StartsWith(PathGuard.Canonicalize(ws.WorktreesRoot) + "/", dev.RootPath);
        Assert.NotEqual(src, dev.RootPath); Assert.NotEqual(rep.ClonePath, dev.RootPath);

        // a write inside the write roots resolves into the worktree, never into the clone or the source
        var ok = PathGuard.Resolve(dev.RootPath, "src/calc.py", Access.Write, ["src"]);
        Assert.True(ok.Allowed);
        Assert.StartsWith(dev.RootPath + "/", ok.FullPath);
        // everything that would reach the clone or the source is refused
        Assert.False(PathGuard.Resolve(dev.RootPath, "../../../" + Path.GetRelativePath("/", src) + "/src/calc.py", Access.Write, ["src"]).Allowed);
        Assert.False(PathGuard.Resolve(dev.RootPath, src + "/src/calc.py", Access.Write, ["src"]).Allowed);
        Assert.False(PathGuard.Resolve(dev.RootPath, "tests/test_calc.py", Access.Write, ["src"]).Allowed);       // outside the write roots
        Assert.Equal(fingerprint, await _h.Get<GitService>().FingerprintAsync(src));
    }

    [Fact]
    public async Task Cleanup_of_a_failed_registration_can_only_remove_a_folder_below_the_workspace_root()
    {
        var src = await SourceRepoAsync();
        var data = _h.DataDir;
        Directory.CreateDirectory(Path.Combine(data, "evidence-keep")); File.WriteAllText(Path.Combine(data, "evidence-keep", "x"), "x");
        var wsRoot = PathGuard.Canonicalize(Repos);

        WorkspaceManager.TryRemoveOwnClone(src, wsRoot, src);                         // the source
        WorkspaceManager.TryRemoveOwnClone(wsRoot, wsRoot, src);                      // the root itself
        WorkspaceManager.TryRemoveOwnClone(data, wsRoot, src);                        // the data folder (database, evidence)
        WorkspaceManager.TryRemoveOwnClone(Path.GetDirectoryName(src)!, wsRoot, src); // a parent of the source
        Assert.True(Directory.Exists(src)); Assert.True(Directory.Exists(wsRoot)); Assert.True(File.Exists(Path.Combine(data, "evidence-keep", "x")));
        Assert.True(File.Exists(Path.Combine(data, "autonomix.db")) || Directory.GetFiles(data).Length > 0);

        var mine = Directory.CreateDirectory(Path.Combine(wsRoot, "mine")).FullName;
        WorkspaceManager.TryRemoveOwnClone(mine, wsRoot, src);
        Assert.False(Directory.Exists(mine));
    }

    [Fact]
    public async Task An_existing_clone_on_another_branch_or_with_a_relative_remote_to_the_source_is_refused()
    {
        var src = await SourceRepoAsync();
        var a = await Manager.RegisterAsync(Req(src, name: "one"));
        Assert.True(a.Ok);
        await RepoFixture.GitAsync(a.ClonePath!, "checkout", "-q", "-b", "other");
        var r1 = await Manager.RegisterAsync(Req(src, name: "one", useExisting: true));
        Assert.False(r1.Ok); Assert.Contains("not on branch", r1.Steps.Last().Detail);

        var clone = Path.Combine(Repos, "rel");
        await RepoFixture.GitAsync(Repos, "-c", "protocol.file.allow=always", "clone", "-q", src, clone);
        await RepoFixture.GitAsync(clone, "remote", "set-url", "origin", Path.GetRelativePath(clone, src));
        var r2 = await Manager.RegisterAsync(Req(src, name: "rel", useExisting: true));
        Assert.False(r2.Ok); Assert.Contains("remote", r2.Steps.Last().Detail);
    }

    [Fact]
    public async Task When_recording_fails_after_the_project_exists_the_result_says_so_and_the_clone_stays()
    {
        var src = await SourceRepoAsync();
        Directory.CreateDirectory(Path.Combine(_h.DataDir, OwnerConfigStore.FileName));      // the Owner file cannot be written
        var rep = await Manager.RegisterAsync(Req(src));
        Assert.False(rep.Ok);
        Assert.Equal("registered-incomplete", rep.Outcome);
        Assert.NotNull(rep.ProjectId);
        Assert.True(Directory.Exists(rep.ClonePath));
        Assert.Contains(rep.Steps, x => x.Name == "Record" && x.Status == "fail");
        var again = await Manager.RegisterAsync(Req(src, useExisting: true));                 // no second project for the same clone
        Assert.False(again.Ok);
        Assert.Single(await _h.Get<WorkItemService>().ListProjectsAsync());
    }

    [Fact]
    public async Task A_failed_clone_leaves_no_folder_behind()
    {
        var src = await SourceRepoAsync();
        var dest = Path.Combine(Repos, "broken");
        await Assert.ThrowsAsync<GitException>(() => _h.Get<GitService>().CloneAsync(src, dest, "main", new string('a', 40)));   // checkout of an unknown commit fails
        Assert.False(Directory.Exists(dest));
    }

    [Fact]
    public async Task A_tag_or_remote_tracking_name_is_not_accepted_as_the_base_branch()
    {
        var src = await SourceRepoAsync();
        await RepoFixture.GitAsync(src, "tag", "v1.0");
        var rep = await Manager.RegisterAsync(Req(src) with { BaseBranch = "v1.0" });
        Assert.False(rep.Ok);
        Assert.Contains("not a local branch", rep.Steps.Last().Detail);
        Assert.Empty(Directory.GetFileSystemEntries(Repos));
    }
}
