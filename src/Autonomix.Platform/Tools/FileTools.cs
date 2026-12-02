using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Autonomix.Platform.Agents;
using Autonomix.Platform.Workspaces;

namespace Autonomix.Platform.Tools;

internal static class FileToolSupport
{
    public const long MaxReadBytes = 1_000_000;
    public const int MaxWriteChars = 400_000;

    public static bool LooksBinary(string path)
    {
        using var fs = File.OpenRead(path);
        var buf = new byte[4096];
        var n = fs.Read(buf, 0, buf.Length);
        return buf.AsSpan(0, n).Contains((byte)0);
    }

    public static bool Hidden(string name) => PathGuard.IsGitName(name) || PathGuard.IsSecretName(name);

    public static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Writes through a temporary file in the same folder, so a reader never sees half a file.</summary>
    public static void WriteAtomic(string full, string content)
    {
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, ".ax-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
    }
}

public sealed class ListFilesTool : ITool
{
    public string Name => ToolNames.ListFiles;
    public string Description => "List the files and folders in a workspace folder. Folders end with /.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Schema { get; } = ArgSchema.Object(("path", "string", "Folder relative to the workspace root, '.' for the root", false, 400));
    public ToolPlan Plan(Args a) => ToolPlan.Uses(new ResourceUse(a.Str("path") ?? ".", Access.Read, AllowRoot: true));

    public Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var p = call.Recheck();
        if (!Directory.Exists(p.Full)) throw new ToolFailure("not a folder: " + p.Rel);
        var sb = new StringBuilder();
        var n = 0;
        foreach (var e in new DirectoryInfo(p.Full).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (FileToolSupport.Hidden(e.Name) || e.LinkTarget != null) continue;
            sb.AppendLine(e is DirectoryInfo ? e.Name + "/" : $"{e.Name}  ({((FileInfo)e).Length} bytes)");
            if (++n >= 200) { sb.AppendLine("... (more entries not shown)"); break; }
        }
        return Task.FromResult(n == 0 ? "(empty)" : sb.ToString());
    }
}

public sealed class ReadFileTool : ITool
{
    public string Name => ToolNames.ReadFile;
    public string Description => "Read a text file. Optional start_line (1-based) and max_lines (default 200) select a part.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("path", "string", "File path relative to the workspace root", true, 400),
        ("start_line", "integer", "First line to return, starting at 1", false, 0),
        ("max_lines", "integer", "Number of lines to return, at most 400", false, 0));
    public ToolPlan Plan(Args a) => ToolPlan.Uses(new ResourceUse(a.Str("path")!, Access.Read));

    public Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var p = call.Recheck();
        var fi = new FileInfo(p.Full);
        if (!fi.Exists) throw new ToolFailure("no such file: " + p.Rel);
        if (fi.Length > FileToolSupport.MaxReadBytes) throw new ToolFailure($"file is larger than {FileToolSupport.MaxReadBytes} bytes; use search_files");
        if (FileToolSupport.LooksBinary(p.Full)) throw new ToolFailure("file looks binary");
        var start = Math.Max(1, call.Arguments.Int("start_line") ?? 1);
        var max = Math.Clamp(call.Arguments.Int("max_lines") ?? 200, 1, 400);
        var sb = new StringBuilder();
        var line = 0; var emitted = 0; var more = false;
        foreach (var l in File.ReadLines(p.Full))
        {
            line++;
            if (line < start) continue;
            if (emitted >= max) { more = true; break; }
            sb.Append(line).Append(": ").AppendLine(l);
            emitted++;
        }
        if (more) sb.AppendLine($"... (more lines; continue with start_line={line})");
        return Task.FromResult(emitted == 0 ? "(no lines in this range)" : sb.ToString());
    }
}

