using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autonomix.Api;
using Microsoft.AspNetCore.Builder;
using Autonomix.Platform.AccessTokens;
using Autonomix.Platform.Config;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Tools;
using Autonomix.Platform.Workspaces;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>A real application on a throw-away data folder, with the Owner's own folders for repository roots.</summary>
public sealed class OwnerApp : IAsyncDisposable
{
    public string Base { get; }                    // temp folder holding the data folder and everything the test creates
    public string DataDir { get; }
    public WebApplication App { get; private set; } = null!;
    public string Url { get; private set; } = "";
    public string Token { get; private set; } = "";

    public OwnerApp(string? baseDir = null)
    {
        Base = PathGuard.Canonicalize(Directory.CreateDirectory(baseDir ?? Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"))).FullName);
        DataDir = Path.Combine(Base, "data");
    }

    public string Dir(string name) => PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Base, name)).FullName);

    public async Task<OwnerApp> StartAsync(params string[] extraArgs)
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        App = ApiApp.Build(["--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", DataDir, "--environment", "Production", .. extraArgs]);
        await ApiApp.InitialiseAsync(App);
        await App.StartAsync();
        Url = $"http://127.0.0.1:{port}";
        Token = File.ReadAllText(Path.Combine(DataDir, ApiApp.TokenFileName)).Trim();
        return this;
    }

    public HttpClient Client(string? bearer = null, bool anonymous = false)
    {
        var c = new HttpClient { BaseAddress = new Uri(Url) };
        if (!anonymous) c.DefaultRequestHeaders.Authorization = new("Bearer", bearer ?? Token);
        return c;
    }

    public async Task StopAsync() { await App.StopAsync(); await App.DisposeAsync(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch { }
        try { Directory.Delete(Base, true); } catch { }
    }

    public async Task<JsonElement> ConfigAsync(HttpClient? c = null)
    {
        c ??= Client();
        return JsonDocument.Parse(await c.GetStringAsync("/api/settings/configuration")).RootElement.Clone();
    }

    public static async Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(HttpClient c, object body)
    {
        var r = await c.PutAsJsonAsync("/api/settings/configuration", body);
        var t = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, t.Length == 0 ? default : JsonDocument.Parse(t).RootElement.Clone());
    }

    public object Proposal(int revision, IEnumerable<string> roots, string? workspaceRoot = null, bool confirm = true) => new
    {
        revision, confirm, allowedRepositoryRoots = roots.ToArray(),
        workspace = new { defaultRoot = workspaceRoot ?? roots.First(), strategy = "DisposableClone", executionMode = "ControlledDevelopment" },
    };
}

