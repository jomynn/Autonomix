using System.Net;

namespace Autonomix.Platform.Providers;

/// <summary>Enforces the Owner's "local models only" decision (Q3).</summary>
public static class OllamaGuard
{
    /// <summary>True for model names that Ollama serves from a remote host (for example "glm-5.2:cloud").</summary>
    public static bool LooksRemote(string model)
    {
        var m = model.Trim().ToLowerInvariant();
        return m.EndsWith(":cloud") || m.EndsWith("-cloud") || m.Contains(":cloud-");
    }

    /// <summary>The provider address must be this machine. Anything else is refused at startup.</summary>
    public static void RequireLoopback(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"Ollama BaseUrl is not a valid http(s) URL: {baseUrl}");
        if (uri.IsLoopback) return;
        if (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)) return;
        throw new InvalidOperationException($"Ollama BaseUrl must be a loopback address (local models only), got host '{uri.Host}'");
    }
}
