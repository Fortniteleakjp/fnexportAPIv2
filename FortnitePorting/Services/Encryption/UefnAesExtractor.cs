using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using EpicManifestParser;
using EpicManifestParser.UE;
using EpicManifestParser.ZlibngDotNetDecompressor;
using Newtonsoft.Json.Linq;
using ZlibngDotNet;

namespace FortnitePorting.Services;

/// <summary>
/// Obtains the Fortnite AES key WITHOUT running or injecting into any process: it downloads the
/// Unreal Editor for Fortnite (appName "Fortnite_Studio") build's
/// <c>UnrealEditorFortnite-Win64-Shipping.exe</c> from the manifest and statically scans it with
/// <see cref="AesFinder"/>. UEFN reads the same encrypted Fortnite paks, so its editor binary embeds the
/// same pak AES key, and (unlike the anti-cheat-protected game client) the key can be recovered by a
/// purely static file scan.
/// </summary>
public static class UefnAesExtractor
{
    // The UEFN build comes from fljpapi, which asks Epic's launcher service for the Fortnite_Studio item with
    // an entitled launcherAppClient2 token and returns its signed manifest URLs (same shape as the live
    // client's build). UEFN_BUILD_API_URL points it elsewhere (prod: http://127.0.0.1:8080/...).
    private static readonly string UefnBuildApiUrl =
        Environment.GetEnvironmentVariable("UEFN_BUILD_API_URL") is { Length: > 0 } configured
            ? configured
            : "https://fljpapi.jp/api/v3/build?platform=Windows&app=uefn";

    private const string AppName = "Fortnite_Studio";
    private const string ExeName = "UnrealEditorFortnite-Win64-Shipping.exe";

    // UEFN is distributed through the same Fortnite CloudDir as the live client (same public CDN used by
    // ManifestService). Overridable in case the build is mirrored elsewhere.
    private static readonly string ChunkBaseUrl =
        Environment.GetEnvironmentVariable("UEFN_CHUNK_BASE")
        ?? "http://download.epicgames.com/Builds/Fortnite/CloudDir/";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> InFlight = new(StringComparer.Ordinal);
    private static Zlibng? _zlibng;
    private static readonly object ZlibLock = new();

    /// <summary>The DLL that carries the pak AES key and that the mapping generator loads.</summary>
    public const string CommonDllName = "UnrealEditorFortnite-Common-Win64-Shipping.dll";