public class OwnerSettingsAuthorizationTests
{
    [Fact]
    public async Task Only_the_Owner_token_reads_or_changes_configuration_and_a_token_with_every_scope_cannot()
    {
        await using var a = await new OwnerApp().StartAsync();
        var roots = (await a.ConfigAsync()).GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("effective").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var body = a.Proposal(0, roots);

        // Owner: allowed
        using var owner = a.Client();
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/settings/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/settings/configuration/validate", body)).StatusCode);

        // no credential: 401 on every route
        using var anon = a.Client(anonymous: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/settings/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PutAsJsonAsync("/api/settings/configuration", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/settings/projects/register", new { name = "x" })).StatusCode);

        // a wrong token is also refused
        using var wrong = a.Client("not-the-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PutAsJsonAsync("/api/settings/configuration", body)).StatusCode);

        // an access token holding every scope: 403 on read, validate, save and project registration
        var res = await owner.PostAsJsonAsync("/api/access-tokens", new { name = "all", scopes = AccessScopes.All, expiresInDays = 1 });
        var secret = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()!;
        using var pat = a.Client(secret);
        Assert.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/settings")).StatusCode);           // the read-only effective view stays readable
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.GetAsync("/api/settings/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/settings/configuration/validate", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PutAsJsonAsync("/api/settings/configuration", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/settings/projects/prepare", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await pat.PostAsJsonAsync("/api/settings/projects/register", new { name = "x" })).StatusCode);
        Assert.False(File.Exists(Path.Combine(a.DataDir, OwnerConfigStore.FileName)), "a refused request must not write anything");
    }

    [Fact]
    public async Task No_agent_tool_can_reach_the_configuration_services()
    {
        // Developer, Reviewer and scheduled agents act only through registered tools. None of them is given a way to the Owner configuration.
        await using var a = await new OwnerApp().StartAsync();
        var forbidden = new[] { typeof(OwnerConfigService), typeof(OwnerConfigState), typeof(Autonomix.Developer.WorkspaceManager) };
        var tools = a.App.Services.GetServices<ITool>().ToList();
        Assert.NotEmpty(tools);
        foreach (var t in tools)
        {
            var type = t.GetType();
            var deps = type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
                .Concat(type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public).Select(f => f.FieldType));
            Assert.DoesNotContain(deps, d => forbidden.Contains(d));
            Assert.DoesNotContain("config", t.Name, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public class OwnerSettingsConfigurationTests
{
    [Fact]
    public async Task Owner_saves_roots_and_workspace_which_persist_across_restart_and_the_original_root_is_kept()
    {
        var a = await new OwnerApp().StartAsync();
        try
        {
            var cfg = await a.ConfigAsync();
            var original = cfg.GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("effective").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Equal([Path.Combine(a.DataDir, "repos")], original);                 // the default root is the initial one
            var extra = a.Dir("more-repos");
            using var c = a.Client();

            var (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [.. original, extra], original[0]));
            Assert.Equal(HttpStatusCode.OK, st);
            Assert.Equal("saved", body.GetProperty("status").GetString());
            var f = body.GetProperty("configuration").GetProperty("fields").GetProperty("allowedRepositoryRoots");
            Assert.Equal(original, f.GetProperty("effective").EnumerateArray().Select(x => x.GetString()).ToArray());   // running process unchanged
            Assert.Equal(2, f.GetProperty("saved").GetArrayLength());
            Assert.True(f.GetProperty("pendingRestart").GetBoolean());
            Assert.True(body.GetProperty("restartRequired").GetBoolean());
            Assert.Equal("default", f.GetProperty("source").GetString());                // still the default until it is applied

            var file = Path.Combine(a.DataDir, OwnerConfigStore.FileName);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

            await a.StopAsync();
            await a.StartAsync();                                                        // restart on the same data folder
            var after = (await a.ConfigAsync()).GetProperty("fields").GetProperty("allowedRepositoryRoots");
            Assert.Equal([original[0], extra], after.GetProperty("effective").EnumerateArray().Select(x => x.GetString()).ToArray());
            Assert.Equal("owner", after.GetProperty("source").GetString());
            Assert.False(after.GetProperty("pendingRestart").GetBoolean());
            Assert.False((await a.ConfigAsync()).GetProperty("restartRequired").GetBoolean());
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task Invalid_configuration_is_not_persisted_and_a_change_needs_confirmation()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var good = a.Dir("good-root");
        var file = Path.Combine(a.DataDir, OwnerConfigStore.FileName);

        // one good root plus one bad root: the whole proposal is refused, the good root is not saved either
        var (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [good, "relative/path"], good));
        Assert.Equal((HttpStatusCode)422, st);
        Assert.Equal("invalid", body.GetProperty("status").GetString());
        Assert.False(File.Exists(file));

        // valid but unconfirmed: nothing written, the changes are listed
        (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [good], good, confirm: false));
        Assert.Equal(HttpStatusCode.Conflict, st);
        Assert.Equal("confirmation-required", body.GetProperty("status").GetString());
        Assert.NotEmpty(body.GetProperty("report").GetProperty("changes").EnumerateArray());
        Assert.False(File.Exists(file));

        // unsupported strategy and mode
        var p = new { revision = 0, confirm = true, allowedRepositoryRoots = new[] { good }, workspace = new { defaultRoot = good, strategy = "InPlace", executionMode = "Autonomous" } };
        (st, body) = await OwnerApp.PutAsync(c, p);
        Assert.Equal((HttpStatusCode)422, st);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task A_save_that_fails_midway_keeps_the_previous_configuration()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var r1 = a.Dir("first-root"); var r2 = a.Dir("second-root");
        var (st, _) = await OwnerApp.PutAsync(c, a.Proposal(0, [r1], r1));
        Assert.Equal(HttpStatusCode.OK, st);
        var file = Path.Combine(a.DataDir, OwnerConfigStore.FileName);
        var before = File.ReadAllText(file);

        File.SetUnixFileMode(a.DataDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);   // the folder can no longer be written to
        try
        {
            using var c2 = a.Client();
            var res = await c2.PutAsJsonAsync("/api/settings/configuration", a.Proposal(1, [r2], r2));
            Assert.False(res.IsSuccessStatusCode);
        }
        finally { File.SetUnixFileMode(a.DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        Assert.Equal(before, File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(a.DataDir, "owner-config.json.tmp-*"));
        var saved = (await a.ConfigAsync()).GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("saved").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal([r1], saved);
        Assert.Equal(1, (await a.ConfigAsync()).GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task Concurrent_saves_from_the_same_revision_let_exactly_one_win()
    {
        await using var a = await new OwnerApp().StartAsync();
        var dirs = Enumerable.Range(0, 8).Select(i => a.Dir("race-" + i)).ToArray();
        var results = await Task.WhenAll(dirs.Select(async d =>
        {
            using var c = a.Client();
            return (await OwnerApp.PutAsync(c, a.Proposal(0, [d], d))).Status;
        }));
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(7, results.Count(s => s == HttpStatusCode.Conflict));
        var cfg = await a.ConfigAsync();
        Assert.Equal(1, cfg.GetProperty("revision").GetInt32());
        Assert.Single(cfg.GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("saved").EnumerateArray());
        // the file is whole JSON, not a mixture
        JsonDocument.Parse(File.ReadAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName)));
    }

    [Fact]
    public async Task An_environment_or_command_line_override_wins_is_shown_as_such_and_cannot_be_saved_over()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        var forced = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(baseDir, "forced")).FullName);
        await using var a = new OwnerApp(baseDir);
        await a.StartAsync("--Autonomix:AllowedRepositoryRoots:0", forced);
        using var c = a.Client();

        var f = (await a.ConfigAsync()).GetProperty("fields");
        var roots = f.GetProperty("allowedRepositoryRoots");
        Assert.Equal("environment", roots.GetProperty("source").GetString());
        Assert.True(roots.GetProperty("overridden").GetBoolean());
        Assert.False(roots.GetProperty("editable").GetBoolean());
        Assert.Equal([forced], roots.GetProperty("effective").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.True(f.GetProperty("workspaceStrategy").GetProperty("editable").GetBoolean());   // other fields stay editable

        var other = a.Dir("other");
        var (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [other], other));
        Assert.Equal((HttpStatusCode)422, st);
        Assert.Contains("environment", string.Join(" ", body.GetProperty("report").GetProperty("errors").EnumerateArray().Select(x => x.GetString())));

        // the same value as the override is not a change to the override; the other fields can still be saved
        var sub = Path.Combine(forced, "sub"); Directory.CreateDirectory(sub);
        (st, _) = await OwnerApp.PutAsync(c, new
        {
            revision = 0, confirm = true, allowedRepositoryRoots = new[] { forced },
            workspace = new { defaultRoot = sub, strategy = "DisposableClone", executionMode = "ControlledDevelopment" },
        });
        Assert.Equal(HttpStatusCode.OK, st);
        var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName))).RootElement;
        Assert.False(saved.TryGetProperty("allowedRepositoryRoots", out _), "an environment-controlled value is never written to the Owner's file");
    }

    [Fact]
    public async Task Configuration_changes_are_recorded_in_evidence_without_secrets()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var r = a.Dir("evidence-root");
        var cfgText = await c.GetStringAsync("/api/settings/configuration");
        Assert.DoesNotContain(a.Token, cfgText);                                            // the Owner token is never shown
        var (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [r], r));
        Assert.Equal(HttpStatusCode.OK, st);
        Assert.DoesNotContain(a.Token, body.GetRawText());

        var ev = a.App.Services.GetRequiredService<EvidenceService>();
        var rec = (await ev.ListAsync(null, 50)).Single(x => x.Type == "owner_config.changed");
        Assert.Contains(r, rec.DataJson);
        Assert.Contains("AllowedRepositoryRoots", rec.DataJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"before\"", rec.DataJson); Assert.Contains("\"after\"", rec.DataJson);
        Assert.DoesNotContain(a.Token, rec.DataJson);
        Assert.True((await ev.VerifyChainAsync()).Ok);
    }

