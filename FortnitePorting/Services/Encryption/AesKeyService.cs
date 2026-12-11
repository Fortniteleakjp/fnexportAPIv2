using FortnitePorting.Models;

namespace FortnitePorting.Services;

/// <summary>
/// Formerly fetched AES keys from third-party lists (api.fortniteapi.com, uedb.dev). External key sources are
/// no longer used: keys come only from our own mechanisms (aes.json, the UEFN DLL scan, the Epic keychain via
/// fljpapi and AesFinder). The method stays so its callers keep compiling; it always answers "no data".
/// </summary>
public static class AesKeyService
{
    public static Task<(FortniteApiAesResponse? Data, string Source)> FetchAsync(
        HttpClient client, Action<string>? log = null, CancellationToken cancellationToken = default)
        => Task.FromResult<(FortniteApiAesResponse?, string)>((null, string.Empty));
}
