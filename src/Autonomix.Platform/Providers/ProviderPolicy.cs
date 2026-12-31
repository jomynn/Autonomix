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
    public static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "openai", "anthropic", "gemini" };

    public static string EffectiveBaseUrl(ProviderConfig p) =>
        p.BaseUrl.Length > 0 ? p.BaseUrl
        : p.Kind == "anthropic" ? "https://api.anthropic.com"
        : p.Kind == "gemini" ? "https://generativelanguage.googleapis.com/v1beta"
        : "";

    /// <param name="resolveNames">False when saving an agent: host names are then checked only on each call, so startup does not depend on the provider being reachable.</param>
    /// <param name="model">The model part of "@name/model". A provider that is not marked Cloud may still be an Ollama server that forwards
    /// ":cloud" models to a remote service, so such names are refused there; they are only allowed on a Cloud provider, behind AllowCloud.</param>
    /// <param name="purpose">The feature making the call. A cloud provider is allowed when AllowCloud is on, or when this purpose is listed in CloudScopes.</param>
    public static ProviderConfig Resolve(AutonomixOptions o, string name, bool resolveNames = true, string? model = null, string? purpose = null)
    {
        var p = o.Providers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ProviderException($"provider '{name}' is not configured");
        if (!p.Enabled) throw new ProviderException($"provider '{name}' is disabled");
        if (!p.Cloud && model != null && OllamaGuard.LooksRemote(model))
            throw new ProviderException($"model '{model}' is served from the cloud; provider '{name}' is not marked Cloud");
        if (p.Kind == "anthropic" && p.MaxOutputTokens is < 1 or > 1_000_000)
            throw new ProviderException($"provider '{name}' has MaxOutputTokens {p.MaxOutputTokens}; it must be a positive number the model allows");
        if (!Kinds.Contains(p.Kind)) throw new ProviderException($"provider '{name}' has an unknown Kind '{p.Kind}' (use openai, anthropic or gemini)");
        if (!Uri.TryCreate(EffectiveBaseUrl(p), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ProviderException($"provider '{name}' has an invalid BaseUrl");
        if (p.Cloud)
        {
            if (!o.AllowCloud && !CloudAllowedFor(o, purpose))
                throw new ProviderException(o.CloudScopes.Count == 0
                    ? $"provider '{name}' is a cloud provider and AllowCloud is off"
                    : $"provider '{name}' is a cloud provider and AllowCloud is off; cloud is allowed only for: {string.Join(", ", o.CloudScopes)}");
            if (uri.Scheme != "https") throw new ProviderException($"cloud provider '{name}' must use https");
        }
        else if (!IsPrivateHost(uri, resolveNames))
            throw new ProviderException($"provider '{name}' is marked local but '{uri.Host}' is not a loopback or private-network address; mark it Cloud");
        return p;
    }

    /// <summary>True when the Owner allowed cloud providers for this purpose. Unknown purposes are never allowed.</summary>
    public static bool CloudAllowedFor(AutonomixOptions o, string? purpose) =>
        purpose != null && CloudPurpose.All.Contains(purpose, StringComparer.Ordinal) && o.CloudScopes.Contains(purpose, StringComparer.Ordinal);

    /// <summary>
    /// The one rule for which roles stay local, or null when this agent may run on this model: a Reviewer checks other models' work and
    /// reads the whole diff, so it needs a local model until the Owner lifts that. Lifting it opens no cloud: AllowCloud still decides.
    /// </summary>
    public static string? WhyRoleMayNotUse(AutonomixOptions o, Persistence.AgentRole role, string model) =>
        MustBeLocal(o, role) && WhyNotLocal(o, model) is { } why
            ? $"a {role} runs on a local model, and '{model}' is not one ({why}); choose a local model for the agent" : null;

    public static bool MustBeLocal(AutonomixOptions o, Persistence.AgentRole role) => role == Persistence.AgentRole.Reviewer && o.Review.RequireLocalModel;

    /// <summary>
    /// Null when every model this reference could reach stays on this machine or private network: Ollama without a ":cloud" model, or a
    /// provider not marked Cloud whose fallbacks are not Cloud either. Otherwise the reason. Used where the Owner asked for local only.
    /// </summary>
    public static string? WhyNotLocal(AutonomixOptions o, string model, int depth = 0)
    {
        if (depth > 3) return "the fallback chain is too long to check";
        ModelRef r;
        try { r = ModelRef.Parse(model); } catch (ProviderException e) { return e.Message; }
        if (r.Provider == null) return OllamaGuard.LooksRemote(r.Model) ? $"'{model}' is an Ollama cloud model" : null;
        var p = o.Providers.FirstOrDefault(x => string.Equals(x.Name, r.Provider, StringComparison.OrdinalIgnoreCase));
        if (p == null) return $"provider '{r.Provider}' is not configured";
        if (p.Cloud) return $"provider '{p.Name}' is a cloud provider";
        if (OllamaGuard.LooksRemote(r.Model)) return $"'{model}' is served from the cloud";
        return p.Fallback.Length > 0 ? WhyNotLocal(o, p.Fallback, depth + 1) is { } f ? $"its fallback is not local: {f}" : null : null;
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
