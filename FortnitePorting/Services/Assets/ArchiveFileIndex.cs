using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.VirtualFileSystem;

namespace FortnitePorting.Services;

public static class ArchiveFileIndex
{
    private sealed class Snapshot
    {
        public string[] Paths = [];
        public int FileCount = -1;
    }

    private static readonly ConditionalWeakTable<object, Snapshot> Snapshots = new();

    // Merged indexes for a set of archives, keyed by the identity and file count of every archive in the
    // set. Merging every mounted archive means de-duplicating and sorting millions of paths, which used to
    // happen on every request; now it happens once per distinct mount state.
    private const int MaxSets = 16;
    private static readonly ConcurrentDictionary<string, Lazy<string[]>> Merged = new(StringComparer.Ordinal);

    // Derived per-set data (directory listings, lookup tables) built from a set of archives. Keyed like
    // Merged plus a caller-chosen name, and cleared together with it.
    private static readonly ConcurrentDictionary<string, Lazy<object>> Derived = new(StringComparer.Ordinal);

    public static IReadOnlyList<string> For(IReadOnlyDictionary<string, GameFile> files)
    {
        var snapshot = Snapshots.GetOrCreateValue(files);
        lock (snapshot)
        {
            if (snapshot.FileCount != files.Count)
            {
                snapshot.Paths = files.Keys.Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
                snapshot.FileCount = files.Count;
            }
            return snapshot.Paths;
        }
    }

    public static IReadOnlyList<string> For(IEnumerable<IAesVfsReader> readers)
    {
        var archives = readers as IAesVfsReader[] ?? readers.ToArray();
        if (archives.Length == 1) return For(archives[0].Files);

        var key = SetKey(archives);
        var lazy = Merged.GetOrAdd(key, _ =>
        {
            TrimIfFull(Merged, MaxSets);
            return new Lazy<string[]>(() => Merge(archives), LazyThreadSafetyMode.ExecutionAndPublication);
        });
        try
        {
            return lazy.Value;
        }
        catch
        {
            Merged.TryRemove(new KeyValuePair<string, Lazy<string[]>>(key, lazy));
            throw;
        }
    }

    /// <summary>
    /// Returns a value computed once per archive set and <paramref name="name"/> (for example a filtered
    /// directory listing). Concurrent callers share one computation.
    /// </summary>
    public static T Cached<T>(IEnumerable<IAesVfsReader> readers, string name, Func<IAesVfsReader[], T> factory)
        where T : class
    {
        var archives = readers as IAesVfsReader[] ?? readers.ToArray();
        var key = name + "\n" + SetKey(archives);
        var lazy = Derived.GetOrAdd(key, _ =>
        {
            TrimIfFull(Derived, MaxSets * 8);
            return new Lazy<object>(() => factory(archives), LazyThreadSafetyMode.ExecutionAndPublication);
        });
        try
        {
            return (T)lazy.Value;
        }
        catch
        {
            Derived.TryRemove(new KeyValuePair<string, Lazy<object>>(key, lazy));
            throw;
        }
    }

    public static void Clear()
    {
        Snapshots.Clear();
        Merged.Clear();
        Derived.Clear();
    }

    private static string[] Merge(IAesVfsReader[] archives)
    {
        // Same result as Distinct + OrderBy over every archive (first spelling of a path wins), with one sort.
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reader in archives)
        {
            foreach (var path in For(reader.Files)) set.Add(path);
        }

        var merged = set.ToArray();
        Array.Sort(merged, StringComparer.OrdinalIgnoreCase);
        return merged;
    }

    /// <summary>
    /// Identifies a set of archives by object identity, name and file count (which changes when an
    /// archive is mounted with a newly submitted key), in the order given.
    /// </summary>
    private static string SetKey(IAesVfsReader[] archives)
    {
        var sb = new StringBuilder(archives.Length * 48);
        foreach (var reader in archives)
        {
            sb.Append(RuntimeHelpers.GetHashCode(reader).ToString("x"))
              .Append(':').Append(reader.Name)
              .Append(':').Append(reader.Files.Count)
              .Append('|');
        }
        return sb.ToString();
    }

    private static void TrimIfFull<TValue>(ConcurrentDictionary<string, TValue> map, int max)
    {
        // Mount states change rarely; when they pile up the old ones are simply dropped.
        if (map.Count >= max) map.Clear();
    }
}
