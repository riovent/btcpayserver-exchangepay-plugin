using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class OkxStreamTests
{
    private const string Secret = "secret456";
    private const string Passphrase = "Phrase!789";
    private const string Uid = "289320****60975104";

    // The push sample of OKX's docs: a deposit to the sub-account "test", sent to that sub-account's own subscription.
    private const string Pushed =
        """{"arg":{"channel":"deposit-info","uid":"289320****60975104"},"data":[{"actualDepBlkConfirm":"0","amt":"1","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"88165462","from":"","fromWdId":"","pTime":"1674103661147","state":"0","subAcct":"test","to":"TEhFAqpuHa3LY*****8ByNoGnrmexeGMw","ts":"1674103661123","txId":"bc5376817*****************dbb0d729f6b","uid":"289320****60975104"}]}""";

    private const string LoggedIn = """{"event":"login","code":"0","msg":"","connId":"a4d3ae55"}""";
    private const string Subscribed = """{"id":"deposits","event":"subscribe","arg":{"channel":"deposit-info"},"connId":"a4d3ae55"}""";
    private const string Config = """{"code":"0","msg":"","data":[{"ip":"","mainUid":"289320****60975104","perm":"read_only","type":"0","uid":"289320****60975104"}]}""";

    private static ChainMap Chains => OkxExchange.Descriptor.Chains;

    private static OkxPushClient Create(FakeConnector connector, FakeHttp http, string? region = null) =>
        new(new PushClientContext(
            new ExchangeConnectionOptions
            {
                Exchange = ExchangeKind.Okx,
                Credentials = new ExchangeCredentials("key123", Secret, Passphrase),
                Region = region
            },
            connector, http.Client(), TimeProvider.System));

    [Fact]
    public void Login_is_signed_over_the_fixed_verify_request()
    {
        var message = OkxPushClient.BuildLogin(new ExchangeCredentials("key123", Secret, Passphrase),
            DateTimeOffset.FromUnixTimeSeconds(1538054050), out var signature);
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        Assert.Equal("login", root.GetProperty("op").GetString());
        var arg = Assert.Single(root.GetProperty("args").EnumerateArray().ToArray());
        Assert.Equal("key123", arg.GetProperty("apiKey").GetString());
        Assert.Equal(Passphrase, arg.GetProperty("passphrase").GetString());
        // Unix seconds, as a string.
        Assert.Equal("1538054050", arg.GetProperty("timestamp").GetString());
        var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret),
            Encoding.UTF8.GetBytes("1538054050GET/users/self/verify")));
        Assert.Equal(expected, arg.GetProperty("sign").GetString());
        // The builder names the signature, so that the client can keep it out of what it reports.
        Assert.Equal(expected, signature);
        Assert.DoesNotContain(Secret, message);
    }

    [Fact]
    public void Subscribes_to_the_deposit_channel()
    {
        using var doc = JsonDocument.Parse(OkxPushClient.BuildSubscribe());
        var root = doc.RootElement;
        Assert.Equal("subscribe", root.GetProperty("op").GetString());
        var arg = Assert.Single(root.GetProperty("args").EnumerateArray().ToArray());
        Assert.Equal("deposit-info", arg.GetProperty("channel").GetString());
        // The channel takes no currency: one subscription covers every asset.
        Assert.False(arg.TryGetProperty("ccy", out _));
    }

    [Fact]
    public void A_pushed_deposit_of_the_account_is_a_record()
    {
        var hint = Assert.Single(OkxPushClient.Parse(Pushed, Chains, Uid));

        Assert.Equal("USDT", hint.Asset);
        Assert.False(hint.Resync);
        var record = hint.Record!;
        Assert.Equal("88165462", record.DepositId);
        Assert.Equal("USDT", record.Asset);
        Assert.Equal("USDT-TRC20", record.Chain);
        Assert.Equal("tron", record.NetworkId);
        Assert.Equal(1m, record.Amount);
        Assert.Equal(DepositState.Pending, record.State);
        Assert.Equal("0", record.RawStatus);
        Assert.False(record.IsInternal);
        Assert.Equal("TEhFAqpuHa3LY*****8ByNoGnrmexeGMw", record.Address);
        Assert.Equal("bc5376817*****************dbb0d729f6b", record.TxId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1674103661123), record.Timestamp);
    }

    [Fact]
    public void The_pushed_record_reads_like_the_history_record()
    {
        using var doc = JsonDocument.Parse(Pushed);
        var fromHistory = OkxClient.ParseDeposit(doc.RootElement.GetProperty("data")[0], Chains);
        Assert.Equal(fromHistory, Assert.Single(OkxPushClient.Parse(Pushed, Chains, Uid)).Record);
    }

    [Fact]
    public void A_deposit_of_a_sub_account_is_not_the_main_accounts()
    {
        // The main account hears about it too, but the money went to another account.
        Assert.Empty(OkxPushClient.Parse(Pushed, Chains, "100000000000000001"));
    }

    [Fact]
    public void Without_the_account_id_a_sub_account_deposit_is_only_a_hint()
    {
        var hint = Assert.Single(OkxPushClient.Parse(Pushed, Chains, null));
        Assert.Equal("USDT", hint.Asset);
        Assert.Null(hint.Record);
    }

    [Fact]
    public void Without_the_account_id_a_main_account_deposit_is_a_record()
    {
        var message = Pushed.Replace("\"subAcct\":\"test\"", "\"subAcct\":\"\"");
        var hint = Assert.Single(OkxPushClient.Parse(message, Chains, null));
        Assert.Equal("88165462", hint.Record!.DepositId);
    }

    [Fact]
    public void A_record_that_cannot_be_read_is_still_a_hint()
    {
        var message = """{"arg":{"channel":"deposit-info","uid":"1"},"data":[{"amt":"1","ccy":"btc","state":"0","subAcct":"","uid":"1"}]}""";
        var hint = Assert.Single(OkxPushClient.Parse(message, Chains, "1"));
        Assert.Equal("BTC", hint.Asset);
        Assert.Null(hint.Record);
    }

    [Theory]
    [InlineData("pong")]
    [InlineData(LoggedIn)]
    [InlineData(Subscribed)]
    [InlineData("""{"arg":{"channel":"withdrawal-info","uid":"1"},"data":[{"ccy":"USDT","wdId":"1","state":"2"}]}""")]
    [InlineData("""{"event":"unsubscribe","arg":{"channel":"deposit-info"},"connId":"a4d3ae55"}""")]
    public void Other_messages_are_ignored(string message) => Assert.Empty(OkxPushClient.Parse(message, Chains, Uid));

    [Fact]
    public void An_error_on_the_stream_drops_the_connection()
    {
        var ex = Assert.Throws<ExchangeApiException>(() =>
            OkxPushClient.Parse("""{"event":"error","code":"60011","msg":"Please log in","connId":"a4d3ae55"}""", Chains, Uid));
        Assert.Equal("60011", ex.Code);
    }

    [Fact]
    public void An_announced_disconnect_drops_the_connection()
    {
        Assert.Throws<PushStreamException>(() => OkxPushClient.Parse(
            """{"event":"notice","code":"64008","msg":"The connection will soon be closed for a service upgrade. Please reconnect.","connId":"a4d3ae55"}""",
            Chains, Uid));
    }

    [Fact]
    public async Task Logs_in_subscribes_and_passes_records_on()
    {
        var connector = new FakeConnector();
        var channel = connector.Add(LoggedIn, Subscribed, "pong", Pushed);
        var http = new FakeHttp().On("/api/v5/account/config", Config);
        var client = Create(connector, http);

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Record is not null)
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(new Uri("wss://ws.okx.com/ws/v5/business"), Assert.Single(connector.Uris));
        Assert.Equal(2, channel.Sent.Count);
        Assert.Contains("\"op\":\"login\"", channel.Sent[0]);
        Assert.Contains("\"apiKey\":\"key123\"", channel.Sent[0]);
        Assert.Equal(OkxPushClient.BuildSubscribe(), channel.Sent[1]);
        Assert.DoesNotContain(channel.Sent, m => m.Contains(Secret));
        Assert.Equal(2, hints.Count);
        Assert.True(hints[0].Resync);
        Assert.Equal("88165462", hints[1].Record!.DepositId);
        // The account's own id was read once, with a signed request.
        var req = Assert.Single(http.Requests);
        Assert.Equal("key123", req.Headers["OK-ACCESS-KEY"]);
    }

    [Fact]
    public async Task Works_without_the_account_id()
    {
        var connector = new FakeConnector();
        connector.Add(LoggedIn, Subscribed, Pushed);
        // The account call fails: the stream still opens, and the sub-account record comes as a plain hint.
        var client = Create(connector, new FakeHttp().On("/api/v5/account/config", """{"code":"50001","msg":"Service temporarily unavailable","data":[]}"""));

        var hints = new List<DepositHint>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(h =>
        {
            hints.Add(h);
            if (h.Asset is not null)
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(2, hints.Count);
        Assert.Equal("USDT", hints[1].Asset);
        Assert.Null(hints[1].Record);
    }

    [Fact]
    public async Task A_rejected_login_is_reported_and_retried()
    {
        var connector = new FakeConnector();
        var rejected = connector.Add("""{"event":"error","code":"60009","msg":"Login failed.","connId":"a4d3ae55"}""");
        connector.Add(LoggedIn, Subscribed);
        var client = Create(connector, new FakeHttp().On("/api/v5/account/config", Config));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectionsAtFirstHint = 0;
        await client.RunAsync(_ =>
        {
            connectionsAtFirstHint = connector.Uris.Count;
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        // No subscription was sent on the connection whose login failed.
        Assert.Single(rejected.Sent);
        Assert.Equal(2, connectionsAtFirstHint);
    }

    [Fact]
    public async Task A_closed_connection_during_login_is_reported()
    {
        var client = new OkxPushClient(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.Okx, Credentials = new ExchangeCredentials("key123", Secret, Passphrase) },
            new ClosingConnector(), new FakeHttp().On("/api/v5/account/config", Config).Client(), TimeProvider.System));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hints = 0;
        var run = client.RunAsync(_ =>
        {
            hints++;
            return ValueTask.CompletedTask;
        }, cts.Token);
        while (client.LastError is null && !cts.IsCancellationRequested)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        cts.Cancel();
        await run;

        // Never counted as connected: the login was not confirmed.
        Assert.Equal(0, hints);
        Assert.False(client.IsConnected);
        Assert.Contains("closed the connection", client.LastError);
        Assert.DoesNotContain(Secret, client.LastError);
        Assert.DoesNotContain(Passphrase, client.LastError);
    }

    [Fact]
    public async Task The_european_site_has_its_own_stream()
    {
        var connector = new FakeConnector();
        connector.Add(LoggedIn, Subscribed);
        var client = Create(connector, new FakeHttp().On("/api/v5/account/config", Config), region: "eea");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunAsync(_ =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);

        Assert.Equal(new Uri("wss://wseea.okx.com/ws/v5/business"), Assert.Single(connector.Uris));
    }

    [Fact]
    public void A_site_without_a_stream_has_no_push_client()
    {
        Assert.Throws<InvalidOperationException>(() => Create(new FakeConnector(), new FakeHttp(), region: "tr"));
    }

    [Fact]
    public void Requires_the_passphrase()
    {
        Assert.Throws<ArgumentException>(() => new OkxPushClient(new PushClientContext(
            new ExchangeConnectionOptions { Exchange = ExchangeKind.Okx, Credentials = new ExchangeCredentials("key123", Secret) },
            new FakeConnector(), new FakeHttp().Client(), TimeProvider.System)));
    }

    /// <summary>Every connection is closed by the other side right away.</summary>
    private sealed class ClosingConnector : IWebSocketConnector
    {
        public Task<IWebSocketChannel> ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult<IWebSocketChannel>(new FakeChannel([]) { CloseWhenDone = true });
    }
}
