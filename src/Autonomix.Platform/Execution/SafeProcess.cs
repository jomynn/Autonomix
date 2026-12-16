using System.Diagnostics;
using System.Text;

namespace Autonomix.Platform.Execution;

public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr, bool StdoutTruncated, bool StderrTruncated, bool TimedOut, bool Cancelled, long Ms);

/// <summary>
/// Starts a program without a shell, with an explicit argument list and an explicit, minimal environment.
/// Output is capped and the whole process tree is killed on timeout or cancellation.
/// </summary>
public static class SafeProcess
{
    public const int MaxCapture = 1_000_000;

    public static async Task<ProcessResult> RunAsync(
        string file, IEnumerable<string> args, string workingDir, IReadOnlyDictionary<string, string> env,
        TimeSpan timeout, CancellationToken ct, Func<Task>? onKill = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in env) psi.Environment[k] = v;

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        proc.StandardInput.Close();

        var so = Capture(proc.StandardOutput);
        var se = Capture(proc.StandardError);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var timedOut = false;
        var cancelled = false;
        try { await proc.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            cancelled = ct.IsCancellationRequested;
            if (onKill != null) { try { await onKill(); } catch { /* best effort */ } }
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            await Task.WhenAny(proc.WaitForExitAsync(CancellationToken.None), Task.Delay(5000));
        }
        var (outText, outTrunc) = await so;
        var (errText, errTrunc) = await se;
        return new ProcessResult(proc.HasExited ? proc.ExitCode : -1, outText, errText, outTrunc, errTrunc, timedOut, cancelled, sw.ElapsedMilliseconds);
    }

    private static async Task<(string, bool)> Capture(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        var truncated = false;
        int n;
        while ((n = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            var room = MaxCapture - sb.Length;
            sb.Append(buf, 0, Math.Min(n, room));
            if (n > room) truncated = true;     // keep draining so the child never blocks on a full pipe
        }
        return (sb.ToString(), truncated);
    }

    /// <summary>The few host variables a trusted helper program (docker, git) needs. Nothing else is inherited.</summary>
    public static Dictionary<string, string> MinimalEnv(params string[] extraNames)
    {
        var d = new Dictionary<string, string>();
        foreach (var n in new[] { "PATH", "HOME", "TMPDIR" }.Concat(extraNames))
            if (Environment.GetEnvironmentVariable(n) is { Length: > 0 } v) d[n] = v;
        return d;
    }
}
