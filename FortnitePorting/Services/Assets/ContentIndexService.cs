using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Localization;
using CUE4Parse.UE4.Objects.UObject;
using FortnitePorting.Models;
using Newtonsoft.Json;

namespace FortnitePorting.Services;

/// <summary>
/// Full-text index over the strings inside every game file, one index per build version.
///
/// For each package (.uasset/.umap) the index records every string the package contains: its name map
/// (row names, referenced object names, tags …) and every string value of every export as it appears
/// in the JSON export (FString/FText source strings, soft object paths, import references …). Text
/// files (.ini/.json/.txt/.csv/.xml) contribute their lines, and localization resources (.locres)
/// contribute every localized string, in every language.
///
/// A new build is indexed incrementally: a file whose bytes did not change reuses the strings recorded
/// for the previous build, so only new and modified packages are deserialized. Building never holds the
/// whole index in memory: strings are written to sorted run files and merged (see ContentIndexWriter). Each file is marked as
/// added / modified / unchanged relative to the previous indexed build, which is what the search
/// filter "added" / "changed" uses.
///
/// Indexes are written to SEARCH_INDEX_DIR (default &lt;project root&gt;/search_index) and survive restarts.
///
/// Indexing never competes with the API: it runs on its own threads (not the thread pool that serves
/// requests, the AES monitors and mapping generation) at the lowest OS priority, holds the provider
/// reload gate for one file at a time, and backs off while requests are running. When AES keys mount
/// more archives after a build was indexed, the build is indexed again (only the new files are read).
///
/// Environment (all optional):
///   SEARCH_INDEX_ENABLED   false disables indexing (search answers 503)            (default true)
///   SEARCH_INDEX_DIR       where index files are stored                             (default search_index)
///   SEARCH_INDEX_THREADS   low-priority worker threads while indexing               (default cores/4)
///   SEARCH_INDEX_HEAP_HEADROOM_MB garbage the heap may gather beyond what was live after the
///                          last collection before indexing forces one               (default 4096)
///   SEARCH_INDEX_BUFFER_MB strings a worker collects before writing them sorted to disk (default 256)
///   SEARCH_INDEX_KEEP      how many builds to keep on disk                          (default 20)
///   SEARCH_INDEX_LOADED    how many older builds to keep in memory besides latest   (default 1)
///   SEARCH_INDEX_FORCE_REINDEX true indexes the mounted build once more after startup
///   SEARCH_INDEX_PATHS     comma-separated path prefixes to index (default: every file)
/// </summary>
public sealed class ContentIndexService : BackgroundService
{
    public const byte StatusUnchanged = 0;
    public const byte StatusAdded = 1;
    public const byte StatusModified = 2;
    public const byte StatusUnknown = 255; // first indexed build: nothing to compare against

    private const int MinStringLength = 2;
    private const int MaxStringLength = 1024;

