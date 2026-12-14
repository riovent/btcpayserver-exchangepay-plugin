using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.CryptoCom;

/// <summary>
/// Crypto.com Exchange v1 signature: hex HMAC-SHA256 of method + id + api_key + parameter string + nonce.
/// A pure function so it can be checked against the documented algorithm.
/// </summary>
public static class CryptoComSigner
{
    public static string Sign(string secret, string method, long id, string apiKey,
        IEnumerable<KeyValuePair<string, string>> parameters, long nonce) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(method + id.Inv() + apiKey + ParameterString(parameters) + nonce.Inv())));

    /// <summary>
    /// The parameters sorted by name, each name directly followed by its value, nothing in between.
    /// Only text values are supported: the exchange wants every number sent as text, and none of the
    /// signed calls of this library sends a list or a nested object.
    /// </summary>
    public static string ParameterString(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Concat(parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + p.Value));
}
