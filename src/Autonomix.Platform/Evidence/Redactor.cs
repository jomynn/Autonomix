using System.Text.RegularExpressions;

namespace Autonomix.Platform.Evidence;

/// <summary>
/// Removes values that look like credentials before text reaches logs or evidence.
/// Pattern based, so it reduces exposure but cannot be relied on as the only protection:
/// secret files are denied at the workspace boundary and are never read in the first place.
/// </summary>
public static partial class Redactor
{
    public const string Mask = "[REDACTED]";

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{30,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9\-]{10,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})")]
    private static partial Regex TokenShapes();

    // Also matches the JSON-escaped form (\"key\": \"value\") because evidence is stored as JSON text.
    [GeneratedRegex(@"(?i)((?:api[_\-]?key|secret|token|passw(?:or)?d|authorization)\\?""?\s*[:=]\s*\\?""?)([^\s""',;\\]{6,})")]
    private static partial Regex Assignment();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        text = PrivateKey().Replace(text, Mask);
        text = TokenShapes().Replace(text, Mask);
        text = Assignment().Replace(text, m => m.Groups[1].Value + Mask);
        return text;
    }
}
