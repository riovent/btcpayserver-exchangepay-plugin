using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class GateStreamTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private const string Subscribed =
        """{"time":1797076800,"time_ms":1797076800123,"channel":"spot.balances","event":"subscribe","error":null,"result":{"status":"success"}}""";

    private static string Update(string changeType, string change, string currency = "USDT") =>
        $$"""{"time":1605248616,"time_ms":1605248616763,"channel":"spot.balances","event":"update","result":[{"timestamp":"1667556323","timestamp_ms":"1667556323730","user":"1000001","currency":"{{currency}}","change":"{{change}}","total":"222244.3827652","available":"222244.3827","freeze":"5","freeze_change":"0","change_type":"{{changeType}}"}]}""";

    private static GatePushClient Create(FakeConnector connector, string? region = null) =>
        new(new PushClientContext(
            new ExchangeConnectionOptions
            {
                Exchange = ExchangeKind.Gate,
                Credentials = new ExchangeCredentials("key123", "secret456"),
                Region = region
            },
            connector, new HttpClient(new FakeHttp()), new FixedTime(Now)));

    [Fact]
    public void Subscribe_message_is_signed_over_channel_event_and_time()
    {
        var message = GatePushClient.BuildSubscribe(new ExchangeCredentials("key123", "secret456"), 1611541000, out var signature);
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        Assert.Equal(1611541000, root.GetProperty("time").GetInt64());
        Assert.Equal("spot.balances", root.GetProperty("channel").GetString());
        Assert.Equal("subscribe", root.GetProperty("event").GetString());
        // One subscription without a payload covers every asset.
        Assert.False(root.TryGetProperty("payload", out _));
        var auth = root.GetProperty("auth");
        Assert.Equal("api_key", auth.GetProperty("method").GetString());
        Assert.Equal("key123", auth.GetProperty("KEY").GetString());
        var expected = Convert.ToHexStringLower(HMACSHA512.HashData(
            Encoding.UTF8.GetBytes("secret456"), Encoding.UTF8.GetBytes("channel=spot.balances&event=subscribe&time=1611541000")));
        Assert.Equal(expected, auth.GetProperty("SIGN").GetString());
        // The builder names the signature, so that the client can keep it out of what it reports.
        Assert.Equal(expected, signature);
        Assert.Equal(128, expected.Length);
        Assert.DoesNotContain("secret456", message);
    }

    [Fact]
    public void A_deposit_is_a_hint_for_that_asset()
    {
        var hint = Assert.Single(GatePushClient.Parse(Update("deposit", "100", "usdt")));
        Assert.Equal("USDT", hint.Asset);
        Assert.Null(hint.Record);
        Assert.False(hint.Resync);
    }

    [Theory]
    // How a transfer from another Gate user is labelled is not documented.
    [InlineData("other")]
    [InlineData("some-new-type")]
    public void A_rising_balance_that_is_not_the_accounts_own_doing_is_a_hint(string changeType) =>
        Assert.Equal("BTC", Assert.Single(GatePushClient.Parse(Update(changeType, "0.001", "BTC"))).Asset);

    [Fact]
    public void Older_messages_without_a_change_type_count_by_their_sign()
    {
        const string rising = """{"time":1605248616,"channel":"spot.balances","event":"update","result":[{"timestamp":"1605248616","timestamp_ms":"1605248616123","user":"1000001","currency":"USDT","change":"100","total":"1032951.325075926","available":"1022943.325075926"}]}""";
        Assert.Equal("USDT", Assert.Single(GatePushClient.Parse(rising)).Asset);
        Assert.Empty(GatePushClient.Parse(rising.Replace("\"change\":\"100\"", "\"change\":\"-100\"")));
    }

    [Theory]
    [InlineData("order-create", "0")]
    [InlineData("order-match", "15")]
    [InlineData("order-update", "15")]
    [InlineData("trade-fee-deduct", "-0.01")]
    [InlineData("withdraw", "-50")]
    [InlineData("margin-transfer", "20")]
    [InlineData("future-transfer", "20")]
    [InlineData("cross-margin-transfer", "20")]
    [InlineData("other", "-1")]
    [InlineData("other", "not-a-number")]
    public void Trades_transfers_and_falling_balances_are_ignored(string changeType, string change) =>
        Assert.Empty(GatePushClient.Parse(Update(changeType, change)));

    [Theory]
    [InlineData("""{"time":1545404023,"channel":"spot.pong","event":"","error":null,"result":null}""")]
    [InlineData(Subscribed)]
    [InlineData("""{"time":1605248616,"channel":"spot.orders","event":"update","result":[{"currency":"USDT","change":"5","change_type":"deposit"}]}""")]
    [InlineData("""{"time":1605248616,"channel":"spot.balances","event":"update","result":[]}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(GatePushClient.Parse(message));

    [Fact]
    public void One_message_can_name_several_assets_each_once()
    {
        const string message = """{"time":1,"channel":"spot.balances","event":"update","result":[{"currency":"USDT","change":"5","change_type":"deposit"},{"currency":"ETH","change":"-1","change_type":"withdraw"},{"currency":"BTC","change":"0.1","change_type":"deposit"},{"currency":"USDT","change":"7","change_type":"deposit"}]}""";
        Assert.Equal(["USDT", "BTC"], GatePushClient.Parse(message).Select(h => h.Asset));
    }

    [Fact]
    public void An_error_on_the_channel_drops_the_connection()
    {
        var ex = Assert.Throws<ExchangeApiException>(() => GatePushClient.Parse(
            """{"time":1,"channel":"spot.balances","event":"update","error":{"code":4,"message":"authentication fail"},"result":null}"""));
        Assert.Equal("4", ex.Code);
    }

    [Fact]
    public async Task Connects_subscribes_and_passes_hints_on()
    {
        var connector = new FakeConnector();
        var channel = connector.Add(
            Subscribed,
            """{"time":1545404023,"channel":"spot.pong","event":"","error":null,"result":null}""",
            Update("order-create", "0"),
            Update("deposit", "25.5"));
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

        Assert.Equal(new Uri("wss://api.gateio.ws/ws/v4/"), Assert.Single(connector.Uris));
        Assert.Equal(GatePushClient.BuildSubscribe(new ExchangeCredentials("key123", "secret456"), Now.ToUnixTimeSeconds(), out _), Assert.Single(channel.Sent));
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("USDT", hints[1].Asset);
    }

    [Fact]
    public async Task A_rejected_subscription_is_reported_and_retried()
    {
        var connector = new FakeConnector();
        connector.Add("""{"time":1797076800,"channel":"spot.balances","event":"subscribe","error":{"code":4,"message":"authentication fail"},"result":null}""");
        connector.Add(Subscribed);
        var client = Create(connector);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectedOnTry = 0;
        await client.RunAsync(_ =>
        {
            connectedOnTry = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        Assert.Equal(2, connectedOnTry);
    }

    [Fact]
    public async Task The_rejection_is_the_reported_error_and_holds_no_secret()
    {
        var connector = new FakeConnector();
        connector.Add("""{"time":1797076800,"channel":"spot.balances","event":"subscribe","error":{"code":4,"message":"authentication fail"},"result":null}""");
        var client = Create(connector);

        // The first try fails at once; the run is stopped while it waits to try again.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await client.RunAsync(_ => ValueTask.CompletedTask, cts.Token);

        Assert.False(client.IsConnected);
        Assert.Contains("authentication fail", client.LastError);
        Assert.DoesNotContain("secret456", client.LastError);
    }

    [Fact]
    public async Task The_eu_platform_has_its_own_address()
    {
        var connector = new FakeConnector();
        connector.Add(Subscribed);
        var client = Create(connector, "eu");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(_ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        Assert.Equal(new Uri("wss://api.gateeu.com/ws/v4/"), Assert.Single(connector.Uris));
    }

    [Fact]
    public async Task A_platform_without_a_stream_address_reports_that_and_connects_nowhere()
    {
        var connector = new FakeConnector();
        var client = Create(connector, "tr");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await client.RunAsync(_ => ValueTask.CompletedTask, cts.Token);
        Assert.Empty(connector.Uris);
        Assert.False(client.IsConnected);
        Assert.Contains("no WebSocket address", client.LastError);
    }
}
