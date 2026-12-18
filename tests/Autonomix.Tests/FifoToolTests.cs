using System.Runtime.InteropServices;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Persistence;
using Autonomix.Platform.Providers;
using Autonomix.Platform.Tasks;
using Autonomix.Platform.Tools;
using Autonomix.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// A FIFO in the workspace, through the real tools (the agent loop, the policy engine, then <c>ReadFileTool</c>, <c>SearchFilesTool</c> and
/// <c>ListFilesTool</c> themselves), not through the helpers they use. Each task must finish within a limit.
/// </summary>
public class FifoToolTests
{
    [DllImport("libc", SetLastError = true)] private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    private static readonly string[] Tools = [ToolNames.ListFiles, ToolNames.ReadFile, ToolNames.SearchFiles];

    private static async Task<(string Reply, string Fifo)> RunToolAsync(string tool, object args)
    {
        var p = new FakeProvider().Call(tool, args).Say("done");
        using var h = new TestHost(null, s => s.AddSingleton<IModelProvider>(p));
        await h.StartEngineAsync();
        var (a, w) = await h.AddAgentAndWorkspaceAsync(grants: new Grants(Tools, [], []));
        File.WriteAllText(Path.Combine(w.RootPath, "plain.txt"), "a needle in a plain file\n");
        var fifo = Path.Combine(w.RootPath, "pipe");
        Assert.Equal(0, mkfifo(fifo, 0x1A4));

        var svc = h.Get<TaskService>();
        var t = await svc.CreateAsync(new CreateTaskRequest(a.Id, w.Id, "go"));
        var wait = h.WaitFinalAsync(t.Id);
        if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(30))) != wait)
        {
            try { using var unblock = File.Open(fifo, FileMode.Open, FileAccess.Write); } catch { }   // let the blocked open return before failing
            throw new Xunit.Sdk.XunitException($"{tool} hung on a FIFO in the workspace (no result in 30 s)");
        }
        var done = await wait;
        Assert.Equal(AgentTaskStatus.Succeeded, done.Status);
        var msgs = await svc.MessagesAsync(done.SessionId);
        return (msgs.Where(m => m.Role == "tool").First().Content, fifo);
    }

    [Fact]
    public async Task The_read_file_tool_refuses_a_FIFO_and_returns()
    {
        if (!SafeFs_Supported) return;
        var (reply, _) = await RunToolAsync("read_file", new { path = "pipe" });
        Assert.Contains("not a regular file", reply);
    }

    [Fact]
    public async Task The_search_files_tool_skips_a_FIFO_finds_the_regular_file_and_returns()
    {
        if (!SafeFs_Supported) return;
        var (reply, _) = await RunToolAsync("search_files", new { query = "needle", path = "." });
        Assert.Contains("plain.txt:1", reply);
        Assert.DoesNotContain("pipe", reply);
    }

    [Fact]
    public async Task The_list_files_tool_does_not_list_a_FIFO_as_a_file_and_returns()
    {
        if (!SafeFs_Supported) return;
        var (reply, _) = await RunToolAsync("list_files", new { path = "." });
        Assert.Contains("plain.txt", reply);
        Assert.DoesNotContain("pipe", reply);
    }

    private static bool SafeFs_Supported => Autonomix.Platform.Workspaces.SafeFs.Supported;
}
