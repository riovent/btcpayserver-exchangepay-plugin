using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

public class WhiteBitSignerTests
{
    private const string Body = """{"request":"/api/v4/main-account/history","nonce":1594297865000,"nonceWindow":true}""";
    private const string Payload = "eyJyZXF1ZXN0IjoiL2FwaS92NC9tYWluLWFjY291bnQvaGlzdG9yeSIsIm5vbmNlIjoxNTk0Mjk3ODY1MDAwLCJub25jZVdpbmRvdyI6dHJ1ZX0=";

    [Fact]
    public void The_payload_is_the_body_in_base64()
    {
        Assert.Equal(Payload, WhiteBitSigner.Payload(Body));
        Assert.Equal(Body, Encoding.UTF8.GetString(Convert.FromBase64String(WhiteBitSigner.Payload(Body))));
    }

    [Fact]
    public void The_signature_is_the_hex_hmac_sha512_of_the_payload_text()
    {
        // Worked out by hand with another HMAC implementation.
        Assert.Equal(
            "deb2f2d97379b0f3ec8e827dcfc9af45999a259ee18f0fcb89b8b5dded2a46faca58b2d83e0be27823a786fe0dc378791135f38d10f3c4b9a5a2920f912760b4",
            WhiteBitSigner.Sign("secret456", Payload));
    }

    [Fact]
    public void The_signature_covers_the_base64_text_not_the_json()
    {
        var overPayload = Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes("s"), Encoding.UTF8.GetBytes(Payload)));
        var overJson = Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes("s"), Encoding.UTF8.GetBytes(Body)));
        Assert.Equal(overPayload, WhiteBitSigner.Sign("s", Payload));
        Assert.NotEqual(overJson, WhiteBitSigner.Sign("s", Payload));
        Assert.Equal(128, WhiteBitSigner.Sign("s", Payload).Length);
    }
}
