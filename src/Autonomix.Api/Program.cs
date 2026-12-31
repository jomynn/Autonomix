using Autonomix.Api;
using Microsoft.AspNetCore.Builder;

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

// Export and verify of the evidence checkpoint: read-only, no instance lock, so they work while the app runs.
if (EvidenceCli.Handles(args)) return await EvidenceCli.RunAsync(args, Console.Out, Console.Error);
// Checks an audit bundle: only the files named are read. No database, no data folder, no network.
if (BundleCli.Handles(args)) return BundleCli.Run(args, Console.Out, Console.Error);
// Restores a backup into a temporary folder and checks it there. The data folder is not opened.
if (BackupCli.Handles(args)) return await BackupCli.RunAsync(args, Console.Out, Console.Error);

WebApplication app;
try { app = ApiApp.Build(args); }
catch (InstanceLockException e) { Console.Error.WriteLine(e.Message); return InstanceLock.ExitCode; }
try { await ApiApp.InitialiseAsync(app); }
catch (Autonomix.Platform.Persistence.SchemaTooNewException e)
{
    Console.Error.WriteLine(e.Message);
    await app.DisposeAsync();   // releases the instance lock
    return Autonomix.Platform.Persistence.SchemaTooNewException.ExitCode;
}
catch (Autonomix.Platform.Persistence.SchemaUpgradeException e)
{
    Console.Error.WriteLine(e.Message);
    await app.DisposeAsync();
    return Autonomix.Platform.Persistence.SchemaUpgradeException.ExitCode;
}
await app.RunAsync();
return 0;

/// <summary>Lets tests start the real application in-process.</summary>
public partial class Program;
