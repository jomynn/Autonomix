using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Tests;

/// <summary>
/// Work order 4, item 2: hostile paths through the real HTTP API, against the two workspace routes. They are GUARDS: they passed on the code as
/// it was (checked by hand at 37ab089) and are here so the property stays. Each path is sent in two encodings: percent-encoded as a client
/// normally does, and with every character percent-encoded.
/// </summary>
public class HostilePathApiTests : IClassFixture<ApiFixture>, IDisposable
{
    private const string Secret = "TOP SECRET OUTSIDE THE WORKSPACE";
    private readonly ApiFixture _f;
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "autonomix-hostile-" + Guid.NewGuid().ToString("N"));

    public HostilePathApiTests(ApiFixture f) { _f = f; Directory.CreateDirectory(_outside); File.WriteAllText(Path.Combine(_outside, "host-secret.txt"), Secret); }
    public void Dispose() { try { Directory.Delete(_outside, true); } catch { } }

    private async Task<string> WorkspaceAsync()
    {
        var c = _f.Client();
        var j = JsonDocument.Parse(await (await c.PostAsJsonAsync("/api/workspaces", new { name = "hostile " + Guid.NewGuid().ToString("N")[..6] })).Content.ReadAsStringAsync()).RootElement;
        var id = j.GetProperty("id").GetString()!;
        var root = j.GetProperty("rootPath").GetString()!;
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "ok.txt"), "fine");
        Directory.CreateDirectory(Path.Combine(root, ".git")); File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]");
        File.WriteAllText(Path.Combine(root, ".env"), "KEY=1");
        File.CreateSymbolicLink(Path.Combine(root, "link-file"), Path.Combine(_outside, "host-secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(root, "link-dir"), _outside);
        Directory.CreateSymbolicLink(Path.Combine(root, "src", "deep-link"), _outside);
        return id;
    }

    private static string AllEncoded(string s) => string.Concat(System.Text.Encoding.UTF8.GetBytes(s).Select(b => "%" + b.ToString("X2")));

    public static IEnumerable<object[]> Hostile() => new[]
    {
        "..", "../", "../host-secret.txt", "src/../../x", "%2e%2e/%2e%2e/etc/passwd", "....//....//etc/passwd",
        "/etc/passwd", "//etc/passwd", "C:\\Windows\\win.ini", "..\\..\\etc\\passwd", "src\\..\\..\\x", "~", "~/.ssh/id_rsa",
        "link-file", "link-dir", "link-dir/host-secret.txt", "src/deep-link/host-secret.txt", "src/deep-link",
        ".git", ".git/config", ".GIT/config", ".env", "src/\0hidden", "a\u0000b", new string('a', 500),
    }.Select(p => new object[] { p });

    [Theory, MemberData(nameof(Hostile))]
    public async Task A_hostile_path_never_reaches_a_file_outside_the_workspace_on_either_route(string path)
    {
        var id = await WorkspaceAsync();
        var c = _f.Client();
        foreach (var encoded in new[] { Uri.EscapeDataString(path), AllEncoded(path) })
            foreach (var route in new[] { "files", "file" })
            {
                var res = await c.GetAsync($"/api/workspaces/{id}/{route}?path={encoded}");
                var body = await res.Content.ReadAsStringAsync();
                Assert.DoesNotContain(Secret, body);
                Assert.DoesNotContain("host-secret", body);       // not even the name of what is outside
                Assert.DoesNotContain("KEY=1", body);
                Assert.DoesNotContain("[core]", body);
                Assert.NotEqual(HttpStatusCode.InternalServerError, res.StatusCode);   // refused, not crashed
                Assert.True(res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{route} {path} ({encoded}) answered {(int)res.StatusCode}");
            }
    }

    [Fact]
    public async Task A_plain_path_inside_the_workspace_still_works_on_both_routes_and_links_are_not_listed()
    {
        var id = await WorkspaceAsync();
        var c = _f.Client();
        var view = JsonDocument.Parse(await c.GetStringAsync($"/api/workspaces/{id}/file?path=src/ok.txt")).RootElement;
        Assert.Equal("fine", view.GetProperty("content").GetString());
        var names = JsonDocument.Parse(await c.GetStringAsync($"/api/workspaces/{id}/files")).RootElement.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToArray();
        Assert.Contains("src", names);
        Assert.DoesNotContain("link-file", names);
        Assert.DoesNotContain("link-dir", names);
        Assert.DoesNotContain(".git", names);
        Assert.DoesNotContain(".env", names);
    }

    [Fact]
    public async Task A_workspace_named_with_a_path_gets_a_folder_named_by_its_id()
    {
        var c = _f.Client();
        var j = JsonDocument.Parse(await (await c.PostAsJsonAsync("/api/workspaces", new { name = "../../evil" })).Content.ReadAsStringAsync()).RootElement;
        var root = j.GetProperty("rootPath").GetString()!;
        Assert.Equal(j.GetProperty("id").GetString(), Path.GetFileName(root));
        Assert.True(PathGuard.IsInside(Path.Combine(_f.DataDir, "workspaces"), root));
    }

    [Fact]
    public async Task A_kickoff_review_titled_with_a_path_is_exported_under_a_plain_name()
    {
        var c = _f.Client();
        var res = await c.PostAsJsonAsync("/api/kickoff", new { title = "../../../etc/evil", brief = (string?)null, documents = new[] { new { name = "../../notes.md", content = "# notes\nsome text" } } });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var id = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        var export = await c.GetAsync($"/api/kickoff/{id}/export");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var name = export.Content.Headers.ContentDisposition?.FileNameStar ?? export.Content.Headers.ContentDisposition?.FileName ?? "";
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("\\", name);
        Assert.DoesNotContain("..", name.Replace(".md", ""));
        Assert.EndsWith(".md", name);
    }
}
