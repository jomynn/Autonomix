using System.Net;
using Autonomix.Platform.Config;

namespace Autonomix.Platform.Providers;

/// <summary>A model reference: plain "qwen2.5:7b" means Ollama, "@name/model" means a configured provider.</summary>
public readonly record struct ModelRef(string? Provider, string Model)
{
    public static ModelRef Parse(string raw)
    {
        raw = raw.Trim();
        if (!raw.StartsWith('@')) return new ModelRef(null, raw);
        var slash = raw.IndexOf('/');
        if (slash < 2 || slash == raw.Length - 1) throw new ProviderException($"model '{raw}' must look like @provider/model");
        return new ModelRef(raw[1..slash], raw[(slash + 1)..]);
    }
}

/// <summary>Decides whether a provider may be used. Used both when an agent is saved and on every call.</summary>
public static class ProviderPolicy
{
    /// <param name="resolveNames">False when saving an agent: host names are then checked only on each call, so startup does not depend on the provider being reachable.</param>
    public static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "openai", "anthropic", "gemini" };

    public static string EffectiveBaseUrl(ProviderConfig p) =>
        p.BaseUrl.Length > 0 ? p.BaseUrl
        : p.Kind == "anthropic" ? "https://api.anthropic.com"
        : p.Kind == "gemini" ? "https://generativelanguage.googleapis.com/v1beta"
        : "";

    public static ProviderConfig Resolve(AutonomixOptions o, string name, bool resolveNames = true)
    {
        var p = o.Providers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ProviderException($"provider '{name}' is not configured");
        if (!p.Enabled) throw new ProviderException($"provider '{name}' is disabled");
        if (!Kinds.Contains(p.Kind)) throw new ProviderException($"provider '{name}' has an unknown Kind '{p.Kind}' (use openai, anthropic or gemini)");
        if (!Uri.TryCreate(EffectiveBaseUrl(p), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ProviderException($"provider '{name}' has an invalid BaseUrl");
        if (p.Cloud)
        {
            if (!o.AllowCloud) throw new ProviderException($"provider '{name}' is a cloud provider and AllowCloud is off");
            if (uri.Scheme != "https") throw new ProviderException($"cloud provider '{name}' must use https");
        }
        else if (!IsPrivateHost(uri, resolveNames))
            throw new ProviderException($"provider '{name}' is marked local but '{uri.Host}' is not a loopback or private-network address; mark it Cloud");
        return p;
    }

    public static bool IsPrivateHost(Uri uri, bool resolveNames = true)
    {
        if (uri.IsLoopback) return true;
        if (IPAddress.TryParse(uri.Host, out var ip)) return IsPrivate(ip);
        if (!resolveNames) return true;
        // A host name (for example a container service name) is private only if every address it resolves to is private.
        // Names that do not resolve are refused. The check runs again on every call.
        try
        {
            var all = Dns.GetHostAddresses(uri.Host);
            return all.Length > 0 && all.All(IsPrivate);
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31;
    }
}
