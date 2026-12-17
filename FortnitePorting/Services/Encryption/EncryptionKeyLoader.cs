using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Objects.Core.Misc;
using FortnitePorting.Models;
using Newtonsoft.Json;

namespace FortnitePorting.Services;

/// <summary>
/// Loads the AES keys before the archives are mounted.
/// <para>
/// Main key, in this order — each candidate is proven by decrypting an archive that needs it
/// (<see cref="AesKeyPicker"/>), so a stale or wrong key is never applied:
///   1. aes.json — the key that worked last time (no network).
///   2. The Unreal Editor for Fortnite build (manifest from fljpapi, files from Epic's CDN): its Common DLL
///      carries the same pak key, found by a static scan (<see cref="UefnAesExtractor"/>).
/// External key lists are never used: every key comes from our own sources.
/// Dynamic (per-pak) keys come from Epic's keychain via fljpapi (<see cref="KeychainService"/>); the
/// AesKeyMonitorService keeps adding them afterwards.
/// </para>
/// </summary>
public static class EncryptionKeyLoader
{
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly FGuid MainGuid = new(0, 0, 0, 0);
    private const string CommonDll = "UnrealEditorFortnite-Common-Win64-Shipping.dll";

    private static string GetAesFilePath(string rootDir)
    {
        if (string.IsNullOrEmpty(rootDir))
        {
            rootDir = AppPaths.ProjectRoot;
        }
        return Path.Combine(rootDir, "aes.json");
    }

