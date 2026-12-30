using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autonomix.Platform.Evidence;

namespace Autonomix.Developer.Audit;

/// <summary>
/// Masks what must not leave the machine in a file: credentials (<see cref="Redactor"/>, access tokens, the Owner token) and absolute paths of
/// this machine. JSON is searched value by value after unescaping, so an escape cannot hide a path. Pattern based: it lowers the risk and is
/// not a proof.
/// </summary>
public sealed partial class BundleScrubber
{
    public const string PathMask = "[PATH]";

    private readonly Regex? _roots;
    private readonly Func<string, bool>? _isSecret;

    /// <param name="roots">Folders known to be on this machine (data folder, repositories, home).</param>
    /// <param name="isSecret">Tells whether a 64-digit hex value is the Owner token.</param>
    public BundleScrubber(IEnumerable<string?> roots, Func<string, bool>? isSecret = null)
    {
        var known = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!.TrimEnd('/', '\\')).Where(r => r.Length > 3 && r.IndexOfAny(['/', '\\']) >= 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length).ToList();
        if (known.Count > 0)
            _roots = new Regex($@"(?:{string.Join('|', known.Select(Regex.Escape))})(?![\w-])(?:[/\\][^\s""'<>|]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        _isSecret = isSecret;
    }

    [GeneratedRegex(@"(?<![\w.~-])/(?:Users|home|root|Volumes|private|tmp|var|mnt|media|srv|opt)/[^\s""'<>|]+")]
    private static partial Regex UnixPath();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]{1,2}[^\s\\/""'<>|:]+[\\/][^\s""'<>|]*|(?<![\\\w])\\\\[\w.-]+\\[^\s""'<>|]+")]
    private static partial Regex WindowsPath();

    [GeneratedRegex(@"amx_pat_[0-9A-Za-z]{8,}")]
    private static partial Regex AccessToken();

    [GeneratedRegex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])")]
    private static partial Regex Hex64();

    public string Clean(string text)
    {
        if (text.Length == 0) return text;
        text = Redactor.Redact(text);
        text = AccessToken().Replace(text, Redactor.Mask);
        if (_isSecret != null) text = Hex64().Replace(text, m => _isSecret(m.Value) ? Redactor.Mask : m.Value);
        if (_roots != null) text = _roots.Replace(text, PathMask);
        text = UnixPath().Replace(text, PathMask);
        return WindowsPath().Replace(text, PathMask);
    }

    /// <summary>The JSON with every string cleaned. Text that is not JSON, or whose field names had to be masked, is dropped whole.</summary>
    public (string Json, bool Changed) CleanJson(string json)
    {
        if (Redactor.Redact(json) != json) return ("{}", true);   // a credential next to its field name, which one value alone does not show
        try
        {
            var root = JsonNode.Parse(json);
            var changed = false;
            root = Walk(root, ref changed);
            return changed ? (root?.ToJsonString(AuditBundle.Json) ?? "null", true) : (json, false);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return ("{}", true); }
    }

    private JsonNode? Walk(JsonNode? n, ref bool changed)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (name, value) in o.ToList())
                {
                    if (Clean(name) != name) throw new InvalidOperationException("a field name must be masked");
                    var was = changed;
                    changed = false;
                    var now = Walk(value, ref changed);
                    if (changed) { if (!ReferenceEquals(now, value)) o[name] = now; }
                    changed |= was;
                }
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    var was = changed;
                    changed = false;
                    var now = Walk(a[i], ref changed);
                    if (changed && !ReferenceEquals(now, a[i])) a[i] = now;
                    changed |= was;
                }
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s):
                var clean = Clean(s);
                if (clean == s) return v;
                changed = true;
                return JsonValue.Create(clean);
            default: return n;
        }
    }

    /// <summary>A copy of a bundle part with every string in it cleaned.</summary>
    public T CleanPart<T>(T part)
    {
        var changed = false;
        var node = Walk(JsonSerializer.SerializeToNode(part, AuditBundle.Json), ref changed);
        return changed ? node.Deserialize<T>(AuditBundle.Json)! : part;
    }
}
