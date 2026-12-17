namespace Autonomix.Tests;

internal static class TestPaths
{
    /// <summary>
    /// A new, unique folder path under the temp folder that is always at least three levels deep
    /// (<c>/tmp/autonomix-tests/&lt;kind&gt;/&lt;guid&gt;</c>). The platform refuses a root with fewer than three levels as "too broad", and
    /// <c>/tmp/&lt;name&gt;</c> on Linux has only two, so a test that asks about the folder itself would get that error
    /// instead of the one it is checking. On macOS the temp folder is already deep enough.
    /// </summary>
    public static string Unique(string kind) => Path.Combine(Path.GetTempPath(), "autonomix-tests", kind, Guid.NewGuid().ToString("N"));
}
