using System.Text;
using Autonomix.Developer.Audit;
using Autonomix.Platform.Evidence;

namespace Autonomix.Api;

/// <summary>
/// <c>--verify-bundle &lt;file&gt; [--checkpoint &lt;file&gt;]</c> checks an audit bundle, and with a checkpoint that was exported earlier and kept
/// elsewhere also that the bundle belongs to that log. It reads only the files named: no database, settings, data folder or network. Exit codes as
/// for <see cref="EvidenceCli"/>: 0 passed, 1 failed, 2 could not be carried out, which includes a bundle that cannot be checked completely.
/// </summary>
public static class BundleCli
{
    public const string Flag = "--verify-bundle", Against = "--checkpoint";
    private const long MaxBytes = 512L * 1024 * 1024;

    public static bool Handles(string[] args) => args.Contains(Flag);

    public static int Run(string[] args, TextWriter @out, TextWriter err)
    {
        string? bundle = null, kept = null;
        for (var i = 0; i < args.Length; i += 2)
        {
            var file = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null;
            if (args[i] == Flag && bundle == null && file != null) bundle = file;
            else if (args[i] == Against && kept == null && file != null) kept = file;
            else { err.WriteLine($"Usage: {Flag} <bundle file> [{Against} <exported checkpoint file>]"); return 2; }
        }
        try
        {
            CheckpointData? checkpoint = null;
            if (kept != null)
            {
                var read = CheckpointFile.Read(kept);
                if (read.State != CheckpointFileState.Ok) { err.WriteLine($"The checkpoint file cannot be used: {Plain(read.Error ?? "there is no such file")}"); return 2; }
                if (read.Data!.Failure != null) { err.WriteLine("The checkpoint file records a failed check, so nothing can be compared with it."); return 2; }
                checkpoint = read.Data;
            }
            if (new FileInfo(bundle!).Length > MaxBytes) { err.WriteLine("The bundle file is too large."); return 2; }
            var r = AuditBundleVerifier.Verify(File.ReadAllBytes(bundle!), checkpoint);

            var what = r.Bundle == null ? "" : $" Bundle of \"{Plain(r.Bundle.Node.Name)}\" ({Plain(r.Bundle.Node.Id)}), records #{r.Bundle.Chain.FirstId} to #{r.Bundle.Chain.LastId}, exported {r.Bundle.ExportedAt:u}.";
            @out.WriteLine(r.Verdict switch
            {
                BundleVerdict.Passed => "OK: every record matches its hash and the chain ends at the checkpoint." + what,
                BundleVerdict.Failed => "FAILED: do not rely on this bundle." + what,
                _ => "NOT FULLY CHECKED: nothing wrong was found, but parts could not be checked. This is not a pass." + what,
            });
            foreach (var p in r.Problems) @out.WriteLine("FAILED: " + Plain(p));
            foreach (var n in r.NotChecked) @out.WriteLine("NOT CHECKED: " + Plain(n));
            foreach (var n in r.Notes) @out.WriteLine("Note: " + Plain(n));
            return r.Verdict switch { BundleVerdict.Passed => 0, BundleVerdict.Failed => 1, _ => 2 };
        }
        catch (BundleUnreadableException e) { err.WriteLine(e.Message); return 2; }
        catch (Exception e) { err.WriteLine("The command could not be carried out: " + Plain(e.Message)); return 2; }
    }

    /// <summary>One line without control or format characters: the text comes from a file that may have been made to mislead.</summary>
    private static string Plain(string s)
    {
        var b = new StringBuilder();
        foreach (var c in s.Length > 300 ? s[..300] + "…" : s)
            b.Append(char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? '?' : c);
        return b.ToString();
    }
}
