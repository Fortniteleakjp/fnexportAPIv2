global using EpicManifestParser;

using FortnitePorting.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.Sources.Clear();
builder.Configuration.AddEnvironmentVariables();
if (args != null) builder.Configuration.AddCommandLine(args);

builder.Host.UseContentRoot(Directory.GetCurrentDirectory());

var port = AppStartup.Port;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddApiEndpoints();
builder.Services.AddHostedService<AesKeyMonitorService>();
builder.Services.AddHostedService<AesFinderKeyService>();
builder.Services.AddHostedService<BackupWarmupService>();
builder.Services.AddHostedService<FileIndexWarmupService>();

AppStartup.PrintBanner();

if (SelfUpdateService.RunStartupUpdate())
{
    return;
}

// Mapping downloads work while the game files mount (minutes after a new build); the real server takes over after.
var boot = BootServer.TryStart(port);

var mounted = AppStartup.InitializeFileProvider();
if (mounted == null)
{
    if (boot != null) boot.DisposeAsync().AsTask().GetAwaiter().GetResult();
    return;
}

builder.Services.AddMountedBuild(mounted);

var app = builder.Build();
app.RegisterCaches();
app.UseApiEndpoints();
if (boot != null) boot.DisposeAsync().AsTask().GetAwaiter().GetResult();

Console.WriteLine($"\n✓ Server ready to start");
UpdateTiming.Mark("server-ready");
Console.WriteLine($"Listening on http://0.0.0.0:{port}");
Console.WriteLine($"Swagger UI:  http://localhost:{port}/swagger\n");
app.Run();
