using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using FortnitePorting.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FortnitePorting.Controllers
{
    /// <summary>
    /// Full-text search endpoints over all files: fast path/name search (substring, prefix,
    /// suffix, exact, wildcard, glob, regex, tokens) and a bounded content search inside parsed
    /// asset properties.
    /// </summary>
    [ApiController]
    [VersionAware]
    [Route("api/v1/search")]
    public partial class SearchController : ControllerBase
    {
        private readonly RequestBuildProvider _build;
        // Read lazily: the version filter binds the provider after controller construction.
        private IFileProvider _provider => _build.Provider;

        /// <summary>Cache-key prefix that keeps an older build's content out of the live cache.</summary>
        private string _scope => _build.CacheScope;

        /// <summary>
        /// Whether this request may use the shared byte/export caches. They are scoped to the request generation and path
        /// and are reset whenever the mounted file count changes, so they belong to the live build:
        /// a request reading an older build bypasses them rather than poisoning or clearing them.
        /// </summary>
        private bool _contentCacheUsable => ContentCacheEnabled && _build.IsLive;
        private readonly ILogger<SearchController> _logger;
        private readonly IMemoryCache _cache;

        // Cache of decompressed file bytes, shared across requests so a second (different) content
        // query does not have to re-read/re-decompress the same files. Bounded by ContentCacheBudget.
        private static readonly ConcurrentDictionary<string, byte[]> BytesCache = new(StringComparer.OrdinalIgnoreCase);
        // Cache serialized package exports per file so a different query does not re-parse a matched asset.
        // An empty string is used as the cached value for a file that has no serializable exports.
        private static readonly ConcurrentDictionary<string, string> AssetJsonCache = new(StringComparer.OrdinalIgnoreCase);
        private static long _bytesCacheUsed;
        // Bytes (UTF-16) held by AssetJsonCache, bounded by AssetJsonCacheBudget.
        private static long _assetJsonCacheUsed;
        private static readonly long AssetJsonCacheBudget = ResolveAssetJsonCacheBudget();
        // How many matches of one content search get snippets; the rest are returned path-only.
        private static readonly int SnippetResultLimit = ResolveSnippetResultLimit();
        private static int _bytesCacheFileCount = -1;
        private static readonly long ContentCacheBudget = ResolveCacheBudget();
        private static readonly bool ContentCacheEnabled = ContentCacheBudget > 0;
        private static readonly bool ContentCacheUnbounded = ContentCacheBudget == long.MaxValue;
        // How many files content search scans concurrently (defaults to every core).
        private static readonly int ScanParallelism = ResolveParallelism();
        // How long a content-search response is cached for an identical query. Long by default:
        // a cached response can only ever belong to the mounted build, because the mounted file
        // count is part of the cache key and a provider reload clears the whole response cache
        // through CacheRegistry. Scanning is by far the expensive part, so there is nothing to
        // gain from expiring a still-valid result.
        private static readonly TimeSpan ResultCacheTtl = ResolveCacheTtl("SEARCH_CONTENT_CACHE_MINUTES");
        // How long a path-search response is cached for an identical query.
        private static readonly TimeSpan PathResultCacheTtl = ResolveCacheTtl("SEARCH_PATH_CACHE_MINUTES");
        // Ceiling on how long a single cached response may live even if it keeps being hit, so a
        // hot query cannot pin its memory forever.
        private static readonly TimeSpan ResultCacheMaxLifetime = ResolveCacheTtl("SEARCH_CACHE_MAX_MINUTES", DefaultCacheMaxMinutes);
        // Default sliding lifetime of a cached search response (24 hours).
        private const int DefaultCacheMinutes = 24 * 60;
        // Default absolute lifetime of a cached search response (7 days).
        private const int DefaultCacheMaxMinutes = 7 * 24 * 60;
        // Lifetime granted to a result that the wall-clock budget cut short, so a retry can produce
        // the complete answer instead of being served the partial one for the rest of the day.
        private static readonly TimeSpan PartialResultCacheTtl = TimeSpan.FromMinutes(5);

        // Cap regex evaluation per candidate so a single pathological match cannot dominate.
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
        // Overall wall-clock budget for a single path scan. It is the last stop for a pathological
        // query (a regex over millions of paths), not a result limit: a scan of the whole build takes
        // seconds, so a budget this generous leaves an ordinary broad query complete rather than
        // reporting it truncated when the machine happens to be busy.
        private static readonly TimeSpan ScanTimeBudget = TimeSpan.FromSeconds(120);
        // Cap on the candidate set gathered (and sorted) by the content search. Set above the total
        // file count so an exhaustive scan is never silently capped.
        private const int MaxContentCandidates = 3_000_000;
        // Reject overly long regex/wildcard patterns (compilation cost is attacker-amplifiable).
        private const int MaxPatternLength = 1000;
        // Extensions that belong to the same logical cooked asset (used by dedupe).
        private static readonly string[] CookedExtensions =
        {
            ".uasset", ".uexp", ".ubulk", ".uptnl", ".umap"
        };

        // Content search: files parsed as UE packages (their exports are serialized to JSON).
        private static readonly HashSet<string> PackageExtensions =
            new(StringComparer.OrdinalIgnoreCase) { ".uasset", ".umap" };

        // Content search: files read as raw text/bytes (config, registry, plain text, etc.).
        private static readonly HashSet<string> TextExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".ini", ".txt", ".json", ".csv", ".xml", ".cfg", ".uplugin", ".uproject",
                ".bin", ".pem", ".cer", ".crt", ".log", ".md", ".verse"
            };

        // Cap how many bytes of a raw (non-package) file are decoded for content search
        // (large enough to cover the AssetRegistry, which can be tens of MB).
        private const int MaxRawBytes = 64 * 1024 * 1024;

        public SearchController(RequestBuildProvider provider, ILogger<SearchController> logger, IMemoryCache cache)
        {
            _build = provider;
            _logger = logger;
            _cache = cache;
        }


        /// <summary>
        /// Searches the paths/names of all loaded files for a word, string, or codename.
        /// </summary>
        /// <param name="q">The word, string, or codename to search for (required).</param>
        /// <param name="mode">Match mode: contains (default) / prefix / suffix / exact / wildcard / glob / regex / tokens.
        /// glob is path-aware: * and ? stop at '/', ** crosses directories, [abc] is a character class, {a,b} an alternation.</param>
        /// <param name="field">Match target: path (default) / name / stem (without extension).</param>
        /// <param name="caseSensitive">Match case-sensitively (default false).</param>
        /// <param name="ext">Filter by extension (comma-separated, e.g. .uasset,.umap; empty matches all).</param>
        /// <param name="dir">Restrict to paths under this directory (e.g. FortniteGame/Content/Athena).</param>
        /// <param name="dedupe">Collapse cooked-asset duplicates (.uasset/.uexp/.ubulk, etc.) into one (default false).</param>
        /// <param name="page">The page number (1-based).</param>
        /// <param name="pageSize">The number of items per page (default 0 = every match in one response).</param>
        /// <returns>The matching files (path / name / ext) and the total count.</returns>
        /// <param name="target">path for path matching, or content for full-text content search.</param>
        /// <param name="pathContains">Additional path-fragment filter for content candidates.</param>
        /// <param name="maxScan">Maximum candidates scanned during content search.</param>
        /// <param name="maxResults">Maximum files returned by content search (default 0 = every match).</param>
        /// <param name="snippetsPerFile">Maximum snippets per matching content file.</param>
        [HttpGet]
        public IActionResult Search(
            [FromQuery] string? q = null,
            [FromQuery] string mode = "contains",
            [FromQuery] string field = "path",
            [FromQuery] bool caseSensitive = false,
            [FromQuery] string? ext = null,
            [FromQuery] string? dir = null,
            [FromQuery] bool dedupe = false,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 0,
            CancellationToken cancellationToken = default,
            [FromQuery] string target = "path",
            [FromQuery] string? pathContains = null,
            [FromQuery] int maxScan = 3_000_000,
            [FromQuery] int maxResults = 0,
            [FromQuery] int snippetsPerFile = 3)
        {
            target = (target ?? "path").Trim().ToLowerInvariant();
            if (target == "content")
                return SearchContent(q, dir, pathContains, ext ?? "", caseSensitive, maxScan, maxResults, snippetsPerFile, cancellationToken);
            if (target != "path") return BadRequest(new { message = "target must be path or content." });
            if (string.IsNullOrWhiteSpace(q))
            {
                return BadRequest(new { message = "The 'q' parameter is required." });
            }

            if (page < 1) page = 1;
            if (pageSize < 0) pageSize = 0;   // 0 = no page limit: every match in one response

            mode = (mode ?? "contains").Trim().ToLowerInvariant();
            field = (field ?? "path").Trim().ToLowerInvariant();
            if (field != "path" && field != "name" && field != "stem")
            {
                return BadRequest(new { message = "The 'field' parameter must be one of: path, name, stem." });
            }

            // Trim once and use this value for both matching and the echoed response (kept consistent).
            var needle = q.Trim();
            if ((mode == "regex" || mode == "wildcard" || mode == "glob") && needle.Length > MaxPatternLength)
            {
                return BadRequest(new { message = $"The pattern is too long (max {MaxPatternLength} characters for regex/wildcard/glob)." });
            }

            PathMatcher matcher;
            try
            {
                matcher = BuildMatcher(needle, mode, caseSensitive);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }

            var extensions = ParseExtensions(ext);
            var hasExtFilter = extensions.Count > 0;
            var dirPrefix = NormalizeDirPrefix(dir);
            var pathCacheKey = string.Concat(
                _scope, "sp|", _provider.Files.Count.ToString(), "|",
                JsonConvert.SerializeObject(new
                {
                    query = needle,
                    mode,
                    field,
                    caseSensitive,
                    extensions,
                    directory = dirPrefix,
                    dedupe,
                    page,
                    pageSize
                }));

            if (_cache.TryGetValue(pathCacheKey, out byte[]? cachedPathJson) && cachedPathJson != null)
            {
                _logger.LogInformation("Path search cache hit: {Query}", needle);
                return File(cachedPathJson, JsonResponse.ContentType);
            }

            _logger.LogInformation("Path search cache miss: {Query}", needle);

            var stopwatch = Stopwatch.StartNew();

            // A prefix (and its special case, an exact path) is itself a range of the sorted index, so
            // such a query is answered by a binary search instead of a scan. The matcher still runs, so
            // a case-sensitive query still rejects what only matches case-insensitively.
            var pathPrefix = field == "path" && (mode == "prefix" || mode == "exact") ? needle : null;

            var index = FileIndex.For(_provider);
            // timedOut is set only when the wall-clock budget stopped the scan. Unlike a match cap, that
            // outcome depends on machine load rather than the query, so such a result must not be cached
            // for the long lifetime a complete one gets.
            var ids = ScanPaths(index, dirPrefix, hasExtFilter ? extensions : null, pathPrefix, field, matcher,
                stopwatch, cancellationToken, out var timedOut);
            var truncated = timedOut;

            // The ids come back in path order, so this is the sorted match list. No cap on its length: a
            // broad query returns every match and paging slices it. It holds references to the index's own
            // strings, so even a match on the whole build costs one array of references.
            var matches = new List<string>(ids.Length);
            foreach (var id in ids) matches.Add(index.PathAt(id));

            // Collapse the cooked variants of one asset (e.g. Foo.uasset + Foo.uexp + Foo.ubulk) into a
            // single representative entry, preferring the canonical primary file (.uasset/.umap) over
            // side files (.uexp/.ubulk/.uptnl).
            var orderedList = dedupe ? DedupeSorted(matches) : matches;
            var total = orderedList.Count;
            if (pageSize == 0) pageSize = Math.Max(total, 1);
            var totalPages = (int)Math.Ceiling(total / (double)pageSize);
            // The path is the whole result: the file name and the extension are both parts of it, and
            // repeating them made every entry three strings where one says the same thing.
            var paged = PageSlice.From(orderedList, page, pageSize)
                .Select(k => new { path = k })
                .ToList();

            var response = new
            {
                query = needle,
                mode,
                field,
                caseSensitive,
                extensions = hasExtFilter ? extensions : new List<string> { "(all)" },
                directory = dirPrefix?.TrimEnd('/'),
                dedupe,
                totalMatches = total,
                // True when the scan was stopped early (time budget / cancellation),
                // so there may be additional matches not represented here.
                truncated,
                totalPages,
                currentPage = page,
                pageSize,
                results = paged
            };
            var responseJson = JsonResponse.Serialize(response);
            if (!cancellationToken.IsCancellationRequested)
            {
                var pathCacheOptions = BuildCacheOptions(timedOut ? Min(PathResultCacheTtl, PartialResultCacheTtl) : PathResultCacheTtl);
                if (pathCacheOptions != null) _cache.Set(pathCacheKey, responseJson, pathCacheOptions);
            }

            return File(responseJson, JsonResponse.ContentType);
        }

        /// <summary>Paths one parallel scan task matches before it takes the next slice.</summary>
        private const int ScanChunkSize = 16_384;

        /// <summary>
        /// The ids (positions in <paramref name="index"/>) of the paths that pass the directory, prefix and
        /// extension filters and the matcher, in path order, matched on every core.
        /// </summary>
        /// <remarks>
        /// The directory and the prefix are contiguous ranges of the sorted index and each extension is a
        /// precomputed bucket, so the candidates are one range or a few bucket slices. They are cut into
        /// fixed slices that the cores take in turn; each slice keeps its hits in order, and concatenating
        /// the slices restores the order of the whole. The index is sorted by path, so ascending ids are
        /// the paths in order: several buckets are put back in order by sorting integers, not strings.
        /// </remarks>
        private static int[] ScanPaths(FileIndex index, string? dirPrefix, IReadOnlyList<string>? extensions,
            string? pathPrefix, string field, PathMatcher matcher, Stopwatch stopwatch,
            CancellationToken cancellationToken, out bool timedOut)
        {
            timedOut = false;

            var (start, end) = index.PrefixRange(dirPrefix);
            if (pathPrefix != null)
            {
                var (prefixStart, prefixEnd) = index.PrefixRange(pathPrefix);
                start = Math.Max(start, prefixStart);
                end = Math.Min(end, prefixEnd);
            }

            if (start >= end) return Array.Empty<int>();

            // The candidates: the index range itself (Bucket null, From/To are ids), or each extension
            // bucket's slice of it (From/To are positions in the bucket, which holds ascending ids).
            var segments = new List<(int[]? Bucket, int From, int To)>();
            if (extensions == null || extensions.Count == 0)
            {
                segments.Add((null, start, end));
            }
            else
            {
                foreach (var extension in extensions)
                {
                    var bucket = index.Bucket(extension);
                    var from = Array.BinarySearch(bucket, start);
                    if (from < 0) from = ~from;
                    var to = Array.BinarySearch(bucket, end);
                    if (to < 0) to = ~to;
                    if (from < to) segments.Add((bucket, from, to));
                }
            }

            var chunks = new List<(int[]? Bucket, int From, int To)>();
            foreach (var (bucket, from, to) in segments)
            {
                for (var c = from; c < to; c += ScanChunkSize)
                {
                    chunks.Add((bucket, c, Math.Min(to, c + ScanChunkSize)));
                }
            }

            var found = new int[chunks.Count][];
            var stop = 0;
            Parallel.For(0, chunks.Count, new ParallelOptions { MaxDegreeOfParallelism = ScanParallelism }, c =>
            {
                var (bucket, from, to) = chunks[c];
                List<int>? hits = null;
                for (var p = from; p < to; p++)
                {
                    // The budget is checked within a slice too, so one slow pattern cannot run on for a
                    // whole slice after the budget has gone.
                    if (((p - from) & 1023) == 0)
                    {
                        if (Volatile.Read(ref stop) != 0) break;
                        if (cancellationToken.IsCancellationRequested || stopwatch.Elapsed > ScanTimeBudget)
                        {
                            Volatile.Write(ref stop, 1);
                            break;
                        }
                    }

                    var i = bucket == null ? p : bucket[p];
                    var matched = field switch
                    {
                        "name" => matcher(index.NameAt(i)),
                        "stem" => matcher(index.StemAt(i)),
                        _ => matcher(index.PathAt(i))
                    };

                    if (matched) (hits ??= new List<int>()).Add(i);
                }

                found[c] = hits?.ToArray() ?? Array.Empty<int>();
            });

            timedOut = Volatile.Read(ref stop) != 0;

            var total = 0;
            foreach (var hits in found) total += hits.Length;
            var ids = new int[total];
            var at = 0;
            foreach (var hits in found)
            {
                hits.CopyTo(ids, at);
                at += hits.Length;
            }

            if (segments.Count > 1) Array.Sort(ids);
            return ids;
        }

        /// <summary>
        /// Collapses the cooked variants of one asset into a single representative entry, preferring the
        /// canonical primary file (.uasset/.umap) over the side files (.uexp/.ubulk/.uptnl).
        /// </summary>
        /// <remarks>
        /// <paramref name="sorted"/> must be sorted case-insensitively. Every variant of an asset then
        /// sits in the contiguous run of paths that start with "&lt;base&gt;.", so one walk over the list
        /// replaces grouping it: a query matching the whole build costs one more list of references
        /// instead of a key string, a grouping node and two LINQ orderings per match — the difference
        /// between a few hundred megabytes and an out-of-memory abort.
        /// </remarks>
        private static List<string> DedupeSorted(List<string> sorted)
        {
            var result = new List<string>(sorted.Count);
            var i = 0;
            while (i < sorted.Count)
            {
                var path = sorted[i];
                var baseLength = CookedBaseLength(path);
                if (baseLength == path.Length)
                {
                    // Not a cooked file, so it represents itself.
                    result.Add(path);
                    i++;
                    continue;
                }

                var blockStart = result.Count;
                var best = path;
                var bestRank = CookedRank(path, baseLength);
                var j = i + 1;
                for (; j < sorted.Count; j++)
                {
                    var candidate = sorted[j];

                    // The sort puts everything sharing this base inside the "<base>." run, so the first
                    // path that leaves the run ends the block.
                    if (candidate.Length <= baseLength || candidate[baseLength] != '.' ||
                        !candidate.AsSpan(0, baseLength).Equals(path.AsSpan(0, baseLength), StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (CookedBaseLength(candidate) != baseLength)
                    {
                        // Same stem but an extension that is not a cooked one (.ucas sorts between
                        // .ubulk and .uexp, for one): its own group, kept as it is.
                        result.Add(candidate);
                        continue;
                    }

                    var rank = CookedRank(candidate, baseLength);
                    if (rank < bestRank || (rank == bestRank && candidate.Length < best.Length))
                    {
                        best = candidate;
                        bestRank = rank;
                    }
                }

                result.Add(best);
                if (result.Count - blockStart > 1)
                {
                    // A block that also yielded non-cooked paths appended them before its representative.
                    result.Sort(blockStart, result.Count - blockStart, StringComparer.OrdinalIgnoreCase);
                }

                i = j;
            }

            return result;
        }

        /// <summary>
        /// The length of <paramref name="path"/> without its cooked extension, or its full length when the
        /// extension is not one of <see cref="CookedExtensions"/>. Allocates nothing.
        /// </summary>
        private static int CookedBaseLength(string path)
        {
            var slash = path.LastIndexOf('/');
            var dot = path.LastIndexOf('.');
            if (dot <= slash) return path.Length;

            var ext = path.AsSpan(dot);
            foreach (var cooked in CookedExtensions)
            {
                if (ext.Equals(cooked, StringComparison.OrdinalIgnoreCase)) return dot;
            }

            return path.Length;
        }

        /// <summary>
        /// <see cref="CanonicalRank"/> for a path whose cooked extension starts at
        /// <paramref name="baseLength"/>: 0 for the primary file, 1 for a side file. Allocates nothing.
        /// </summary>
        private static int CookedRank(string path, int baseLength)
        {
            var ext = path.AsSpan(baseLength);
            return ext.Equals(".uasset", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".umap", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        }

        // CONTENT_CACHE_MB: decompressed-bytes cache budget in MB. 0 disables it, a positive value sets
        // the limit, "unlimited" restores the old behaviour. The default is a quarter of the memory the
        // GC may use: an unbounded cache filled by a whole-game scan grew past a 16 GB heap.
        private static long ResolveCacheBudget()
        {
            var v = Environment.GetEnvironmentVariable("CONTENT_CACHE_MB")?.Trim();
            if (string.Equals(v, "unlimited", StringComparison.OrdinalIgnoreCase)) return long.MaxValue;
            if (!string.IsNullOrEmpty(v) && long.TryParse(v, out var mb) && mb >= 0)
            {
                return mb * 1024L * 1024L;
            }
            return HeapFraction(4);
        }

        // ASSET_JSON_CACHE_MB: budget for serialized exports kept between content searches. 0 disables
        // it; the default is a tenth of the memory the GC may use.
        private static long ResolveAssetJsonCacheBudget()
        {
            var v = Environment.GetEnvironmentVariable("ASSET_JSON_CACHE_MB")?.Trim();
            if (!string.IsNullOrEmpty(v) && long.TryParse(v, out var mb) && mb >= 0)
            {
                return mb * 1024L * 1024L;
            }
            return HeapFraction(10);
        }

        // SEARCH_SNIPPET_RESULTS: how many matches of a content search get snippets (default 200).
        // Snippets need each asset parsed, so this bounds the memory and time of a broad query.
        private static int ResolveSnippetResultLimit()
        {
            var v = Environment.GetEnvironmentVariable("SEARCH_SNIPPET_RESULTS")?.Trim();
            if (!string.IsNullOrEmpty(v) && int.TryParse(v, out var n) && n >= 0) return n;
            return 200;
        }

        /// <summary>1/<paramref name="divisor"/> of the memory available to the GC (honours container and GCHeapHardLimit settings).</summary>
        private static long HeapFraction(int divisor)
        {
            var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (available <= 0) available = 8L * 1024 * 1024 * 1024;
            return available / divisor;
        }

        // SEARCH_CONTENT_CACHE_MINUTES / SEARCH_PATH_CACHE_MINUTES / SEARCH_CACHE_MAX_MINUTES: how long a
        // search response stays cached, in minutes. 0 disables caching for that kind of search.
        private static TimeSpan ResolveCacheTtl(string variable, int defaultMinutes = DefaultCacheMinutes)
        {
            var v = Environment.GetEnvironmentVariable(variable)?.Trim();
            if (!string.IsNullOrEmpty(v) && int.TryParse(v, out var minutes) && minutes >= 0)
            {
                return TimeSpan.FromMinutes(minutes);
            }
            return TimeSpan.FromMinutes(defaultMinutes);
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        /// <summary>
        /// Cache options for a search response: a long sliding lifetime so a repeated query keeps
        /// hitting the cache, bounded by an absolute lifetime so it cannot be pinned indefinitely.
        /// Returns null when caching is turned off for this kind of search.
        /// </summary>
        private static MemoryCacheEntryOptions? BuildCacheOptions(TimeSpan ttl)
        {
            if (ttl <= TimeSpan.Zero) return null;

            var options = new MemoryCacheEntryOptions { SlidingExpiration = ttl };
            if (ResultCacheMaxLifetime > TimeSpan.Zero && ResultCacheMaxLifetime > ttl)
            {
                options.AbsoluteExpirationRelativeToNow = ResultCacheMaxLifetime;
            }
            return options;
        }

        // SEARCH_THREADS: content-scan parallelism (default = logical CPU count).
        private static int ResolveParallelism()
        {
            var v = Environment.GetEnvironmentVariable("SEARCH_THREADS")?.Trim();
            if (!string.IsNullOrEmpty(v) && int.TryParse(v, out var t) && t > 0) return t;
            return Math.Max(1, Environment.ProcessorCount);
        }

        /// <summary>
        /// Returns the file's decompressed bytes, serving from (and populating) the shared cache so a
        /// later scan over the same file avoids re-reading/decompressing it.
        /// </summary>
        private byte[]? GetFileBytes(string path)
        {
            EnsureBytesCacheVersion();
            var cacheKey = $"{_scope}{path}";
            if (_contentCacheUsable && BytesCache.TryGetValue(cacheKey, out var hit)) return hit;

            // The paths handed here come from the index, so resolve the file there: the provider's own
            // path overload sorts its whole archive list up to three times per call, which a parallel
            // scan over thousands of files feels immediately.
            if (!FileIndex.For(_provider).TryGetFile(path, out var gameFile)) return null;
            if (!_provider.TrySaveAsset(gameFile, out var bytes) || bytes == null) return null;

            var canCache = _contentCacheUsable && MemoryGuard.CanGrow &&
                           (ContentCacheUnbounded ||
                            (Interlocked.Read(ref _bytesCacheUsed) <= long.MaxValue - bytes.Length &&
                             Interlocked.Read(ref _bytesCacheUsed) + bytes.Length <= ContentCacheBudget));
            if (canCache)
            {
                if (BytesCache.TryAdd(cacheKey, bytes)) Interlocked.Add(ref _bytesCacheUsed, bytes.Length);
            }
            return bytes;
        }

        /// <summary>Bytes held by the caches <see cref="ClearCaches"/> drops.</summary>
        public static long CachedBytes
            => Interlocked.Read(ref _bytesCacheUsed) + Interlocked.Read(ref _assetJsonCacheUsed);

        /// <summary>
        /// Drops every cached byte blob and serialized export. Called when the provider is rebuilt for a
        /// new build: the cached content belongs to the previous build's containers.
        /// </summary>
        public static void ClearCaches()
        {
            lock (BytesCache)
            {
                BytesCache.Clear();
                AssetJsonCache.Clear();
                Interlocked.Exchange(ref _bytesCacheUsed, 0);
                Interlocked.Exchange(ref _assetJsonCacheUsed, 0);
                Volatile.Write(ref _bytesCacheFileCount, -1);
            }
        }

        private void EnsureBytesCacheVersion()
        {
            if (!_contentCacheUsable) return;

            var fileCount = _provider.Files.Count;
            if (Volatile.Read(ref _bytesCacheFileCount) == fileCount) return;

            lock (BytesCache)
            {
                if (_bytesCacheFileCount == fileCount) return;
                BytesCache.Clear();
                AssetJsonCache.Clear();
                Interlocked.Exchange(ref _bytesCacheUsed, 0);
                Interlocked.Exchange(ref _assetJsonCacheUsed, 0);
                Volatile.Write(ref _bytesCacheFileCount, fileCount);
                _logger.LogInformation("Search byte cache reset for mounted file count {FileCount}", fileCount);
            }
        }

    }
}