    public static async Task LoadEncryptionKeysAsync(DefaultFileProvider provider, string rootDir, string? gameBuild = null)
    {
        if (string.IsNullOrEmpty(rootDir)) rootDir = AppPaths.ProjectRoot;
        var stepWatch = System.Diagnostics.Stopwatch.StartNew();

        // The build's own mapping is generated from the same UEFN build, so it starts now, beside the key
        // extraction (they share the Common DLL download), instead of after the archives are mounted.
        Mappings.WineMappingGenerator.EnsureAsync(provider, rootDir, gameBuild);
        var aesFilePath = GetAesFilePath(rootDir);
        var saved = ReadSaved(aesFilePath);
        var needsMain = provider.RequiredKeys.Contains(MainGuid);

        string? mainKey = null;
        var source = "";

        // 1. The key that worked last time.
        if (!string.IsNullOrEmpty(saved?.MainKey) && (!needsMain || AesKeyPicker.Validate(provider, MainGuid, saved.MainKey)))
        {
            mainKey = saved.MainKey;
            source = "aes.json";
        }

        // 2. Our own extraction from the UEFN build's Common DLL. Third-party key lists are not used.
        if (mainKey == null)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Console.WriteLine("Extracting the main AES key from the UEFN build (manifest via fljpapi, files from Epic)...");
                // The previous UEFN would only give the previous key: wait for this update's (usually out in
                // the same minute; the prefetch started at boot is normally already downloading its DLL).
                if (!await UefnAesExtractor.WaitForUefnAsync(rootDir, gameBuild, msg => Console.WriteLine($"  {msg}")))
                    Console.WriteLine($"  No UEFN of {gameBuild} yet; trying the live one");
                var dl = await UefnAesExtractor.DownloadAsync(rootDir, _httpClient, CommonDll, msg => Console.WriteLine($"  {msg}"), false, default, gameBuild);
                var fetched = started.Elapsed.TotalSeconds;
                var candidates = AesImmediateScanner.OrderCandidates(null, null, AesImmediateScanner.FindInFile(dl.LocalPath));
                var scanned = started.Elapsed.TotalSeconds;
                var pick = AesKeyPicker.Pick(provider, MainGuid, candidates);
                Console.WriteLine($"  UEFN extraction: DLL {(dl.Downloaded ? "downloaded" : "cached")} {fetched:F1}s, " +
                                  $"scan {scanned - fetched:F1}s ({candidates.Count} candidates), verify {started.Elapsed.TotalSeconds - scanned:F1}s");
                if (pick.Key != null && (pick.Validated || !needsMain))
                {
                    mainKey = pick.Key;
                    source = $"UEFN {dl.Build}";
                }
                else
                {
                    Console.WriteLine($"✗ UEFN: {pick.Reason}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"✗ UEFN extraction failed: {ex.Message}");
            }
        }

        // An unverifiable saved key beats nothing at all.
        if (mainKey == null && !string.IsNullOrEmpty(saved?.MainKey))
        {
            mainKey = saved.MainKey;
            source = "aes.json (unverified)";
        }

        if (mainKey == null)
        {
            Console.WriteLine("✗ Error: Could not obtain a valid AES key.");
            throw new Exception("Could not obtain the main AES key (aes.json and the UEFN extraction both failed)");
        }

        var loaded = 0;
        try
        {
            provider.SubmitKey(MainGuid, new FAesKey(mainKey));
            loaded++;
            Console.WriteLine($"✓ Main AES key from {source}");
            // Only the call that checks the key against the archives counts (the first one, before they are
            // registered, takes aes.json as it is).
            if (needsMain) UpdateTiming.Mark("main-key", gameBuild, $"from {source}, {stepWatch.Elapsed.TotalSeconds:F1}s in this step");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error registering the main key: {ex.Message}");
        }

        // Dynamic keys: Epic's keychain first, then what was saved or came with a third-party list.
        var dynamicKeys = new Dictionary<string, DynamicKey>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (guid, entry) in await KeychainService.FetchAsync())
            {
                if (!string.IsNullOrWhiteSpace(entry.Aes))
                {
                    dynamicKeys[NormalizeGuid(guid)] = new DynamicKey { Guid = guid, Key = entry.Aes, Name = entry.Item };
                }
            }
            Console.WriteLine($"✓ Keychain: {dynamicKeys.Count} key(s)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ Keychain unavailable ({ex.Message}); using saved dynamic keys.");
        }
        foreach (var k in (saved?.DynamicKeys ?? new()))
        {
            if (!string.IsNullOrEmpty(k.Guid) && !string.IsNullOrEmpty(k.Key)) dynamicKeys.TryAdd(NormalizeGuid(k.Guid), k);
        }

        foreach (var k in dynamicKeys.Values)
        {
            try
            {
                provider.SubmitKey(ParseGuid(k.Guid), new FAesKey(k.Key));
                loaded++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Key registration error ({k.Name}): {ex.Message}");
            }
        }
        Console.WriteLine($"✓ Registered encryption keys with the provider: {loaded} key(s)");

        // Remember what worked, so the next start needs no network for the main key — but never let an
        // older build (a historical one being mounted) overwrite the live build's keys.
        var buildFile = aesFilePath + ".build";
        var savedBuild = File.Exists(buildFile) ? (await File.ReadAllTextAsync(buildFile)).Trim() : null;
        if (!string.IsNullOrEmpty(gameBuild) && !string.IsNullOrEmpty(savedBuild)
            && Version.TryParse(UefnAesExtractor.VersionOf(gameBuild), out var mine)
            && Version.TryParse(UefnAesExtractor.VersionOf(savedBuild), out var theirs) && mine < theirs)
        {
            Console.WriteLine($"Not saving aes.json: {gameBuild} is older than {savedBuild}");
            return;
        }
        try
        {
            if (!string.IsNullOrEmpty(gameBuild)) await File.WriteAllTextAsync(buildFile, gameBuild);
            var record = new FortniteApiAesResponse
            {
                Version = saved?.MainKey == mainKey && !string.IsNullOrEmpty(saved?.Version) ? saved!.Version : source,
                MainKey = mainKey,
                DynamicKeys = dynamicKeys.Values.ToList()
            };
            await File.WriteAllTextAsync(aesFilePath, JsonConvert.SerializeObject(record, Formatting.Indented));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ Failed to save aes.json: {ex.Message}");
        }
    }

    private static FortniteApiAesResponse? ReadSaved(string path)
    {
        try
        {
            return File.Exists(path) ? JsonConvert.DeserializeObject<FortniteApiAesResponse>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeGuid(string guid) => guid.Replace("-", "").Trim().ToUpperInvariant();

    private static FGuid ParseGuid(string text)
    {
        var hex = NormalizeGuid(text);
        if (hex.Trim('0').Length == 0) return MainGuid;
        if (hex.Length == 32)
        {
            return new FGuid(
                Convert.ToUInt32(hex[..8], 16), Convert.ToUInt32(hex[8..16], 16),
                Convert.ToUInt32(hex[16..24], 16), Convert.ToUInt32(hex[24..], 16));
        }
        return new FGuid(text);
    }
}
