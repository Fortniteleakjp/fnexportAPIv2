using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CUE4Parse.MappingsProvider.Usmap;

namespace FortnitePorting.Services.Mappings;

/// <summary>
/// What the mapping list reports about a stored .usmap: its SHA-1, compression and how many enums and
/// structs it holds. Reading those means parsing the whole file, so the result is kept per file and only
/// recomputed when the file's size or write time changes.
/// </summary>
public static partial class MappingInfo
{
    public sealed record Details(string Hash, string? Compression, int? Enums, int? Structs);

    private sealed record Entry(long Length, DateTime WrittenUtc, Lazy<Details> Details);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.Ordinal);

    public static Details Get(FileInfo file)
    {
        var entry = Cache.AddOrUpdate(file.Name,
            _ => NewEntry(file),
            (_, old) => old.Length == file.Length && old.WrittenUtc == file.LastWriteTimeUtc ? old : NewEntry(file));
        try { return entry.Details.Value; }
        catch
        {
            Cache.TryRemove(new KeyValuePair<string, Entry>(file.Name, entry)); // try again next time
            throw;
        }
    }

    private static Entry NewEntry(FileInfo file)
        => new(file.Length, file.LastWriteTimeUtc, new Lazy<Details>(() => Read(file.FullName), LazyThreadSafetyMode.ExecutionAndPublication));

    private static Details Read(string path)
    {
        var data = File.ReadAllBytes(path);
        var hash = Convert.ToHexStringLower(SHA1.HashData(data));
        try
        {
            var parser = new UsmapParser(data, Path.GetFileName(path));
            return new Details(hash, CompressionName(parser.CompressionMethod), parser.Mappings?.Enums.Count, parser.Mappings?.Types.Count);
        }
        catch
        {
            return new Details(hash, CompressionFromName(Path.GetFileName(path)), null, null);
        }
    }

    private static string? CompressionName(EUsmapCompressionMethod method) => method switch
    {
        EUsmapCompressionMethod.None => "None",
        EUsmapCompressionMethod.Oodle => "Oodle",
        EUsmapCompressionMethod.Brotli => "Brotli",
        EUsmapCompressionMethod.ZStandard => "Zstandard",
        _ => null
    };

    private static string? CompressionFromName(string name)
    {
        var stem = Stem(name);
        return stem.Length < 3 ? null : stem[^3..].ToLowerInvariant() switch
        {
            "_zs" => "Zstandard",
            "_oo" => "Oodle",
            "_br" => "Brotli",
            _ => null
        };
    }

    private static string Stem(string name)
        => name.EndsWith(".usmap", StringComparison.OrdinalIgnoreCase) ? name[..^".usmap".Length] : name;

    /// <summary>The build the file is for: its name without the compression suffix and extension,
    /// e.g. <c>++Fortnite+Release-44.00-CL-61084164-Windows</c>.</summary>
    public static string Version(string name)
    {
        var stem = Stem(name);
        return CompressionSuffix().IsMatch(stem) ? stem[..^3] : stem; // _zs, _oo, _br
    }

    /// <summary>The platform in the build name (<c>...-CL-61084164-Windows</c>), or null.</summary>
    public static string? Platform(string name)
    {
        var m = PlatformPattern().Match(Version(name));
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Whether a file belongs to the version asked for: <c>44.00</c>, <c>CL-61084164</c>,
    /// <c>61084164</c> or the full build name.</summary>
    public static bool Matches(string name, string version)
    {
        var v = version.Trim();
        if (v.Length == 0) return false;
        var build = Version(name);
        if (build.Equals(v, StringComparison.OrdinalIgnoreCase)) return true;
        var release = ReleasePattern().Match(build);
        if (release.Success)
        {
            if (release.Groups[1].Value == v) return true;
            var cl = v.StartsWith("CL-", StringComparison.OrdinalIgnoreCase) ? v[3..] : v;
            if (release.Groups[2].Value == cl) return true;
        }
        // FModel-style names: FortniteGame_44_00
        var short_ = ShortPattern().Match(build);
        return short_.Success && $"{short_.Groups[1].Value}.{short_.Groups[2].Value}" == v;
    }

    [GeneratedRegex("_(zs|oo|br)$", RegexOptions.IgnoreCase)]
    private static partial Regex CompressionSuffix();

    [GeneratedRegex(@"-CL-\d+-([A-Za-z0-9]+)$")]
    private static partial Regex PlatformPattern();

    [GeneratedRegex(@"Release-(\d+\.\d+)-CL-(\d+)")]
    private static partial Regex ReleasePattern();

    [GeneratedRegex(@"^FortniteGame_(\d+)_(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortPattern();
}
