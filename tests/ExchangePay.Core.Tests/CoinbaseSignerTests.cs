using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Coinbase;

namespace ExchangePay.Core.Tests;

public class CoinbaseSignerTests
{
    private const string KeyName = "organizations/3e1a7c52-org/apiKeys/9b0d4f11-key";
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    // A key made for the test run. Coinbase hands its keys out in this form ("EC PRIVATE KEY").
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Pem = Key.ExportECPrivateKeyPem();

    internal static JsonElement Part(string jwt, int index)
    {
        using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(jwt.Split('.')[index]));
        return doc.RootElement.Clone();
    }

    internal static bool Verifies(ECDsa key, string jwt)
    {
        var parts = jwt.Split('.');
        return parts.Length == 3 && key.VerifyData(
            Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    [Fact]
    public void Token_names_the_key_the_request_and_two_minutes()
    {
        var jwt = CoinbaseSigner.BuildJwt(KeyName, Pem, "get", "api.coinbase.com", "/v2/accounts", Now, "0123456789abcdef0123456789abcdef");

        var header = Part(jwt, 0);
        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.GetProperty("typ").GetString());
        Assert.Equal(KeyName, header.GetProperty("kid").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef", header.GetProperty("nonce").GetString());

        var claims = Part(jwt, 1);
        Assert.Equal(KeyName, claims.GetProperty("sub").GetString());
        Assert.Equal("cdp", claims.GetProperty("iss").GetString());
        Assert.Equal(Now.ToUnixTimeSeconds(), claims.GetProperty("nbf").GetInt64());
        Assert.Equal(Now.ToUnixTimeSeconds() + 120, claims.GetProperty("exp").GetInt64());
        // The form of Coinbase's own example: method, host and path, no scheme and no query.
        Assert.Equal("GET api.coinbase.com/v2/accounts", claims.GetProperty("uri").GetString());
    }

    [Fact]
    public void Signature_is_es256_over_header_and_claims()
    {
        var jwt = CoinbaseSigner.BuildJwt(KeyName, Pem, "POST", "api.coinbase.com", "/v2/accounts/abc/addresses", Now);
        Assert.True(Verifies(Key, jwt));
        // r and s side by side, 32 bytes each, in base64url without padding.
        Assert.Equal(64, Base64Url.DecodeFromChars(jwt.Split('.')[2]).Length);
        Assert.DoesNotContain('=', jwt);
        Assert.DoesNotContain('+', jwt);
        Assert.DoesNotContain('/', jwt);

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(Verifies(other, jwt));
    }

    [Fact]
    public void Every_token_gets_a_nonce_of_its_own()
    {
        var a = Part(CoinbaseSigner.BuildJwt(KeyName, Pem, "GET", "api.coinbase.com", "/v2/user", Now), 0).GetProperty("nonce").GetString()!;
        var b = Part(CoinbaseSigner.BuildJwt(KeyName, Pem, "GET", "api.coinbase.com", "/v2/user", Now), 0).GetProperty("nonce").GetString()!;
        Assert.NotEqual(a, b);
        Assert.Equal(32, a.Length);
        Assert.All(a, c => Assert.True(char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c)));
    }

    public static TheoryData<string> PemForms => new()
    {
        // As in a PEM file.
        Pem,
        Pem.Replace("\n", "\r\n"),
        // As in Coinbase's JSON key file: the line breaks as the two characters \n, with or without the quotes.
        Pem.Replace("\n", "\\n"),
        "\"" + Pem.Replace("\n", "\\n") + "\\n\"",
        "  " + Pem + "\n\n",
        // Pasted into a one-line field that turned the line breaks into spaces.
        Pem.Replace("\n", " "),
        // The same key in the other standard wrapping.
        Key.ExportPkcs8PrivateKeyPem()
    };

    [Theory]
    [MemberData(nameof(PemForms))]
    public void Reads_the_key_in_every_form_it_is_pasted_in(string pem)
    {
        var jwt = CoinbaseSigner.BuildJwt(KeyName, pem, "GET", "api.coinbase.com", "/v2/accounts", Now);
        Assert.True(Verifies(Key, jwt));
    }

    // The Ed25519 example key of RFC 8410.
    private const string Ed25519Pem = """
        -----BEGIN PRIVATE KEY-----
        MC4CAQAwBQYDK2VwBCIEINTuctv5E1hK1bbY8fdp+K06/nwoy/HU++CXqI9EdVhC
        -----END PRIVATE KEY-----
        """;

    public static TheoryData<string> BadKeys()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return new TheoryData<string>
        {
            "",
            "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0",
            "-----BEGIN EC PRIVATE KEY-----\nc2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0\n-----END EC PRIVATE KEY-----",
            Ed25519Pem,
            // Another curve would sign, but not as ES256.
            p384.ExportECPrivateKeyPem(),
            // The public half alone cannot sign.
            Key.ExportSubjectPublicKeyInfoPem()
        };
    }

    [Theory]
    [MemberData(nameof(BadKeys))]
    public void An_unusable_key_is_refused_without_repeating_it(string pem)
    {
        var ex = Assert.Throws<ArgumentException>(() => CoinbaseSigner.BuildJwt(KeyName, pem, "GET", "api.coinbase.com", "/v2/accounts", Now));
        Assert.Contains("ECDSA", ex.Message);
        foreach (var line in pem.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("-----", StringComparison.Ordinal))
                Assert.DoesNotContain(line, ex.Message);
        }
        Assert.Null(ex.InnerException);
    }
}
