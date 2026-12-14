using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Bitstamp;

/// <summary>
/// Bitstamp API v2 header signature: hex HMAC-SHA256 of
/// "BITSTAMP " + key + VERB + host + path + query + content type + nonce + timestamp(ms) + "v2" + body.
/// A pure function so it can be checked against the documented algorithm.
/// </summary>
public static class BitstampSigner
{
    public const string Version = "v2";

    /// <param name="host">Host name in lower case, with the port when it is not the default one.</param>
    /// <param name="path">Request path with its leading and trailing slash.</param>
    /// <param name="query">Query string with its leading question mark, or empty.</param>
    /// <param name="contentType">The Content-Type header exactly as sent, or empty for a request without a body.</param>
    /// <param name="nonce">A fresh lower-case UUID per request, 36 characters.</param>
    public static string Sign(string secret, string apiKey, string method, string host, string path, string query,
        string contentType, string nonce, long timestampMs, string body = "") =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(
            AuthHeader(apiKey) + method.ToUpperInvariant() + host + path + query + contentType + nonce + timestampMs.Inv() + Version + body)));

    /// <summary>Value of the X-Auth header, which is also the start of the signed text.</summary>
    public static string AuthHeader(string apiKey) => "BITSTAMP " + apiKey;
}
