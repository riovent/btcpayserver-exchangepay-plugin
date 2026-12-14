using System.Security.Cryptography;
using System.Text;

namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>
/// Kraken's request signature. A pure function so it can be checked against the example in Kraken's
/// authentication guide.
/// </summary>
public static class KrakenSigner
{
    /// <summary>
    /// API-Sign: base64 HMAC-SHA512 of path + SHA256(nonce + body), keyed with the base64-decoded private key.
    /// </summary>
    /// <param name="secret">The private key as Kraken shows it (base64).</param>
    /// <param name="path">The request path from /0/private on, for example /0/private/DepositStatus.</param>
    /// <param name="nonce">The nonce, exactly as it stands in the body.</param>
    /// <param name="body">The body exactly as it is sent.</param>
    public static string Sign(string secret, string path, string nonce, string body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        byte[] key;
        try
        {
            key = Convert.FromBase64String(secret.Trim());
        }
        catch (FormatException)
        {
            // The framework's own message is replaced so that nothing of the key can end up in a log.
            throw new ArgumentException("The Kraken private key is not valid base64. Copy it again from Kraken.", nameof(secret));
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(nonce + body));
        var prefix = Encoding.UTF8.GetBytes(path);
        var message = new byte[prefix.Length + digest.Length];
        prefix.CopyTo(message, 0);
        digest.CopyTo(message, prefix.Length);
        return Convert.ToBase64String(HMACSHA512.HashData(key, message));
    }
}
