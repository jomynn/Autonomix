using Autonomix.Platform.Backup;

namespace Autonomix.Api;

/// <summary>
/// <c>--check-backup &lt;folder&gt;</c> restores a backup into a temporary folder and checks it there: every file against the manifest, the
/// database's own integrity, the evidence chain with its checkpoint, and the rows of every table against the counts taken from the source
/// when the backup was made. It reads no configuration, so it cannot touch the data in use. Exit codes as <see cref="EvidenceCli"/>:
/// 0 passed, 1 failed, 2 not carried out.
/// </summary>
public static class BackupCli
{
    public const string Flag = "--check-backup";

    public static bool Handles(string[] args) => args.Contains(Flag);

    public static async Task<int> RunAsync(string[] args, TextWriter @out, TextWriter err)
    {
        if (args.Length != 2 || args[0] != Flag || args[1].StartsWith("--")) { err.WriteLine($"Usage: {Flag} <backup folder>"); return 2; }
        BackupCheckResult r;
        try { r = await BackupCheck.RunAsync(Path.GetFullPath(args[1])); }
        catch (Exception e) when (e is not OperationCanceledException) { err.WriteLine("The command could not be carried out: " + Line(e.GetBaseException().Message)); return 2; }

        if (r.Verdict == BackupVerdict.NotCarriedOut)
        {
            foreach (var p in r.Problems) err.WriteLine(Line(p));
            return 2;
        }
        if (r.Verdict == BackupVerdict.Failed)
        {
            @out.WriteLine("FAILED: this backup must not be relied on.");
            foreach (var p in r.Problems) @out.WriteLine("  " + Line(p));
            return 1;
        }
        var m = r.Manifest!;
        @out.WriteLine($"OK: restored into a temporary folder and checked. Made {m.CreatedAt:u}, schema version {m.SchemaVersion}, " +
            $"{m.Rows.Values.Sum()} rows in {m.Rows.Count} tables as in the source at that time, evidence chain intact up to record #{m.Evidence.LastId}.");
        return 0;
    }

    /// <summary>One short line without control characters: a damaged file's text ends up on a terminal.</summary>
    private static string Line(string s)
    {
        s = new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return s.Length > 300 ? s[..300] + "…" : s;
    }
}