public sealed class SearchFilesTool : ITool
{
    public string Name => ToolNames.SearchFiles;
    public string Description => "Find lines containing a text (case-insensitive, literal) in the files below a folder.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("query", "string", "Text to look for", true, 200),
        ("path", "string", "Folder to search, '.' for the whole workspace", false, 400));
    public ToolPlan Plan(Args a) =>
        string.IsNullOrWhiteSpace(a.Str("query")) ? ToolPlan.Invalid("query is empty")
        : ToolPlan.Uses(new ResourceUse(a.Str("path") ?? ".", Access.Read, AllowRoot: true));

    public Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var p = call.Recheck();
        var query = call.Arguments.Str("query")!;
        if (!Directory.Exists(p.Full)) throw new ToolFailure("not a folder: " + p.Rel);
        var root = call.WorkspaceRoot.TrimEnd('/') + "/";
        var hits = new StringBuilder();
        var count = 0;

        IEnumerable<string> Walk(string dir)
        {
            foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (FileToolSupport.Hidden(e.Name) || e.LinkTarget != null) continue;
                if (e is DirectoryInfo d) { foreach (var f in Walk(d.FullName)) yield return f; }
                else if (e is FileInfo fi && fi.Length <= FileToolSupport.MaxReadBytes) yield return fi.FullName;
            }
        }

        foreach (var file in Walk(p.Full))
        {
            ct.ThrowIfCancellationRequested();
            if (FileToolSupport.LooksBinary(file)) continue;
            var n = 0;
            foreach (var l in File.ReadLines(file))
            {
                n++;
                if (l.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Append(file[root.Length..]).Append(':').Append(n).Append(": ").AppendLine(l.Length > 200 ? l[..200] + "…" : l);
                    if (++count >= 50) { hits.AppendLine("... (stopped at 50 matches)"); return Task.FromResult(hits.ToString()); }
                }
            }
        }
        return Task.FromResult(count == 0 ? "no matches" : hits.ToString());
    }
}

public sealed class WriteFileTool : ITool
{
    public string Name => ToolNames.WriteFile;
    public string Description => "Create or overwrite a text file with the full content you give.";
    public ToolKind Kind => ToolKind.Write;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("path", "string", "File path relative to the workspace root", true, 400),
        ("content", "string", "Complete new file content", true, FileToolSupport.MaxWriteChars));
    public ToolPlan Plan(Args a) => ToolPlan.Uses(new ResourceUse(a.Str("path")!, Access.Write));

    public Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var p = call.Recheck();
        var content = call.Arguments.Str("content")!;
        FileToolSupport.WriteAtomic(p.Full, content);
        return Task.FromResult($"wrote {Encoding.UTF8.GetByteCount(content)} bytes to {p.Rel} (sha256 {FileToolSupport.Sha(content)[..16]})");
    }
}

public sealed class ReplaceInFileTool : ITool
{
    public string Name => ToolNames.ReplaceInFile;
    public string Description => "Replace one exact piece of text in an existing file. old_text must occur exactly once.";
    public ToolKind Kind => ToolKind.Write;
    public JsonObject Schema { get; } = ArgSchema.Object(
        ("path", "string", "File path relative to the workspace root", true, 400),
        ("old_text", "string", "Exact text to replace; must occur exactly once", true, 20_000),
        ("new_text", "string", "Replacement text", true, 20_000));
    public ToolPlan Plan(Args a) => string.IsNullOrEmpty(a.Str("old_text")) ? ToolPlan.Invalid("old_text is empty")
        : ToolPlan.Uses(new ResourceUse(a.Str("path")!, Access.Write));

    public Task<string> RunAsync(AuthorizedCall call, CancellationToken ct)
    {
        var p = call.Recheck();
        var fi = new FileInfo(p.Full);
        if (!fi.Exists) throw new ToolFailure("no such file: " + p.Rel);
        if (fi.Length > FileToolSupport.MaxReadBytes || FileToolSupport.LooksBinary(p.Full)) throw new ToolFailure("file is too large or binary");
        var text = File.ReadAllText(p.Full);
        var old = call.Arguments.Str("old_text")!;
        var count = 0;
        for (var i = text.IndexOf(old, StringComparison.Ordinal); i >= 0; i = text.IndexOf(old, i + old.Length, StringComparison.Ordinal)) count++;
        if (count != 1) throw new ToolFailure($"old_text occurs {count} times; it must occur exactly once");
        var updated = text.Replace(old, call.Arguments.Str("new_text")!, StringComparison.Ordinal);
        FileToolSupport.WriteAtomic(p.Full, updated);
        return Task.FromResult($"replaced 1 occurrence in {p.Rel} (sha256 {FileToolSupport.Sha(updated)[..16]})");
    }
}
