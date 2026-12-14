using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ExchangePay.Core;

/// <summary>
/// Signature schemes of the supported exchanges. Pure functions so they can be checked against
/// the exchanges' published examples.
/// </summary>
public static class RequestSigner
{
    /// <summary>Binance: hex HMAC-SHA256 of query string + body.</summary>
    public static string Binance(string secret, string queryString, string body = "") =>
        Hex(HMACSHA256.HashData(Utf8(secret), Utf8(queryString + body)));

    /// <summary>OKX: base64 HMAC-SHA256 of timestamp + METHOD + requestPath(with query) + body.</summary>
    public static string Okx(string secret, string isoTimestamp, string method, string requestPathWithQuery, string body = "") =>
        Convert.ToBase64String(HMACSHA256.HashData(Utf8(secret), Utf8(isoTimestamp + method.ToUpperInvariant() + requestPathWithQuery + body)));

    /// <summary>OKX timestamp format, for example 2020-12-08T09:08:57.715Z.</summary>
    public static string OkxTimestamp(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Bybit v5: hex HMAC-SHA256 of timestamp + apiKey + recvWindow + (query string for GET, body for POST).</summary>
    public static string Bybit(string secret, long timestampMs, string apiKey, int recvWindow, string queryOrBody) =>
        Hex(HMACSHA256.HashData(Utf8(secret),
            Utf8(timestampMs.ToString(CultureInfo.InvariantCulture) + apiKey + recvWindow.ToString(CultureInfo.InvariantCulture) + queryOrBody)));

    /// <summary>KuCoin: base64 HMAC-SHA256 of timestamp + METHOD + endpoint(with query) + body.</summary>
    public static string KuCoin(string secret, long timestampMs, string method, string endpointWithQuery, string body = "") =>
        Convert.ToBase64String(HMACSHA256.HashData(Utf8(secret),
            Utf8(timestampMs.ToString(CultureInfo.InvariantCulture) + method.ToUpperInvariant() + endpointWithQuery + body)));

    /// <summary>KuCoin key version 2 and 3: the passphrase is sent as base64 HMAC-SHA256 of itself keyed with the secret.</summary>
    public static string KuCoinPassphrase(string secret, string passphrase) =>
        Convert.ToBase64String(HMACSHA256.HashData(Utf8(secret), Utf8(passphrase)));

    /// <summary>Bitget: base64 HMAC-SHA256 of timestamp + METHOD + path + ("?" + query when present) + body.</summary>
    public static string Bitget(string secret, long timestampMs, string method, string path, string query, string body = "") =>
        Convert.ToBase64String(HMACSHA256.HashData(Utf8(secret),
            Utf8(timestampMs.ToString(CultureInfo.InvariantCulture) + method.ToUpperInvariant() + path +
                 (string.IsNullOrEmpty(query) ? "" : "?" + query) + body)));

    /// <summary>Gate v4: hex HMAC-SHA512 of METHOD\nPATH\nQUERY\nhex(SHA512(body))\nTIMESTAMP(seconds).</summary>
    public static string Gate(string secret, string method, string path, string query, string body, long timestampSeconds)
    {
        var bodyHash = Hex(SHA512.HashData(Utf8(body)));
        var payload = string.Join('\n', method.ToUpperInvariant(), path, query, bodyHash,
            timestampSeconds.ToString(CultureInfo.InvariantCulture));
        return Hex(HMACSHA512.HashData(Utf8(secret), Utf8(payload)));
    }

    /// <summary>Builds a query string in the given order, percent-encoding the values.</summary>
    public static string BuildQuery(IEnumerable<KeyValuePair<string, string?>> parameters) =>
        string.Join('&', parameters
            .Where(p => p.Value is not null)
            .Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value!)));

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
