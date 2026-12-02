using System.Text.RegularExpressions;

namespace Autonomix.Platform.Execution;

public sealed record TestTotals(int Passed, int Failed, int Skipped, int Total, string Framework);

/// <summary>Reads test totals from runner output. The platform trusts these numbers, never the agent's description of them.</summary>
public static partial class TestResultParser
{
    [GeneratedRegex(@"^Ran (\d+) tests? in ", RegexOptions.Multiline)] private static partial Regex UnitRan();
    [GeneratedRegex(@"^FAILED \((.*?)\)", RegexOptions.Multiline)] private static partial Regex UnitFailed();
    [GeneratedRegex(@"^OK(?: \((.*?)\))?\s*$", RegexOptions.Multiline)] private static partial Regex UnitOk();
    [GeneratedRegex(@"(\w+)=(\d+)")] private static partial Regex KeyVal();

    [GeneratedRegex(@"(\d+) (passed|failed|skipped|error|errors|xfailed|xpassed|deselected)")] private static partial Regex PytestPart();
    [GeneratedRegex(@"^=+ .*\b\d+ (?:passed|failed|skipped|error).* in [\d.]+s", RegexOptions.Multiline)] private static partial Regex PytestLine();

    [GeneratedRegex(@"(?:Passed|Failed)!\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+)")] private static partial Regex Dotnet();

    public static TestTotals? Parse(string output)
    {
        var ran = UnitRan().Match(output);
        if (ran.Success)
        {
            var total = int.Parse(ran.Groups[1].Value);
            int failed = 0, skipped = 0;
            var f = UnitFailed().Match(output);
            var ok = UnitOk().Match(output);
            var detail = f.Success ? f.Groups[1].Value : ok.Success ? ok.Groups[1].Value : "";
            foreach (Match m in KeyVal().Matches(detail))
            {
                var v = int.Parse(m.Groups[2].Value);
                switch (m.Groups[1].Value)
                {
                    case "failures" or "errors": failed += v; break;
                    case "skipped": skipped += v; break;
                }
            }
            if (!f.Success && !ok.Success) return null;     // the summary line is missing: do not guess
            return new TestTotals(total - failed - skipped, failed, skipped, total, "unittest");
        }

        var pl = PytestLine().Match(output);
        if (pl.Success)
        {
            int p = 0, fl = 0, sk = 0;
            foreach (Match m in PytestPart().Matches(pl.Value))
            {
                var v = int.Parse(m.Groups[1].Value);
                switch (m.Groups[2].Value)
                {
                    case "passed": p = v; break;
                    case "failed" or "error" or "errors": fl += v; break;
                    case "skipped" or "xfailed" or "deselected": sk += v; break;
                }
            }
            return new TestTotals(p, fl, sk, p + fl + sk, "pytest");
        }

        int dp = 0, df = 0, ds = 0, dt = 0; var found = false;
        foreach (Match m in Dotnet().Matches(output))
        {
            found = true; df += int.Parse(m.Groups[1].Value); dp += int.Parse(m.Groups[2].Value);
            ds += int.Parse(m.Groups[3].Value); dt += int.Parse(m.Groups[4].Value);
        }
        return found ? new TestTotals(dp, df, ds, dt, "dotnet") : null;
    }

    /// <summary>Passing means the process succeeded and a real, non-empty, fully executed test run was seen.</summary>
    public static bool IsCleanPass(int exitCode, bool timedOut, TestTotals? t) =>
        exitCode == 0 && !timedOut && t is { Total: > 0, Failed: 0, Skipped: 0 };
}
