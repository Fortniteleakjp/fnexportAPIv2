using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using FortnitePorting.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace FortnitePorting.Controllers;

/// <summary>
/// FModel backups (<c>.fbkp</c>): the file list of a build, so FModel can show only what a later build
/// added or changed ("All But New" / "All But Modified").
/// <para>
/// A backup is written once per build and kept on disk; the newest <c>BACKUP_KEEP</c> builds (default 5)
/// stay downloadable, so a client can diff against any of the last five versions.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/backup")]
public sealed class BackupController : ControllerBase
{
    private readonly IFileProvider _provider;
    private readonly ManifestService _manifestService;
    private readonly ILogger<BackupController> _logger;
    private readonly HistoricalBuildService _historical;

    public BackupController(IFileProvider provider, ManifestService manifestService, ILogger<BackupController> logger,
        HistoricalBuildService historical)
    {
        _provider = provider;
        _manifestService = manifestService;
        _logger = logger;
        _historical = historical;
    }

    /// <summary>
    /// Operator only (POST, local port): writes and stores the standard backup of an archived build, e.g.
    /// build=43.10, from its archive (mounting it if needed). Used for builds that went live before backups
    /// were written automatically.
    /// </summary>
    [HttpPost("archived")]
    public async Task<IActionResult> BuildArchived([FromQuery] string build, CancellationToken ct = default)
    {
        var full = string.IsNullOrWhiteSpace(build) ? null
            : build.StartsWith("++", StringComparison.Ordinal) ? build
            : new[] { _historical.PinnedBuild }.Concat(_historical.Loaded.Select(b => b.BuildVersion))
                .FirstOrDefault(b => b != null && ShortVersion(b).Replace('_', '.') == build.Trim());
        if (full == null || !_historical.CanLoad(full))
        {
            return NotFound(new { message = $"No archived build '{build}'." });
        }

        using var lease = await _historical.LeaseAsync(full, ct);
        var provider = lease.Provider;
        var fileName = $"FortniteGame_{ShortVersion(full)}.fbkp";
        var entries = CollectEntries(provider, includePayloads: false);
        var etag = ETagFor($"{full}|n{provider.Files.Count}|archived|v{FbkpBackupWriter.Version}");
        var diskName = fileName.Replace(".fbkp", "") + "." + etag[..8] + ".fbkp";
        Directory.CreateDirectory(StoreDirectory);
        var finalPath = Path.Combine(StoreDirectory, diskName);
        var tempPath = finalPath + ".tmp";
        await using (var temp = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            FbkpBackupWriter.Write(temp, entries, true, ct);
        }
        System.IO.File.Move(tempPath, finalPath, overwrite: true);

        lock (StoreLock)
        {
            SaveHistory(new BackupRecord
            {
                Build = full,
                Version = ShortVersion(full).Replace('_', '.'),
                FileName = fileName,
                DiskName = diskName,
                Bytes = new FileInfo(finalPath).Length,
                Entries = entries.Count,
                CreatedUtc = DateTime.UtcNow,
                ETag = etag,
                ProviderFiles = provider.Files.Count,
                UefnBuild = VfsLoader.UefnBuildOf(provider) ?? ""
            });
        }

        _logger.LogInformation("Built archived backup {Path} with {EntryCount} entries", finalPath, entries.Count);
        return Ok(new { build = full, fileName, files = entries.Count, bytes = new FileInfo(finalPath).Length,
            uefnBuild = VfsLoader.UefnBuildOf(provider) });
    }

