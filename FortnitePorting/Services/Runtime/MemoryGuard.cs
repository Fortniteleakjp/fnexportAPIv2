namespace FortnitePorting.Services;

/// <summary>
/// Keeps optional caches from crowding out requests. A cache with a fixed budget has no idea how much the
/// mounted builds take: with two builds mounted, a full search cache left the heap so close to its hard
/// limit that reading a 3 MB asset spent half a minute in the garbage collector and then failed. Caches
/// registered here stop growing at <see cref="GrowPercent"/> of the heap limit and are dropped at
/// <see cref="ReleasePercent"/>; losing one only costs re-reading the files.
/// </summary>
public static class MemoryGuard
{
    /// <summary>Optional caches take nothing new in above this share of the heap limit.</summary>
    public const int GrowPercent = 65;

    /// <summary>Optional caches are dropped above this share of the heap limit.</summary>
    public const int ReleasePercent = 75;

    private const long WorthReleasing = 64L * 1024 * 1024;
    private const int SampleMilliseconds = 250;

    private static readonly List<(string Name, Func<long> Used, Action Release)> Caches = new();
    private static readonly object ReleaseLock = new();
    private static Timer? _timer;
    private static long _sampledAt = long.MinValue / 2;
    private static int _sampledPercent;

    /// <summary>Whether an optional cache may take in more.</summary>
    public static bool CanGrow => UsedPercent < GrowPercent;

    /// <summary>Share of the heap limit in use, as of the last collection.</summary>
    public static int UsedPercent
    {
        get
        {
            // Asked once per scanned file, so the reading is reused for a moment.
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _sampledAt) >= SampleMilliseconds)
            {
                Volatile.Write(ref _sampledPercent, Percent(0));
                Interlocked.Exchange(ref _sampledAt, now);
            }

            return Volatile.Read(ref _sampledPercent);
        }
    }

    public static void Register(string name, Func<long> used, Action release)
    {
        lock (ReleaseLock)
        {
            Caches.Add((name, used, release));
        }
    }

    /// <summary>Starts the periodic check (called once at startup).</summary>
    public static void Start()
        => _timer ??= new Timer(_ => MakeRoom(0), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

    /// <summary>Drops the optional caches when <paramref name="bytes"/> more would put the heap over <see cref="ReleasePercent"/>.</summary>
    public static bool MakeRoom(long bytes) => Percent(bytes) >= ReleasePercent && Release();

    /// <summary>Drops the optional caches now. False when they held nothing worth dropping.</summary>
    public static bool Release()
    {
        lock (ReleaseLock)
        {
            long freed = 0;
            foreach (var (name, used, release) in Caches)
            {
                try
                {
                    var bytes = used();
                    if (bytes < WorthReleasing) continue;
                    release();
                    freed += bytes;
                    Console.WriteLine($"  Memory is short ({Percent(0)}% of the heap limit): dropped {name} ({bytes >> 20} MB)");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  ✗ Failed to drop '{name}': {ex.Message}");
                }
            }

            if (freed == 0) return false;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
            return true;
        }
    }

    private static int Percent(long extra)
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        if (info.TotalAvailableMemoryBytes <= 0) return 0;
        var used = info.HeapSizeBytes - info.FragmentedBytes + extra;
        return (int)(used * 100 / info.TotalAvailableMemoryBytes);
    }
}
