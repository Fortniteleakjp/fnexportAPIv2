using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.VirtualFileSystem;
using FortnitePorting.Models;
using FortnitePorting.Services;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;

namespace FortnitePorting.Controllers;

public partial class AesController
{
    [HttpGet("keys")]
    public async Task<IActionResult> GetPakKeys(CancellationToken cancellationToken)
    {
        if (_provider is not AbstractVfsFileProvider vfsProvider)
        {
            return StatusCode(500, new { message = "The configured file provider is not a VFS provider." });
        }

        IReadOnlyDictionary<string, KeychainEntry> keychain;
        try
        {
            keychain = await KeychainService.FetchAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499, new { message = "The request was cancelled." });
        }
        catch (Exception ex)
        {
            return StatusCode(502, new
            {
                message = "Failed to retrieve the live keychain API.",
                source = KeychainService.Url,
                error = ex.Message
            });
        }

        var archives = ArchiveCatalog.All(vfsProvider).Where(IsKeychainArchive).ToList();
        var unloadedPaths = vfsProvider.UnloadedVfs
            .Select(archive => archive.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var archiveKeys = archives
            .Select(archive => new
            {
                Archive = archive,
                Key = GetKey(vfsProvider, keychain, archive.EncryptionKeyGuid)
            })
            .ToList();

        var dynamicKeys = archiveKeys
            .Where(entry => entry.Key != null)
            .Select(entry =>
            {
                var archive = entry.Archive;
                var guid = FormatGuid(archive.EncryptionKeyGuid);
                return new ArchiveDynamicKey
                {
                    Name = archive.Name,
                    Key = entry.Key!,
                    Guid = guid,
                    Keychain = CreateKeychain(guid, entry.Key!),
                    FileCount = archive.FileCount,
                    Size = CreateSize(archive.Length),
                    Mounted = !unloadedPaths.Contains(archive.Path)
                };
            })
            .OrderBy(key => key.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // A key that just appeared in the keychain: mount it now instead of at the monitor's next tick.
        if (dynamicKeys.Any(key => !key.Mounted))
        {
            AesKeyMonitorService.RequestCheck();
        }

        var unloaded = archiveKeys
            .Where(entry => entry.Key == null && unloadedPaths.Contains(entry.Archive.Path))
            .Select(entry => new ArchiveUnloadedArchive
            {
                Name = entry.Archive.Name,
                Guid = FormatGuid(entry.Archive.EncryptionKeyGuid),
                FileCount = ArchiveCatalog.CountFiles(entry.Archive),
                Size = CreateSize(entry.Archive.Length)
            })
            .OrderBy(archive => archive.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var mainKey = GetLoadedKey(vfsProvider, new CUE4Parse.UE4.Objects.Core.Misc.FGuid(0, 0, 0, 0)) ?? string.Empty;
        if (mainKey.Length > 0)
        {
            // The first answer with the new build's key: fljpbot asks every 5 seconds and posts it right away.
            UpdateTiming.Mark("aes-keys-served", _manifestService.GameBuild,
                $"first /api/v1/aes/keys answer, {dynamicKeys.Count} dynamic key(s); fljpbot posts within ~5 s");
            UpdateTiming.Summarize("aes", _manifestService.GameBuild);
        }

        return Ok(new ArchiveKeysResponse
        {
            Version = _manifestService.GameVersion,
            MainKey = mainKey,
            DynamicKeys = dynamicKeys,
            Unloaded = unloaded
        });
    }

    private static bool IsKeychainArchive(IAesVfsReader archive)
    {
        var isPakOrUtoc = archive.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)
                          || archive.Name.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase);
        var isOnDemandUtoc = archive.Name.EndsWith(".o.utoc", StringComparison.OrdinalIgnoreCase);
        return isPakOrUtoc && !isOnDemandUtoc && archive.EncryptionKeyGuid.IsValid();
    }



    private static string? GetLoadedKey(AbstractVfsFileProvider provider, CUE4Parse.UE4.Objects.Core.Misc.FGuid guid)
    {
        return provider.Keys.TryGetValue(guid, out var key) && key is not null ? key.KeyString : null;
    }

    private static string? GetKey(
        AbstractVfsFileProvider provider,
        IReadOnlyDictionary<string, KeychainEntry> keychain,
        CUE4Parse.UE4.Objects.Core.Misc.FGuid guid)
    {
        var guidText = FormatGuid(guid);
        if (keychain.TryGetValue(guidText, out var keychainEntry) && !string.IsNullOrWhiteSpace(keychainEntry.Aes))
        {
            return keychainEntry.Aes;
        }

        return GetLoadedKey(provider, guid);
    }

    private static string CreateKeychain(string guid, string key)
    {
        var normalized = key.Trim();
        if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[2..];
        }

        try
        {
            return $"{guid}:{Convert.ToBase64String(Convert.FromHexString(normalized))}";
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    private static ArchiveSize CreateSize(long raw)
    {
        const double Kilo = 1024;
        const double Mega = Kilo * 1024;
        const double Giga = Mega * 1024;

        if (raw < (long)Kilo)
        {
            return new ArchiveSize { Raw = raw, Formatted = $"{raw} B" };
        }

        var (value, unit) = raw switch
        {
            >= (long)Giga => (raw / Giga, "GB"),
            >= (long)Mega => (raw / Mega, "MB"),
            _ => (raw / Kilo, "KB")
        };
        var formatted = $"{value.ToString("0.00", CultureInfo.InvariantCulture)} {unit}";

        return new ArchiveSize { Raw = raw, Formatted = formatted };
    }

    private static string FormatGuid(CUE4Parse.UE4.Objects.Core.Misc.FGuid guid)
    {
        return guid.ToString();
    }
}