    /// <summary>
    /// Lists the stored backups, newest first (default), or downloads the current build's backup with
    /// format=fbkp (kept for FModel and older clients).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string format = "json", [FromQuery] bool includePayloads = false,
        [FromQuery] bool compress = true, CancellationToken cancellationToken = default)
        => (format ?? "json").Trim().ToLowerInvariant() switch
        {
            "json" => await List(cancellationToken),
            "fbkp" => await Download(includePayloads, compress, cancellationToken),
            _ => BadRequest(new { message = "format must be json or fbkp." })
        };

    /// <summary>Downloads one stored backup by its file name, e.g. FortniteGame_43_11.fbkp.</summary>
    [HttpGet("{fileName}")]
    public IActionResult DownloadStored([FromRoute] string fileName)
    {
        BackupRecord? record;
        lock (StoreLock)
        {
            record = LoadHistory().FirstOrDefault(r => string.Equals(r.FileName, fileName, StringComparison.OrdinalIgnoreCase));
        }

        var path = record == null ? null : Path.Combine(StoreDirectory, record.DiskName);
        if (record == null || !System.IO.File.Exists(path))
        {
            List<string> available;
            lock (StoreLock) available = LoadHistory().Select(r => r.FileName).ToList();
            return NotFound(new { message = $"No stored backup named '{fileName}'.", available });
        }

        return SendFile(path!, record.FileName, record.ETag, record.Entries);
    }

    // --- Listing --------------------------------------------------------------------------------------

    private async Task<IActionResult> List(CancellationToken ct)
    {
        // Make sure the build that is mounted now has its backup, so the list always starts with it.
        if (!string.IsNullOrWhiteSpace(MountedBuild()))
        {
            await GetOrBuildAsync(includePayloads: false, compress: true, ct);
        }

        List<BackupRecord> history;
        lock (StoreLock) history = LoadHistory();

        var items = history.Select((r, i) => new
        {
            version = r.Version,
            build = r.Build,
            fileName = r.FileName,
            downloadUrl = AbsoluteUrl("/api/v1/backup/" + Uri.EscapeDataString(r.FileName)),
            size = new { bytes = r.Bytes, text = FormatBytes(r.Bytes) },
            files = r.Entries,
            uefnBuild = string.IsNullOrEmpty(r.UefnBuild) ? null : r.UefnBuild,
            uefnVersion = string.IsNullOrEmpty(r.UefnBuild) ? null : ShortVersion(r.UefnBuild).Replace('_', '.'),
            createdAt = r.CreatedUtc,
            isLatest = i == 0
        }).ToList();

        Response.Headers.CacheControl = "public, max-age=60";
        return Ok(new
        {
            description = $"FModel 用のバックアップファイル（.fbkp）です。新しいバージョン順に最大 {Keep} 件あります。" +
                          "FModel の「バックアップの読み込み」で開くと、そのバージョン以降に追加・変更されたファイルだけを表示できます。",
            latest = items.FirstOrDefault(),
            count = items.Count,
            keep = Keep,
            backups = items
        });
    }

    // --- Download of the current build ----------------------------------------------------------------

    private async Task<IActionResult> Download(bool includePayloads, bool compress, CancellationToken ct)
    {
        var backup = await GetOrBuildAsync(includePayloads, compress, ct);
        return SendFile(backup.Path, BuildFileName(), backup.ETag, backup.Entries);
    }

    private IActionResult SendFile(string path, string fileName, string etag, int entries)
    {
        Response.Headers["X-Backup-Entries"] = entries.ToString();
        Response.Headers["X-Backup-Version"] = FbkpBackupWriter.Version.ToString();
        Response.Headers.CacheControl = "public, max-age=300";
        // PhysicalFile answers If-None-Match with 304 and supports ranges, so repeat downloads are cheap.
        return PhysicalFile(path, "application/octet-stream", fileName, lastModified: null,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + etag + "\""), enableRangeProcessing: true);
    }

    // --- Store ----------------------------------------------------------------------------------------
    // Building a backup walks every mounted file and LZ4-compresses the list (about a CPU second), so each
    // build's standard backup (no payloads, compressed) is written once to backup_cache and recorded in
    // index.json. Other variants are kept only for the current build.

    private sealed record Built(string Path, int Entries, string ETag);

    private sealed class BackupRecord
    {
        public string Build { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public string DiskName { get; set; } = "";
        public long Bytes { get; set; }
        public int Entries { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string ETag { get; set; } = "";
        /// <summary>
        /// How many files the provider had mounted when the backup was written. A build's archives can be
        /// mounted in steps (AES keys and on-demand containers arrive later), so a backup taken early misses
        /// files: when the count differs, the backup is written again. 0 (records of older versions) always does.
        /// </summary>
        public int ProviderFiles { get; set; }
        /// <summary>The UEFN build whose containers were mounted with the game when the backup was written
        /// (UEFN ships separately and can be ahead of the game), or "" when none was.</summary>
        public string UefnBuild { get; set; } = "";
    }

    private static readonly object StoreLock = new();
    private static readonly Dictionary<string, Built> Variants = new();
    private static readonly SemaphoreSlim BuildGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static long Changelist(string? build)
    {
        var m = System.Text.RegularExpressions.Regex.Match(build ?? "", @"-CL-(\d+)");
        return m.Success && long.TryParse(m.Groups[1].Value, out var cl) ? cl : 0;
    }

    private static int Keep =>
        int.TryParse(Environment.GetEnvironmentVariable("BACKUP_KEEP"), out var n) && n > 0 ? Math.Min(n, 50) : 5;

    private static string StoreDirectory => Path.Combine(AppPaths.ProjectRoot, "backup_cache");
    private static string IndexPath => Path.Combine(StoreDirectory, "index.json");

    /// <summary>Stored backups, newest first. Call with <see cref="StoreLock"/> held.</summary>
    private static List<BackupRecord> LoadHistory()
    {
        try
        {
            if (!System.IO.File.Exists(IndexPath)) return new List<BackupRecord>();
            var list = JsonSerializer.Deserialize<List<BackupRecord>>(System.IO.File.ReadAllText(IndexPath)) ?? new();
            return list.Where(r => System.IO.File.Exists(Path.Combine(StoreDirectory, r.DiskName)))
                .OrderByDescending(r => Changelist(r.Build)).ThenByDescending(r => r.CreatedUtc).ToList();
        }
        catch
        {
            return new List<BackupRecord>();
        }
    }

    /// <summary>Records a backup and drops the ones beyond <see cref="Keep"/>. Call with the lock held.</summary>
    private static void SaveHistory(BackupRecord added)
    {
        var list = LoadHistory();
        foreach (var same in list.Where(r => string.Equals(r.Build, added.Build, StringComparison.OrdinalIgnoreCase)
                                             && !string.Equals(r.DiskName, added.DiskName, StringComparison.Ordinal)))
        {
            TryDelete(Path.Combine(StoreDirectory, same.DiskName)); // an earlier backup of the same build
        }
        list = list.Where(r => !string.Equals(r.Build, added.Build, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(added);
        list = list.OrderByDescending(r => Changelist(r.Build)).ThenByDescending(r => r.CreatedUtc).ToList();
        foreach (var old in list.Skip(Keep))
        {
            TryDelete(Path.Combine(StoreDirectory, old.DiskName));
        }
        list = list.Take(Keep).ToList();
        var tmp = IndexPath + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOptions));
        System.IO.File.Move(tmp, IndexPath, overwrite: true);
    }

    private string VariantKey(bool includePayloads, bool compress) =>
        $"{MountedBuild()}|g{ProviderReloadGate.Instance.Generation}|n{_provider.Files.Count}|p{(includePayloads ? 1 : 0)}|c{(compress ? 1 : 0)}|v{FbkpBackupWriter.Version}";

    private static string ETagFor(string key)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    private async Task<Built> GetOrBuildAsync(bool includePayloads, bool compress, CancellationToken ct)
    {
        var key = VariantKey(includePayloads, compress);
        var standard = !includePayloads && compress;
        var build = MountedBuild();

        Built? Hit()
        {
            lock (StoreLock)
            {
                if (Variants.TryGetValue(key, out var v) && System.IO.File.Exists(v.Path)) return v;
                if (!standard) return null;
                // After a restart the stored backup of the mounted build is reused as long as the build matches
                // and it was written with every file that is mounted now.
                var files = _provider.Files.Count;
                var uefn = VfsLoader.UefnBuildOf(_provider) ?? "";
                var rec = LoadHistory().FirstOrDefault(r => string.Equals(r.Build, build, StringComparison.OrdinalIgnoreCase)
                                                            && r.ProviderFiles == files
                                                            && string.Equals(r.UefnBuild ?? "", uefn, StringComparison.OrdinalIgnoreCase));
                if (rec == null) return null;
                var hit = new Built(Path.Combine(StoreDirectory, rec.DiskName), rec.Entries, rec.ETag);
                Variants[key] = hit;
                return hit;
            }
        }

        if (Hit() is { } cached) return cached;

        // One build at a time: a burst of clients right after a new build waits for the first one.
        await BuildGate.WaitAsync(ct);
        try
        {
            if (Hit() is { } again) return again;

            Directory.CreateDirectory(StoreDirectory);
            var etag = ETagFor(key);
            var diskName = (standard ? BuildFileName() : etag + ".fbkp").Replace(".fbkp", "") + "." + etag[..8] + ".fbkp";
            var finalPath = Path.Combine(StoreDirectory, diskName);
            var tempPath = finalPath + ".tmp";
            var providerFiles = _provider.Files.Count;
            var entries = CollectEntries(_provider, includePayloads);
            try
            {
                await using (var temp = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    FbkpBackupWriter.Write(temp, entries, compress, ct);
                }
                System.IO.File.Move(tempPath, finalPath, overwrite: true);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }

            var built = new Built(finalPath, entries.Count, etag);
            lock (StoreLock)
            {
                // Variants of earlier generations go; the stored history is managed by SaveHistory.
                foreach (var k in Variants.Keys.Where(k => k != key && !k.StartsWith(key[..key.IndexOf("|p", StringComparison.Ordinal)], StringComparison.Ordinal)).ToList())
                {
                    if (!k.Contains("|p0|c1|")) TryDelete(Variants[k].Path);
                    Variants.Remove(k);
                }
                Variants[key] = built;

                if (standard)
                {
                    SaveHistory(new BackupRecord
                    {
                        Build = build,
                        Version = ShortVersion(build).Replace('_', '.'),
                        FileName = BuildFileName(),
                        DiskName = diskName,
                        Bytes = new FileInfo(finalPath).Length,
                        Entries = entries.Count,
                        CreatedUtc = DateTime.UtcNow,
                        ETag = etag,
                        ProviderFiles = providerFiles,
                        UefnBuild = VfsLoader.UefnBuildOf(_provider) ?? ""
                    });
                }
            }

            _logger.LogInformation("Built backup {Path} with {EntryCount} entries", finalPath, entries.Count);
            return built;
        }
        finally
        {
            BuildGate.Release();
        }
    }

    /// <summary>
    /// Snapshots the files to back up. Taking the list up front keeps the count in the header and the
    /// records that follow consistent even if the provider is rebuilt while the backup is written.
    /// </summary>
    private static List<GameFile> CollectEntries(IFileProvider provider, bool includePayloads)
    {
        var entries = new List<GameFile>(provider.Files.Count);
        foreach (var file in provider.Files.Values)
        {
            if (!includePayloads && file.IsUePackagePayload) continue;
            entries.Add(file);
        }
        return entries;
    }

    // --- Names ----------------------------------------------------------------------------------------

    /// <summary>
    /// Names the backup after the build it describes: <c>FortniteGame_42_00.fbkp</c>. Falls back to
    /// FModel's date-based name only when the build version is not known yet.
    /// </summary>
    private string BuildFileName()
    {
        var suffix = ShortVersion(MountedBuild());
        if (string.IsNullOrEmpty(suffix))
        {
            suffix = DateTime.Now.ToString("MM'_'dd'_'yyyy");
        }

        return $"FortniteGame_{suffix}.fbkp";
    }

    /// <summary>
    /// The build whose archives are actually mounted. It can lag the manifest while a reload is
    /// pending, and the backup describes what is mounted, not what is about to be.
    /// </summary>
    private string MountedBuild() =>
        !string.IsNullOrWhiteSpace(_manifestService.AppliedBuildVersion)
            ? _manifestService.AppliedBuildVersion
            : _manifestService.GameBuild;

    /// <summary>
    /// Reduces "++Fortnite+Release-42.00-CL-56878558-Windows" to "42_00", matching how
    /// ManifestService pulls the release number out of the build string.
    /// </summary>
    private static string ShortVersion(string? buildVersion)
    {
        if (string.IsNullOrWhiteSpace(buildVersion)) return string.Empty;

        var parts = buildVersion.Split('-');
        var version = parts.Length > 2 ? parts[1] : buildVersion;

        version = version.Trim().Replace('.', '_');
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            version = version.Replace(invalid, '_');
        }
        return version;
    }

    /// <summary>
    /// The public URL of a path. Behind nginx and fljpapi the request arrives as plain http from loopback,
    /// so the scheme the client used comes from X-Forwarded-Proto.
    /// </summary>
    private string AbsoluteUrl(string path)
    {
        var proto = Request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim();
        var scheme = proto is "http" or "https" ? proto : Request.Scheme;
        return $"{scheme}://{Request.Host}{path}";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.0} {units[i]}";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        }
        catch
        {
            // A leftover file is not worth failing the request over.
        }
    }
}