    // Chunk downloads of UEFN manifests. EpicManifestParser's default client gives up after 30 seconds, which a
    // busy host (a build switch downloads GBs at once) hits: one slow chunk then failed a whole mapping.
    private static readonly HttpClient ChunkHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        MaxConnectionsPerServer = 32
    }) { Timeout = TimeSpan.FromMinutes(3) };

    // Polling for the UEFN of a new build: short requests, its own client so a long download never blocks it.
    private static readonly HttpClient PollHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    // One wait per game build, shared by the AES extraction, the DLL prefetch, the UEFN containers and the
    // mapping generator. A wait that ends without the UEFN is dropped, so a later caller polls again.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool>>> UefnWaits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Waits until the UEFN build of <paramref name="gameBuild"/>'s update is known (a stored manifest that
    /// <see cref="Covers"/> it), asking fljpapi every UEFN_POLL_SECONDS (default 10) for up to
    /// UEFN_WAIT_MINUTES (default 15). Epic usually publishes UEFN in the same minute as the game, but the
    /// first answer after a new build can still be the previous one. True when it is there; false when the
    /// wait ran out, or Epic already serves a newer release than the game build (an older build).
    /// </summary>
    public static Task<bool> WaitForUefnAsync(string rootDir, string? gameBuild, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameBuild) || VersionOf(gameBuild) == null) return Task.FromResult(false);
        log ??= Console.WriteLine;
        if (FindStoredManifestPath(rootDir, gameBuild, _ => { }) is { } stored && Covers(stored.Build, gameBuild))
        {
            UpdateTiming.Mark("uefn-available", gameBuild, $"{stored.Build} (already stored)");
            return Task.FromResult(true);
        }
        var lazy = UefnWaits.GetOrAdd(gameBuild, b => new Lazy<Task<bool>>(() => Task.Run(() => PollForUefnAsync(rootDir, b, log))));
        var task = lazy.Value;
        _ = task.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || !t.Result) UefnWaits.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(gameBuild, lazy));
        }, TaskScheduler.Default);
        return task;
    }

    private static async Task<bool> PollForUefnAsync(string rootDir, string gameBuild, Action<string> log)
    {
        var waitMinutes = int.TryParse(Environment.GetEnvironmentVariable("UEFN_WAIT_MINUTES"), out var m) && m >= 0 ? m : 15;
        var interval = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("UEFN_POLL_SECONDS"), out var s) && s > 0 ? s : 10);
        var watch = Stopwatch.StartNew();
        string? lastSeen = null;
        while (true)
        {
            if (FindStoredManifestPath(rootDir, gameBuild, _ => { }) is { } stored && Covers(stored.Build, gameBuild))
            {
                if (lastSeen != null) log($"UEFN {stored.Build} is out ({watch.Elapsed.TotalSeconds:F0}s after the first check)");
                UpdateTiming.Mark("uefn-available", gameBuild, $"{stored.Build} (stored)");
                return true;
            }
            try
            {
                var live = await LiveBuildAsync(PollHttp, fresh: true);
                if (Covers(live, gameBuild))
                {
                    var (result, bytes) = await LoadFromBuildApiAsync(PollHttp, _ => { }, default, fresh: true);
                    StoreManifest(rootDir, result.Build, bytes, log);
                    log($"UEFN {result.Build} is out ({watch.Elapsed.TotalSeconds:F0}s after the first check)");
                    UpdateTiming.Mark("uefn-available", gameBuild,
                        $"{result.Build}{(lastSeen != null ? $", {watch.Elapsed.TotalSeconds:F0}s after the first check" : "")}");
                    if (Covers(result.Build, gameBuild)) return true;
                }
                else if (Version.TryParse(VersionOf(live), out var uefnVersion) && Version.TryParse(VersionOf(gameBuild), out var gameVersion)
                         && uefnVersion > gameVersion)
                {
                    return false; // an older game build: its UEFN will not come any more
                }
                else if (live != lastSeen)
                {
                    log($"UEFN is still {live}; checking every {interval.TotalSeconds:F0}s for the UEFN of {gameBuild}...");
                    UpdateTiming.Mark("uefn-still-old", gameBuild, $"Epic still serves {live}");
                }
                lastSeen = live ?? "";
            }
            catch (Exception ex)
            {
                log($"Checking the live UEFN failed: {ex.Message}");
                lastSeen ??= "";
            }
            if (watch.Elapsed >= TimeSpan.FromMinutes(waitMinutes))
            {
                log($"No UEFN of {gameBuild} after {waitMinutes} min");
                return false;
            }
            await Task.Delay(interval);
        }
    }

    /// <summary>
    /// Downloads the Common DLL of <paramref name="gameBuild"/>'s UEFN in the background as soon as that UEFN
    /// is out, while the game's archives are still being registered, so the AES extraction and the mapping
    /// generator find it on disk. A no-op when it is already cached. UEFN_PREFETCH=0 turns it off.
    /// </summary>
    public static void StartCommonDllPrefetch(string rootDir, string? gameBuild)
    {
        if (string.IsNullOrWhiteSpace(gameBuild)
            || string.Equals(Environment.GetEnvironmentVariable("UEFN_PREFETCH"), "0", StringComparison.Ordinal)) return;
        _ = Task.Run(async () =>
        {
            void Log(string msg) => Console.WriteLine($"[prefetch] {msg}");
            try
            {
                if (!await WaitForUefnAsync(rootDir, gameBuild, Log)) return;
                var watch = Stopwatch.StartNew();
                var dl = await DownloadAsync(rootDir, PollHttp, CommonDllName, _ => { }, false, default, gameBuild);
                Log($"Common DLL of {dl.Build} {(dl.Downloaded ? $"downloaded in {watch.Elapsed.TotalSeconds:F1}s" : "already cached")}");
                UpdateTiming.Mark("common-dll", gameBuild, dl.Downloaded ? $"downloaded in {watch.Elapsed.TotalSeconds:F1}s" : "already cached");
            }
            catch (Exception ex)
            {
                Log($"Common DLL of {gameBuild}: {ex.Message}");
            }
        });
    }

    /// <summary>Saves a manifest file, retrying (a chunk can time out on a busy host): 3 tries.</summary>
    private static async Task SaveWithRetryAsync(FFileManifest file, string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await file.GetStream().SaveFileAsync(path, maxDegreeOfParallelism: Environment.ProcessorCount, cancellationToken: ct);
                return;
            }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested)
            {
                Console.WriteLine($"  {Path.GetFileName(file.FileName)}: download failed ({ex.Message}); retrying ({attempt + 1}/3)");
                await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
            }
        }
    }

    public sealed class Result
    {
        public string AppName { get; set; } = UefnAesExtractor.AppName;
        public string? LabelName { get; set; }
        public string? Build { get; set; }
        public string? VersionName { get; set; }
        public string? DownloadUrl { get; set; }
        public string? ExePath { get; set; }
        public long ExeSize { get; set; }
        public string? ExeLocalPath { get; set; }
        public bool Downloaded { get; set; }
        public List<string> Keys { get; set; } = new();
        /// <summary>How many of <see cref="Keys"/> came from the mov-imm32 scan (they are listed first).</summary>
        public int ImmediateKeyCount { get; set; }
        public double ScanSeconds { get; set; }
    }

    private static Zlibng GetZlibng()
    {
        if (_zlibng != null) return _zlibng;
        lock (ZlibLock)
        {
            _zlibng ??= new Zlibng(LibraryDownloader.EnsureZlibngDll());
            return _zlibng;
        }
    }

    /// <summary>
    /// UEFN manifests kept in PROJECT_ROOT/uefn_manifests: every live one fetched is saved there, and any
    /// can be dropped in by hand. Epic only serves the newest UEFN build, so an older game build (whose pak
    /// key the newest UEFN no longer carries) can still get its key from the UEFN build of the same version.
    /// </summary>
    public static string StoredManifestDirectory(string rootDir) => Path.Combine(rootDir, "uefn_manifests");

    public static string? VersionOf(string? build)
    {
        var m = System.Text.RegularExpressions.Regex.Match(build ?? "", @"Release-(\d+\.\d+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// The UEFN manifest of the same release as <paramref name="gameBuild"/>: a stored one, else the live
    /// one when it is that release (it is then stored too). Null when Epic has moved UEFN past that release
    /// and none was kept.
    /// </summary>
    public static async Task<(string Path, string Build)?> GetManifestForGameAsync(string rootDir, HttpClient http,
        string gameBuild, Action<string> log, CancellationToken ct = default, bool allowNewer = false)
    {
        var found = FindStoredManifestPath(rootDir, gameBuild, log);
        if (found != null && Covers(found.Value.Build, gameBuild)) return found;

        // None stored, or only an older UEFN of this release (e.g. the game got a hotfix build): ask for the live one.
        Result result;
        byte[] bytes;
        try
        {
            (result, bytes) = await LoadFromBuildApiAsync(http, log, ct);
        }
        catch (Exception ex) when (found != null && ex is not OperationCanceledException)
        {
            log($"Live UEFN manifest unavailable ({ex.Message}); using the stored {found.Value.Build}");
            return found;
        }
        StoreManifest(rootDir, result.Build, bytes, log);
        found = FindStoredManifestPath(rootDir, gameBuild, log);
        if (found != null || !allowNewer) return found;

        // A newer UEFN is good enough for a mapping (types are added far more often than changed).
        if (Version.TryParse(VersionOf(result.Build), out var uefnVersion) && Version.TryParse(VersionOf(gameBuild), out var gameVersion)
            && uefnVersion > gameVersion && FindStoredManifestPath(rootDir, result.Build, log) is { } newer)
        {
            log($"No UEFN {gameVersion} manifest; using the newer {result.Build}");
            return newer;
        }
        return null;
    }

    /// <summary>
    /// The UEFN build's manifest deserialized ready to mount (ChunkBaseUrl + chunk cache set, so its
    /// containers' streams resolve from the CDN). Uses the stored/live manifest of the same release as
    /// <paramref name="gameBuild"/>, or a newer UEFN build when Epic has moved past it. Null when none is
    /// available. Used to add UEFN's editor containers to the live provider (VfsLoader).
    /// </summary>
    public static async Task<(FBuildPatchAppManifest Manifest, string Build)?> GetMountableManifestAsync(
        string rootDir, HttpClient http, string gameBuild, Action<string> log, CancellationToken ct = default)
    {
        var found = await GetManifestForGameAsync(rootDir, http, gameBuild, log, ct, allowNewer: true);
        if (found == null) return null;

        var chunkCacheDir = Path.Combine(rootDir, "uefn_cache", "chunks");
        Directory.CreateDirectory(chunkCacheDir);
        var bytes = await File.ReadAllBytesAsync(found.Value.Path, ct);
        var manifest = FBuildPatchAppManifest.Deserialize(bytes, o =>
        {
            o.ChunkBaseUrl = ChunkBaseUrl;
            o.Client = ChunkHttp;
            o.Decompressor = ManifestZlibngDotNetDecompressor.Decompress;
            o.DecompressorState = GetZlibng();
            o.ChunkCacheDirectory = chunkCacheDir;
            o.CacheChunksAsIs = false;
        });
        return (manifest, found.Value.Build);
    }

    /// <summary>The changelist of a build name (<c>...-CL-61384392-Windows</c> → 61384392), or 0.</summary>
    public static long ChangelistOf(string? build)
    {
        var m = System.Text.RegularExpressions.Regex.Match(build ?? "", @"-CL-(\d+)");
        return m.Success && long.TryParse(m.Groups[1].Value, out var cl) ? cl : 0;
    }

    /// <summary>
    /// True when <paramref name="uefnBuild"/> is at least as new as <paramref name="gameBuild"/> (same release,
    /// changelist not older). An older UEFN of the same release predates the game build: its DLLs give the
    /// previous build's mapping, so it is used only when no newer one turns up.
    /// </summary>
    public static bool Covers(string? uefnBuild, string? gameBuild)
        => VersionOf(uefnBuild) == VersionOf(gameBuild) && ChangelistOf(uefnBuild) >= ChangelistOf(gameBuild);

    /// <summary>
    /// The stored UEFN manifest of <paramref name="gameBuild"/>'s release that fits it best: the oldest one whose
    /// changelist is not older than the game build's (UEFN of the same update), else the newest older one.
    /// Several builds of one release (hotfix updates) are stored side by side, so the version alone is not enough.
    /// </summary>
    private static (string Path, string Build)? FindStoredManifestPath(string rootDir, string? gameBuild, Action<string> log)
    {
        var version = VersionOf(gameBuild);
        var dir = StoredManifestDirectory(rootDir);
        if (version == null || !Directory.Exists(dir)) return null;

        var candidates = new List<(string Path, string Build, long Cl)>();
        foreach (var path in Directory.GetFiles(dir, "*.manifest"))
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                var manifest = FBuildPatchAppManifest.Deserialize(bytes, o =>
                {
                    o.Decompressor = ManifestZlibngDotNetDecompressor.Decompress;
                    o.DecompressorState = GetZlibng();
                });
                var build = manifest.Meta.BuildVersion;
                if (VersionOf(build) != version) continue;
                candidates.Add((path, build, ChangelistOf(build)));
            }
            catch (Exception ex)
            {
                log($"Stored UEFN manifest {Path.GetFileName(path)} could not be read: {ex.Message}");
            }
        }
        if (candidates.Count == 0) return null;

        var gameCl = ChangelistOf(gameBuild);
        var covering = candidates.Where(c => c.Cl >= gameCl).OrderBy(c => c.Cl).ToList();
        var best = covering.Count > 0 ? covering[0] : candidates.OrderByDescending(c => c.Cl).First();
        return (best.Path, best.Build);
    }

    private static void StoreManifest(string rootDir, string? build, byte[] bytes, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(build)) return;
        try
        {
            var dir = StoredManifestDirectory(rootDir);
            Directory.CreateDirectory(dir);
            var name = string.Concat(build.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".manifest";
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) File.WriteAllBytes(path, bytes);
        }
        catch (Exception ex)
        {
            log($"Saving the UEFN manifest failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Restores the files of a manifest that <paramref name="select"/> picks (by manifest path) under
    /// <paramref name="destRoot"/>, keeping their manifest paths. A file already there with the right size is
    /// kept, and one found in <paramref name="reuse"/> (manifest path → local file of the same size) is copied
    /// instead of downloaded. Returns the paths in the manifest that were selected and the bytes downloaded.
    /// </summary>
    public static async Task<(List<string> Files, long Downloaded)> RestoreFilesAsync(byte[] manifestBytes, string destRoot,
        Func<string, bool> select, Func<string, string?>? reuse, Action<string> log, CancellationToken ct = default)
    {
        var manifest = FBuildPatchAppManifest.Deserialize(manifestBytes, o =>
        {
            o.ChunkBaseUrl = ChunkBaseUrl;
            o.Client = ChunkHttp;
            o.Decompressor = ManifestZlibngDotNetDecompressor.Decompress;
            o.DecompressorState = GetZlibng();
            o.CacheChunksAsIs = false;
        });
        var files = new List<string>();
        long downloaded = 0;
        foreach (var file in manifest.Files.Where(f => select(f.FileName.Replace('\\', '/'))))
        {
            var rel = file.FileName.Replace('\\', '/');
            files.Add(rel);
            var local = Path.Combine(destRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            if (File.Exists(local) && new FileInfo(local).Length == file.FileSize) continue;
            var cached = reuse?.Invoke(rel);
            if (cached != null && File.Exists(cached) && new FileInfo(cached).Length == file.FileSize)
            {
                File.Copy(cached, local, true);
                log($"  {rel}: reused {cached}");
                continue;
            }
            await SaveWithRetryAsync(file, local, ct);
            downloaded += file.FileSize;
        }
        return (files, downloaded);
    }

    /// <summary>The Common DLL the AES extraction already downloaded for <paramref name="uefnBuild"/>, if any.</summary>
    public static string CachedDownloadPath(string rootDir, string uefnBuild, string fileName)
        => Path.Combine(rootDir, "uefn_cache", $"{uefnBuild}__{fileName}");

    /// <summary>Resolves the Fortnite_Studio entry and downloads + parses its build manifest.</summary>
    private static async Task<(Result Result, FBuildPatchAppManifest Manifest, string CacheDir)> LoadManifestAsync(
        string rootDir, HttpClient http, Action<string> log, CancellationToken ct, string? gameBuild = null)
    {
        Result result;
        byte[] manifestBytes;
        (Result, byte[])? stored = null;
        if (gameBuild != null)
        {
            // Same choice as the mapping generator: the UEFN of this game build's update, fetching the live one
            // when only an older UEFN of the release is stored.
            var found = await GetManifestForGameAsync(rootDir, http, gameBuild, log, ct);
            if (found != null)
            {
                log($"Using the stored UEFN manifest {Path.GetFileName(found.Value.Path)} ({found.Value.Build}) for the game build {gameBuild}");
                stored = (new Result { Build = found.Value.Build, VersionName = found.Value.Build, LabelName = "stored" },
                    await File.ReadAllBytesAsync(found.Value.Path, ct));
            }
        }
        if (stored != null)
        {
            (result, manifestBytes) = stored.Value;
        }
        else
        {
            (result, manifestBytes) = await LoadFromBuildApiAsync(http, log, ct);
            StoreManifest(rootDir, result.Build, manifestBytes, log);
        }

        var cacheDir = Path.Combine(rootDir, "uefn_cache");
        var chunkCacheDir = Path.Combine(cacheDir, "chunks");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(chunkCacheDir);

        var manifest = FBuildPatchAppManifest.Deserialize(manifestBytes, o =>
        {
            o.ChunkBaseUrl = ChunkBaseUrl;
            o.Client = ChunkHttp;
            o.Decompressor = ManifestZlibngDotNetDecompressor.Decompress;
            o.DecompressorState = GetZlibng();
            o.ChunkCacheDirectory = chunkCacheDir;
            o.CacheChunksAsIs = false;
        });

        return (result, manifest, cacheDir);
    }

    /// <summary>
    /// The build API's elements[0]. With <paramref name="fresh"/> a throwaway query parameter is added, so
    /// fljpapi's 30-second response cache cannot hand back the previous UEFN right after an update.
    /// </summary>
    private static async Task<JObject> LiveElementAsync(HttpClient http, bool fresh, CancellationToken ct)
    {
        var url = fresh
            ? UefnBuildApiUrl + (UefnBuildApiUrl.Contains('?') ? "&" : "?") + "_=" + DateTime.UtcNow.Ticks
            : UefnBuildApiUrl;
        var json = await http.GetStringAsync(url, ct);
        return (JObject.Parse(json)["elements"] as JArray)?.OfType<JObject>().FirstOrDefault()
               ?? throw new InvalidOperationException($"{UefnBuildApiUrl} returned no build.");
    }

    /// <summary>The build Epic serves for UEFN now (no manifest download).</summary>
    private static async Task<string?> LiveBuildAsync(HttpClient http, bool fresh, CancellationToken ct = default)
        => (string?)(await LiveElementAsync(http, fresh, ct))["buildVersion"];

    /// <summary>
    /// fljpapi /api/v3/build?platform=Windows&amp;app=uefn → elements[0]: build version, the manifest's SHA-1 and
    /// signed manifest URLs on several CDNs. Each URL is tried in turn; the file must match the hash.
    /// </summary>
    private static async Task<(Result, byte[])> LoadFromBuildApiAsync(HttpClient http, Action<string> log, CancellationToken ct,
        bool fresh = false)
    {
        var element = await LiveElementAsync(http, fresh, ct);

        var result = new Result
        {
            LabelName = (string?)element["labelName"],
            Build = (string?)element["buildVersion"],
            VersionName = (string?)element["buildVersion"]
        };
        var expectedHash = (string?)element["hash"];

        Exception? last = null;
        foreach (var m in (element["manifests"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var uri = (string?)m["uri"];
            if (string.IsNullOrEmpty(uri)) continue;
            var query = string.Join("&", ((m["queryParams"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                .Select(q => $"{Uri.EscapeDataString((string?)q["name"] ?? "")}={Uri.EscapeDataString((string?)q["value"] ?? "")}"));
            var url = query.Length > 0 ? $"{uri}?{query}" : uri;
            try
            {
                log($"{AppName} [{result.LabelName}] {result.Build} -> {uri}");
                var bytes = await http.GetByteArrayAsync(url, ct);
                if (!string.IsNullOrEmpty(expectedHash) &&
                    !string.Equals(Convert.ToHexString(SHA1.HashData(bytes)), expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("manifest hash mismatch");
                }
                result.DownloadUrl = uri;
                log($"Manifest downloaded: {bytes.Length:N0} bytes; parsing...");
                return (result, bytes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                log($"Manifest from {new Uri(uri).Host} failed: {ex.Message}");
            }
        }

        throw new InvalidOperationException("No manifest URL of the UEFN build could be downloaded.", last);
    }

    /// <summary>
    /// Lists the build's Win64 binaries (exe/dll) with sizes — diagnostic for locating which module
    /// actually carries the embedded AES key.
    /// </summary>
    public static async Task<object> ListBinariesAsync(string rootDir, HttpClient http, Action<string>? log = null,
        CancellationToken ct = default)
    {
        log ??= _ => { };
        var (result, manifest, _) = await LoadManifestAsync(rootDir, http, log, ct);

        var binaries = manifest.Files
            .Where(f =>
            {
                var n = f.FileName.Replace('\\', '/');
                return n.Contains("/Binaries/Win64/", StringComparison.OrdinalIgnoreCase)
                       && (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                           || n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(f => f.FileSize)
            .Select(f => new { file = f.FileName, sizeBytes = f.FileSize })
            .ToList();

        return new
        {
            build = result.Build,
            version = result.VersionName,
            label = result.LabelName,
            totalFiles = manifest.Files.Count,
            win64BinaryCount = binaries.Count,
            binaries
        };
    }

    public sealed class DownloadResult
    {
        public string? Build { get; set; }
        public string? VersionName { get; set; }
        public string? LabelName { get; set; }
        public string? DownloadUrl { get; set; }
        public string? FilePath { get; set; }   // path inside the manifest
        public long FileSize { get; set; }
        public string LocalPath { get; set; } = "";
        public bool Downloaded { get; set; }
    }

    /// <summary>
    /// Downloads a single binary from the Fortnite_Studio manifest to a local cache file (no scanning).
    /// By default targets <c>UnrealEditorFortnite-Win64-Shipping.exe</c>; pass <paramref name="targetFileName"/>
    /// (a file name or path suffix) to fetch a different module (e.g. the Common DLL).
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(string rootDir, HttpClient http, string? targetFileName = null,
        Action<string>? log = null, bool forceDownload = false, CancellationToken ct = default, string? gameBuild = null)
    {
        log ??= _ => { };
        var (result, manifest, cacheDir) = await LoadManifestAsync(rootDir, http, log, ct, gameBuild);

        var wanted = string.IsNullOrWhiteSpace(targetFileName) ? ExeName : targetFileName!.Replace('\\', '/');
        var file = manifest.Files.FirstOrDefault(f =>
                       string.Equals(Path.GetFileName(f.FileName), wanted, StringComparison.OrdinalIgnoreCase))
                   ?? manifest.Files.FirstOrDefault(f =>
                       f.FileName.Replace('\\', '/').EndsWith(wanted, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException(
                       $"'{wanted}' not found in manifest ({manifest.Files.Count} files).");

        var localPath = Path.Combine(cacheDir, $"{result.Build}__{Path.GetFileName(file.FileName)}");
        var dl = new DownloadResult
        {
            Build = result.Build,
            VersionName = result.VersionName,
            LabelName = result.LabelName,
            DownloadUrl = result.DownloadUrl,
            FilePath = file.FileName,
            FileSize = file.FileSize,
            LocalPath = localPath
        };
        log($"Target: {file.FileName} ({file.FileSize:N0} bytes)");

        // One download per file at a time: the AES extraction and the mapping generator both want the Common
        // DLL of the same UEFN build right after a new build, and the second caller waits for the first.
        while (true)
        {
            if (InFlight.TryGetValue(localPath, out var running))
            {
                log("Waiting for the download already in progress...");
                await running.WaitAsync(ct);
                continue;
            }
            var haveCached = File.Exists(localPath) && new FileInfo(localPath).Length == file.FileSize;
            if (haveCached && !forceDownload)
            {
                log("Using cached download.");
                return dl;
            }
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!InFlight.TryAdd(localPath, mine.Task)) continue;
            try
            {
                log("Downloading via manifest chunks...");
                await SaveWithRetryAsync(file, localPath + ".part", ct);
                File.Move(localPath + ".part", localPath, true);
                dl.Downloaded = true;
                log($"Download complete: {localPath}");
                return dl;
            }
            finally
            {
                InFlight.TryRemove(localPath, out Task? _);
                mine.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Downloads a binary from the Fortnite_Studio manifest and statically scans it for keys with both
    /// built-in scanners: <see cref="AesFinder"/> for keys stored as a precomputed key schedule, and
    /// <see cref="AesImmediateScanner"/> for keys stored as <c>mov imm32</c> instruction immediates, which is
    /// how current Fortnite builds embed the MainAES key in the Common DLL. Every candidate is returned;
    /// deciding which one is the pak key is <see cref="AesKeyPicker"/>'s job.
    /// </summary>
    public static async Task<Result> ExtractAsync(string rootDir, HttpClient http, Action<string>? log = null,
        string? targetFileName = null, bool forceDownload = false, CancellationToken ct = default)
    {
        log ??= _ => { };
        var dl = await DownloadAsync(rootDir, http, targetFileName, log, forceDownload, ct);

        var result = new Result
        {
            Build = dl.Build,
            VersionName = dl.VersionName,
            LabelName = dl.LabelName,
            DownloadUrl = dl.DownloadUrl,
            ExePath = dl.FilePath,
            ExeSize = dl.FileSize,
            ExeLocalPath = dl.LocalPath,
            Downloaded = dl.Downloaded
        };

        log("Scanning for AES-256 keys (no execution / no injection)...");
        var sw = Stopwatch.StartNew();

        // Immediate-pattern candidates come first: that is where current builds keep the pak key, and they
        // are already ordered so the most key-like block leads.
        var immediate = AesImmediateScanner.FindInFile(dl.LocalPath);
        var keys = new List<string>(immediate.Select(c => c.Key));
        var seen = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in AesFinder.FindKeysInFile(dl.LocalPath))
        {
            if (seen.Add(k)) keys.Add(k);
        }

        result.Keys = keys;
        result.ImmediateKeyCount = immediate.Count;
        sw.Stop();
        result.ScanSeconds = sw.Elapsed.TotalSeconds;
        log($"Scan complete in {result.ScanSeconds:F1}s; found {result.Keys.Count} candidate key(s) " +
            $"({immediate.Count} from instruction immediates).");

        return result;
    }
}
