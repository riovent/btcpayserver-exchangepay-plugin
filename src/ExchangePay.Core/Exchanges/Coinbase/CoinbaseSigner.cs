using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExchangePay.Core.Exchanges.Coinbase;

/// <summary>
/// Coinbase's request signature: a short-lived JSON Web Token (ES256) that names the one request it is for.
/// A new token is made for every request.
/// </summary>
public static class CoinbaseSigner
{
    /// <summary>Coinbase rejects tokens that live longer than two minutes.</summary>
    public const int LifetimeSeconds = 120;

    // One fixed text for every way the key can be wrong. The framework's own messages are not passed on, so
    // nothing of the key can end up in a log.
    private const string BadKey =
        "The Coinbase API secret is not a usable private key. Paste the whole private key of an ECDSA (ES256) API key, " +
        "from -----BEGIN EC PRIVATE KEY----- to the END line. Ed25519 keys do not work with this API.";

    /// <summary>Builds the token that goes into "Authorization: Bearer".</summary>
    /// <param name="keyName">The API key name, "organizations/{org}/apiKeys/{key}".</param>
    /// <param name="privateKeyPem">The private key in PEM form, with real line breaks or with literal \n sequences.</param>
    /// <param name="method">HTTP method of the request.</param>
    /// <param name="host">Host of the request, without scheme.</param>
    /// <param name="path">Path of the request, without the query string.</param>
    /// <param name="now">The current time; the token is valid from here for <see cref="LifetimeSeconds"/>.</param>
    /// <param name="nonce">Random text that makes the token unique. Null picks 16 random bytes in hex.</param>
    public static string BuildJwt(string keyName, string privateKeyPem, string method, string host, string path, DateTimeOffset now, string? nonce = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentNullException.ThrowIfNull(privateKeyPem);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var key = ImportKey(privateKeyPem);
        var notBefore = now.ToUnixTimeSeconds();
        var header = Encode(w =>
        {
            w.WriteString("alg", "ES256");
            w.WriteString("kid", keyName);
            w.WriteString("nonce", nonce ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
            w.WriteString("typ", "JWT");
        });
        var claims = Encode(w =>
        {
            w.WriteString("sub", keyName);
            w.WriteString("iss", "cdp");
            w.WriteNumber("nbf", notBefore);
            w.WriteNumber("exp", notBefore + LifetimeSeconds);
            // The request the token is for: "GET api.coinbase.com/v2/accounts".
            w.WriteString("uri", string.Create(CultureInfo.InvariantCulture, $"{method.ToUpperInvariant()} {host}{path}"));
        });
        var signed = header + "." + claims;
        byte[] signature;
        try
        {
            // A JWT signature is the two numbers r and s side by side, not the DER form certificates use.
            signature = key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            // A PEM block that holds only the public half imports fine and fails here.
            throw new ArgumentException(BadKey, nameof(privateKeyPem));
        }
        return signed + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>Reads the private key. Throws an <see cref="ArgumentException"/> that never repeats the key.</summary>
    internal static ECDsa ImportKey(string privateKeyPem)
    {
        var key = ECDsa.Create();
        var usable = false;
        try
        {
            key.ImportFromPem(NormalizePem(privateKeyPem));
            // ES256 is ECDSA on the P-256 curve; a key on another curve would sign something Coinbase rejects.
            usable = IsP256(key.ExportParameters(false).Curve);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException)
        {
        }
        if (usable)
            return key;
        key.Dispose();
        throw new ArgumentException(BadKey, nameof(privateKeyPem));
    }

    private static bool IsP256(ECCurve curve) =>
        curve.IsNamed &&
        (curve.Oid.Value == "1.2.840.10045.3.1.7" || curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "prime256v1" or "secp256r1");

    /// <summary>
    /// The key as PEM text with real line breaks. Coinbase's key file is JSON, so a key copied out of it
    /// carries its line breaks as the two characters \n, sometimes with the surrounding quotes.
    /// </summary>
    internal static string NormalizePem(string pem) =>
        pem.Trim().Trim('"').Replace("\\r", "", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal).Trim();

    private static string Encode(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Base64Url.EncodeToString(buffer.ToArray());
    }
}
