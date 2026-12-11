using CUE4Parse.FileProvider;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FortnitePorting.Services;

/// <summary>
/// Builds the live build's <see cref="FileIndex"/> in the background as soon as its mounted file set
/// settles, so the first request after a start (or after more containers mount) finds it ready.
/// <para>
/// Without it the index was built by whichever request needed it first: path search, exports, cosmetics
/// and every other endpoint that resolves a path waited ten seconds or more on the first call after a
/// restart, and again each time the mounted file count moved.
/// </para>
/// </summary>
public sealed class FileIndexWarmupService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private readonly IFileProvider _provider;
    private readonly ILogger<FileIndexWarmupService> _logger;

    public FileIndexWarmupService(IFileProvider provider, ILogger<FileIndexWarmupService> logger)
    {
        _provider = provider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // never hold up the host's start
        var lastCount = -1;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var count = _provider.Files.Count;

                // Build once the mounted count has held still for one interval: while containers are still
                // mounting, every step would make a fresh index stale again at once. A request arriving
                // while this builds waits on the same build (FileIndex.For locks) instead of starting another.
                if (count > 0 && count == lastCount && !ProviderReloadGate.Instance.IsReloading && !FileIndex.IsCurrent(_provider))
                {
                    FileIndex.For(_provider);
                }

                lastCount = count;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "File index warm-up failed; retrying");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