    [Fact]
    public async Task A_damaged_configuration_file_does_not_stop_startup_and_is_reported()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var a = new OwnerApp(baseDir);
        Directory.CreateDirectory(a.DataDir);
        File.WriteAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName), "{ not json");
        await a.StartAsync();
        var errors = (await a.ConfigAsync()).GetProperty("status").GetProperty("errors");
        Assert.NotEmpty(errors.EnumerateArray());
        Assert.Equal([Path.Combine(a.DataDir, "repos")],
            (await a.ConfigAsync()).GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("effective").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Fact]
    public async Task A_saved_root_that_has_become_unsafe_is_ignored_at_startup()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var a = new OwnerApp(baseDir);
        Directory.CreateDirectory(a.DataDir);
        File.WriteAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName), JsonSerializer.Serialize(new { revision = 1, allowedRepositoryRoots = new[] { "/" } }));
        await a.StartAsync();
        var cfg = await a.ConfigAsync();
        Assert.Equal([Path.Combine(a.DataDir, "repos")], cfg.GetProperty("fields").GetProperty("allowedRepositoryRoots").GetProperty("effective").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Contains("ignored", cfg.GetProperty("status").GetProperty("errors")[0].GetString());
    }
}

public class OwnerSettingsReviewFixTests
{
    [Fact]
    public async Task A_trailing_slash_is_not_a_change_and_the_workspace_path_is_not_in_the_token_readable_view()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var r = a.Dir("slash-root");
        var (st, body) = await OwnerApp.PutAsync(c, a.Proposal(0, [r], r));
        Assert.Equal(HttpStatusCode.OK, st);
        (st, body) = await OwnerApp.PutAsync(c, a.Proposal(1, [r + "/"], r + "/"));
        Assert.Equal("unchanged", body.GetProperty("status").GetString());
        Assert.Equal(1, (await a.ConfigAsync()).GetProperty("revision").GetInt32());

