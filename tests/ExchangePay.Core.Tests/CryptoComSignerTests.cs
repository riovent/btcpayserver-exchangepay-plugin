using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Exchanges.CryptoCom;

namespace ExchangePay.Core.Tests;

public class CryptoComSignerTests
{
    [Fact]
    public void Parameters_are_sorted_by_name_and_joined_without_separators()
    {
        var text = CryptoComSigner.ParameterString(
        [
            new("page_size", "200"), new("currency", "XRP"), new("start_ts", "1587846300000"), new("page", "0")
        ]);
        Assert.Equal("currencyXRPpage0page_size200start_ts1587846300000", text);
        Assert.Equal("", CryptoComSigner.ParameterString([]));
    }

    [Fact]
    public void Signature_is_hex_hmac_sha256_of_method_id_key_parameters_nonce()
    {
        var signature = CryptoComSigner.Sign("secret456", "private/get-deposit-history", 11, "key123",
            [new("page_size", "2"), new("currency", "XRP")], 1587846358253);
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret456"),
            Encoding.UTF8.GetBytes("private/get-deposit-history" + "11" + "key123" + "currencyXRPpage_size2" + "1587846358253")));
        Assert.Equal(expected, signature);
        Assert.Equal(64, signature.Length);
        Assert.Equal(signature.ToLowerInvariant(), signature);
    }

    [Fact]
    public void A_call_without_parameters_signs_method_id_key_nonce()
    {
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret456"),
            Encoding.UTF8.GetBytes("public/auth" + "1" + "key123" + "1587846358253")));
        Assert.Equal(expected, CryptoComSigner.Sign("secret456", "public/auth", 1, "key123", [], 1587846358253));
    }
}
