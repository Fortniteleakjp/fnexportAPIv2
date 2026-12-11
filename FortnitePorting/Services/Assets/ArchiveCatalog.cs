using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.Pak;
using FortnitePorting.Models;

namespace FortnitePorting.Services;

public static class ArchiveCatalog
{
    public static IEnumerable<IAesVfsReader> All(AbstractVfsFileProvider provider)
        => provider.MountedVfs.Concat(provider.UnloadedVfs).GroupBy(reader => reader.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First());

    public static IEnumerable<IAesVfsReader> Match(IEnumerable<IAesVfsReader> readers, string? query)
        => string.IsNullOrWhiteSpace(query) ? readers : readers.Where(reader =>
            reader.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || reader.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            reader.Name.Contains("chunk" + query, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The number of files in an archive, also when it is still encrypted. A mounted archive reports its
    /// file list. An encrypted IoStore container cannot list its files without the key (the directory
    /// index is encrypted), but its table of contents is not: every file the directory index lists is one
    /// chunk of a package (.uasset/.umap), bulk data (.ubulk), optional bulk data (.uptnl) or
    /// memory-mapped bulk data (.m.ubulk), so those chunks are counted instead. Returns null when nothing
    /// can be known without the key (a .pak whose index is encrypted).
    /// </summary>
    public static int? CountFiles(IAesVfsReader archive)
    {
        if (archive.FileCount > 0) return archive.FileCount;
        return archive is IoStoreReader ioStore ? CountTocFiles(ioStore) : null;
    }

    /// <summary>Files an IoStore container's directory index lists, counted from its table of contents.</summary>
    public static int CountTocFiles(IoStoreReader ioStore)
    {

        var ue5 = ioStore.Game >= CUE4Parse.UE4.Versions.EGame.GAME_UE5_0;
        var package = ue5 ? (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType5.ExportBundleData : (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType.ExportBundleData;
        var bulk = ue5 ? (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType5.BulkData : (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType.BulkData;
        var optional = ue5 ? (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType5.OptionalBulkData : (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType.OptionalBulkData;
        var mapped = ue5 ? (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType5.MemoryMappedBulkData : (byte)CUE4Parse.UE4.IO.Objects.EIoChunkType.MemoryMappedBulkData;

        var count = 0;
        foreach (ref readonly var chunk in ioStore.TocResource.ChunkIds.AsSpan())
        {
            var type = chunk.ChunkType;
            if (type == package ? chunk._chunkIndex == 0 : type == bulk || type == optional || type == mapped)
                count++;
        }
        return count;
    }

    public static ArchiveInfo Metadata(IAesVfsReader archive, AbstractVfsFileProvider provider, bool enabled)
    {
        var loadedKey = provider.Keys.TryGetValue(archive.EncryptionKeyGuid, out var key) ? key.KeyString : string.Empty;

        return new ArchiveInfo
        {
            Name = archive.Name,
            Length = archive.Length,
            FileCount = archive.FileCount,
            MountPoint = archive.MountPoint,
            IsEncrypted = archive.IsEncrypted,
            IsEnabled = enabled,
            IsLooseFilesContainer = false,
            Key = loadedKey,
            Guid = archive.EncryptionKeyGuid.ToString(CUE4Parse.UE4.Objects.Core.Misc.EGuidFormats.UniqueObjectGuid),
            CompressionMethods = GetCompressionMethods(archive)
        };
    }

    private static IReadOnlyList<string> GetCompressionMethods(IAesVfsReader archive)
    {
        return archive switch
        {
            PakFileReader pak => pak.Info.CompressionMethods
                .Select(method => method.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            IoStoreReader ioStore => ioStore.TocResource.CompressionMethods
                .Select(method => method.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            _ => Array.Empty<string>()
        };
    }
}
