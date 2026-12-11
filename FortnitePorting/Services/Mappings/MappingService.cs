using System.Text.Json;
using System.Text.RegularExpressions;
using FortnitePorting.Models;

namespace FortnitePorting.Services;

/// <summary>
/// Service that downloads and manages mapping files
/// </summary>
public static class MappingService
{
    /// <summary>
    /// Downloads or verifies the mapping file. When <paramref name="forceDownload"/> is false and the
    /// latest mapping is already present locally, the download is skipped (used by the per-build
    /// retry loop so it doesn't re-download the same file every poll).
    /// </summary>
    /// <param name="gameBuild">
    /// The build the mapping is for. When the API has not published that build's mapping yet, a mapping
    /// already stored for it (dumped, generated or imported) is returned instead of the API's older one.
    /// </param>
    public static string EnsureMappingFile(string rootDir, bool forceDownload = true, string? gameBuild = null)
    {
        var mappingsDir = Path.Combine(rootDir, "mappings");
        Directory.CreateDirectory(mappingsDir);

        // A mapping already stored for this exact build (generated here from the UEFN DLLs, imported, or
        // downloaded earlier) wins over asking anyone: the APIs may still serve another build's mapping.
        var own = FindStoredMapping(mappingsDir, gameBuild);
        if (own != null)
        {
            Console.WriteLine($"Using the stored mapping for {gameBuild}: {Path.GetFileName(own)}");
            return own;
        }

        // External mapping APIs are not used. Until the mapping generated here from the build's UEFN DLLs
        // (WineMappingGenerator) is ready, the newest stored mapping stands in; the provider switches over
        // when the generated one is written.
        var newest = new DirectoryInfo(mappingsDir).GetFiles("*.usmap")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
        if (newest != null)
        {
            Console.WriteLine($"No mapping for {gameBuild} yet; using the newest stored one ({Path.GetFileName(newest)}) until it is generated.");
            return newest;
        }

        throw new Exception("No stored mapping exists yet; it is generated from the UEFN build in the background.");
    }

    /// <summary>
    /// The build name as a file name: "++Fortnite+Release-42.00-CL-56878558-Windows" stays as it is (characters
    /// a file name cannot hold become '_'). The name mappings are stored under, as other mapping APIs do.
    /// </summary>
    public static string? FullBuildName(string? build)
    {
        if (string.IsNullOrWhiteSpace(build)) return null;
        var name = build.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }
        return name;
    }

    /// <summary>
    /// Reduces "++Fortnite+Release-42.00-CL-56878558-Windows" to "FortniteGame_42_00", the name this API
    /// gives the mappings it dumps for a build.
    /// </summary>
    public static string? ShortBuildName(string? build)
    {
        if (string.IsNullOrWhiteSpace(build)) return null;

        var parts = build.Split('-');
        var version = (parts.Length > 2 ? parts[1] : build).Trim().Replace('.', '_');
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            version = version.Replace(invalid, '_');
        }

        return string.IsNullOrWhiteSpace(version) ? null : $"FortniteGame_{version}";
    }

    /// <summary>
    /// True when a mapping file is named after <paramref name="build"/>: the API's own naming
    /// ("++Fortnite+Release-42.30-CL-58557680[-Windows]_zs.usmap", matched on the changelist so the
    /// platform suffix may be missing), or the one this API uses for dumps ("FortniteGame_42_30_*.usmap").
    /// Dump names only carry the version, so a hotfix build with a new changelist accepts them too.
    /// </summary>
    public static bool BelongsToBuild(string? fileName, string? build)
    {
        if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(build)) return false;

        var clEnd = Regex.Match(build, @"-CL-\d+");
        var core = clEnd.Success ? build[..(clEnd.Index + clEnd.Length)] : build;
        if (StartsWithToken(fileName, core)) return true;

        var shortName = ShortBuildName(build);
        return shortName != null && StartsWithToken(fileName, shortName);
    }

    /// <summary>The newest mapping in <paramref name="mappingsDir"/> named after <paramref name="build"/>, or null.</summary>
    public static string? FindStoredMapping(string mappingsDir, string? build)
    {
        if (string.IsNullOrEmpty(build) || !Directory.Exists(mappingsDir)) return null;

        return new DirectoryInfo(mappingsDir).GetFiles("*.usmap")
            .Where(f => BelongsToBuild(f.Name, build))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    /// <summary>Prefix match that refuses to stop inside a number ("42_3" must not match "42_30").</summary>
    private static bool StartsWithToken(string value, string prefix)
        => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
           && (value.Length == prefix.Length || !char.IsDigit(value[prefix.Length]));
}
