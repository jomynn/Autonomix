using Autonomix.Platform.Workspaces;

namespace Autonomix.Tests;

public sealed class PathGuardFixture : IDisposable
{
    public string Root { get; }
    public string Outside { get; }

    public PathGuardFixture()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-pg-" + Guid.NewGuid().ToString("N"));
        Root = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "ws")).FullName);
        Outside = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "outside")).FullName);
        File.WriteAllText(Path.Combine(Outside, "host-secret.txt"), "TOP SECRET");
        Directory.CreateDirectory(Path.Combine(Root, "src"));
        Directory.CreateDirectory(Path.Combine(Root, "tests"));
        Directory.CreateDirectory(Path.Combine(Root, ".git"));
        File.WriteAllText(Path.Combine(Root, "src", "a.py"), "x");
        File.WriteAllText(Path.Combine(Root, ".env"), "KEY=1");
        File.WriteAllText(Path.Combine(Root, "README.md"), "hi");
        Directory.CreateSymbolicLink(Path.Combine(Root, "src", "link-dir"), Outside);
        File.CreateSymbolicLink(Path.Combine(Root, "src", "link-file"), Path.Combine(Outside, "host-secret.txt"));
    }

    public void Dispose() { try { Directory.Delete(Path.GetDirectoryName(Root)!, true); } catch { } }
}

public class PathGuardTests : IClassFixture<PathGuardFixture>
{
    private readonly PathGuardFixture _f;
    public PathGuardTests(PathGuardFixture f) => _f = f;

    private GuardResult R(string? rel, Access a = Access.Read, string[]? wr = null, bool root = false) =>
        PathGuard.Resolve(_f.Root, rel, a, wr ?? [], root);

    [Theory]
    [InlineData("README.md")]
    [InlineData("src/a.py")]
    [InlineData("./src/./a.py")]
    [InlineData("src//a.py")]
    public void Plain_paths_inside_the_workspace_are_allowed(string rel)
    {
        var r = R(rel);
        Assert.True(r.Allowed, r.Reason);
        Assert.StartsWith(_f.Root, r.FullPath);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("~/secrets")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("../outside/host-secret.txt")]
    [InlineData("src/../../outside/host-secret.txt")]
    [InlineData("src/..")]
    [InlineData("a\\b")]
    [InlineData("a\0b")]
    [InlineData("a\nb")]
    [InlineData(null)]
    public void Absolute_parent_and_malformed_paths_are_denied(string? rel) => Assert.False(R(rel, root: true).Allowed);

    [Theory]
    [InlineData(".git")]
    [InlineData(".git/config")]
    [InlineData(".GIT/config")]
    [InlineData(".Git/HEAD")]
    [InlineData("src/.git/config")]
    [InlineData(".git.")]
    [InlineData(".git ")]
    [InlineData("．git/config")]       // full-width full stop
    [InlineData(".ｇｉｔ/config")]      // full-width letters
    public void Git_internals_are_denied_in_every_spelling(string rel) => Assert.False(R(rel).Allowed);

    [Theory]
    [InlineData(".env")]
    [InlineData(".ENV")]
    [InlineData(".env.local")]
    [InlineData("config/.env.production")]
    [InlineData("deploy/server.pem")]
    [InlineData("deploy/private.KEY")]
    [InlineData("id_rsa")]
    [InlineData("cfg/client_secret_1.json")]
    [InlineData(".ssh/config")]
    [InlineData(".aws/credentials")]
    [InlineData("credentials.json")]
    [InlineData(".npmrc")]
    public void Secret_like_names_are_denied_for_read_and_write(string rel)
    {
        Assert.False(R(rel).Allowed);
        Assert.False(R(rel, Access.Write, ["."]).Allowed);
    }

    [Fact]
    public void Symlinks_are_never_followed()
    {
        Assert.False(R("src/link-dir/host-secret.txt").Allowed);
        Assert.False(R("src/link-dir").Allowed);
        Assert.False(R("src/link-file").Allowed);
        Assert.False(R("src/link-file", Access.Write, ["."]).Allowed);
        Assert.False(R("src/link-dir/new.txt", Access.Write, ["."]).Allowed);
    }

    [Fact]
    public void Root_listing_is_only_allowed_when_asked_for_and_never_for_writes()
    {
        Assert.True(R(".", root: true).Allowed);
        Assert.True(R("", root: true).Allowed);
        Assert.False(R(".", root: false).Allowed);
        Assert.False(R(".", Access.Write, ["."], root: true).Allowed);
    }

    [Fact]
    public void Writes_are_limited_to_write_roots()
    {
        Assert.True(R("src/new.py", Access.Write, ["src"]).Allowed);
        Assert.True(R("src/deep/er/new.py", Access.Write, ["src"]).Allowed);
        Assert.True(R("SRC/new.py", Access.Write, ["src"]).Allowed);          // case-insensitive file system
        Assert.False(R("tests/test_a.py", Access.Write, ["src"]).Allowed);
        Assert.False(R("srcx/a.py", Access.Write, ["src"]).Allowed);          // prefix of a name is not a folder prefix
        Assert.False(R("README.md", Access.Write, ["src"]).Allowed);
        Assert.False(R("src/a.py", Access.Write, []).Allowed);
        Assert.True(R("README.md", Access.Write, ["."]).Allowed);
    }

    [Fact]
    public void Writing_to_a_directory_is_denied() => Assert.False(R("src", Access.Write, ["."]).Allowed);

    [Fact]
    public void Malicious_write_roots_do_not_widen_access()
    {
        Assert.False(R("tests/x.py", Access.Write, ["../tests"]).Allowed);
        Assert.False(R("tests/x.py", Access.Write, ["/"]).Allowed);
        Assert.False(R(".git/hooks/pre-commit", Access.Write, ["."]).Allowed);
    }

    [Fact]
    public void A_path_that_becomes_a_symlink_after_the_check_is_caught_by_the_recheck()
    {
        var r = R("src/late.txt", Access.Write, ["src"]);
        Assert.True(r.Allowed);
        File.CreateSymbolicLink(Path.Combine(_f.Root, "src", "late.txt"), Path.Combine(_f.Outside, "host-secret.txt"));
        try { Assert.False(R("src/late.txt", Access.Write, ["src"]).Allowed); }
        finally { File.Delete(Path.Combine(_f.Root, "src", "late.txt")); }
    }

    [Fact]
    public void Canonicalize_resolves_links_in_platform_chosen_roots()
    {
        var link = Path.Combine(Path.GetDirectoryName(_f.Root)!, "rootlink");
        Directory.CreateSymbolicLink(link, _f.Root);
        try { Assert.Equal(_f.Root, PathGuard.Canonicalize(link)); }
        finally { Directory.Delete(link); }
    }
}
