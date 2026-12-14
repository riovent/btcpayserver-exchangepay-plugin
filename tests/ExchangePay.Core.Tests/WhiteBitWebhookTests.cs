using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Exchanges.WhiteBit;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class WhiteBitWebhookTests
{
    private const string WebhookSecret = "hook-secret-1";
    private static readonly ExchangeCredentials Credentials = new("key123", "secret456");
    private static readonly WhiteBitWebhook Webhook = new();

    private static string Call(string method, string ticker = "BTC", int status = 15) => $$"""
        {"method":"{{method}}","params":{"address":"3ApEASLcrQtZpg1TsssFgYF5V5YQJAKvuE","amount":"0.000600000000000000","createdAt":1593437922,"currency":"Bitcoin","description":"","fee":"0.000000000000000000","memo":"","method":1,"network":"BTC","status":{{status}},"ticker":"{{ticker}}","transactionHash":"a275a514013e4e0f927fd0d1bed215e7f6f2c4c6ce762836fe135ec22529d886","uniqueId":null,"confirmations":{"actual":1,"required":2},"nonce":1700000000001},"id":"45a1d85d-2fdf-483e-8dfa-6d253148c730"}
        """;

    private static string Hmac(string secret, string signed) =>
        Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signed)));

    /// <summary>A call as WhiteBIT sends it: the body, the body in base64 and the signature of that text.</summary>
    private static WebhookRequest Signed(string body, string secret = WebhookSecret, string httpMethod = "POST")
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));
        return new WebhookRequest(httpMethod, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json",
            ["X-TXC-APIKEY"] = "hook-public-key",
            ["X-TXC-PAYLOAD"] = payload,
            ["X-TXC-SIGNATURE"] = Hmac(secret, payload)
        }, body);
    }

    [Theory]
    [InlineData("deposit.accepted", 15)]
    [InlineData("deposit.updated", 29)]
    [InlineData("deposit.processed", 3)]
    [InlineData("deposit.canceled", 4)]
    [InlineData("deposit.aml_frozen", 21)]
    public void A_deposit_call_is_a_hint_for_its_asset(string method, int status)
    {
        var response = Webhook.Handle(Signed(Call(method, "btc", status)), Credentials, WebhookSecret);

        Assert.Equal(200, response.StatusCode);
        var hint = Assert.Single(response.Hints);
        Assert.Equal("BTC", hint.Asset);
        // The call has no id the history shares, so it never stands in for the history's record.
        Assert.Null(hint.Record);
        Assert.False(hint.Resync);
    }

    [Fact]
    public void A_ticker_that_is_not_a_plain_asset_code_gives_a_hint_without_an_asset()
    {
        var response = Webhook.Handle(Signed(Call("deposit.processed", "USDT_ETH")), Credentials, WebhookSecret);
        Assert.Equal(200, response.StatusCode);
        Assert.Null(Assert.Single(response.Hints).Asset);
    }

    [Theory]
    [InlineData("""{"method":"withdraw.successful","params":{"address":"TXdest","amount":"5","ticker":"USDT","method":2,"status":3,"uniqueId":"bpx1","nonce":2},"id":"1"}""")]
    [InlineData("""{"method":"code.apply","params":{"code":"WB-1","nonce":3},"id":"2"}""")]
    [InlineData("""{"method":"deposit.virtual_account_status","params":{"status":"active","nonce":4},"id":"3"}""")]
    [InlineData("""{"params":{"ticker":"BTC"},"id":"4"}""")]
    [InlineData("""["deposit.processed"]""")]
    [InlineData("not json")]
    public void Other_verified_calls_are_answered_without_a_hint(string body)
    {
        var response = Webhook.Handle(Signed(body), Credentials, WebhookSecret);
        Assert.Equal(200, response.StatusCode);
        Assert.Empty(response.Hints);
    }

    [Fact]
    public void A_wrong_signature_is_rejected()
    {
        var response = Webhook.Handle(Signed(Call("deposit.processed"), secret: "someone-elses"), Credentials, WebhookSecret);
        Assert.Equal(401, response.StatusCode);
        Assert.Empty(response.Hints);
        Assert.Same(WebhookResponse.Rejected, response);
    }

    [Fact]
    public void A_call_without_a_signature_is_rejected()
    {
        var body = Call("deposit.processed");
        var unsigned = new WebhookRequest("POST", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-TXC-PAYLOAD"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(body))
        }, body);
        Assert.Same(WebhookResponse.Rejected, Webhook.Handle(unsigned, Credentials, WebhookSecret));
    }

    [Fact]
    public void Only_a_post_is_a_webhook_call()
    {
        Assert.Same(WebhookResponse.Rejected, Webhook.Handle(Signed(Call("deposit.processed"), httpMethod: "GET"), Credentials, WebhookSecret));
    }

    [Fact]
    public void The_body_next_to_a_signed_payload_is_not_trusted()
    {
        // Payload and signature of a withdrawal call, with a deposit call put in the body.
        var genuine = Signed("""{"method":"withdraw.successful","params":{"ticker":"USDT","nonce":2},"id":"1"}""");
        var tampered = genuine with { Body = Call("deposit.processed") };

        var response = Webhook.Handle(tampered, Credentials, WebhookSecret);
        Assert.Equal(200, response.StatusCode);
        Assert.Empty(response.Hints);
    }

    [Fact]
    public void A_signature_over_the_body_itself_is_accepted_too()
    {
        var body = Call("deposit.processed", "ETH");
        var request = new WebhookRequest("POST", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-TXC-PAYLOAD"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
            ["X-TXC-SIGNATURE"] = Hmac(WebhookSecret, body)
        }, body);

        Assert.Equal("ETH", Assert.Single(Webhook.Handle(request, Credentials, WebhookSecret).Hints).Asset);
    }

    [Fact]
    public void A_call_signed_with_the_api_secret_is_accepted_too()
    {
        var request = Signed(Call("deposit.accepted"), secret: Credentials.ApiSecret);
        Assert.Single(Webhook.Handle(request, Credentials, WebhookSecret).Hints);
        Assert.Single(Webhook.Handle(request, Credentials, null).Hints);
    }

    [Fact]
    public void Without_the_webhook_secret_a_call_signed_with_it_cannot_be_verified()
    {
        Assert.Same(WebhookResponse.Rejected, Webhook.Handle(Signed(Call("deposit.processed")), Credentials, null));
        Assert.Same(WebhookResponse.Rejected, Webhook.Handle(Signed(Call("deposit.processed")), Credentials, ""));
    }

    [Fact]
    public void Header_names_and_the_hex_digits_may_come_in_any_case()
    {
        var signed = Signed(Call("deposit.processed", "LTC"));
        var request = new WebhookRequest("post", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-txc-payload"] = signed.Headers["X-TXC-PAYLOAD"],
            ["x-txc-signature"] = signed.Headers["X-TXC-SIGNATURE"].ToUpperInvariant()
        }, signed.Body);

        Assert.Equal("LTC", Assert.Single(Webhook.Handle(request, Credentials, WebhookSecret).Hints).Asset);
    }

    [Fact]
    public void Says_how_to_switch_the_webhook_on()
    {
        Assert.NotEmpty(Webhook.SetupHints);
        Assert.Contains(Webhook.SetupHints, h => h.Contains("whiteBIT-verification.txt"));
        Assert.Same(Webhook.SetupHints, Webhook.SetupHints);
    }
}
