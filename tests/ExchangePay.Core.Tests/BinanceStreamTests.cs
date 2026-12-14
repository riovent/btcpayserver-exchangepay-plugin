using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class BinanceStreamTests
{
    [Fact]
    public void Subscribe_message_is_signed_over_sorted_parameters()
    {
        var message = BinancePushClient.BuildSubscribe(new ExchangeCredentials("key123", "secret456"), 1770736694138, out var signature);
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        Assert.Equal("userDataStream.subscribe.signature", root.GetProperty("method").GetString());
        var p = root.GetProperty("params");
        Assert.Equal("key123", p.GetProperty("apiKey").GetString());
        Assert.Equal(1770736694138, p.GetProperty("timestamp").GetInt64());
        Assert.Equal(RequestSigner.Binance("secret456", "apiKey=key123&timestamp=1770736694138"), p.GetProperty("signature").GetString());
        // The builder names the signature, so that the client can keep it out of what it reports.
        Assert.Equal(p.GetProperty("signature").GetString(), signature);
        Assert.DoesNotContain("secret456", message);
    }

    [Fact]
    public void A_positive_balance_update_is_a_hint_for_that_asset()
    {
        var hints = BinancePushClient.Parse("""{"subscriptionId":0,"event":{"e":"balanceUpdate","E":1573200697110,"a":"BTC","d":"100.00000000","T":1573200697068}}""");
        Assert.Equal("BTC", Assert.Single(hints).Asset);
    }

    [Theory]
    [InlineData("""{"subscriptionId":0,"event":{"e":"balanceUpdate","E":1,"a":"BTC","d":"-1.5","T":1}}""")]
    [InlineData("""{"subscriptionId":0,"event":{"e":"outboundAccountPosition","E":1564034571105,"u":1564034571073,"B":[{"a":"ETH","f":"10000.000000","l":"0.000000"}]}}""")]
    [InlineData("""{"id":"x","status":200,"result":{}}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(BinancePushClient.Parse(message));

    [Fact]
    public void A_terminated_stream_drops_the_connection()
    {
        Assert.Throws<PushStreamException>(() => BinancePushClient.Parse("""{"subscriptionId":0,"event":{"e":"eventStreamTerminated","E":1}}"""));
    }

    [Fact]
    public async Task Connects_subscribes_and_passes_hints_on()
    {
        var connector = new FakeConnector();
        var channel = connector.Add(
            """{"id":"subscribe","status":200,"result":{"subscriptionId":0}}""",
            """{"subscriptionId":0,"event":{"e":"balanceUpdate","E":1,"a":"USDT","d":"25.5","T":1}}""");
        var client = new BinancePushClient(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.Binance, Credentials = new ExchangeCredentials("key123", "secret456") },
            connector, new HttpClient(new FakeHttp()), TimeProvider.System));

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Asset == "USDT")
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        await run;

        Assert.Equal(new Uri("wss://ws-api.binance.com:443/ws-api/v3"), Assert.Single(connector.Uris));
        Assert.Contains("userDataStream.subscribe.signature", Assert.Single(channel.Sent));
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("USDT", hints[1].Asset);
    }

    [Fact]
    public async Task A_rejected_subscription_is_reported_and_retried()
    {
        var connector = new FakeConnector();
        connector.Add("""{"id":"subscribe","status":401,"error":{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}}""");
        connector.Add("""{"id":"subscribe","status":200,"result":{"subscriptionId":0}}""");
        var client = new BinancePushClient(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.Binance, Credentials = new ExchangeCredentials("key123", "secret456") },
            connector, new HttpClient(new FakeHttp()), TimeProvider.System));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string? errorAfterFirstTry = null;
        var run = client.RunAsync(h =>
        {
            errorAfterFirstTry = connector.Uris.Count == 2 ? "second" : null;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        await run;
        Assert.Equal(2, connector.Uris.Count);
        Assert.Equal("second", errorAfterFirstTry);
    }
}
