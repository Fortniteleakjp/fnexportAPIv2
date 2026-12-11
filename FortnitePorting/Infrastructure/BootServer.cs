using FortnitePorting.Services.Mappings;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace FortnitePorting.Services;

/// <summary>
/// A small HTTP server that answers while the file provider is still mounting (several minutes after a new build).
/// The mapping of a new build is ready long before the mount ends, and it only needs the files on disk, so
/// <c>/api/v1/mappings</c>, <c>/mappings/all</c> and <c>/mappings/{fileName}</c> are served from the mapping store
/// in the same shape as <see cref="Controllers.MappingsController"/>; every other route says the service is starting.
/// Stopped right before the real server takes the port. Disable with BOOT_SERVER=false.
/// </summary>
public sealed class BootServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private BootServer(WebApplication app) => _app = app;

    /// <summary>Starts it on the same endpoint as the real server, or returns null (disabled, or the port is busy).</summary>
    public static BootServer? TryStart(string port)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("BOOT_SERVER"), "false", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddEnvironmentVariables(); // Kestrel__Endpoints__* as for the real server
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
            builder.Logging.ClearProviders();

            var app = builder.Build();
            var mappings = app.MapGroup("/api/v1/mappings");
            mappings.MapGet("/", (HttpRequest request) =>
                Results.Json(MappingStore.List().Take(1).Select(f => Describe(request, f)).ToList()));
            mappings.MapGet("/all", (HttpRequest request) =>
                Results.Json(MappingStore.List().Select(f => Describe(request, f)).ToList()));
            mappings.MapGet("/{fileName}", (string fileName, HttpResponse response) => Download(fileName, response));
            app.MapFallback(async context =>
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "60";
                await context.Response.WriteAsJsonAsync(new
                {
                    status = 503,
                    message = "The service is loading the game files. Try again in a few minutes."
                });
            });

            app.StartAsync().GetAwaiter().GetResult();
            Console.WriteLine($"Boot server: answering /api/v1/mappings on port {port} while mounting");
            return new BootServer(app);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Boot server not started: {ex.Message}");
            return null;
        }
    }

    private static string DownloadPath(string name) => "/api/v1/mappings/" + Uri.EscapeDataString(name);

    private static object Describe(HttpRequest request, FileInfo file)
    {
        var info = MappingInfo.Get(file);
        var proto = request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim();
        var scheme = proto is "http" or "https" ? proto : request.Scheme;
        return new
        {
            hash = info.Hash,
            fileName = file.Name,
            size = file.Length,
            url = $"{scheme}://{request.Host}{DownloadPath(file.Name)}",
            jsonUrl = (string?)null,
            uploadedAt = file.LastWriteTimeUtc,
            meta = new
            {
                version = MappingInfo.Version(file.Name),
                compressionMethod = info.Compression,
                platform = MappingInfo.Platform(file.Name),
                source = "FLJP",
                enumCount = info.Enums,
                structCount = info.Structs
            }
        };
    }

    private static IResult Download(string fileName, HttpResponse response)
    {
        FileInfo? file;
        try
        {
            file = MappingStore.Find(fileName);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
        if (file == null)
        {
            if (MappingStore.Alias(fileName) is { } renamed) return Results.Redirect(DownloadPath(renamed), permanent: true);
            return Results.NotFound(new { message = $"No stored mapping named '{fileName}'." });
        }
        response.Headers.CacheControl = "public, max-age=3600";
        var etag = new EntityTagHeaderValue($"\"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}\"");
        return Results.File(file.FullName, "application/octet-stream", file.Name,
            new DateTimeOffset(file.LastWriteTimeUtc), etag, enableRangeProcessing: true);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _app.StopAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Boot server stop: {ex.Message}");
        }
        await _app.DisposeAsync();
        Console.WriteLine("Boot server stopped");
    }
}
