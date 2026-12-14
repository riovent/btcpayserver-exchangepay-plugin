using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Exchanges.Bitstamp;

namespace ExchangePay.Core.Tests;

public class BitstampSignerTests
{
    private const string Nonce = "f93c979d-b00d-43a9-9b9c-fd4cd9547fa6";
    private const long Timestamp = 1797076800000;

    private static string Hmac(string secret, string text) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public void Signs_a_request_with_a_form_body()
    {
        // The signed text written out by hand, part after part.
        const string text = "BITSTAMP key123" + "POST" + "www.bitstamp.net" + "/api/v2/usdc_address/" + "" +
                            "application/x-www-form-urlencoded" + Nonce + "1797076800000" + "v2" + "network=ethereum";
        Assert.Equal(Hmac("secret456", text),
            BitstampSigner.Sign("secret456", "key123", "POST", "www.bitstamp.net", "/api/v2/usdc_address/", "",
                "application/x-www-form-urlencoded", Nonce, Timestamp, "network=ethereum"));
    }

    [Fact]
    public void Signs_a_request_with_a_query_and_no_body()
    {
        const string text = "BITSTAMP key123" + "GET" + "www.bitstamp.net" + "/api/v2/crypto-transactions/deposits/" +
                            "?limit=100&offset=0" + Nonce + "1797076800000" + "v2";
        Assert.Equal(Hmac("secret456", text),
            BitstampSigner.Sign("secret456", "key123", "GET", "www.bitstamp.net", "/api/v2/crypto-transactions/deposits/",
                "?limit=100&offset=0", "", Nonce, Timestamp));
    }

    [Fact]
    public void The_signature_is_lower_case_hex_of_a_sha256()
    {
        var signature = BitstampSigner.Sign("secret456", "key123", "POST", "www.bitstamp.net", "/api/v2/websockets_token/", "", "", Nonce, Timestamp);
        Assert.Equal(64, signature.Length);
        Assert.All(signature, c => Assert.True(c is >= '0' and <= '9' or >= 'a' and <= 'f'));
    }

    [Fact]
    public void The_method_is_signed_in_upper_case()
    {
        Assert.Equal(
            BitstampSigner.Sign("secret456", "key123", "POST", "www.bitstamp.net", "/api/v2/fees/withdrawal/", "", "", Nonce, Timestamp),
            BitstampSigner.Sign("secret456", "key123", "post", "www.bitstamp.net", "/api/v2/fees/withdrawal/", "", "", Nonce, Timestamp));
    }

    [Theory]
    [InlineData("other-secret", "key123", "GET", "/api/v2/a/", "", Nonce, Timestamp, "")]
    [InlineData("secret456", "key124", "GET", "/api/v2/a/", "", Nonce, Timestamp, "")]
    [InlineData("secret456", "key123", "POST", "/api/v2/a/", "", Nonce, Timestamp, "")]
    [InlineData("secret456", "key123", "GET", "/api/v2/b/", "", Nonce, Timestamp, "")]
    [InlineData("secret456", "key123", "GET", "/api/v2/a/", "?x=1", Nonce, Timestamp, "")]
    [InlineData("secret456", "key123", "GET", "/api/v2/a/", "", "00000000-0000-4000-8000-000000000000", Timestamp, "")]
    [InlineData("secret456", "key123", "GET", "/api/v2/a/", "", Nonce, Timestamp + 1, "")]
    [InlineData("secret456", "key123", "GET", "/api/v2/a/", "", Nonce, Timestamp, "x=1")]
    public void Every_part_of_the_request_changes_the_signature(string secret, string key, string method, string path,
        string query, string nonce, long timestamp, string body)
    {
        var reference = BitstampSigner.Sign("secret456", "key123", "GET", "www.bitstamp.net", "/api/v2/a/", "", "", Nonce, Timestamp);
        Assert.NotEqual(reference, BitstampSigner.Sign(secret, key, method, "www.bitstamp.net", path, query, "", nonce, timestamp, body));
    }

    [Fact]
    public void The_key_header_carries_the_exchange_name()
    {
        Assert.Equal("BITSTAMP key123", BitstampSigner.AuthHeader("key123"));
        Assert.Equal("v2", BitstampSigner.Version);
    }
}
