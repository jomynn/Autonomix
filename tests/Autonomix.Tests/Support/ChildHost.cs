using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;

namespace Autonomix.Tests.Support;

/// <summary>The real API as a child process on a temporary data folder, for tests that need a second process.</summary>
public sealed class ChildHost : IDisposable
{
    public Process Process { get; }
    public string Output => _out.ToString();
    public int Port { get; }
    private readonly System.Text.StringBuilder _out = new();

    private ChildHost(Process p, int port) { Process = p; Port = port; }

    public static string ApiDll()
    {
        // .../tests/Autonomix.Tests/bin/<Config>/net10.0/ -> .../src/Autonomix.Api/bin/<Config>/net10.0/Autonomix.Api.dll
        var dir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var tfm = dir.Name; var config = dir.Parent!.Name;
        var root = dir; while (root != null && !File.Exists(Path.Combine(root.FullName, "Autonomix.slnx"))) root = root.Parent;
        return Path.Combine(root!.FullName, "src", "Autonomix.Api", "bin", config, tfm, "Autonomix.Api.dll");
    }

    public static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    /// <summary>Starts the API and returns once it answers HTTP (any status), or when it has exited.</summary>
    public static async Task<ChildHost> StartAsync(string dataDir, params string[] extra)
    {
        var port = FreePort();
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { ApiDll(), "--urls", $"http://127.0.0.1:{port}", "--Autonomix:DataDir", dataDir, "--environment", "Production" }.Concat(extra)) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        var h = new ChildHost(p, port);
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (h._out) h._out.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (h._out) h._out.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var until = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < until && !p.HasExited)
        {
            try { await http.GetAsync($"http://127.0.0.1:{port}/api/health"); return h; } catch { await Task.Delay(200); }
        }
        return h;
    }

    public async Task<bool> WaitForExitAsync(int seconds = 30)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await Process.WaitForExitAsync(cts.Token); return true; } catch (OperationCanceledException) { return false; }
    }

    public void Kill() { try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); } catch { } }
    public void Dispose() { Kill(); Process.Dispose(); }

    /// <summary>Writes an agent task straight into a database file, with the given status. Fills the other required columns.</summary>
    public static string InsertTask(string dataDir, string status)
    {
        var id = Guid.NewGuid().ToString("N");
        using var c = new SqliteConnection($"Data Source={Path.Combine(dataDir, "autonomix.db")};Default Timeout=30;Pooling=False");
        c.Open();
        var cols = new List<(string Name, string Type)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name, type FROM pragma_table_info('Tasks') WHERE \"notnull\" = 1";
            using var r = cmd.ExecuteReader();
            while (r.Read()) cols.Add((r.GetString(0), r.GetString(1)));
        }
        using var ins = c.CreateCommand();
        ins.CommandText = $"INSERT INTO \"Tasks\" ({string.Join(",", cols.Select(x => $"\"{x.Name}\""))}) VALUES ({string.Join(",", cols.Select((x, i) => "$p" + i))})";
        for (var i = 0; i < cols.Count; i++)
            ins.Parameters.AddWithValue("$p" + i, cols[i].Name switch
            {
                "Id" => id, "Status" => status, "Kind" => "Chat", "WriteRootsJson" => "[]",
                "CreatedAt" => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff"),
                _ => cols[i].Type.Contains("INT", StringComparison.OrdinalIgnoreCase) ? 0L : (object)"",
            });
        ins.ExecuteNonQuery();
        return id;
    }

    public static string StatusOf(string dataDir, string id)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(dataDir, "autonomix.db")};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT \"Status\" FROM \"Tasks\" WHERE \"Id\" = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return (string)cmd.ExecuteScalar()!;
    }
}
