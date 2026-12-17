using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FortnitePorting.Services;

/// <summary>
/// Writes the FModel backup (.fbkp) of a build as soon as it is mounted, instead of on the first request to
/// /api/v1/backup. Every 30 seconds, while no reload is running, it asks the backup list on the local port,
/// which writes the mounted build's backup when it is missing or was taken with fewer files than are mounted
/// now, with the same code path clients use (BackupController).
/// </summary>
public sealed class BackupWarmupService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(15);
    private readonly ILogger<BackupWarmupService> _logger;

    public BackupWarmupService(ILogger<BackupWarmupService> logger) => _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var baseUrl = $"http://127.0.0.1:{AppStartup.Port}/api/v1";
        // Writing a backup of ~1.5M files takes a couple of minutes: wait for it rather than cancel it.
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        string? done = null;
        string? warmed = null;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); // let the server finish starting
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Right after a build switch the mapping generator downloads GBs of DLLs: mounting the previous build and
        // writing the backup beside it slowed the whole process down until its downloads timed out. Hold off while
        // it runs, for at most MaxHold, then go on either way.
        var started = System.Diagnostics.Stopwatch.StartNew();
        var held = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (Mappings.WineMappingGenerator.IsBusy && started.Elapsed < MaxHold)
                {
                    if (!held) _logger.LogInformation("Backup warm-up waits for the mapping generator");
                    held = true;
                }
                else if (!ProviderReloadGate.Instance.IsReloading)
                {
                    var mounted = await MountedBuildAsync(http, baseUrl, stoppingToken);
                    // Asked on every round, not once per build: the list writes the backup again when more files
                    // were mounted since (AES keys and on-demand containers can arrive after the build), and
                    // answers from the stored one otherwise.
                    if (!string.IsNullOrWhiteSpace(mounted))
                    {
                        var latest = await LatestBackupBuildAsync(http, baseUrl, stoppingToken);
                        if (string.Equals(latest, mounted, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(mounted, done, StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.LogInformation("Backup of {Build} is ready", mounted);
                            done = mounted;
                        }

                        // Keep the previous build mounted and read once, so /changes requests answer at once
                        // instead of mounting it first (the build itself is pinned in HistoricalBuildService).
                        var previous = await PreviousBuildAsync(http, baseUrl, stoppingToken);
                        if (previous != null && !string.Equals(previous, warmed, StringComparison.OrdinalIgnoreCase))
                        {
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            using var resp = await http.GetAsync(baseUrl + "/changes/file?from=" + Uri.EscapeDataString(previous)
                                + "&path=FortniteGame/Config/DefaultFortReleaseVersion.ini&format=patch", stoppingToken);
                            if (resp.IsSuccessStatusCode)
                            {
                                _logger.LogInformation("Previous build {Build} is mounted and warm ({Seconds:F1}s)", previous, sw.Elapsed.TotalSeconds);
                                warmed = previous;
                            }
                        }
                        else if (previous != null)
                        {
                            // Cheap when it is still mounted; mounts it again if anything dropped it.
                            using var _ = await http.GetAsync(baseUrl + "/changes/file?from=" + Uri.EscapeDataString(previous)
                                + "&path=FortniteGame/Config/DefaultFortReleaseVersion.ini&format=patch", stoppingToken);
                        }
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Backup warm-up failed; retrying");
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

    /// <summary>The build the provider has applied, or null while it is switching builds.</summary>
    private static async Task<string?> MountedBuildAsync(HttpClient http, string baseUrl, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(baseUrl + "/build", ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("reloading", out var r) && r.ValueKind == JsonValueKind.True) return null;
        return root.TryGetProperty("appliedBuild", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
    }

    /// <summary>The newest archived build other than the live one (the one kept mounted), or null.</summary>
    private static async Task<string?> PreviousBuildAsync(HttpClient http, string baseUrl, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(baseUrl + "/versions", ct));
        if (!doc.RootElement.TryGetProperty("builds", out var builds) || builds.ValueKind != JsonValueKind.Array) return null;
        string? best = null;
        long bestCl = -1;
        foreach (var b in builds.EnumerateArray())
        {
            if (b.TryGetProperty("isLive", out var live) && live.ValueKind == JsonValueKind.True) continue;
            if (b.TryGetProperty("readable", out var ok) && ok.ValueKind == JsonValueKind.False) continue;
            var name = b.TryGetProperty("build", out var n) ? n.GetString() : null;
            var cl = b.TryGetProperty("changelist", out var c) && long.TryParse(c.GetString(), out var v) ? v : 0;
            if (name != null && cl > bestCl) { best = name; bestCl = cl; }
        }
        return best;
    }

    /// <summary>Asks the backup list (which writes the mounted build's backup when it is missing) for its newest build.</summary>
    private static async Task<string?> LatestBackupBuildAsync(HttpClient http, string baseUrl, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(baseUrl + "/backup", ct));
        return doc.RootElement.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object
               && latest.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString()
            : null;
    }
}
