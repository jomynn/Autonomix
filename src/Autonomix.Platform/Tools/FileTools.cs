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
        return LooksBinary(fs);
    }

    /// <summary>Looks at the first bytes of an already opened file and puts the position back at the start.</summary>
    public static bool LooksBinary(Stream fs)
    {
        var buf = new byte[4096];
        var n = fs.Read(buf, 0, buf.Length);
        fs.Position = 0;
        return buf.AsSpan(0, n).Contains((byte)0);
    }

    public static bool Hidden(string name) => PathGuard.IsGitName(name) || PathGuard.IsSecretName(name);

    public static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// Writes below the workspace root through folders opened one by one without following links (<see cref="SafeFs"/>), so a folder swapped for
    /// a link after the check cannot redirect the write. Where that is not available the path-based write is used.
    /// </summary>
    public static void WriteAtomic(string root, string rel, string full, string content)
    {
        if (SafeFs.Supported) { try { SafeFs.WriteAtomic(root, rel, content); return; } catch (IOException e) { throw new ToolFailure(e.Message); } }
        WriteAtomic(full, content);
    }

    public static FileStream OpenRead(string root, string rel, string full)
    {
        if (!SafeFs.Supported) return File.OpenRead(full);
        try { return SafeFs.OpenRead(root, rel); } catch (IOException e) { throw new ToolFailure(e.Message); }
    }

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
        var sb = new StringBuilder();
        var n = 0;
        if (SafeFs.Supported)
        {
            // From the opened folder, not from a path that could be swapped after the check.
            List<SafeFs.Entry> entries;
            try { entries = SafeFs.List(call.WorkspaceRoot, p.Rel == "." ? "" : p.Rel); }
            catch (IOException e) { throw new ToolFailure(e.Message); }
            foreach (var e in entries.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (FileToolSupport.Hidden(e.Name) || e.IsLink) continue;
                sb.AppendLine(e.IsDirectory ? e.Name + "/" : e.Error != null ? $"{e.Name}  (not readable: {e.Error})" : $"{e.Name}  ({e.Length} bytes)");
                if (++n >= 200) { sb.AppendLine("... (more entries not shown)"); break; }
            }
            return Task.FromResult(n == 0 ? "(empty)" : sb.ToString());
        }
        if (!Directory.Exists(p.Full)) throw new ToolFailure("not a folder: " + p.Rel);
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
        if (!File.Exists(p.Full)) throw new ToolFailure("no such file: " + p.Rel);
        using var fs = FileToolSupport.OpenRead(call.WorkspaceRoot, p.Rel, p.Full);   // opened without following links; everything below reads this handle
        if (fs.Length > FileToolSupport.MaxReadBytes) throw new ToolFailure($"file is larger than {FileToolSupport.MaxReadBytes} bytes; use search_files");
        if (FileToolSupport.LooksBinary(fs)) throw new ToolFailure("file looks binary");
        var start = Math.Max(1, call.Arguments.Int("start_line") ?? 1);
        var max = Math.Clamp(call.Arguments.Int("max_lines") ?? 200, 1, 400);
        var sb = new StringBuilder();
        var line = 0; var emitted = 0; var more = false;
        using var reader = new StreamReader(fs);
        for (var l = reader.ReadLine(); l != null; l = reader.ReadLine())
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
        var hits = new StringBuilder();
        var count = 0;
        var unread = 0;
        var baseRel = p.Rel == "." ? "" : p.Rel;

        // Folders and files are reached through the workspace root, one opened folder at a time, so a swap after the check cannot send the search elsewhere.
        IEnumerable<string> Walk(string relDir)
        {
            List<SafeFs.Entry> entries;
            try { entries = SafeFs.Supported ? SafeFs.List(call.WorkspaceRoot, relDir) : LegacyList(call.WorkspaceRoot, relDir); }
            catch (IOException) { unread++; yield break; }
            foreach (var e in entries.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (FileToolSupport.Hidden(e.Name) || e.IsLink) continue;
                if (e.Error != null) { unread++; continue; }
                var rel = relDir.Length == 0 ? e.Name : relDir + "/" + e.Name;
                if (e.IsDirectory) { foreach (var f in Walk(rel)) yield return f; }
                else if (e.Length <= FileToolSupport.MaxReadBytes) yield return rel;
            }
        }

        foreach (var rel in Walk(baseRel))
        {
            ct.ThrowIfCancellationRequested();
            FileStream fs;
            try { fs = FileToolSupport.OpenRead(call.WorkspaceRoot, rel, Path.Combine(call.WorkspaceRoot, rel)); }
            catch (Exception e) when (e is ToolFailure or IOException or UnauthorizedAccessException) { unread++; continue; }
            using (fs)
            {
                if (FileToolSupport.LooksBinary(fs)) continue;
                var n = 0;
                using var reader = new StreamReader(fs);
                for (var l = reader.ReadLine(); l != null; l = reader.ReadLine())
                {
                    n++;
                    if (l.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        hits.Append(rel).Append(':').Append(n).Append(": ").AppendLine(l.Length > 200 ? l[..200] + "…" : l);
                        if (++count >= 50) { hits.AppendLine("... (stopped at 50 matches)"); return Task.FromResult(hits.ToString()); }
                    }
                }
            }
        }
        // Said, so that "no matches" is not taken for "it is nowhere".
        var note = unread == 0 ? "" : $"({unread} {(unread == 1 ? "file or folder" : "files or folders")} could not be read and {(unread == 1 ? "was" : "were")} not searched)";
        return Task.FromResult(count == 0 ? (note.Length == 0 ? "no matches" : "no matches " + note) : hits.ToString() + note);
    }

    private static List<SafeFs.Entry> LegacyList(string root, string rel)
    {
        var dir = Path.Combine(root, rel);
        return new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Select(e => new SafeFs.Entry(e.Name, e is DirectoryInfo, e.LinkTarget != null, e is FileInfo fi ? fi.Length : 0)).ToList();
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
        FileToolSupport.WriteAtomic(call.WorkspaceRoot, p.Rel, p.Full, content);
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
        if (!File.Exists(p.Full)) throw new ToolFailure("no such file: " + p.Rel);
        string text;
        using (var fs = FileToolSupport.OpenRead(call.WorkspaceRoot, p.Rel, p.Full))
        {
            if (fs.Length > FileToolSupport.MaxReadBytes || FileToolSupport.LooksBinary(fs)) throw new ToolFailure("file is too large or binary");
            using var reader = new StreamReader(fs);
            text = reader.ReadToEnd();
        }
        var old = call.Arguments.Str("old_text")!;
        var count = 0;
        for (var i = text.IndexOf(old, StringComparison.Ordinal); i >= 0; i = text.IndexOf(old, i + old.Length, StringComparison.Ordinal)) count++;
        if (count != 1) throw new ToolFailure($"old_text occurs {count} times; it must occur exactly once");
        var updated = text.Replace(old, call.Arguments.Str("new_text")!, StringComparison.Ordinal);
        FileToolSupport.WriteAtomic(call.WorkspaceRoot, p.Rel, p.Full, updated);
        return Task.FromResult($"replaced 1 occurrence in {p.Rel} (sha256 {FileToolSupport.Sha(updated)[..16]})");
    }
}
