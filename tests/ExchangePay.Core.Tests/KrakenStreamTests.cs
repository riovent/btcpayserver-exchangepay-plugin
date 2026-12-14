using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Kraken;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class KrakenStreamTests
{
    // The private key of the example in Kraken's authentication guide.
    private const string Secret = "kQH5HW/8p1uGOVjbgWA7FunAmGO8lsSUXNsu3eow76sz84Q18fWxnyRzBHCd3pd5nE9qa99HAZtuZuj6F1huXg==";

    // The example of Kraken's reference.
    private const string Token = "1Dwc4lzSwNWOAwkMdqhssNNFhs1ed606d1WcF3XfEMw";
    private const string TokenAnswer = """{"error":[],"result":{"token":"1Dwc4lzSwNWOAwkMdqhssNNFhs1ed606d1WcF3XfEMw","expires":900}}""";

    private const string Subscribed =
        """{"method":"subscribe","req_id":1,"result":{"channel":"balances","snapshot":false},"success":true,"time_in":"2023-09-22T10:23:42.900000Z","time_out":"2023-09-22T10:23:42.900100Z"}""";

    // The example of Kraken's reference.
    private const string DepositUpdate = """
        {"channel":"balances","type":"update","data":[{"ledger_id":"ADKKFF-WEA5A-CNUBHG","ref_id":"AGBWUJRU-LAREZ-W3UFAN",
         "timestamp":"2023-09-22T10:23:42.925034Z","type":"deposit","asset":"BTC","category":"deposit","wallet_type":"spot",
         "wallet_id":"main","amount":0.01,"fee":0.0,"balance":0.02}],"sequence":2}
        """;

    private static KrakenPushClient Create(FakeConnector connector, FakeHttp http) => new(new PushClientContext(
        new ExchangeConnectionOptions { Exchange = ExchangeKind.Kraken, Credentials = new ExchangeCredentials("key123", Secret) },
        connector, http.Client(), TimeProvider.System));

    [Fact]
    public void Subscribe_message_names_the_channel_and_carries_the_token()
    {
        using var doc = JsonDocument.Parse(KrakenPushClient.BuildSubscribe(Token));
        var root = doc.RootElement;
        Assert.Equal("subscribe", root.GetProperty("method").GetString());
        Assert.Equal(1, root.GetProperty("req_id").GetInt32());
        var p = root.GetProperty("params");
        Assert.Equal("balances", p.GetProperty("channel").GetString());
        Assert.Equal(Token, p.GetProperty("token").GetString());
        Assert.False(p.GetProperty("snapshot").GetBoolean());
    }

    [Fact]
    public void A_deposit_entry_is_a_hint_for_that_asset()
    {
        Assert.Equal("BTC", Assert.Single(KrakenPushClient.Parse(DepositUpdate)).Asset);
    }

    [Fact]
    public void Hints_use_canonical_codes_and_name_an_asset_once()
    {
        var hints = KrakenPushClient.Parse("""
            {"channel":"balances","type":"update","data":[
              {"type":"deposit","asset":"XBT","wallet_type":"spot","wallet_id":"main","amount":"0.5","balance":1.5},
              {"type":"deposit","asset":"BTC","wallet_type":"spot","wallet_id":"main","amount":0.25,"balance":1.75},
              {"type":"transfer","asset":"USDT","wallet_type":"spot","wallet_id":"main","amount":12.5,"balance":12.5}
            ],"sequence":7}
            """);
        Assert.Equal(["BTC", "USDT"], hints.Select(h => h.Asset));
        Assert.All(hints, h => Assert.False(h.Resync));
    }

    [Theory]
    // Money going out.
    [InlineData("""{"channel":"balances","type":"update","data":[{"type":"withdrawal","asset":"BTC","amount":-0.01,"balance":0.01}],"sequence":3}""")]
    [InlineData("""{"channel":"balances","type":"update","data":[{"type":"deposit","asset":"BTC","amount":-0.01,"balance":0.01}],"sequence":3}""")]
    // A trade credits one asset and is not a payment.
    [InlineData("""{"channel":"balances","type":"update","data":[{"type":"trade","asset":"USDT","amount":100,"balance":100}],"sequence":4}""")]
    // A move between the account's own wallets.
    [InlineData("""{"channel":"balances","type":"update","data":[{"type":"transfer","subtype":"spotfromfutures","asset":"USDT","amount":100,"balance":100}],"sequence":5}""")]
    // The snapshot lists what is already there.
    [InlineData("""{"channel":"balances","type":"snapshot","data":[{"asset":"BTC","asset_class":"currency","balance":1.2,"wallets":[{"type":"spot","id":"main","balance":1.2}]}],"sequence":1}""")]
    [InlineData("""{"channel":"heartbeat"}""")]
    [InlineData("""{"channel":"status","type":"update","data":[{"api_version":"v2","connection_id":1,"system":"online","version":"2.0.0"}]}""")]
    [InlineData("""{"method":"pong","time_in":"2023-09-24T14:10:23.799685Z","time_out":"2023-09-24T14:10:23.799703Z"}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(KrakenPushClient.Parse(message));

    [Fact]
    public async Task Fetches_a_token_subscribes_and_passes_hints_on()
    {
        var http = new FakeHttp().On("/0/private/GetWebSocketsToken", TokenAnswer);
        var connector = new FakeConnector();
        var channel = connector.Add(
            """{"channel":"status","type":"update","data":[{"api_version":"v2","connection_id":1,"system":"online","version":"2.0.0"}]}""",
            Subscribed,
            """{"channel":"heartbeat"}""",
            DepositUpdate);
        var client = Create(connector, http);

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Asset == "BTC")
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(new Uri("wss://ws-auth.kraken.com/v2"), Assert.Single(connector.Uris));
        var tokenRequest = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, tokenRequest.Method);
        Assert.Equal("/0/private/GetWebSocketsToken", tokenRequest.Uri.AbsolutePath);
        Assert.True(tokenRequest.Headers.ContainsKey("API-Sign"));

        using var sent = JsonDocument.Parse(Assert.Single(channel.Sent));
        Assert.Equal("balances", sent.RootElement.GetProperty("params").GetProperty("channel").GetString());
        Assert.Equal(Token, sent.RootElement.GetProperty("params").GetProperty("token").GetString());

        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("BTC", hints[1].Asset);
    }

    [Fact]
    public async Task A_rejected_subscription_is_reported_and_retried_with_a_new_token()
    {
        var http = new FakeHttp().On("/0/private/GetWebSocketsToken", TokenAnswer);
        var connector = new FakeConnector();
        connector.Add("""{"method":"subscribe","req_id":1,"success":false,"error":"EGeneral:Permission denied","time_in":"2023-09-22T10:23:42.900000Z","time_out":"2023-09-22T10:23:42.900100Z"}""");
        connector.Add(Subscribed);
        var client = Create(connector, http);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectionsAtFirstHint = 0;
        await client.RunAsync(h =>
        {
            connectionsAtFirstHint = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(2, connectionsAtFirstHint);
        // Every connection gets a token of its own.
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task An_error_text_that_repeats_the_token_is_not_passed_on()
    {
        var http = new FakeHttp().On("/0/private/GetWebSocketsToken", TokenAnswer);
        var connector = new FakeConnector();
        connector.Add($$"""{"method":"subscribe","req_id":1,"success":false,"error":"Token {{Token}} is not valid"}""");
        var client = Create(connector, http);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await client.RunAsync(_ => ValueTask.CompletedTask, cts.Token);

        Assert.Contains("rejected", client.LastError);
        Assert.DoesNotContain(Token, client.LastError);
    }

    [Fact]
    public async Task A_key_that_may_not_use_the_stream_shows_as_the_last_error()
    {
        var http = new FakeHttp().On("/0/private/GetWebSocketsToken", """{"error":["EGeneral:Permission denied"]}""");
        var connector = new FakeConnector();
        var client = Create(connector, http);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await client.RunAsync(_ => ValueTask.CompletedTask, cts.Token);

        Assert.Empty(connector.Uris);
        Assert.False(client.IsConnected);
        Assert.Contains("Permission denied", client.LastError);
        Assert.DoesNotContain(Secret, client.LastError);
    }
}
