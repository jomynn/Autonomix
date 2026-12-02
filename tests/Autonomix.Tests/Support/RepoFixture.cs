using Autonomix.Platform.Execution;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Tests.Support;

public static class RepoFixture
{
    public const string BuggyCalc = "def add(a, b):\n    return a - b\n\n\ndef double(a):\n    return a * 2\n";
    public const string FixedCalc = "def add(a, b):\n    return a + b\n\n\ndef double(a):\n    return a * 2\n";
    public const string Tests = "import unittest\nfrom src.calc import add, double\n\n\nclass CalcTests(unittest.TestCase):\n    def test_add(self):\n        self.assertEqual(add(2, 3), 5)\n\n    def test_double(self):\n        self.assertEqual(double(4), 8)\n\n\nif __name__ == '__main__':\n    unittest.main()\n";

    public static async Task<string> GitAsync(string dir, params string[] args)
    {
        var env = SafeProcess.MinimalEnv();
        env["GIT_CONFIG_GLOBAL"] = "/dev/null"; env["GIT_CONFIG_NOSYSTEM"] = "1";
        var all = new[] { "-c", "user.name=Test", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main" }.Concat(args);
        var r = await SafeProcess.RunAsync("git", all, dir, env, TimeSpan.FromSeconds(30), default);
        if (r.ExitCode != 0) throw new Exception($"git {args[0]} failed: {r.Stderr}");
        return r.Stdout.Trim();
    }

    /// <summary>A small python repository with one failing test, under a disposable root.</summary>
    public static async Task<string> CreateDisposableRepoAsync(string root, string name = "calc-demo")
    {
        var dir = Path.Combine(PathGuard.Canonicalize(Directory.CreateDirectory(root).FullName), name);
        Directory.CreateDirectory(Path.Combine(dir, "src")); Directory.CreateDirectory(Path.Combine(dir, "tests"));
        File.WriteAllText(Path.Combine(dir, "src", "__init__.py"), "");
        File.WriteAllText(Path.Combine(dir, "src", "calc.py"), BuggyCalc);
        File.WriteAllText(Path.Combine(dir, "tests", "__init__.py"), "");
        File.WriteAllText(Path.Combine(dir, "tests", "test_calc.py"), Tests);
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "__pycache__/\n*.pyc\n");
        await GitAsync(dir, "init", "-q");
        await GitAsync(dir, "add", "-A");
        await GitAsync(dir, "commit", "-q", "-m", "initial: add() has a bug");
        return dir;
    }
}
