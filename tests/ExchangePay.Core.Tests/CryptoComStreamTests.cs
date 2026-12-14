using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class CryptoComStreamTests
{
    private const string AuthOk = """{"id":1,"method":"public/auth","code":0}""";
    private const string SubscribeOk = """{"id":2,"method":"subscribe","code":0,"channel":"user.transactions"}""";
    private const string Heartbeat = """{"id":1587523073344,"method":"public/heartbeat","code":0}""";
    private const string HeartbeatAnswer = """{"id":1587523073344,"method":"public/respond-heartbeat"}""";

    private static string Journal(string type, string asset, string quantity) =>
        """{"id":-1,"method":"subscribe","code":0,"result":{"subscription":"user.transactions","channel":"user.transactions","data":[""" +
        $$"""{"account_id":"52e7c00f-1324-5a6z-bfgt-de445bde21a5","event_date":"2026-12-12","journal_type":"{{type}}","journal_id":"6530219466236751873","transaction_qty":"{{quantity}}","transaction_cost":"{{quantity}}","realized_pnl":"0","order_id":null,"trade_id":null,"trade_match_id":"0","event_timestamp_ms":1765540800000,"event_timestamp_ns":"1765540800000000000","client_oid":"","taker_side":"","side":"","instrument_name":"{{asset}}" }""" +
        "]}}";

    private static CryptoComPushClient Create(FakeConnector connector, TimeSpan? pause = null) =>
        new(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.CryptoCom, Credentials = new ExchangeCredentials("key123", "secret456") },
            connector, new HttpClient(new FakeHttp()), TimeProvider.System))
        {
            ConnectPause = pause ?? TimeSpan.Zero
        };

    [Fact]
    public void Login_message_is_signed_like_a_request_without_parameters()
    {
        var message = CryptoComPushClient.BuildAuth(new ExchangeCredentials("key123", "secret456"), 1, 1587846358253, out var signature);
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        Assert.Equal("public/auth", root.GetProperty("method").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt64());
        Assert.Equal("key123", root.GetProperty("api_key").GetString());
        Assert.Equal(1587846358253, root.GetProperty("nonce").GetInt64());
        Assert.Equal(CryptoComSigner.Sign("secret456", "public/auth", 1, "key123", [], 1587846358253), root.GetProperty("sig").GetString());
        // The builder names the signature, so that the client can keep it out of what it reports.
        Assert.Equal(root.GetProperty("sig").GetString(), signature);
        Assert.False(root.TryGetProperty("params", out _));
        Assert.DoesNotContain("secret456", message);
    }

    [Fact]
    public void Subscribe_message_names_the_transactions_channel()
    {
        using var doc = JsonDocument.Parse(CryptoComPushClient.BuildSubscribe(2, 1587846358253));
        var root = doc.RootElement;
        Assert.Equal("subscribe", root.GetProperty("method").GetString());
        Assert.Equal(2, root.GetProperty("id").GetInt64());
        Assert.Equal(1587846358253, root.GetProperty("nonce").GetInt64());
        var channel = Assert.Single(root.GetProperty("params").GetProperty("channels").EnumerateArray());
        Assert.Equal("user.transactions", channel.GetString());
    }

    [Fact]
    public void A_deposit_entry_is_a_hint_for_that_asset()
    {
        var hint = Assert.Single(CryptoComPushClient.Parse(Journal("ONCHAIN_DEPOSIT", "USDT", "25.5")));
        Assert.Equal("USDT", hint.Asset);
        // Asset and amount are all the entry carries, so the history has to say what arrived.
        Assert.Null(hint.Record);
        Assert.False(hint.Resync);
    }

    [Fact]
    public void Every_deposit_entry_of_a_message_gives_a_hint()
    {
        var message = """
            {"id":-1,"method":"subscribe","code":0,"result":{"subscription":"user.transactions","channel":"user.transactions","data":[
              {"journal_type":"ONCHAIN_DEPOSIT","instrument_name":"btc","transaction_qty":"0.5"},
              {"journal_type":"TRADING","instrument_name":"BTC_USDT","transaction_qty":"0.1"},
              {"journal_type":"ONCHAIN_DEPOSIT","instrument_name":"ETH","transaction_qty":"1"}
            ]}}
            """;
        Assert.Equal(["BTC", "ETH"], CryptoComPushClient.Parse(message).Select(h => h.Asset));
    }

    [Theory]
    [InlineData("ONCHAIN_WITHDRAWAL", "USDT", "-25.5")]
    [InlineData("TRADING", "BTC_USDT", "0.1")]
    [InlineData("TRADE_FEE", "USDT", "-0.01")]
    [InlineData("SUBACCOUNT_TX", "USDT", "10")]
    [InlineData("ONCHAIN_DEPOSIT", "USDT", "-3")]
    public void Other_journal_entries_are_ignored(string type, string asset, string quantity) =>
        Assert.Empty(CryptoComPushClient.Parse(Journal(type, asset, quantity)));

    [Theory]
    [InlineData(AuthOk)]
    [InlineData(SubscribeOk)]
    [InlineData("""{"id":-1,"method":"subscribe","code":0,"result":{"subscription":"user.balance","channel":"user.balance","data":[{"instrument_name":"USD","total_cash_balance":"100"}]}}""")]
    [InlineData("""{"id":-1,"method":"subscribe","code":0,"result":{"subscription":"user.transactions","channel":"user.transactions","data":[]}}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(CryptoComPushClient.Parse(message));

    [Fact]
    public void An_error_on_the_channel_drops_the_connection()
    {
        Assert.Throws<PushStreamException>(() => CryptoComPushClient.Parse("""{"id":-1,"method":"subscribe","code":40101,"message":"UNAUTHORIZED"}"""));
    }

    [Fact]
    public async Task Connects_logs_in_subscribes_answers_heartbeats_and_passes_hints_on()
    {
        var connector = new FakeConnector();
        // A heartbeat may arrive at any time, also in the middle of the login.
        var channel = connector.Add(Heartbeat, AuthOk, SubscribeOk, Heartbeat, Journal("ONCHAIN_DEPOSIT", "USDT", "25.5"));
        var client = Create(connector);

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Asset == "USDT")
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(new Uri("wss://stream.crypto.com/exchange/v1/user"), Assert.Single(connector.Uris));
        Assert.Equal(4, channel.Sent.Count);
        Assert.Contains("\"public/auth\"", channel.Sent[0]);
        Assert.Equal(HeartbeatAnswer, channel.Sent[1]);
        Assert.Contains("\"user.transactions\"", channel.Sent[2]);
        Assert.Equal(HeartbeatAnswer, channel.Sent[3]);
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("USDT", hints[1].Asset);
        Assert.All(channel.Sent, m => Assert.DoesNotContain("secret456", m));
    }

    [Fact]
    public async Task A_rejected_login_is_reported_and_retried()
    {
        var connector = new FakeConnector();
        var rejected = connector.Add("""{"id":1,"method":"public/auth","code":40101,"message":"UNAUTHORIZED"}""");
        connector.Add(AuthOk, SubscribeOk);
        var client = Create(connector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectionsAtFirstHint = 0;
        await client.RunAsync(h =>
        {
            connectionsAtFirstHint = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        // Nothing is subscribed on a connection whose login failed.
        Assert.Single(rejected.Sent);
        Assert.Equal(2, connectionsAtFirstHint);
    }

    [Fact]
    public async Task A_rejected_subscription_is_an_error()
    {
        var connector = new FakeConnector();
        connector.Add(AuthOk, """{"id":2,"method":"subscribe","code":40004,"message":"MISSING_OR_INVALID_ARGUMENT"}""");
        var client = Create(connector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var hints = 0;
        // The second connect fails because nothing more is scripted; by then the error has been recorded.
        var run = client.RunAsync(_ =>
        {
            hints++;
            return ValueTask.CompletedTask;
        }, cts.Token);
        while (connector.Uris.Count < 2 && !cts.IsCancellationRequested)
            await Task.Delay(20);
        cts.Cancel();
        await run;

        Assert.Equal(0, hints);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public void The_descriptor_builds_the_push_client()
    {
        var client = CryptoComExchange.Descriptor.CreatePushClient!(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.CryptoCom, Credentials = new ExchangeCredentials("key123", "secret456") },
            new FakeConnector(), new HttpClient(new FakeHttp()), TimeProvider.System));
        var push = Assert.IsType<CryptoComPushClient>(client);
        // One second between connecting and the first request, as Crypto.com asks.
        Assert.Equal(TimeSpan.FromSeconds(1), push.ConnectPause);
        Assert.False(push.IsConnected);
    }
}