        var res = await c.PostAsJsonAsync("/api/access-tokens", new { name = "r", scopes = new[] { AccessScopes.Read }, expiresInDays = 1 });
        var secret = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()!;
        using var pat = a.Client(secret);
        var settings = JsonDocument.Parse(await pat.GetStringAsync("/api/settings")).RootElement;
        Assert.False(settings.TryGetProperty("workspace", out _));
    }
}

public class OwnerSettingsReviewFix2Tests
{
    [Fact]
    public async Task A_stale_saved_value_under_an_environment_override_is_no_phantom_change()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var a = new OwnerApp(baseDir);
        var saved = a.Dir("saved-ws"); var forced = a.Dir("forced-ws");
        Directory.CreateDirectory(a.DataDir);
        File.WriteAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName), JsonSerializer.Serialize(new
        { revision = 1, allowedRepositoryRoots = new[] { saved }, workspace = new { defaultRoot = saved, strategy = "DisposableClone", executionMode = "ControlledDevelopment" } }));
        await a.StartAsync("--Autonomix:AllowedRepositoryRoots:0", forced, "--Autonomix:Workspace:DefaultRoot", forced);
        using var c = a.Client();
        // what the page sends: no roots (overridden), the workspace with the effective, overridden root
        var (st, body) = await OwnerApp.PutAsync(c, new { revision = 1, confirm = true, workspace = new { defaultRoot = forced, strategy = "DisposableClone", executionMode = "ControlledDevelopment" } });
        Assert.Equal(HttpStatusCode.OK, st);
        Assert.Equal("unchanged", body.GetProperty("status").GetString());
        Assert.Equal(1, (await a.ConfigAsync()).GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task A_workspace_only_proposal_is_checked_against_the_saved_roots_and_backups_are_private()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var b1 = a.Dir("b-root"); var b2 = a.Dir("b-root-2");
        var (st, _) = await OwnerApp.PutAsync(c, a.Proposal(0, [b1], b1));
        Assert.Equal(HttpStatusCode.OK, st);                                           // saved, pending restart: B is not in force yet
        var sub = Path.Combine(b1, "clones"); Directory.CreateDirectory(sub);
        (st, var body) = await OwnerApp.PutAsync(c, new { revision = 1, confirm = true, workspace = new { defaultRoot = sub, strategy = "DisposableClone", executionMode = "ControlledDevelopment" } });
        Assert.Equal(HttpStatusCode.OK, st);                                           // judged against the saved root B, not the running one
        Assert.Equal("saved", body.GetProperty("status").GetString());
        (st, _) = await OwnerApp.PutAsync(c, a.Proposal(2, [b1, b2], sub));
        Assert.Equal(HttpStatusCode.OK, st);
        var prev = Path.Combine(a.DataDir, OwnerConfigStore.FileName + ".prev");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(prev));
    }

    [Fact]
    public async Task A_dangling_symbolic_link_is_not_a_root_to_create_and_a_failed_folder_creation_is_a_clear_error()
    {
        await using var a = await new OwnerApp().StartAsync();
        var parent = a.Dir("parent");
        var dangling = Path.Combine(parent, "dangling");
        Directory.CreateSymbolicLink(dangling, Path.Combine(a.Base, "nowhere"));
        using var c = a.Client();
        var r = await c.PostAsJsonAsync("/api/settings/configuration/validate", a.Proposal(0, [dangling], dangling, false));
        var rep = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        Assert.False(rep.GetProperty("valid").GetBoolean());
        Assert.Contains("symbolic link", rep.GetProperty("roots")[0].GetProperty("errors")[0].GetString());

        // a folder that cannot be created: the error says so and nothing is saved
        var locked = a.Dir("locked");
        var target = Path.Combine(locked, "new-root");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var res = await c.PutAsJsonAsync("/api/settings/configuration", a.Proposal(0, [target], target));
            Assert.False(res.IsSuccessStatusCode);
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.False(File.Exists(Path.Combine(a.DataDir, OwnerConfigStore.FileName)));
    }
}

