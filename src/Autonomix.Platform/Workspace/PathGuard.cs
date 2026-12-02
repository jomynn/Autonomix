using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Autonomix.Platform.Workspaces;

public enum Access { Read, Write }

public sealed record GuardResult(bool Allowed, string Reason, string RelPath, string FullPath)
{
    public static GuardResult Deny(string reason) => new(false, reason, "", "");
}

/// <summary>
/// The single place that decides whether a workspace-relative path may be touched.
/// Rules: relative paths only; no "..", no backslashes or control characters; no ".git" in any spelling that could
/// name it; no secret-looking names; no symbolic link anywhere on the path; writes only under the task's write roots.
/// Tools never receive a raw path: they receive the result of this check and repeat it right before use.
/// </summary>
public static partial class PathGuard
{
    public const int MaxPathChars = 400;

    [GeneratedRegex(@"^\.env(\..*)?$|\.(pem|key|p12|pfx|jks|keystore|kdbx)$|^id_(rsa|dsa|ecdsa|ed25519)$|secret.*\.(json|ya?ml|toml|txt)$|^\.(npmrc|netrc|pgpass|pypirc|htpasswd)$|^credentials(\..*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    private static readonly HashSet<string> SecretDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".ssh", ".aws", ".gnupg", ".docker", ".kube", ".azure", ".config" };

    public static bool IsSecretName(string segment) => SecretName().IsMatch(segment) || SecretDirs.Contains(segment);

    public static bool IsGitName(string segment)
    {
        // NFKC folds look-alikes such as full-width letters; trailing dots or spaces are stripped by some file systems.
        var s = segment.Normalize(NormalizationForm.FormKC).TrimEnd('.', ' ').ToLowerInvariant();
        return s == ".git";
    }

    /// <summary>Splits a relative path into clean segments, or explains why it is not acceptable.</summary>
    public static bool TrySplit(string? rel, out string[] segments, out string error)
    {
        segments = [];
        error = "";
        if (rel is null) { error = "path is missing"; return false; }
        if (rel.Length > MaxPathChars) { error = "path is too long"; return false; }
        foreach (var ch in rel)
            if (ch < 0x20 || ch == 0x7f || ch == '\\') { error = "path contains a control character or backslash"; return false; }
        if (rel.StartsWith('/') || rel.StartsWith('~') || Regex.IsMatch(rel, @"^[A-Za-z]:")) { error = "absolute paths are not allowed"; return false; }

        var list = new List<string>();
        foreach (var seg in rel.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { error = "'..' is not allowed"; return false; }
            if (IsGitName(seg)) { error = "the .git folder is not accessible"; return false; }
            if (IsSecretName(seg)) { error = "secret-like files and folders are not accessible"; return false; }
            list.Add(seg);
        }
        segments = list.ToArray();
        return true;
    }

    public static GuardResult Resolve(string root, string? rel, Access access, IReadOnlyList<string> writeRoots, bool allowRoot = false)
    {
        if (!TrySplit(rel, out var segs, out var err)) return GuardResult.Deny(err);
        if (segs.Length == 0)
        {
            if (!allowRoot || access == Access.Write) return GuardResult.Deny("a file path is required");
            return new GuardResult(true, "workspace root", ".", root);
        }

        var cur = root;
        var exists = true;
        for (var i = 0; i < segs.Length; i++)
        {
            cur = Path.Combine(cur, segs[i]);
            if (!exists) continue;
            FileSystemInfo info = i < segs.Length - 1 ? new DirectoryInfo(cur) : (Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur));
            if (!info.Exists && !File.Exists(cur) && !Directory.Exists(cur)) { exists = false; continue; }
            if (info.LinkTarget != null || (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                return GuardResult.Deny("symbolic links are not followed");
        }

        var relNorm = string.Join('/', segs);
        if (access == Access.Write)
        {
            if (!InsideWriteRoots(relNorm, writeRoots)) return GuardResult.Deny("outside the folders this task may write");
            if (Directory.Exists(cur)) return GuardResult.Deny("target is a directory");
        }

        var full = Path.GetFullPath(cur);
        var rootFull = Path.GetFullPath(root).TrimEnd('/') + "/";
        if (!full.StartsWith(rootFull, StringComparison.Ordinal)) return GuardResult.Deny("path leaves the workspace");
        return new GuardResult(true, "ok", relNorm, full);
    }

    public static bool InsideWriteRoots(string relNorm, IReadOnlyList<string> writeRoots)
    {
        foreach (var wr in writeRoots)
        {
            if (!TrySplit(wr, out var ws, out _)) continue;
            if (ws.Length == 0) return true; // "." = whole workspace; only sandbox workspaces may be given this (checked at task creation)
            var prefix = string.Join('/', ws);
            if (relNorm.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                relNorm.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Resolves symlinks in a folder that the platform itself chose (workspace roots). Not used for agent paths.</summary>
    public static string Canonicalize(string path)
    {
        var p = Path.GetFullPath(path);
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return p;
        var buf = Marshal.AllocHGlobal(4096);
        try
        {
            var r = RealPath(p, buf);
            return r == IntPtr.Zero ? p : Marshal.PtrToStringUTF8(r) ?? p;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    public static bool IsInside(string parent, string child)
    {
        var p = Canonicalize(parent).TrimEnd('/') + "/";
        var c = Canonicalize(child).TrimEnd('/') + "/";
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }
}
