using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.KuCoin;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class KuCoinStreamTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private const string Token =
        """{"code":"200000","data":{"token":"2neAiuYvAU61ZD+XAN/Mg==","instanceServers":[{"endpoint":"wss://ws-api-spot.kucoin.com/","encrypt":true,"protocol":"websocket","pingInterval":18000,"pingTimeout":10000}]}}""";

    private static string Balance(string relationEvent, string availableChange, string currency = "USDT") =>
        $$$"""{"topic":"/account/balance","type":"message","subject":"account.balance","id":"354689988084000","userId":"633559791e1cbc0001f319bc","channelType":"private","data":{"accountId":"548674591753","currency":"{{{currency}}}","total":"21.133773386762","available":"20.132773386762","hold":"1.001","availableChange":"{{{availableChange}}}","holdChange":"0","relationContext":{},"relationEvent":"{{{relationEvent}}}","relationEventId":"354689988084000","time":"1730269283892"}}""";

    private static KuCoinPushClient Create(FakeConnector connector, FakeHttp http, string? region = null, Uri? webSocketUri = null) =>
        new(new PushClientContext(
            new ExchangeConnectionOptions
            {
                Exchange = ExchangeKind.KuCoin,
                Credentials = new ExchangeCredentials("key123", "secret456", "pass789"),
                Region = region,
                WebSocketUri = webSocketUri
            },
            connector, http.Client(), new FixedTime(Now)));

    [Fact]
    public void Subscribe_message_asks_for_the_private_balance_topic()
    {
        using var doc = JsonDocument.Parse(KuCoinPushClient.BuildSubscribe("1545910660739"));
        var root = doc.RootElement;
        Assert.Equal("1545910660739", root.GetProperty("id").GetString());
        Assert.Equal("subscribe", root.GetProperty("type").GetString());
        Assert.Equal("/account/balance", root.GetProperty("topic").GetString());
        Assert.True(root.GetProperty("privateChannel").GetBoolean());
        // An acknowledgement is only sent when asked for.
        Assert.True(root.GetProperty("response").GetBoolean());
    }

    [Fact]
    public void A_deposit_event_is_a_hint_for_that_asset()
    {
        var hints = KuCoinPushClient.Parse(Balance("main.deposit", "25.5", "usdt"));
        var hint = Assert.Single(hints);
        Assert.Equal("USDT", hint.Asset);
        Assert.Null(hint.Record);
        Assert.False(hint.Resync);
    }

    [Theory]
    // A deposit to an address on the spot side and a transfer from another user have no event of their own.
    [InlineData("main.transfer")]
    [InlineData("main.other")]
    [InlineData("trade.transfer")]
    [InlineData("trade.other")]
    [InlineData("other")]
    [InlineData("")]
    public void A_rising_balance_that_is_not_a_trade_is_a_hint(string relationEvent) =>
        Assert.Equal("BTC", Assert.Single(KuCoinPushClient.Parse(Balance(relationEvent, "0.001", "BTC"))).Asset);

    [Theory]
    [InlineData("trade.hold", "-0.5005")]
    [InlineData("trade.setted", "12")]
    [InlineData("trade_hf.setted", "12")]
    [InlineData("margin.transfer", "12")]
    [InlineData("main.withdraw_hold", "-10")]
    [InlineData("main.withdraw_done", "0")]
    [InlineData("main.transfer", "-3")]
    [InlineData("main.other", "not-a-number")]
    public void Trades_and_falling_balances_are_ignored(string relationEvent, string availableChange) =>
        Assert.Empty(KuCoinPushClient.Parse(Balance(relationEvent, availableChange)));

    [Theory]
    [InlineData("""{"id":"hQvf8jkno","type":"welcome"}""")]
    [InlineData("""{"id":"1545910660739","type":"ack"}""")]
    [InlineData("""{"id":"1545910590801","type":"pong"}""")]
    [InlineData("""{"topic":"/spotMarket/tradeOrders","type":"message","subject":"orderChange","data":{"currency":"USDT","availableChange":"5","relationEvent":"main.deposit"}}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(KuCoinPushClient.Parse(message));

    [Fact]
    public void An_error_message_drops_the_connection()
    {
        var ex = Assert.Throws<ExchangeApiException>(() => KuCoinPushClient.Parse("""{"id":"1","type":"error","code":401,"data":"token is expired"}"""));
        Assert.Equal("401", ex.Code);
        Assert.Contains("token is expired", ex.Message);
    }

    [Fact]
    public void The_token_is_added_to_the_address_the_exchange_named()
    {
        var uri = KuCoinPushClient.WithToken(new Uri("wss://ws-api-spot.kucoin.com/endpoint?x=1"), "a+b/c==", "abc123");
        Assert.Equal("ws-api-spot.kucoin.com", uri.Host);
        Assert.Equal("/endpoint", uri.AbsolutePath);
        Assert.Equal("?x=1&token=a%2Bb%2Fc%3D%3D&connectId=abc123", uri.Query);
    }

    [Fact]
    public async Task Fetches_a_token_connects_subscribes_and_passes_hints_on()
    {
        var subscribeId = Now.ToUnixTimeMilliseconds().ToString();
        var http = new FakeHttp().On("/api/v1/bullet-private", Token);
        var connector = new FakeConnector();
        var channel = connector.Add(
            """{"id":"hQvf8jkno","type":"welcome"}""",
            $$"""{"id":"{{subscribeId}}","type":"ack"}""",
            Balance("trade.hold", "-1"),
            Balance("main.deposit", "25.5"));
        var client = Create(connector, http);

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Asset == "USDT")
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        // The token call is a signed POST without a body.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v1/bullet-private", req.Uri.PathAndQuery);
        Assert.Equal("", req.Body);
        Assert.Equal("key123", req.Headers["KC-API-KEY"]);
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "POST", "/api/v1/bullet-private"), req.Headers["KC-API-SIGN"]);

        var uri = Assert.Single(connector.Uris);
        Assert.Equal("wss", uri.Scheme);
        Assert.Equal("ws-api-spot.kucoin.com", uri.Host);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("2neAiuYvAU61ZD+XAN/Mg==", query["token"]);
        Assert.False(string.IsNullOrEmpty(query["connectId"]));

        // Nothing is sent before the welcome; then one subscription, confirmed by its acknowledgement.
        using var sent = JsonDocument.Parse(Assert.Single(channel.Sent));
        Assert.Equal("subscribe", sent.RootElement.GetProperty("type").GetString());
        Assert.Equal("/account/balance", sent.RootElement.GetProperty("topic").GetString());
        Assert.Equal(subscribeId, sent.RootElement.GetProperty("id").GetString());

        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("USDT", hints[1].Asset);
    }

    [Fact]
    public async Task A_custom_address_is_used_instead_of_the_one_in_the_token_answer()
    {
        var http = new FakeHttp().On("/api/v1/bullet-private", Token);
        var connector = new FakeConnector();
        connector.Add("""{"id":"c1","type":"welcome"}""", $$"""{"id":"{{Now.ToUnixTimeMilliseconds()}}","type":"ack"}""");
        var client = Create(connector, http, webSocketUri: new Uri("wss://proxy.example.test/kucoin"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(_ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        var uri = Assert.Single(connector.Uris);
        Assert.Equal("proxy.example.test", uri.Host);
        Assert.Equal("/kucoin", uri.AbsolutePath);
        Assert.Contains("token=", uri.Query);
    }

    [Fact]
    public async Task KuCoin_TR_takes_its_token_from_its_own_host()
    {
        var http = new FakeHttp().On("/api/v1/bullet-private",
            """{"code":"200000","data":{"token":"trtoken","instanceServers":[{"endpoint":"wss://ws-api-spot.kucoin.tr/","pingInterval":18000,"pingTimeout":10000}]}}""");
        var connector = new FakeConnector();
        connector.Add("""{"id":"c1","type":"welcome"}""", $$"""{"id":"{{Now.ToUnixTimeMilliseconds()}}","type":"ack"}""");
        var client = Create(connector, http, region: "tr");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(_ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal("api.kucoin.tr", Assert.Single(http.Requests).Uri.Host);
        Assert.Equal("ws-api-spot.kucoin.tr", Assert.Single(connector.Uris).Host);
    }

    [Fact]
    public async Task A_rejected_connection_is_reported_and_retried()
    {
        var http = new FakeHttp().On("/api/v1/bullet-private", Token);
        var connector = new FakeConnector();
        var rejected = connector.Add("""{"id":"c1","type":"error","code":401,"data":"token is invalid"}""");
        connector.Add("""{"id":"c2","type":"welcome"}""", $$"""{"id":"{{Now.ToUnixTimeMilliseconds()}}","type":"ack"}""");
        var client = Create(connector, http);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectedOnTry = 0;
        await client.RunAsync(_ =>
        {
            connectedOnTry = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(2, connectedOnTry);
        // Every connection gets a token of its own, and nothing is sent on a connection KuCoin refused.
        Assert.Equal(2, http.Requests.Count);
        Assert.Empty(rejected.Sent);
    }

    [Fact]
    public async Task A_failed_token_request_is_the_reported_error_and_holds_no_secret()
    {
        var http = new FakeHttp().On("/api/v1/bullet-private", """{"code":"400003","msg":"KC-API-KEY not exists"}""", System.Net.HttpStatusCode.Unauthorized);
        var connector = new FakeConnector();
        var client = Create(connector, http);

        // The first try fails at once; the run is stopped while it waits to try again.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await client.RunAsync(_ => ValueTask.CompletedTask, cts.Token);

        Assert.False(client.IsConnected);
        Assert.Empty(connector.Uris);
        Assert.Contains("KC-API-KEY not exists", client.LastError);
        Assert.DoesNotContain("secret456", client.LastError);
        Assert.DoesNotContain("pass789", client.LastError);
    }

    // ---- Where the token is sent ------------------------------------------------------------------

    private static string Servers(params string[] endpoints) => JsonSerializer.Serialize(new
    {
        code = "200000",
        data = new
        {
            token = "2neAiuYvAU61ZD+XAN/Mg==",
            instanceServers = endpoints.Select(endpoint => new { endpoint, encrypt = true, protocol = "websocket", pingInterval = 18000, pingTimeout = 10000 })
        }
    });

    private static async Task<Uri> ConnectedToAsync(string tokenAnswer, string? region = null)
    {
        var http = new FakeHttp().On("/api/v1/bullet-private", tokenAnswer);
        var connector = new FakeConnector();
        connector.Add("""{"id":"c1","type":"welcome"}""", $$"""{"id":"{{Now.ToUnixTimeMilliseconds()}}","type":"ack"}""");
        var client = Create(connector, http, region);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(_ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        return Assert.Single(connector.Uris);
    }

    /// <summary>
    /// The server of a connection is the one address that is no constant of this library: KuCoin names it
    /// in the answer that holds the token, and the token travels in the address. A name that is not under
    /// the region's own domain is left aside, and the token goes to the region's own address.
    /// </summary>
    [Theory]
    [InlineData("wss://ws-api-spot.kucoin.com.example.test/")]
    [InlineData("wss://kucoin.com.example.test/")]
    [InlineData("wss://examplekucoin.com/")]
    [InlineData("wss://com/")]
    [InlineData("wss://ws-api-spot.kucoin.tr/")]
    [InlineData("wss://203.0.113.7/")]
    [InlineData("wss://ws-api-spot.kucoin.com:8443/")]
    [InlineData("wss://someone@ws-api-spot.kucoin.com/")]
    [InlineData("wss://someone:word@ws-api-spot.kucoin.com/")]
    [InlineData("ws://ws-api-spot.kucoin.com/")]
    [InlineData("https://ws-api-spot.kucoin.com/")]
    [InlineData("//ws-api-spot.kucoin.com/")]
    [InlineData("not an address")]
    [InlineData("")]
    public async Task The_token_is_only_sent_to_a_server_under_the_region_s_own_domain(string named)
    {
        var uri = await ConnectedToAsync(Servers(named));

        Assert.Equal("wss", uri.Scheme);
        Assert.Equal("ws-api-spot.kucoin.com", uri.Host);
        Assert.Equal(443, uri.Port);
        Assert.Equal("", uri.UserInfo);
        Assert.Equal("2neAiuYvAU61ZD+XAN/Mg==", System.Web.HttpUtility.ParseQueryString(uri.Query)["token"]);
    }

    [Theory]
    [InlineData("wss://ws-api-spot.kucoin.com/endpoint", null, "ws-api-spot.kucoin.com", "/endpoint")]
    [InlineData("wss://ws-push-7.kucoin.com/", null, "ws-push-7.kucoin.com", "/")]
    [InlineData("wss://a.b.kucoin.com/", null, "a.b.kucoin.com", "/")]
    [InlineData("wss://WS-Push.KuCoin.com:443/", null, "ws-push.kucoin.com", "/")]
    [InlineData("wss://ws-push-7.kucoin.tr/", "tr", "ws-push-7.kucoin.tr", "/")]
    public async Task A_server_under_the_region_s_own_domain_is_used_as_KuCoin_names_it(string named, string? region, string host, string path)
    {
        var uri = await ConnectedToAsync(Servers(named), region);

        Assert.Equal(host, uri.Host);
        Assert.Equal(path, uri.AbsolutePath);
        Assert.Equal(443, uri.Port);
    }

    [Fact]
    public async Task Of_several_named_servers_the_first_under_the_region_s_own_domain_is_used()
    {
        var uri = await ConnectedToAsync(Servers("wss://ws.example.test/", "wss://ws-push-2.kucoin.com/", "wss://ws-push-3.kucoin.com/"));

        Assert.Equal("ws-push-2.kucoin.com", uri.Host);
    }

    [Fact]
    public async Task Without_a_named_server_the_region_s_own_address_is_used()
    {
        var uri = await ConnectedToAsync("""{"code":"200000","data":{"token":"2neAiuYvAU61ZD+XAN/Mg=="}}""");

        Assert.Equal("ws-api-spot.kucoin.com", uri.Host);
    }
}
