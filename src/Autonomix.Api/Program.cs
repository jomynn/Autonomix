using Autonomix.Api;

// Used by the container HEALTHCHECK: ask this machine's own API whether it is up, then exit.
if (args.Contains("--healthcheck"))
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        return (await http.GetAsync("http://127.0.0.1:5199/api/health")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception) { return 1; }
}

var app = ApiApp.Build(args);
await ApiApp.InitialiseAsync(app);
await app.RunAsync();
return 0;

/// <summary>Lets tests start the real application in-process.</summary>
public partial class Program;