public class OwnerSettingsReviewFix3Tests
{
    [Fact]
    public async Task A_saved_default_workspace_root_outside_the_roots_now_in_force_is_ignored_and_reported()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var a = new OwnerApp(baseDir);
        var oldRoot = a.Dir("old-root"); var forced = a.Dir("forced-root");
        Directory.CreateDirectory(Path.Combine(oldRoot, "ws"));
        Directory.CreateDirectory(a.DataDir);
        File.WriteAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName), JsonSerializer.Serialize(new
        { revision = 1, workspace = new { defaultRoot = Path.Combine(oldRoot, "ws"), strategy = "DisposableClone", executionMode = "ControlledDevelopment" } }));
        await a.StartAsync("--Autonomix:AllowedRepositoryRoots:0", forced);
        var cfg = await a.ConfigAsync();
        Assert.Equal(forced, cfg.GetProperty("fields").GetProperty("workspaceDefaultRoot").GetProperty("effective").GetString());
        Assert.Contains("ignored at startup", cfg.GetProperty("status").GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task An_unrelated_edit_is_not_blocked_by_the_state_of_a_root_already_in_force_and_failed_saves_remove_the_folders_they_made()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var inForce = Path.Combine(a.DataDir, "repos");
        var fresh = Path.Combine(a.Dir("p"), "fresh");

        // a failed write rolls back the folder it created
        File.SetUnixFileMode(a.DataDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { Assert.False((await c.PutAsJsonAsync("/api/settings/configuration", a.Proposal(0, [inForce, fresh], inForce))).IsSuccessStatusCode); }
        finally { File.SetUnixFileMode(a.DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.False(Directory.Exists(fresh));

        // a damaged current file is not copied over the last good copy
        var (st, _) = await OwnerApp.PutAsync(c, a.Proposal(0, [inForce, fresh], inForce));
        Assert.Equal(HttpStatusCode.OK, st);
        var file = Path.Combine(a.DataDir, OwnerConfigStore.FileName);
        File.WriteAllText(file + ".prev", File.ReadAllText(file));
        var good = File.ReadAllText(file + ".prev");
        File.WriteAllText(file, "{ truncated");
        (st, _) = await OwnerApp.PutAsync(c, a.Proposal(1, [inForce], inForce));
        Assert.Equal(HttpStatusCode.OK, st);
        Assert.Equal(good, File.ReadAllText(file + ".prev"));
        Assert.Equal("{ truncated", File.ReadAllText(file + ".damaged"));
    }
}

public class OwnerSettingsReviewFix4Tests
{
    [Fact]
    public async Task Changing_the_roots_without_the_workspace_must_keep_the_default_root_inside_a_root_and_an_equivalent_override_spelling_is_accepted()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var other = a.Dir("other-root");
        var res = await c.PutAsJsonAsync("/api/settings/configuration", new { revision = 0, confirm = true, allowedRepositoryRoots = new[] { other } });
        Assert.Equal((HttpStatusCode)422, res.StatusCode);
        Assert.Contains("would no longer be inside", await res.Content.ReadAsStringAsync());
        Assert.False(File.Exists(Path.Combine(a.DataDir, OwnerConfigStore.FileName)));

        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var b = new OwnerApp(baseDir);
        var forced = b.Dir("forced");
        await b.StartAsync("--Autonomix:AllowedRepositoryRoots:0", forced + "/", "--Autonomix:Workspace:DefaultRoot", forced);
        using var c2 = b.Client();
        var (st, body) = await OwnerApp.PutAsync(c2, new { revision = 0, confirm = true, allowedRepositoryRoots = new[] { forced }, workspace = new { defaultRoot = forced, strategy = "DisposableClone", executionMode = "ControlledDevelopment" } });
        Assert.Equal(HttpStatusCode.OK, st);                                           // not rejected as a change to an overridden value
        Assert.Equal("unchanged", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_malformed_registration_request_returns_a_step_report()
    {
        await using var a = await new OwnerApp().StartAsync();
        using var c = a.Client();
        var r = await c.PostAsJsonAsync("/api/settings/projects/register", new { name = "x" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        Assert.Contains("steps", await r.Content.ReadAsStringAsync());
    }
}

public class OwnerSettingsPathSecurityTests
{
    private static OwnerApp NewApp() => new();

    private static async Task<JsonElement> ValidateAsync(OwnerApp a, string[] roots, string? ws = null)
    {
        using var c = a.Client();
        var r = await c.PostAsJsonAsync("/api/settings/configuration/validate", a.Proposal(0, roots, ws ?? (roots.Length > 0 ? roots[0] : "/x"), false));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static string FirstRootError(JsonElement report) =>
        string.Join(" | ", report.GetProperty("roots").EnumerateArray().SelectMany(r => r.GetProperty("errors").EnumerateArray()).Select(x => x.GetString()));

    [Theory]
    [InlineData("relative/path", "absolute")]
    [InlineData("~/repos", "absolute")]
    [InlineData("./repos", "absolute")]
    [InlineData("/Volumes/External/../../etc", "traversal")]
    [InlineData("/tmp/a/../b/c", "traversal")]
    [InlineData("", "empty")]
    [InlineData("/", "too broad")]
    [InlineData("/Volumes", "too broad")]
    [InlineData("/Users", "too broad")]
    [InlineData("/usr", "too broad")]
    [InlineData("/usr/local/share", "system")]
    public async Task Unsafe_repository_roots_are_rejected_by_the_server(string path, string reason)
    {
        await using var a = await NewApp().StartAsync();
        var rep = await ValidateAsync(a, [path]);
        Assert.False(rep.GetProperty("valid").GetBoolean());
        Assert.Contains(reason, FirstRootError(rep), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_home_folder_the_data_folder_and_its_internals_are_not_acceptable_roots()
    {
        await using var a = await NewApp().StartAsync();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False((await ValidateAsync(a, [home])).GetProperty("valid").GetBoolean());
        Assert.Contains("data folder", FirstRootError(await ValidateAsync(a, [a.DataDir])));                // the data folder itself
        Assert.Contains("data folder", FirstRootError(await ValidateAsync(a, [a.Base])), StringComparison.OrdinalIgnoreCase);  // a parent that contains it
        Directory.CreateDirectory(Path.Combine(a.DataDir, "githome"));
        Assert.Contains("only its 'repos'", FirstRootError(await ValidateAsync(a, [Path.Combine(a.DataDir, "githome")])));
        Assert.True((await ValidateAsync(a, [Path.Combine(a.DataDir, "repos")])).GetProperty("valid").GetBoolean());       // the initial root stays valid
    }

    [Fact]
    public async Task A_symbolic_link_is_not_accepted_as_a_root_or_a_way_out_of_one()
    {
        await using var a = await NewApp().StartAsync();
        var outside = a.Dir("outside"); var root = a.Dir("root");
        var link = Path.Combine(root, "escape");
        Directory.CreateSymbolicLink(link, outside);

        Assert.Contains("symbolic link", FirstRootError(await ValidateAsync(a, [link])));

        // the workspace root must be inside a root: a link inside the root that leads outside does not count, whether it is the leaf or a parent
        var rep = await ValidateAsync(a, [root], link);
        Assert.False(rep.GetProperty("valid").GetBoolean());
        Directory.CreateDirectory(Path.Combine(outside, "inner"));
        rep = await ValidateAsync(a, [root], Path.Combine(link, "inner"));
        Assert.False(rep.GetProperty("valid").GetBoolean());
        Assert.Contains("inside one", string.Join(" ", rep.GetProperty("workspaceRoot").GetProperty("errors").EnumerateArray().Select(x => x.GetString())));

        // a root reached through a linked parent is saved by its real location
        var viaParent = Path.Combine(link, "inner");
        rep = await ValidateAsync(a, [viaParent]);
        Assert.Equal(Path.Combine(outside, "inner"), rep.GetProperty("roots")[0].GetProperty("canonical").GetString());
    }

    [Fact]
    public async Task A_git_repository_cannot_be_a_root_and_the_workspace_must_be_inside_a_root()
    {
        await using var a = await NewApp().StartAsync();
        var repo = a.Dir("a-repo"); Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Assert.Contains("itself a Git repository", FirstRootError(await ValidateAsync(a, [repo])));
        var kind = (await ValidateAsync(a, [a.Dir("plain")])).GetProperty("roots")[0].GetProperty("kind").GetString();
        Assert.Equal("directory", kind);

        var r1 = a.Dir("r1"); var elsewhere = a.Dir("elsewhere");
        var rep = await ValidateAsync(a, [r1], elsewhere);
        Assert.False(rep.GetProperty("valid").GetBoolean());
        Assert.Contains("inside one", rep.GetProperty("workspaceRoot").GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task A_missing_root_is_only_created_when_its_parent_exists_and_the_save_is_confirmed()
    {
        await using var a = await NewApp().StartAsync();
        var parent = a.Dir("parent");
        var fresh = Path.Combine(parent, "fresh");
        var rep = await ValidateAsync(a, [fresh]);
        Assert.True(rep.GetProperty("valid").GetBoolean());
        Assert.True(rep.GetProperty("roots")[0].GetProperty("willCreate").GetBoolean());
        Assert.False(Directory.Exists(fresh), "validation never creates anything the Owner has not confirmed");
        Assert.False((await ValidateAsync(a, [Path.Combine(parent, "no", "such", "deep")])).GetProperty("valid").GetBoolean());

        using var c = a.Client();
        var (st, _) = await OwnerApp.PutAsync(c, a.Proposal(0, [fresh], fresh));
        Assert.Equal(HttpStatusCode.OK, st);
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    public async Task A_root_cannot_overlap_a_registered_source_repository()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "autonomix-owner-" + Guid.NewGuid().ToString("N"));
        await using var a = new OwnerApp(baseDir);
        var source = a.Dir("source-repo");
        Directory.CreateDirectory(a.DataDir);
        File.WriteAllText(Path.Combine(a.DataDir, OwnerConfigStore.FileName), JsonSerializer.Serialize(new
        { revision = 1, projectSources = new[] { new { projectId = "p", name = "p", sourcePath = source } } }));
        await a.StartAsync();
        Assert.Contains("source repository", FirstRootError(await ValidateAsync(a, [source])));
        var inside = Path.Combine(source, "sub"); Directory.CreateDirectory(inside);
        Assert.Contains("source repository", FirstRootError(await ValidateAsync(a, [inside])));
        Assert.Contains("source repository", FirstRootError(await ValidateAsync(a, [a.Base])));
    }

    [Fact]
    public void The_stored_value_for_a_real_folder_is_its_canonical_path()
    {
        var d = PathGuard.Canonicalize(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "autonomix-pr-" + Guid.NewGuid().ToString("N"), "x")).FullName);
        try
        {
            var rep = PathRules.Check(d, PathContext.For(Path.Combine(Path.GetTempPath(), "some-other-data")), false, true);
            Assert.True(rep.Valid, string.Join(";", rep.Errors));
            Assert.Equal(d, rep.Canonical);
            Assert.True(rep.Writable);
            Assert.True(rep.FreeBytes > 0);
            Assert.Empty(Directory.GetFiles(d));                      // the write probe cleans up after itself
        }
        finally { Directory.Delete(Path.GetDirectoryName(d)!, true); }
    }
}
