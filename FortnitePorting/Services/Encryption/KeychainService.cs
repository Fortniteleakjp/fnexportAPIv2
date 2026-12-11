using FortnitePorting.Models;
using Newtonsoft.Json;

namespace FortnitePorting.Services;

/// <summary>
/// Retrieves the live GUID-to-AES mapping (Epic's keychain, served by fljpapi).
/// <para>
/// <c>KEYCHAIN_URL</c> points it at fljpapi on the same host (production: http://127.0.0.1:8080/...), so the
/// call does not leave the machine. The answer is cached for <see cref="CacheFor"/> and concurrent callers
/// share one request, so public calls to /api/v1/aes/keys cannot turn into one Epic request each.
/// </para>
/// </summary>
public static class KeychainService
{
    private const string DefaultUrl = "https://fljpapi.jp/api/v2/keychain?rou=false";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5); // a new key reaches /aes/keys and the mount within seconds

    public static string Url { get; } =
        Environment.GetEnvironmentVariable("KEYCHAIN_URL") is { Length: > 0 } configured ? configured : DefaultUrl;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static IReadOnlyDictionary<string, KeychainEntry>? _cached;
    private static DateTime _cachedAtUtc;

    public static async Task<IReadOnlyDictionary<string, KeychainEntry>> FetchAsync(
        CancellationToken cancellationToken = default)
    {
        if (_cached is { } fresh && DateTime.UtcNow - _cachedAtUtc < CacheFor) return fresh;

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } again && DateTime.UtcNow - _cachedAtUtc < CacheFor) return again;

            try
            {
                using var response = await Http.GetAsync(Url, cancellationToken);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var data = JsonConvert.DeserializeObject<Dictionary<string, KeychainEntry>>(json)
                           ?? throw new InvalidOperationException("The keychain API returned an empty response.");

                _cached = new Dictionary<string, KeychainEntry>(data, StringComparer.OrdinalIgnoreCase);
                _cachedAtUtc = DateTime.UtcNow;
                return _cached;
            }
            catch when (_cached != null && DateTime.UtcNow - _cachedAtUtc < TimeSpan.FromMinutes(30))
            {
                // A short outage of the keychain should not break the endpoint: keys only ever get added.
                return _cached;
            }
        }
        finally
        {
            Gate.Release();
        }
    }
}
