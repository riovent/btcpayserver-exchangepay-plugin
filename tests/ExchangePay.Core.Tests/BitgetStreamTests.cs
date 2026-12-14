using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Bitget;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class BitgetStreamTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Passphrase = "phrase789";
    private static readonly ExchangeCredentials Credentials = new("key123", Secret, Passphrase);

    // The answers and the push of Bitget's WebSocket pages.
    private const string LoginAck = """{"event":"login","code":"0","msg":""}""";
    private const string LoginRefused = """{"event":"error","code":"30005","msg":"error"}""";
    private const string SubscribeAck = """{"event":"subscribe","arg":{"instType":"SPOT","channel":"account","coin":"default"}}""";
    private const string OfficialPush = """
        {"action":"snapshot","arg":{"instType":"SPOT","channel":"account","coin":"default"},
         "data":[{"coin":"USDT","available":"100000","frozen":"0","locked":"0","limitAvailable":"0","uTime":"1697092295506"}],
         "ts":1695713887792}
        """;

    private static BitgetPushClient Create(FakeConnector connector) => new(new PushClientContext(
        new ExchangeConnectionOptions { Exchange = ExchangeKind.Bitget, Credentials = Credentials },
        connector, new HttpClient(new FakeHttp()), new FixedTime(Now)));

    private static string Push(params (string Coin, string Available, string Frozen, string Locked)[] coins)
    {
        var data = string.Join(",", coins.Select(c =>
            $$"""{"coin":"{{c.Coin}}","available":"{{c.Available}}","frozen":"{{c.Frozen}}","locked":"{{c.Locked}}","limitAvailable":"0","uTime":"1697092295506"}"""));
        return $$"""{"action":"snapshot","arg":{"instType":"SPOT","channel":"account","coin":"default"},"data":[{{data}}],"ts":1695713887792}""";
    }

    [Fact]
    public void Login_message_is_signed_over_the_time_in_seconds()
    {
        var message = BitgetPushClient.BuildLogin(Credentials, Now, out var signature);
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        Assert.Equal("login", root.GetProperty("op").GetString());
        var arg = Assert.Single(root.GetProperty("args").EnumerateArray());
        Assert.Equal("key123", arg.GetProperty("apiKey").GetString());
        Assert.Equal(Passphrase, arg.GetProperty("passphrase").GetString());
        var seconds = Now.ToUnixTimeSeconds().ToString();
        Assert.Equal(seconds, arg.GetProperty("timestamp").GetString());
        // timestamp + "GET" + "/user/verify", computed here.
        var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(seconds + "GET/user/verify")));
        Assert.Equal(expected, arg.GetProperty("sign").GetString());
        // The builder names the signature, so that the client can keep it out of what it reports.
        Assert.Equal(expected, signature);
        // The signature goes out as it is, with no character of it escaped.
        Assert.Contains($"\"sign\":\"{expected}\"", message);
        Assert.DoesNotContain(Secret, message);
    }

    [Fact]
    public void Subscribes_to_the_spot_account_channel()
    {
        using var doc = JsonDocument.Parse(BitgetPushClient.SubscribeMessage);
        Assert.Equal("subscribe", doc.RootElement.GetProperty("op").GetString());
        var arg = Assert.Single(doc.RootElement.GetProperty("args").EnumerateArray());
        Assert.Equal("SPOT", arg.GetProperty("instType").GetString());
        Assert.Equal("account", arg.GetProperty("channel").GetString());
        Assert.Equal("default", arg.GetProperty("coin").GetString());
    }

    [Fact]
    public void A_balance_that_shows_up_or_went_up_is_a_hint_for_that_asset()
    {
        var client = Create(new FakeConnector());

        // The first push of a coin that holds something.
        Assert.Equal("USDT", Assert.Single(client.Parse(OfficialPush)).Asset);
        // The same balance again says nothing new.
        Assert.Empty(client.Parse(OfficialPush));
        Assert.Equal("USDT", Assert.Single(client.Parse(Push(("USDT", "100025.5", "0", "0")))).Asset);
        // A withdrawal or a transfer out.
        Assert.Empty(client.Parse(Push(("USDT", "90000", "0", "0"))));
        // An order that locks part of the balance moves funds inside the account only.
        Assert.Empty(client.Parse(Push(("USDT", "50000", "40000", "0"))));
        Assert.Empty(client.Parse(Push(("USDT", "50000", "30000", "10000"))));
        Assert.Equal("USDT", Assert.Single(client.Parse(Push(("USDT", "50000.01", "30000", "10000")))).Asset);
    }

    [Fact]
    public void Every_coin_of_a_push_is_looked_at()
    {
        var client = Create(new FakeConnector());
        // An empty coin is no deposit; the codes come back in upper case.
        var first = client.Parse(Push(("usdt", "10", "0", "0"), ("BTC", "0", "0", "0"), ("ETH", "0.5", "0", "0")));
        Assert.Equal(["USDT", "ETH"], first.Select(h => h.Asset));
        Assert.All(first, h => Assert.False(h.Resync));
        Assert.All(first, h => Assert.Null(h.Record));

        var second = client.Parse(Push(("USDT", "10", "0", "0"), ("BTC", "0.01", "0", "0"), ("ETH", "0.4", "0", "0")));
        Assert.Equal("BTC", Assert.Single(second).Asset);
    }

    [Theory]
    [InlineData("pong")]
    [InlineData(LoginAck)]
    [InlineData(SubscribeAck)]
    [InlineData("""{"event":"unsubscribe","arg":{"instType":"SPOT","channel":"account","coin":"default"}}""")]
    // Another channel, should one ever be pushed on this connection.
    [InlineData("""{"action":"snapshot","arg":{"instType":"SPOT","channel":"orders","instId":"BTCUSDT"},"data":[{"coin":"USDT","available":"5"}],"ts":1}""")]
    [InlineData("""{"action":"snapshot","arg":{"instType":"SPOT","channel":"account","coin":"default"},"data":[],"ts":1}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(Create(new FakeConnector()).Parse(message));

    [Fact]
    public void An_error_on_the_stream_drops_the_connection()
    {
        var ex = Assert.Throws<PushStreamException>(() => Create(new FakeConnector()).Parse("""{"event":"error","code":"30004","msg":"User needs to log in"}"""));
        Assert.Contains("30004", ex.Message);
    }

    [Fact]
    public async Task Logs_in_subscribes_and_passes_hints_on()
    {
        var connector = new FakeConnector();
        var channel = connector.Add(LoginAck, SubscribeAck, OfficialPush);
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

        Assert.Equal(new Uri("wss://ws.bitget.com/v2/ws/private"), Assert.Single(connector.Uris));
        Assert.Equal([BitgetPushClient.BuildLogin(Credentials, Now, out _), BitgetPushClient.SubscribeMessage], channel.Sent);
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("USDT", hints[1].Asset);
    }

    [Fact]
    public async Task Waits_for_both_confirmations_and_answers_a_ping()
    {
        var connector = new FakeConnector();
        var channel = connector.Add(
            // Nothing of this confirms the login or the account channel.
            "pong",
            """{"event":"login","code":0,"msg":""}""",
            """{"event":"subscribe","arg":{"instType":"SPOT","channel":"orders","instId":"default"}}""",
            SubscribeAck,
            "ping",
            "pong",
            OfficialPush);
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

        Assert.Equal(3, channel.Sent.Count);
        Assert.Contains("\"op\":\"login\"", channel.Sent[0]);
        Assert.Equal(BitgetPushClient.SubscribeMessage, channel.Sent[1]);
        Assert.Equal("pong", channel.Sent[2]);
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
    }

    [Theory]
    [InlineData(LoginRefused, "30005", 1)]
    [InlineData("""{"event":"login","code":"30011","msg":"Invalid ACCESS_KEY"}""", "30011", 1)]
    // Should an answer ever repeat the passphrase or the key, both of which the login carries, it is not passed on.
    [InlineData("""{"event":"error","code":"30012","msg":"Invalid ACCESS_PASSPHRASE phrase789"}""", "30012", 1)]
    [InlineData("""{"event":"error","code":"30011","msg":"Invalid ACCESS_KEY key123"}""", "30011", 1)]
    [InlineData("""{"event":"login","code":"30011","msg":"Invalid ACCESS_KEY key123 secret456"}""", "30011", 1)]
    // The login went through and the subscription did not.
    [InlineData("""{"event":"error","arg":{"instType":"SPOT","channel":"account","coin":"default"},"code":"30001","msg":"Channel does not exist"}""", "30001", 2)]
    public async Task A_refused_login_or_subscription_is_reported(string answer, string code, int sent)
    {
        var connector = new FakeConnector();
        var channel = sent == 1 ? connector.Add(answer) : connector.Add(LoginAck, answer);
        var client = Create(connector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hints = 0;
        var run = client.RunAsync(_ =>
        {
            hints++;
            return ValueTask.CompletedTask;
        }, cts.Token);
        string? error;
        while ((error = client.LastError) is null)
            await Task.Delay(10, cts.Token);
        cts.Cancel();
        await run;

        Assert.Contains(code, error);
        Assert.DoesNotContain(Secret, error);
        Assert.DoesNotContain(Passphrase, error);
        Assert.DoesNotContain("key123", error);
        // Never counted as connected, and nothing was sent after the refusal.
        Assert.Equal(0, hints);
        Assert.False(client.IsConnected);
        Assert.Equal(sent, channel.Sent.Count);
    }

    [Fact]
    public async Task A_refused_login_is_retried()
    {
        var connector = new FakeConnector();
        var first = connector.Add(LoginRefused);
        var second = connector.Add(LoginAck, SubscribeAck);
        var client = Create(connector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectedOn = 0;
        await client.RunAsync(h =>
        {
            connectedOn = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(2, connector.Uris.Count);
        Assert.Equal(2, connectedOn);
        Assert.Single(first.Sent);
        Assert.Equal(2, second.Sent.Count);
    }

    [Fact]
    public async Task After_a_reconnect_the_first_push_counts_again()
    {
        var connector = new FakeConnector();
        // The error drops the first connection. What it had seen of the balances is forgotten with it.
        connector.Add(LoginAck, SubscribeAck, OfficialPush, """{"event":"error","code":"30004","msg":"User needs to log in"}""");
        connector.Add(LoginAck, SubscribeAck, OfficialPush);
        var client = Create(connector);

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (hints.Count == 4)
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(2, connector.Uris.Count);
        Assert.Equal([true, false, true, false], hints.Select(h => h.Resync));
        Assert.Equal(new string?[] { null, "USDT", null, "USDT" }, hints.Select(h => h.Asset));
    }
}
