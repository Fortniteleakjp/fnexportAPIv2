using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Textures;
using EpicManifestParser.ZlibngDotNetDecompressor;
using ZlibngDotNet;

namespace FortnitePorting.Services;

/// <summary>
/// Factory that initializes the CUE4Parse FileProvider
/// </summary>
public static class FileProviderFactory
{
    private sealed class MappingState
    {
        public string? Path;
        public long Length;
        public DateTime ModifiedUtc;
        public object? Container;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFileProvider, MappingState> LoadedMappings = new();
    public sealed class InitializationResult
    {
        public required DefaultFileProvider FileProvider { get; init; }
        public required ManifestService ManifestService { get; init; }
        public required BuildHistoryStore BuildHistory { get; init; }
        public required HistoricalBuildService HistoricalBuilds { get; init; }
        public required BuildDiffService BuildDiffs { get; init; }
        public required DiffJobService DiffJobs { get; init; }
    }

    /// <summary>
    /// Creates and initializes the FileProvider
    /// </summary>
    public static InitializationResult CreateFileProvider()
    {
        var rootDir = AppPaths.ProjectRoot;

        Console.WriteLine($"Project root: {rootDir}\n");

        // 1. Initialize the Oodle compression library
        InitializeOodle();

        // 2. Enable the AssetRipper texture decoder (Detex not required)
        TextureDecoder.UseAssetRipperTextureDecoder = true;
        Console.WriteLine("✓ Enabled the AssetRipper texture decoder\n");

        // 3. Prepare the zlib-ng DLL
        var zlibngPath = LibraryDownloader.EnsureZlibngDll();
        var zlibng = new Zlibng(zlibngPath);

        // 4. Set up the chunk cache directory
        var chunkCacheDir = Path.Combine(rootDir, "chunk_cache");
        Directory.CreateDirectory(chunkCacheDir);

        // 5. Initialize the FileProvider
        var tempDir = Path.Combine(Path.GetTempPath(), "fortnite_manifest_dummy");
        Directory.CreateDirectory(tempDir);

        var provider = new DefaultFileProvider(
            tempDir,
            SearchOption.TopDirectoryOnly,
            versions: new VersionContainer(EGame.GAME_UE6_0),
            pathComparer: StringComparer.OrdinalIgnoreCase);

        // 6. Initialize the ManifestService. The build history store is created first because the
        //    manifest of every build is archived the moment it is loaded — that archive is what lets
        //    an older build still be read after an update replaces it.
        var buildHistory = new BuildHistoryStore(rootDir);
        var manifestService = new ManifestService(provider, chunkCacheDir, zlibng, rootDir, buildHistory);
        manifestService.InitializeAsync().GetAwaiter().GetResult();

        if (!manifestService.IsReady)
        {
            throw new Exception("Failed to initialize the manifest");
        }

        Console.WriteLine("✓ ManifestService initialization complete\n");

        // Clean up memory
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        UpdateTiming.Mark("new-process", manifestService.GameBuild, "the restarted process has the manifest");

        // The UEFN Common DLL (main AES key, mapping generator) downloads beside the archive registration below.
        UefnAesExtractor.StartCommonDllPrefetch(rootDir, manifestService.GameBuild);

        // 7. Load the encryption keys
        EncryptionKeyLoader.LoadEncryptionKeysAsync(provider, rootDir, manifestService.GameBuild).GetAwaiter().GetResult();

        // Clean up memory
        GC.Collect();
        GC.WaitForPendingFinalizers();

        // 8. Load all VFS files
        VfsLoader.LoadAllVfsFiles(provider, manifestService.Manifest);

        // 9. Load the mapping file (optional - controlled by an environment variable)
        var skipMapping = Environment.GetEnvironmentVariable("SKIP_MAPPING")?.ToLower() == "true";
        if (!skipMapping)
        {
            LoadMappingFile(provider, rootDir, manifestService.GameBuild);
        }
        else
        {
            Console.WriteLine("Skipped loading the mapping file (SKIP_MAPPING=true)\n");
        }

        // Record that the VFS files and mappings are applied for the current build (prevents a spurious
        // rebuild on the first poll; the poll only rebuilds when the build actually changes).
        manifestService.MarkCurrentBuildApplied();

        // 10. Wire up the build history: archived builds can be mounted alongside the live one, and
        //     every update records what changed against the build it replaced before that build's
        //     data is dropped.
        var historicalBuilds = new HistoricalBuildService(buildHistory, zlibng, provider, manifestService);
        var buildDiffs = new BuildDiffService(buildHistory, historicalBuilds, provider, manifestService);
        var diffJobs = new DiffJobService(buildDiffs, buildHistory);
        WireBuildHistory(manifestService, historicalBuilds, buildDiffs);

        // The process restarts on a new build (ManifestService), so the switch is noticed here: when the build
        // served last time differs, every older build is unmounted and the ones past the retention policy deleted.
        try
        {
            var marker = Path.Combine(rootDir, "live_build");
            var last = File.Exists(marker) ? File.ReadAllText(marker).Trim() : null;
            var current = manifestService.GameBuild;
            if (!string.IsNullOrEmpty(current))
            {
                if (!string.IsNullOrEmpty(last) && !string.Equals(last, current, StringComparison.OrdinalIgnoreCase))
                {
                    var (_, pruned) = historicalBuilds.DropAllExcept(current);
                    Console.WriteLine($"New build {current} (was {last}): deleted {pruned.Count} older build(s)" +
                                      (pruned.Count > 0 ? $" ({string.Join(", ", pruned)})" : ""));
                    PruneUefnCache(current);
                }
                File.WriteAllText(marker, current);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Dropping the older builds failed: {ex.Message}");
        }

        // 11. Print statistics
        PrintStatistics(provider);

        // 12. Start polling only now that the provider is fully initialized — avoids any race between
        // a poll-triggered mount/mapping-swap and the remaining startup steps above.
        manifestService.StartPolling();

        return new InitializationResult
        {
            FileProvider = provider,
            ManifestService = manifestService,
            BuildHistory = buildHistory,
            HistoricalBuilds = historicalBuilds,
            BuildDiffs = buildDiffs,
            DiffJobs = diffJobs
        };
    }

    /// <summary>
    /// Connects the manifest poller to the build history: keep the live build's AES keys archived, and
    /// record the changelist after every update.
    /// </summary>
    private static void WireBuildHistory(ManifestService manifestService,
        HistoricalBuildService historicalBuilds, BuildDiffService buildDiffs)
    {
        // Fortnite rotates its keys every build and the live key APIs only serve the current ones, so
        // an archived manifest without its keys would parse but decrypt nothing. Refreshed on every
        // poll because keys for paks that were still locked at mount time arrive later.
        manifestService.PollCompleted = () =>
        {
            try
            {
                historicalBuilds.ArchiveLiveKeys(manifestService.GameBuild);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not archive the live AES keys: {ex.Message}");
            }
        };

        manifestService.PollCompleted.Invoke();

        manifestService.BuildUpdated = (previousBuild, currentBuild) =>
        {
            // A new build is live: stop serving the old ones. Every other build is unmounted, and the old build
            // is not mounted again to record a changelist, so memory and CPU go to the new build alone. Archived
            // data is deleted only past the retention policy (BUILD_HISTORY_KEEP, imported builds included).
            try
            {
                var (unloaded, pruned) = historicalBuilds.DropAllExcept(currentBuild);
                Console.WriteLine($"New build {currentBuild}: unmounted {unloaded.Count} and deleted {pruned.Count} older build(s)" +
                                  (pruned.Count > 0 ? $" ({string.Join(", ", pruned)})" : ""));
                PruneUefnCache(currentBuild);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Dropping the builds older than {currentBuild} failed: {ex.Message}");
            }
            return Task.CompletedTask;
        };
    }

    /// <summary>Deletes UEFN downloads (uefn_cache) of releases older than <paramref name="currentBuild"/>.</summary>
    private static void PruneUefnCache(string currentBuild)
    {
        var dir = Path.Combine(AppPaths.ProjectRoot, "uefn_cache");
        if (!Directory.Exists(dir) || !Version.TryParse(UefnAesExtractor.VersionOf(currentBuild), out var current)) return;
        foreach (var file in Directory.GetFiles(dir))
        {
            if (Version.TryParse(UefnAesExtractor.VersionOf(Path.GetFileName(file)), out var v) && v < current)
            {
                try { File.Delete(file); Console.WriteLine($"✓ Deleted the old UEFN download {Path.GetFileName(file)}"); }
                catch (Exception ex) { Console.WriteLine($"Could not delete {file}: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Initializes the Oodle compression library
    /// </summary>
    private static void InitializeOodle()
    {
        try
        {
            var oodlePath = LibraryDownloader.EnsureOodleDll();
            Console.WriteLine($"Retrieved the Oodle library: {oodlePath}");

            OodleHelper.Initialize(oodlePath);
            Console.WriteLine("✓ Oodle initialization succeeded\n");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ Oodle initialization error: {ex.Message}");
            throw new Exception("Failed to initialize the Oodle library", ex);
        }
    }

    /// <summary>
    /// Loads the .usmap mapping into the provider. Loading is the default; if no mapping
    /// can be resolved (e.g. USMAP_PATH points at a missing file, or no download/local file
    /// is available) the step is skipped gracefully rather than failing startup.
    /// </summary>
    private static string? LoadMappingFile(IFileProvider provider, string rootDir, string? gameBuild,
        bool forceDownload = true)
    {
        var usmapPath = ResolveUsmapPath(rootDir, gameBuild, forceDownload);

        // Our own mapping of this build, made from the UEFN DLLs under wine, in the background beside the
        // downloaded one; the provider switches to it when it is written (no-op when it already exists).
        Mappings.WineMappingGenerator.EnsureAsync(provider, rootDir, gameBuild);
        // The mapping with the editor-only properties, for UEFN optional segments (beside the game mapping).
        Mappings.EditorMappings.Apply(provider, rootDir, gameBuild);
        if (usmapPath == null)
        {
            Console.WriteLine("No .usmap mapping available — skipping (some assets may not deserialize).\n");
            return null;
        }

        var state = LoadedMappings.GetOrCreateValue(provider);
        lock (state)
        {
            // The generated mapping of this build may have been written while the path above was resolved:
            // it wins over a downloaded one, so a late start-up load never replaces it.
            if (!string.IsNullOrEmpty(gameBuild) && Mappings.WineMappingGenerator.OwnMappingPath(rootDir, gameBuild) is { } own
                && File.Exists(own) && !string.Equals(Path.GetFullPath(usmapPath), Path.GetFullPath(own), StringComparison.Ordinal))
            {
                usmapPath = own;
            }

            try
            {
                var file = new FileInfo(usmapPath);
                if (state.Path == file.FullName && state.Length == file.Length &&
                    state.ModifiedUtc == file.LastWriteTimeUtc && ReferenceEquals(state.Container, provider.MappingsContainer))
                    return usmapPath;
                // Free memory before loading the mappings
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath);
                state.Path = file.FullName;
                state.Length = file.Length;
                state.ModifiedUtc = file.LastWriteTimeUtc;
                state.Container = provider.MappingsContainer;
                CacheRegistry.ClearAll();
                Console.WriteLine($"✓ Loaded the mapping file: {usmapPath}\n");

                // Free memory after loading as well
                GC.Collect();
                return usmapPath;
            }
            catch (OutOfMemoryException)
            {
                Console.WriteLine($"✗ Failed to load the mapping file: out of memory");
                Console.WriteLine("Warning: some assets cannot be deserialized without mappings");
                Console.WriteLine("Hint: increase memory or exclude unnecessary VFS files\n");
                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"✗ Failed to load the mapping file: {ex.Message}");
                Console.WriteLine("Warning: some assets cannot be deserialized without mappings\n");
                return null;
            }
        }
    }

    /// <summary>Returned by <see cref="ReloadMappings"/> when SKIP_MAPPING is set (treated as "applied").</summary>
    public const string MappingSkipSentinel = "__skipped__";

    /// <summary>
    /// Re-resolves the .usmap (re-downloading the latest only when a newer file is available, unless
    /// USMAP_PATH is pinned to an existing file) and swaps it into the provider. Called when a new
    /// build is detected so the mapping matches the new build without a restart. Respects SKIP_MAPPING.
    /// Returns the loaded .usmap path (or <see cref="MappingSkipSentinel"/> when skipped, or null when
    /// nothing could be loaded).
    /// </summary>
    public static string? ReloadMappings(IFileProvider provider, string rootDir, string? gameBuild)
    {
        var skip = Environment.GetEnvironmentVariable("SKIP_MAPPING")?.ToLower() == "true";
        if (skip)
        {
            Console.WriteLine("Mapping reload skipped (SKIP_MAPPING=true).");
            return MappingSkipSentinel;
        }

        Console.WriteLine("Refreshing .usmap mapping for the current build...");
        return LoadMappingFile(provider, rootDir, gameBuild, forceDownload: false);
    }

    /// <summary>
    /// Resolves which .usmap file to load, or null only when nothing can be obtained:
    ///   1. USMAP_PATH env var — used directly when the file exists.
    ///   2. Otherwise (USMAP_PATH unset or its file missing) the latest mapping is downloaded
    ///      automatically. While the API still serves an older build's mapping, one already stored for
    ///      <paramref name="gameBuild"/> is used instead (falling back to an existing local file). Only
    ///      if no mapping can be downloaded or found locally is null returned so loading is skipped.
    /// </summary>
    private static string? ResolveUsmapPath(string rootDir, string? gameBuild, bool forceDownload = true)
    {
        var envPath = Environment.GetEnvironmentVariable("USMAP_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            Console.WriteLine($"Using mapping from USMAP_PATH: {envPath}");
            return envPath;
        }

        if (!string.IsNullOrWhiteSpace(envPath))
        {
            Console.WriteLine($"USMAP_PATH not found ({envPath}); downloading the latest mapping automatically.");
        }

        // No usable mapping yet -> auto-download the latest (with an existing-local-file fallback).
        try
        {
            return MappingService.EnsureMappingFile(rootDir, forceDownload, gameBuild);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not auto-download a .usmap mapping: {ex.Message}");
            return null; // truly nothing available -> skip
        }
    }

    /// <summary>
    /// Prints the FileProvider statistics
    /// </summary>
    private static void PrintStatistics(DefaultFileProvider provider)
    {
        Console.WriteLine("=== FileProvider statistics ===");
        Console.WriteLine($"Mounted VFS: {provider.MountedVfs.Count}");
        Console.WriteLine($"Available files: {provider.Files.Count}");
        Console.WriteLine($"Encryption keys: {provider.Keys.Count}");

        var memoryMB = GC.GetTotalMemory(false) / 1024 / 1024;
        Console.WriteLine($"Memory usage: {memoryMB} MB");
        Console.WriteLine("========================\n");
    }
}
