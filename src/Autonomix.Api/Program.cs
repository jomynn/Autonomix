using Autonomix.Api;

var app = ApiApp.Build(args);
await ApiApp.InitialiseAsync(app);
await app.RunAsync();

/// <summary>Lets tests start the real application in-process.</summary>
public partial class Program;
