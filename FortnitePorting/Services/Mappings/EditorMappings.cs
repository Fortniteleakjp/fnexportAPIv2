using CUE4Parse.FileProvider;
using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;

namespace FortnitePorting.Services.Mappings;

/// <summary>
/// Loads the mapping with the editor-only properties of a build (<c>mappings/editor/&lt;build&gt;_zs.usmap</c>, made by
/// <see cref="WineMappingGenerator"/>) into a provider's <c>EditorMappingsContainer</c>. CUE4Parse reads the save realms
/// serialized without <c>PKG_FilterEditorOnly</c> (UEFN optional segments) with it and everything else with the game
/// mapping, so the game mapping and the public mapping list stay as they are. Without the file the container is
/// cleared and those realms are read with the game mapping, as before. MAPPINGS_GENERATOR_EDITOR=false turns it off.
/// </summary>
public static class EditorMappings
{
    private sealed record Loaded(long Length, DateTime ModifiedUtc, ITypeMappingsProvider Container)
    {
        public DateTime LastUsedUtc { get; set; }
    }

    // Shared by the providers of one build (the live one, a mounted previous build of the same name, ...).
    private static readonly Dictionary<string, Loaded> Cache = new(StringComparer.Ordinal);
    private const int MaxCached = 3;

    /// <summary>Puts the editor mapping of <paramref name="gameBuild"/> into <paramref name="provider"/>, or clears it
    /// when there is none. Clears the parsed-asset caches when it changes.</summary>
    public static void Apply(IFileProvider provider, string rootDir, string? gameBuild)
    {
        ITypeMappingsProvider? container = null;
        string? path = null;
        try
        {
            if (WineMappingGenerator.EditorEnabled && !string.IsNullOrWhiteSpace(gameBuild)
                && WineMappingGenerator.EditorMappingPath(string.IsNullOrEmpty(rootDir) ? AppPaths.ProjectRoot : rootDir, gameBuild) is { } p
                && File.Exists(p))
            {
                path = p;
                container = Load(p);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ Failed to load the editor mapping {path}: {ex.Message}");
            container = null;
        }

        if (ReferenceEquals(provider.EditorMappingsContainer, container)) return;
        var had = provider.EditorMappingsContainer != null;
        provider.EditorMappingsContainer = container;
        CacheRegistry.ClearAll();
        if (container != null) Console.WriteLine($"✓ Loaded the editor mapping: {path}");
        else if (had) Console.WriteLine($"Editor mapping cleared ({gameBuild} has none)");
    }

    private static ITypeMappingsProvider Load(string path)
    {
        var file = new FileInfo(path);
        lock (Cache)
        {
            if (Cache.TryGetValue(file.FullName, out var hit) && hit.Length == file.Length && hit.ModifiedUtc == file.LastWriteTimeUtc)
            {
                hit.LastUsedUtc = DateTime.UtcNow;
                return hit.Container;
            }

            var loaded = new Loaded(file.Length, file.LastWriteTimeUtc, new FileUsmapTypeMappingsProvider(file.FullName))
            {
                LastUsedUtc = DateTime.UtcNow
            };
            Cache[file.FullName] = loaded;
            foreach (var stale in Cache.OrderByDescending(e => e.Value.LastUsedUtc).Skip(MaxCached).Select(e => e.Key).ToList())
                Cache.Remove(stale);
            return loaded.Container;
        }
    }
}