    /// <summary>
    /// Export classes whose data is geometry, pixels, samples or animation curves. Loading them only
    /// allocates (a mesh or a build-data registry can take gigabytes while it is deserialized) and
    /// yields no searchable text: their names, class and every name they reference are still indexed
    /// from the package's name map and export table.
    /// </summary>
    private static readonly HashSet<string> SkippedExportClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "StaticMesh", "SkeletalMesh", "Skeleton", "PhysicsAsset", "BodySetup", "SkeletalBodySetup", "NavCollision",
        "AnimSequence", "AnimStreamable", "AnimBoneCompressionSettings", "AnimCurveCompressionSettings",
        "SoundWave", "SoundWaveProcedural", "MapBuildDataRegistry", "GeometryCollection", "GeometryCollectionCache",
        "Texture2D", "TextureCube", "Texture2DArray", "TextureCubeArray", "VolumeTexture", "TextureRenderTarget2D",
        "LightMapTexture2D", "ShadowMapTexture2D", "LightMapVirtualTexture2D", "VirtualTexture2D", "RuntimeVirtualTexture",
        "FontFace", "Model", "Polys", "LandscapeComponent", "LandscapeHeightfieldCollisionComponent",
        "LandscapeMeshCollisionComponent", "InstancedStaticMeshComponent", "HierarchicalInstancedStaticMeshComponent",
        "FoliageInstancedStaticMeshComponent", "NiagaraScript", "ShaderCodeLibrary", "MeshDeformer",
    };

    /// <summary>
    /// Classes seen allocating gigabytes while CUE4Parse loads them (for example PCGComputeGraph and
    /// NiagaraDataInterfaceGrid2DCollection take 15-45 GB each); every later export of those classes is
    /// indexed by name only.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _heavyClasses = new(StringComparer.OrdinalIgnoreCase);

    private bool IsSkippedClass(string cls) =>
        SkippedExportClasses.Contains(cls) || _heavyClasses.ContainsKey(cls) ||
        cls.StartsWith("NiagaraDataInterface", StringComparison.OrdinalIgnoreCase) ||
        cls.EndsWith("ComputeGraph", StringComparison.OrdinalIgnoreCase) ||
        cls.StartsWith("CustomizableObject", StringComparison.OrdinalIgnoreCase) ||
        cls.StartsWith("ControlRig", StringComparison.OrdinalIgnoreCase);

    /// <summary>Packages bigger than this only contribute their name map and export table.</summary>
    private const long MaxSerializedPackageSize = 32L * 1024 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ini", "json", "txt", "csv", "xml"
    };

    private readonly IFileProvider _provider;
    private readonly ManifestService _manifest;
    private readonly BuildDiffService _diffs;
    private readonly ILogger<ContentIndexService> _logger;
    private readonly string _dir;
    private readonly int _threads;
    private readonly int _keep;
    private readonly int _loadedOlder;
    private readonly string[] _pathPrefixes;
    private readonly string[] _excludePrefixes;
    private readonly long _heapHeadroomBytes;
    private readonly long _runBufferBytes;
    private long _collectAboveBytes;
    private long _lastForcedCollectTicks;
    private readonly object _memoryGate = new();

    private readonly object _gate = new();
    private ContentIndex? _latest;
    private readonly Dictionary<string, ContentIndex> _loaded = new(StringComparer.Ordinal); // version -> index
    private readonly LinkedList<string> _lru = new();
    private List<ContentIndexInfo> _versions = new();

    // Build progress (read by /status).
    private volatile string _state = "starting";
    private string? _buildingVersion;
    private volatile string? _buildPhase;
    private int _buildTotal, _buildDone, _buildReused, _buildErrors;
    private DateTime? _buildStartedAt;
    private string? _lastError;

    // Worker threads currently inside the reload gate (to tell them apart from API requests).
    private int _workersInGate;
    // Mounted file count seen on the previous pass (a re-index waits until it stops changing).
    private int _lastSeenMountedCount = -1;
    // SEARCH_INDEX_FORCE_REINDEX=true: index the mounted build once more after startup (reusing what is unchanged).
    private readonly bool _trace = string.Equals(Environment.GetEnvironmentVariable("SEARCH_INDEX_TRACE"), "true", StringComparison.OrdinalIgnoreCase);
    private bool _forceReindex = string.Equals(Environment.GetEnvironmentVariable("SEARCH_INDEX_FORCE_REINDEX"), "true", StringComparison.OrdinalIgnoreCase);

    public bool Enabled { get; }

    /// <summary>The build whose content is mounted right now.</summary>
    private string MountedBuild => string.IsNullOrEmpty(_manifest.AppliedBuildVersion) ? _manifest.GameBuild : _manifest.AppliedBuildVersion;

    public ContentIndexService(IFileProvider provider, ManifestService manifest, BuildDiffService diffs, ILogger<ContentIndexService> logger)
    {
        _provider = provider;
        _manifest = manifest;
        _diffs = diffs;
        _logger = logger;

        Enabled = !string.Equals(Environment.GetEnvironmentVariable("SEARCH_INDEX_ENABLED"), "false", StringComparison.OrdinalIgnoreCase);

        var root = AppPaths.ProjectRoot;
        var dir = Environment.GetEnvironmentVariable("SEARCH_INDEX_DIR");
        _dir = !string.IsNullOrWhiteSpace(dir) ? dir : Path.Combine(root, "search_index");

        _threads = ReadInt("SEARCH_INDEX_THREADS", Math.Max(1, Environment.ProcessorCount / 4));
        _heapHeadroomBytes = ReadInt("SEARCH_INDEX_HEAP_HEADROOM_MB", 4096) * 1024L * 1024;
        _runBufferBytes = ReadInt("SEARCH_INDEX_BUFFER_MB", 256) * 1024L * 1024;
        _collectAboveBytes = GC.GetTotalMemory(false) + _heapHeadroomBytes;
        _keep = ReadInt("SEARCH_INDEX_KEEP", 20);
        _loadedOlder = ReadInt("SEARCH_INDEX_LOADED", 1);
        _pathPrefixes = (Environment.GetEnvironmentVariable("SEARCH_INDEX_PATHS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Replace('\\', '/').TrimStart('/'))
            .ToArray();
        // UEFN project templates: a tenth of the files but half of the distinct strings, and the heaviest
        // assets to read (control rigs taking 2-5 GB each). "-" indexes everything.
        var exclude = Environment.GetEnvironmentVariable("SEARCH_INDEX_EXCLUDE");
        _excludePrefixes = (string.IsNullOrWhiteSpace(exclude) ? "FortniteGame/VKTemplates/" : exclude)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p != "-")
            .Select(p => p.Replace('\\', '/').TrimStart('/'))
            .ToArray();
    }

    private static int ReadInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    // ------------------------------------------------------------------ public API

    public IReadOnlyList<ContentIndexInfo> Versions
    {
        get { lock (_gate) return _versions.ToList(); }
    }

    public object Status()
    {
        lock (_gate)
        {
            return new
            {
                enabled = Enabled,
                state = _state,
                currentBuild = MountedBuild,
                latestIndexed = _latest?.Info.Version,
                building = _buildingVersion == null ? null : new
                {
                    version = _buildingVersion,
                    phase = _buildPhase,
                    total = _buildTotal,
                    processed = _buildDone,
                    reused = _buildReused,
                    errors = _buildErrors,
                    percent = _buildTotal == 0 ? 0 : Math.Round(100.0 * _buildDone / _buildTotal, 1),
                    startedAt = _buildStartedAt
                },
                lastError = _lastError,
                indexedVersions = _versions.Count,
                memory = MemorySnapshot()
            };
        }
    }

    private static object MemorySnapshot()
    {
        var gc = GC.GetGCMemoryInfo();
        using var proc = Process.GetCurrentProcess();
        const double MB = 1024 * 1024;
        return new
        {
            gcHeapMB = Math.Round(gc.HeapSizeBytes / MB),
            gcCommittedMB = Math.Round(gc.TotalCommittedBytes / MB),
            processPrivateMB = Math.Round(proc.PrivateMemorySize64 / MB),
            processWorkingSetMB = Math.Round(proc.WorkingSet64 / MB),
            availableMB = Math.Round(gc.TotalAvailableMemoryBytes / MB),
            gen2Collections = GC.CollectionCount(2)
        };
    }

    /// <summary>Resolves "latest" / a full build string / a game version ("33.00") / a CL number.</summary>
    public ContentIndexInfo? ResolveVersion(string? version)
    {
        lock (_gate)
        {
            if (_versions.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(version) || version.Equals("latest", StringComparison.OrdinalIgnoreCase))
                return _versions[^1];

            var v = version.Trim();
            var exact = _versions.LastOrDefault(x => x.Version.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            var cl = v.StartsWith("CL-", StringComparison.OrdinalIgnoreCase) ? v[3..] : v;
            return _versions.LastOrDefault(x => x.GameVersion.Equals(v, StringComparison.OrdinalIgnoreCase)) ??
                   _versions.LastOrDefault(x => x.Version.EndsWith("-CL-" + cl, StringComparison.OrdinalIgnoreCase)) ??
                   _versions.LastOrDefault(x => x.Version.Contains(v, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Returns the in-memory index for a version, loading it from disk when needed.</summary>
    public ContentIndex? GetIndex(ContentIndexInfo info)
    {
        lock (_gate)
        {
            if (_latest != null && _latest.Info.Version == info.Version) return _latest;
            if (_loaded.TryGetValue(info.Version, out var cached))
            {
                _lru.Remove(info.Version);
                _lru.AddFirst(info.Version);
                return cached;
            }
        }

        var loaded = ContentIndex.Load(info.FilePath);

        lock (_gate)
        {
            if (_loaded.TryGetValue(info.Version, out var raced)) return raced;
            _loaded[info.Version] = loaded;
            _lru.AddFirst(info.Version);
            while (_lru.Count > _loadedOlder)
            {
                var evict = _lru.Last!.Value;
                _lru.RemoveLast();
                _loaded.Remove(evict);
            }
            return loaded;
        }
    }

    // ------------------------------------------------------------------ background loop

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            _state = "disabled";
            return;
        }

        Directory.CreateDirectory(_dir);
        await Task.Run(LoadExisting, stoppingToken);

        // Let the AES monitor mount encrypted archives before the first pass.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var build = MountedBuild;
                ContentIndexInfo? latestInfo;
                lock (_gate) latestInfo = _latest?.Info;
                var stable = _manifest.IsReady && _manifest.IsUpToDate && !_manifest.IsReloading && !string.IsNullOrEmpty(build);

                if (stable && build != latestInfo?.Version)
                {
                    // A new build was just mounted: give the AES monitors time to mount newly-encrypted archives.
                    if (latestInfo != null)
                        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

                    if (MountedBuild == build && _manifest.IsUpToDate && !_manifest.IsReloading)
                        await RunBuild(build, stoppingToken);
                }
                else if (stable && latestInfo != null && NeedsReindex(latestInfo))
                {
                    // Keys arrived after this build was indexed: index the archives they mounted.
                    _logger.LogInformation("Search index {Build}: more files mounted ({Old} -> {New}), indexing them",
                        build, latestInfo.MountedFileCount, _lastSeenMountedCount);
                    await RunBuild(build, stoppingToken);
                }
                else
                {
                    _state = "ready";
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _state = "error";
                _logger.LogError(ex, "Search index build failed");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (TaskCanceledException) { break; }
        }
    }

    /// <summary>
    /// True when the mounted build gained files since it was indexed (AES keys mounted encrypted
    /// archives) and the count has stopped changing, so several keys arriving together cost one pass.
    /// </summary>
    private bool NeedsReindex(ContentIndexInfo indexed)
    {
        if (_forceReindex)
        {
            _forceReindex = false;
            return true;
        }
        var count = FileIndex.For(_provider).MountedFileCount;
        var previous = _lastSeenMountedCount;
        _lastSeenMountedCount = count;
        return count > indexed.MountedFileCount && count == previous;
    }

    /// <summary>Runs <see cref="BuildIndex"/> on dedicated low-priority threads and waits for it.</summary>
    private Task RunBuild(string build, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            LowerCurrentThreadPriority();
            try { BuildIndex(build, ct); done.TrySetResult(); }
            catch (OperationCanceledException) { done.TrySetCanceled(); }
            catch (Exception ex) { done.TrySetException(ex); }
        })
        {
            IsBackground = true,
            Name = "search-index",
        };
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Server GC lets garbage pile up while there is memory to spare, and indexing produces a lot of it
    /// quickly. When the heap has grown by the headroom beyond what was live after the last collection,
    /// one worker asks for a full collection. The threshold follows the live size (the index being
    /// built grows it), and collections are at least 30 s apart: a full collection pauses every thread,
    /// requests included, so it must stay rare.
    /// </summary>
    private void KeepHeapBelowLimit()
    {
        if (GC.GetTotalMemory(false) < Volatile.Read(ref _collectAboveBytes)) return;
        if (!Monitor.TryEnter(_memoryGate)) return; // another worker is already on it
        try
        {
            var now = Environment.TickCount64;
            if (now - _lastForcedCollectTicks < 30_000) return;
            if (GC.GetTotalMemory(false) < _collectAboveBytes) return;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false); // a background collection: requests keep running
            _lastForcedCollectTicks = Environment.TickCount64;
            Volatile.Write(ref _collectAboveBytes, GC.GetTotalMemory(false) + _heapHeadroomBytes);
        }
        finally { Monitor.Exit(_memoryGate); }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setpriority(int which, int who, int prio);

    [DllImport("libc")]
    private static extern int gettid();

    /// <summary>
    /// Puts the calling thread at the lowest CPU priority so request, AES and mapping threads always
    /// run first. On Linux, .NET ignores Thread.Priority, so the thread's nice value is raised instead
    /// (allowed without root).
    /// </summary>
    private static void LowerCurrentThreadPriority()
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.Lowest; } catch { /* not supported */ }
        if (!OperatingSystem.IsLinux()) return;
        try { setpriority(0 /* PRIO_PROCESS: a tid selects one thread */, gettid(), 19); } catch { /* best effort */ }
    }

    private void LoadExisting()
    {
        var infos = new List<ContentIndexInfo>();
        try { if (Directory.Exists(Path.Combine(_dir, "tmp"))) Directory.Delete(Path.Combine(_dir, "tmp"), recursive: true); } catch { /* best effort */ }
        foreach (var file in Directory.EnumerateFiles(_dir, "*.idx"))
        {
            try { infos.Add(ContentIndex.ReadInfo(file)); }
            catch (ContentIndex.OldIndexFormatException)
            {
                _logger.LogInformation("Deleting search index in the old format: {File}", file);
                try { File.Delete(file); } catch { /* best effort */ }
                ContentIndex.DeleteUnpacked(file);
            }
            catch (Exception ex) { _logger.LogWarning("Skipping unreadable search index {File}: {Error}", file, ex.Message); }
        }
        infos.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

        ContentIndex? latest = null;
        if (infos.Count > 0)
        {
            try { latest = ContentIndex.Load(infos[^1].FilePath); }
            catch (Exception ex) { _logger.LogWarning("Could not load latest search index: {Error}", ex.Message); }
        }

        lock (_gate)
        {
            _versions = infos;
            _latest = latest;
            _state = latest != null ? "ready" : "waiting";
        }
        _logger.LogInformation("Search index: {Count} indexed build(s) on disk, latest {Latest}", infos.Count, latest?.Info.Version ?? "(none)");
    }

    // ------------------------------------------------------------------ building

    private void BuildIndex(string build, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ContentIndexInfo? prevInfo;      // the newest index: its strings are reused for unchanged files
        ContentIndexInfo? baselineInfo;  // the newest index of an earlier build: what added/modified compare to
        ContentIndex? prev;
        lock (_gate)
        {
            prevInfo = _versions.Count > 0 ? _versions[^1] : null;
            prev = prevInfo != null && _latest?.Info.Version == prevInfo.Version ? _latest : null;
            baselineInfo = _versions.LastOrDefault(v => !string.Equals(v.Version, build, StringComparison.OrdinalIgnoreCase));
            _state = "building";
            _buildingVersion = build;
            _buildPhase = "reading files";
            _buildStartedAt = DateTime.UtcNow;
            _buildDone = _buildReused = _buildErrors = 0;
        }

        _logger.LogInformation("Building search index for {Build} (reusing: {Prev}, compared to: {Base})", build,
            prev?.Info.Version ?? "none", baselineInfo?.Version ?? "none");

        // The previous index (already in memory) supplies the strings of files that did not change.
        Dictionary<string, int>? prevByPath = null;
        if (prev != null)
        {
            prevByPath = new Dictionary<string, int>(prev.Paths.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < prev.Paths.Length; i++) prevByPath[prev.Paths[i]] = i;
        }

        // The earlier build's file table (path -> fingerprint). Usually the same index as prev; when the
        // same build is indexed again after new keys, it is the build before it.
        Dictionary<string, ulong>? baseline = null;
        if (baselineInfo != null)
        {
            if (prev != null && prev.Info.Version == baselineInfo.Version)
            {
                baseline = new Dictionary<string, ulong>(prev.Paths.Length, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < prev.Paths.Length; i++) baseline[prev.Paths[i]] = prev.Fingerprints[i];
            }
            else
            {
                baseline = ContentIndex.LoadFileTable(baselineInfo.FilePath);
            }
        }

        var fileIndex = FileIndex.For(_provider);
        var mountedFileCount = fileIndex.MountedFileCount;
        var files = Enumerable.Range(0, fileIndex.Count)
            .Select(i => fileIndex.TryGetFile(fileIndex.PathAt(i), out var gf) ? gf : null)
            .OfType<GameFile>()
            .Where(f => f.IsUePackage || TextExtensions.Contains(f.Extension) || IsLocres(f))
            .Where(f => _pathPrefixes.Length == 0 || _pathPrefixes.Any(p => f.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Where(f => !_excludePrefixes.Any(p => f.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _buildTotal = files.Length;

        var paths = new string[files.Length];
        var fingerprints = new ulong[files.Length];
        var statuses = new byte[files.Length];
        for (var i = 0; i < files.Length; i++) paths[i] = files[i].Path;
        var prevToNew = prev == null ? null : Enumerable.Repeat(-1, prev.Paths.Length).ToArray();

        // Strings go to sorted run files on disk instead of staying in memory.
        using var writer = new ContentIndexWriter(Path.Combine(_dir, "tmp"), _runBufferBytes);

        var aborted = 0;

        byte StatusOf(string path, ulong fp) =>
            baseline == null ? StatusUnknown :
            !baseline.TryGetValue(path, out var bfp) ? StatusAdded :
            bfp == fp ? StatusUnchanged : StatusModified;

        void IndexFile(int i, ContentIndexWriter.Buffer buffer, StreamWriter? trace)
        {
            var file = files[i];
            if (trace != null)
            {
                trace.BaseStream.SetLength(0);
                trace.Write(file.Path);
                trace.Flush();
            }
            KeepHeapBelowLimit();
            // While API requests are running, give them the CPU, disk and provider first.
            if (ProviderReloadGate.Instance.InFlightRequests > Volatile.Read(ref _workersInGate))
                Thread.Sleep(2);

            // Hold the reload gate while reading, like a request does: a provider rebuild waits for us,
            // and once one has started we stop (the build is re-indexed after it).
            if (Volatile.Read(ref aborted) != 0 || !ProviderReloadGate.Instance.TryEnter())
            {
                Volatile.Write(ref aborted, 1);
                return;
            }
            Interlocked.Increment(ref _workersInGate);
            try
            {
                var fp = Fingerprint(file);
                fingerprints[i] = fp;
                statuses[i] = StatusOf(file.Path, fp);

                if (prev != null && prevByPath!.TryGetValue(file.Path, out var pi) && prev.Fingerprints[pi] == fp)
                {
                    prevToNew![pi] = i; // merged from the previous index at the end
                    Interlocked.Increment(ref _buildReused);
                    return;
                }

                var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var strings = ExtractStrings(file);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                if (allocated > 1L << 30)
                    _logger.LogWarning("Search index: {Path} allocated {MB} MB while being read", file.Path, allocated >> 20);
                buffer.Add(i, strings);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _buildErrors) < 5)
                    _logger.LogWarning("Search index: could not read {Path}: {Error}", file.Path, ex.ToString());
                if (fingerprints[i] == 0) statuses[i] = StatusOf(file.Path, 0);
                Interlocked.Increment(ref _buildErrors);
            }
            finally
            {
                Interlocked.Decrement(ref _workersInGate);
                ProviderReloadGate.Instance.Exit();
                var done = Interlocked.Increment(ref _buildDone);
                if (done % 20000 == 0)
                    _logger.LogInformation("Search index {Build}: {Done}/{Total} files ({Reused} reused, {Runs} runs on disk)",
                        build, done, files.Length, _buildReused, writer.RunCount);
            }
        }

        // Dedicated threads, not the thread pool: a pass over every file takes a long time and must not
        // occupy the pool threads that serve requests, the AES monitors and mapping generation.
        var next = -1;
        void Worker()
        {
            LowerCurrentThreadPriority();
            var buffer = writer.NewBuffer();
            // SEARCH_INDEX_TRACE=true: each worker keeps the file it is reading in search_index/trace-N.txt,
            // so a crash that cannot be caught (corrupt data read by unsafe code) names its file.
            using var trace = _trace
                ? new StreamWriter(new FileStream(Path.Combine(_dir, $"trace-{Environment.CurrentManagedThreadId}.txt"), FileMode.Create, FileAccess.Write, FileShare.Read))
                : null;
            try
            {
                while (!ct.IsCancellationRequested && Volatile.Read(ref aborted) == 0)
                {
                    var i = Interlocked.Increment(ref next);
                    if (i >= files.Length) break;
                    IndexFile(i, buffer, trace);
                }
                if (Volatile.Read(ref aborted) == 0) buffer.Flush();
            }
            catch (Exception ex)
            {
                // Never let an exception escape a raw thread (it would end the process).
                _logger.LogError(ex, "Search index worker failed");
                Volatile.Write(ref aborted, 1);
            }
        }

        var workers = new Thread[Math.Max(1, _threads)];
        for (var w = 0; w < workers.Length; w++)
        {
            workers[w] = new Thread(Worker) { IsBackground = true, Name = $"search-index-{w}" };
            workers[w].Start();
        }
        foreach (var worker in workers) worker.Join();
        ct.ThrowIfCancellationRequested();

        prevByPath = null;
        baseline = null;

        // No earlier build indexed (first run on this server): the build history may still hold the
        // changelist from the previous build, which says which files were added or modified.
        string? comparedTo = baselineInfo?.Version;
        if (baselineInfo == null)
            comparedTo = ApplyRecordedChangelist(build, paths, statuses);

        if (Volatile.Read(ref aborted) != 0 || MountedBuild != build)
        {
            // The build changed while we were indexing; the content is a mix. Start over on the next pass.
            _logger.LogWarning("Provider reloaded during indexing ({Old} -> {New}); discarding", build, MountedBuild);
            lock (_gate) { _buildingVersion = null; _state = "waiting"; }
            return;
        }

        // Merge the runs (and the reused part of the previous index) into the index file, on this
        // low-priority thread; only then load the result.
        _buildPhase = $"merging {writer.RunCount} runs";
        var filePath = Path.Combine(_dir, SafeFileName(build) + ".idx");
        ContentIndexInfo MakeInfo(int stringCount) => new()
        {
            Version = build,
            GameVersion = _manifest.GameVersion,
            PreviousVersion = comparedTo,
            CreatedAt = DateTime.UtcNow,
            FileCount = paths.Length,
            StringCount = stringCount,
            AddedCount = statuses.Count(s => s == StatusAdded),
            ModifiedCount = statuses.Count(s => s == StatusModified),
            MountedFileCount = mountedFileCount,
            FilePath = filePath
        };
        writer.WriteIndex(filePath, MakeInfo, paths, fingerprints, statuses, prev, prevToNew, ct);
        prev = null;
        prevToNew = null;

        _buildPhase = "loading";
        var index = ContentIndex.Load(filePath);
        var info = index.Info;

        lock (_gate)
        {
            _versions.RemoveAll(v => v.Version == build);
            _versions.Add(info);
            _latest = index;
            _loaded.Remove(build);
            _lru.Remove(build);
            _buildingVersion = null;
            _buildPhase = null;
            _state = "ready";
            _lastError = null;
            PruneOld();
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: false);
        _logger.LogInformation("Search index for {Build} ready: {Files} files, {Strings} unique strings, {Added} added, {Modified} modified, {Errors} errors in {Elapsed}",
            build, info.FileCount, info.StringCount, info.AddedCount, info.ModifiedCount, _buildErrors, sw.Elapsed);
    }

    /// <summary>
    /// Marks files added/modified according to the changelist recorded between the previous known build
    /// and this one. Returns that previous build, or null when no complete changelist exists.
    /// </summary>
    private string? ApplyRecordedChangelist(string build, string[] paths, byte[] statuses)
    {
        try
        {
            var previous = _diffs.KnownBuildVersions()
                .FirstOrDefault(b => !string.Equals(b, build, StringComparison.OrdinalIgnoreCase));
            if (previous == null) return null;

            var diff = _diffs.GetOrComposeDiff(previous, build);
            if (diff == null || diff.Truncated || !string.IsNullOrEmpty(diff.PathFilter)) return null;

            var kinds = new Dictionary<string, BuildChangeKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in diff.Entries) kinds[e.Path] = e.Kind;

            for (var i = 0; i < paths.Length; i++)
            {
                statuses[i] = kinds.TryGetValue(paths[i], out var kind) switch
                {
                    true when kind == BuildChangeKind.Added => StatusAdded,
                    true when kind == BuildChangeKind.Modified => StatusModified,
                    _ => StatusUnchanged
                };
            }

            _logger.LogInformation("Search index {Build}: added/modified taken from the recorded changelist against {Previous}", build, previous);
            return previous;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Search index {Build}: could not read the recorded changelist: {Error}", build, ex.Message);
            return null;
        }
    }

    private void PruneOld()
    {
        while (_versions.Count > _keep)
        {
            var old = _versions[0];
            _versions.RemoveAt(0);
            _loaded.Remove(old.Version);
            _lru.Remove(old.Version);
            try { File.Delete(old.FilePath); } catch { /* best effort */ }
            ContentIndex.DeleteUnpacked(old.FilePath);
        }
    }

    private static string SafeFileName(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.ToString();
    }

    /// <summary>Content hash of the file (and its .uexp companion for loose pak packages).</summary>
    private ulong Fingerprint(GameFile file)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(file.Read());
        if (file.IsUePackage && FileIndex.For(_provider).TryGetFile(Path.ChangeExtension(file.Path, ".uexp"), out var uexp))
            md5.AppendData(uexp.Read());
        var hash = md5.GetHashAndReset();
        return BitConverter.ToUInt64(hash, 0) ^ BitConverter.ToUInt64(hash, 8);
    }

    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore });

    private HashSet<string> ExtractStrings(GameFile file)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? s)
        {
            if (s == null) return;
            s = s.Trim();
            if (s.Length < MinStringLength || s == "None" || s.Contains(' ')) return; // 0 separates strings in the index
            if (s.Length > MaxStringLength)
                s = s[..(char.IsHighSurrogate(s[MaxStringLength - 1]) ? MaxStringLength - 1 : MaxStringLength)];
            set.Add(s);
        }

        if (IsLocres(file))
        {
            var locres = new FTextLocalizationResource(file.CreateReader());
            foreach (var ns in locres.Entries)
                foreach (var entry in ns.Value)
                    Add(entry.Value.LocalizedString);
            return set;
        }

        if (!file.IsUePackage)
        {
            var text = DecodeText(file.Read());
            foreach (var line in text.Split('\n')) Add(line);
            return set;
        }

        var package = _provider.LoadPackage(file);
        foreach (var name in package.NameMap) Add(name.Name);

        var serialize = file.Size <= MaxSerializedPackageSize;
        var exports = package.ExportsLazy;
        for (var e = 0; e < exports.Length; e++)
        {
            try
            {
                // The export table first: name and class, without loading the object.
                var resolved = package.ResolvePackageIndex(new FPackageIndex(package, e + 1));
                var cls = resolved?.Class?.Name.Text;
                Add(resolved?.Name.Text);
                Add(cls);
                if (!serialize || (cls != null && IsSkippedClass(cls))) continue;

                var before = GC.GetAllocatedBytesForCurrentThread();
                var value = exports[e].Value;
                var loadCost = GC.GetAllocatedBytesForCurrentThread() - before;
                if (loadCost > MaxAllocationPerExport * 2 && cls != null && _heavyClasses.TryAdd(cls, 0))
                    _logger.LogWarning("Search index: {Class} allocated {MB} MB to load ({Path}); its exports are indexed by name only from now on",
                        cls, loadCost >> 20, file.Path);

                Serializer.Serialize(new StringCollectingJsonWriter(Add, MaxAllocationPerExport), value);
            }
            catch { /* one bad export (or one over its budget) must not drop the rest of the package */ }
        }
        return set;
    }

    private static bool IsLocres(GameFile file) =>
        string.Equals(file.Extension, "locres", StringComparison.OrdinalIgnoreCase);

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// What converting one export may allocate. A few exports (some PCG graphs and Niagara systems)
    /// reference so much that walking them allocates tens of gigabytes; past this budget the walk stops
    /// and the strings found so far are kept.
    /// </summary>
    private const long MaxAllocationPerExport = 256L * 1024 * 1024;

    private sealed class ExportBudgetExceededException : Exception;

    /// <summary>Receives the JSON export of an object and keeps only its string values.</summary>
    private sealed class StringCollectingJsonWriter : JsonWriter
    {
        private readonly Action<string?> _sink;
        private readonly long _allocationLimit;
        private int _events;

        public StringCollectingJsonWriter(Action<string?> sink, long budget)
        {
            _sink = sink;
            _allocationLimit = GC.GetAllocatedBytesForCurrentThread() + budget;
        }

        private void Tick()
        {
            if ((++_events & 1023) == 0 && GC.GetAllocatedBytesForCurrentThread() > _allocationLimit)
                throw new ExportBudgetExceededException();
        }

        public override void WriteValue(string? value) { Tick(); _sink(value); base.WriteValue(value); }
        public override void WriteStartObject() { Tick(); base.WriteStartObject(); }
        public override void WriteStartArray() { Tick(); base.WriteStartArray(); }
        public override void WritePropertyName(string name) { Tick(); base.WritePropertyName(name); }
        public override void WriteValue(int value) { Tick(); base.WriteValue(value); }
        public override void WriteValue(long value) { Tick(); base.WriteValue(value); }
        public override void WriteValue(float value) { Tick(); base.WriteValue(value); }
        public override void WriteValue(double value) { Tick(); base.WriteValue(value); }
        public override void WriteValue(bool value) { Tick(); base.WriteValue(value); }
        public override void WriteNull() { Tick(); base.WriteNull(); }
        public override void Flush() { }
    }
}
