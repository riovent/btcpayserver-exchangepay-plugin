using System.Security.Cryptography;
using System.Text;

namespace ExchangePay.Core.Exchanges.WhiteBit;

/// <summary>
/// WhiteBIT's signature scheme, for requests to its private API and for its webhook calls alike. Pure
/// functions so they can be checked against the exchange's published walkthrough.
/// </summary>
public static class WhiteBitSigner
{
    /// <summary>The value of X-TXC-PAYLOAD: base64 of the JSON body, exactly as it is sent.</summary>
    public static string Payload(string bodyJson) => Convert.ToBase64String(Encoding.UTF8.GetBytes(bodyJson));

    /// <summary>The value of X-TXC-SIGNATURE: hex HMAC-SHA512 of the base64 payload string.</summary>
    public static string Sign(string secret, string payloadBase64) => Sign(secret, Encoding.UTF8.GetBytes(payloadBase64));

    internal static string Sign(string secret, ReadOnlySpan<byte> signed) =>
        Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), signed));
}
