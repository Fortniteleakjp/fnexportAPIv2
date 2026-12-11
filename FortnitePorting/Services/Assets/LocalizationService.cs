using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Localization;

namespace FortnitePorting.Services;

/// <summary>
/// Loads and caches Fortnite .locres localization data and resolves FText keys to localized
/// strings. Shared by the export and cosmetics endpoints.
/// </summary>
public static class LocalizationService
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentDictionary<string, string>>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Drops the cached localization tables. Called when the provider is rebuilt for a new build, since
    /// the .locres files themselves are replaced by the update.
    /// </summary>
    public static void ClearCache()
    {
        Cache.Clear();
        LoadLocks.Clear();
    }

    // One load per table at a time. Loading a language parses hundreds of .locres files; without this,
    // requests that arrive while a table is still loading (or a client retrying after a timeout) each
    // start their own full load, multiplying the work and the memory.
    private static readonly ConcurrentDictionary<string, object> LoadLocks = new(StringComparer.OrdinalIgnoreCase);

    // Flattened copies of the tables for full scans (reverse lookups); built once per table.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Entry[]> Flattened = new();

    /// <summary>One localized string with the namespace and key it belongs to.</summary>
    public readonly record struct Entry(string Namespace, string Key, string Value);

    /// <summary>
    /// Returns every entry of a table loaded by <see cref="Load"/> as an array, built once per table, so
    /// that scans run over contiguous memory and can be split across cores.
    /// </summary>
    public static Entry[] Entries(ConcurrentDictionary<string, ConcurrentDictionary<string, string>> table) =>
        Flattened.GetValue(table, static t =>
        {
            var source = (ConcurrentDictionary<string, ConcurrentDictionary<string, string>>)t;
            var list = new List<Entry>();
            foreach (var ns in source)
            {
                foreach (var pair in ns.Value) list.Add(new Entry(ns.Key, pair.Key, pair.Value));
            }
            return list.ToArray();
        });

    /// <summary>
    /// Loads (and caches) the merged localization table for a language. When <paramref name="chunkNo"/>
    /// is supplied, only matching chunk locres files are used (with a language-only fallback).
    /// </summary>
    /// <param name="scope">
    /// Cache-key prefix identifying the build <paramref name="provider"/> serves. Empty for the live
    /// build; without it two builds could share an entry whenever their mount snapshots happen to match.
    /// </param>
    public static ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Load(
        IFileProvider provider, string lang, string? chunkNo = null, string scope = "")
    {
        var mountSnapshot = GetMountSnapshot(provider);
        var cacheKey = string.IsNullOrEmpty(chunkNo)
            ? $"{scope}{lang}::mount={mountSnapshot}"
            : $"{scope}{lang}::chunk{chunkNo}::mount={mountSnapshot}";
        if (Cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        lock (LoadLocks.GetOrAdd(cacheKey, _ => new object()))
        {
            // Another request may have finished the same table while this one waited.
            if (Cache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            return LoadUncached(provider, lang, chunkNo, scope, mountSnapshot, cacheKey);
        }
    }

    private static ConcurrentDictionary<string, ConcurrentDictionary<string, string>> LoadUncached(
        IFileProvider provider, string lang, string? chunkNo, string scope, string mountSnapshot, string cacheKey)
    {
        ConcurrentDictionary<string, ConcurrentDictionary<string, string>>? cached;
        if (Cache.TryGetValue(cacheKey, out cached))
        {
            return cached;
        }

        var result = new ConcurrentDictionary<string, ConcurrentDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        // The .locres files are their own bucket in the index — a few thousand paths — so picking the
        // ones for a language no longer walks every path in the build.
        var index = FileIndex.For(provider);
        var locresFiles = index.Bucket(".locres")
            .Select(index.PathAt)
            .Where(k =>
            {
                var normalized = k.Replace('\\', '/');
                var langMatch = IsLocresLangMatch(normalized, lang);
                if (!string.IsNullOrEmpty(chunkNo))
                {
                    var chunkMatch = normalized.Contains($"locchunk{chunkNo}", StringComparison.OrdinalIgnoreCase)
                                     || normalized.Contains($"chunk{chunkNo}", StringComparison.OrdinalIgnoreCase);
                    return langMatch && chunkMatch;
                }
                return langMatch;
            })
            .ToList();

        if (locresFiles.Count == 0 && !string.IsNullOrEmpty(chunkNo))
        {
            // Fallback: nothing for the chunk -> match by language only.
            locresFiles = index.Bucket(".locres")
                .Select(index.PathAt)
                .Where(k => IsLocresLangMatch(k.Replace('\\', '/'), lang))
                .ToList();
            // Same key as a language-only load, including the build scope (it used to be left out, so an
            // older build's fallback could be served the live build's table).
            cacheKey = $"{scope}{lang}::mount={mountSnapshot}";
            if (Cache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }
        }

        if (locresFiles.Count == 0)
        {
            Cache[cacheKey] = result;
            return result;
        }

        Parallel.ForEach(locresFiles, path =>
        {
            if (provider.TryCreateReader(path, out var reader))
            {
                try
                {
                    var locres = new FTextLocalizationResource(reader);
                    foreach (var ns in locres.Entries)
                    {
                        // FTextKey does not override ToString(); Str is the namespace itself.
                        var nsKey = ns.Key?.Str ?? string.Empty;
                        var nsDict = result.GetOrAdd(nsKey, _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                        foreach (var val in ns.Value)
                        {
                            nsDict[val.Key.Str] = val.Value.LocalizedString;
                        }
                    }
                }
                catch
                {
                    // Ignore individual locres parse failures.
                }
            }
        });

        Cache[cacheKey] = result;
        return result;
    }

    /// <summary>
    /// Lists the language codes that the mounted build ships .locres files for. The code is the
    /// directory the .locres sits in (Localization/Game/ja/Game.locres -> ja).
    /// </summary>
    public static List<string> GetAvailableLanguages(IFileProvider provider)
    {
        var index = FileIndex.For(provider);
        return index.Bucket(".locres")
            .Select(index.PathAt)
            .Select(k =>
            {
                var parts = k.Replace('\\', '/').Split('/');
                return parts.Length >= 2 ? parts[^2] : null;
            })
            .OfType<string>()
            // Guard against a stray file sitting outside a language directory.
            .Where(l => l.Length < 10 && !l.Contains('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Resolves an FText (namespace, key) to its localized string. Tries the namespace first,
    /// then searches across all namespaces; tolerant of case and surrounding whitespace.
    /// </summary>
    public static bool TryGetLocalizedString(
        ConcurrentDictionary<string, ConcurrentDictionary<string, string>> locData,
        string ns, string key, out string localized)
    {
        if (locData.TryGetValue(ns ?? string.Empty, out var nsDict) && TryFromDict(nsDict, key, out localized))
        {
            return true;
        }

        foreach (var dict in locData.Values)
        {
            if (TryFromDict(dict, key, out localized))
            {
                return true;
            }
        }

        localized = string.Empty;
        return false;
    }

    private static bool TryFromDict(ConcurrentDictionary<string, string> dict, string key, out string localized)
    {
        if (dict.TryGetValue(key, out localized!)) return true;
        if (dict.TryGetValue(key.ToUpperInvariant(), out localized!)) return true;
        if (dict.TryGetValue(key.ToLowerInvariant(), out localized!)) return true;
        if (dict.TryGetValue(key.Trim(), out localized!)) return true;
        localized = string.Empty;
        return false;
    }

    private static bool IsLocresLangMatch(string normalizedPath, string lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return false;

        var candidate = lang.Replace('_', '-').Trim();
        foreach (var segment in normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
            if (segment.StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase) ||
                segment.StartsWith(candidate + "_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return normalizedPath.Contains($".{candidate}.locres", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.Contains($"_{candidate}.locres", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetMountSnapshot(IFileProvider provider)
    {
        if (provider is AbstractVfsFileProvider vfs)
        {
            return $"vfs={vfs.MountedVfs.Count};files={provider.Files.Count}";
        }
        return $"files={provider.Files.Count}";
    }
}
