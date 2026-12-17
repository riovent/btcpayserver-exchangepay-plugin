using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Gate;

namespace ExchangePay.Core.Tests;

public class GateClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (GateClient, FakeHttp) Create(FakeHttp http, string? region = null, IReadOnlyCollection<string>? assets = null) =>
        (new GateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Gate,
            Credentials = new ExchangeCredentials("key123", "secret456"),
            Region = region,
            Assets = assets
        }, new FixedTime(Now)), http);

    private const string Deposits = """
        [
          {"id":"d33361395","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"100","txid":"ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0","chain":"TRX","timestamp":"1797069600","status":"DONE","memo":""},
          {"id":"d33361396","currency":"USDT","address":"0x359a697945E79C7e17b634675BD73B33324E9408","amount":"25.5","txid":"0xabc","chain":"ETH","timestamp":"1797069700","status":"DEP_CREDITED","memo":""},
          {"id":"d33361397","currency":"XRP","address":"rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh","amount":"40","txid":"AB12","chain":"XRP","timestamp":"1797069800","status":"PEND","memo":"101764890"},
          {"id":"d33361398","currency":"BTC","address":"bc1qexample","amount":"0.01","txid":"f00d","chain":"BTC","timestamp":"1797069900","status":"TRACK","memo":""},
          {"id":"d33361399","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"7","txid":"t1","chain":"TRX","timestamp":"1797070000","status":"REVIEW","memo":""},
          {"id":"d33361400","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"8","txid":"t2","chain":"TRX","timestamp":"1797070100","status":"MANUAL","memo":""},
          {"id":"d33361401","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"9","txid":"t3","chain":"TRX","timestamp":"1797070200","status":"BLOCKED","refund_status":"REFUNDING","memo":""},
          {"id":"d33361402","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"10","txid":"t4","chain":"TRX","timestamp":"1797070300","status":"BLOCKED","refund_status":"REFUNDED","memo":""},
          {"id":"d33361403","currency":"USDT","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"11","txid":"t5","chain":"TRX","timestamp":"1797070400","status":"INVALID","memo":""},
          {"id":"d33361404","currency":"USDT_TRX","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"12","txid":"t6","chain":"TRX","timestamp":"1797070500","status":"DONE","memo":""},
          {"id":"d33361405","currency":"usdt","address":"abc","amount":"13","txid":"t7","chain":"NEWCHAIN9","timestamp":"1797070600","status":"SOMETHING_NEW","memo":""},
          {"id":"d33361406","currency":"USDT_TRX","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","amount":"14","txid":"t8","timestamp":"1626345819","status":"DONE","memo":""},
          {"id":"b9000001","currency":"USDT","address":"","amount":"-5","txid":"","chain":"","timestamp":"1797070700","status":"DONE","memo":""}
        ]
        """;

    private const string Transfers = """
        [
          {"id":111,"push_uid":4567,"receive_uid":1234,"currency":"USDT","amount":"12.5","create_time":1797071000,"status":"RECEIVED","message":"order 17","transaction_type":"deposit"},
          {"id":112,"push_uid":4568,"receive_uid":1234,"currency":"usdc","amount":"3","create_time":1797071100,"status":"PENDING","message":"","transaction_type":"deposit"},
          {"id":113,"push_uid":1234,"receive_uid":9999,"currency":"USDT","amount":"50","create_time":1797071200,"status":"RECEIVED","message":"","transaction_type":"withdraw"}
        ]
        """;

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_signs_it()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/deposits", Deposits).On("/wallet/push", "[]"));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-3), To = Now, Assets = ["USDT"] }))
            .ToDictionary(d => d.DepositId);

        // The redeemed code with its negative amount is not a deposit.
        Assert.Equal(12, deposits.Count);
        var first = deposits["d33361395"];
        Assert.Equal("USDT", first.Asset);
        Assert.Equal("TRX", first.Chain);
        Assert.Equal("tron", first.NetworkId);
        Assert.Equal(100m, first.Amount);
        Assert.Null(first.Fee);
        Assert.Equal(DepositState.Settled, first.State);
        Assert.Equal("DONE", first.RawStatus);
        Assert.False(first.IsInternal);
        Assert.Equal("ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0", first.TxId);
        Assert.Equal("TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z", first.Address);
        Assert.Null(first.Memo);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797069600), first.Timestamp);

        // Credited, but the withdrawal lock is still on.
        Assert.Equal(DepositState.Processing, deposits["d33361396"].State);
        Assert.Equal("ethereum", deposits["d33361396"].NetworkId);
        Assert.Equal(DepositState.Pending, deposits["d33361397"].State);
        Assert.Equal("101764890", deposits["d33361397"].Memo);
        Assert.Equal("xrp", deposits["d33361397"].NetworkId);
        Assert.Equal(DepositState.Pending, deposits["d33361398"].State);
        Assert.Equal("bitcoin", deposits["d33361398"].NetworkId);
        Assert.Equal(DepositState.Held, deposits["d33361399"].State);
        Assert.Equal(DepositState.Held, deposits["d33361400"].State);
        Assert.Equal(DepositState.Held, deposits["d33361401"].State);
        Assert.Equal("BLOCKED/REFUNDING", deposits["d33361401"].RawStatus);
        // Sent back to the payer.
        Assert.Equal(DepositState.Failed, deposits["d33361402"].State);
        Assert.Equal("BLOCKED/REFUNDED", deposits["d33361402"].RawStatus);
        Assert.Equal(DepositState.Failed, deposits["d33361403"].State);
        // An old record with the network appended to the asset: the record names that network itself.
        Assert.Equal("USDT", deposits["d33361404"].Asset);
        Assert.Equal("tron", deposits["d33361404"].NetworkId);
        // A status and a network nobody knows yet: not paid, and the network still has an id.
        Assert.Equal(DepositState.Pending, deposits["d33361405"].State);
        Assert.Equal("USDT", deposits["d33361405"].Asset);
        Assert.Equal("x-newchain9", deposits["d33361405"].NetworkId);
        // No network in the record: none is guessed from the asset code.
        Assert.Null(deposits["d33361406"].Chain);
        Assert.Null(deposits["d33361406"].NetworkId);
        Assert.Equal("USDT_TRX", deposits["d33361406"].Asset);

        Assert.Equal(2, http.Requests.Count);
        var req = http.Requests[0];
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.gateio.ws", req.Uri.Host);
        Assert.Equal("/api/v4/wallet/deposits", req.Uri.AbsolutePath);
        Assert.DoesNotContain("currency=", req.Uri.Query);
        Assert.Equal(Now.AddHours(-3).ToUnixTimeSeconds().ToString(), req.Query("from"));
        Assert.Equal(Now.ToUnixTimeSeconds().ToString(), req.Query("to"));
        Assert.Equal("500", req.Query("limit"));
        Assert.Equal("0", req.Query("offset"));

        var timestamp = Now.ToUnixTimeSeconds();
        Assert.Equal("key123", req.Headers["KEY"]);
        Assert.Equal(timestamp.ToString(), req.Headers["Timestamp"]);
        // Signed: method, path with /api/v4, the query exactly as sent, the hash of an empty body, the time in seconds.
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/wallet/deposits", req.Uri.Query.TrimStart('?'), "", timestamp), req.Headers["SIGN"]);
        Assert.False(req.Headers.ContainsKey("KC-API-PASSPHRASE"));
    }

    [Theory]
    [InlineData("DONE", null, DepositState.Settled)]
    [InlineData("DEP_CREDITED", null, DepositState.Processing)]
    [InlineData("PEND", null, DepositState.Pending)]
    [InlineData("TRACK", null, DepositState.Pending)]
    [InlineData("REVIEW", null, DepositState.Held)]
    [InlineData("MANUAL", null, DepositState.Held)]
    [InlineData("BLOCKED", null, DepositState.Held)]
    [InlineData("INVALID", null, DepositState.Failed)]
    [InlineData("done", null, DepositState.Settled)]
    [InlineData("", null, DepositState.Pending)]
    [InlineData("BRAND_NEW", null, DepositState.Pending)]
    [InlineData("BLOCKED", "REFUNDING", DepositState.Held)]
    [InlineData("BLOCKED", "REFUNDED", DepositState.Failed)]
    [InlineData("BLOCKED", "REFUND_FAILED", DepositState.Held)]
    [InlineData("BLOCKED", "REJECTED", DepositState.Held)]
    // A refund outranks a status that says credited.
    [InlineData("DONE", "REFUNDED", DepositState.Failed)]
    [InlineData("DONE", "REFUNDING", DepositState.Held)]
    [InlineData("DEP_CREDITED", "REFUNDING", DepositState.Held)]
    public void Maps_every_status(string status, string? refundStatus, DepositState expected) =>
        Assert.Equal(expected, GateClient.MapStatus(status, refundStatus));

    [Fact]
    public async Task Transfers_to_the_account_uid_are_internal_deposits()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/deposits", "[]").On("/wallet/push", Transfers));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-3), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        // The outgoing transfer is not a deposit.
        Assert.Equal(2, deposits.Length);
        var received = deposits[0];
        // The transfer log numbers its records separately, so the id carries a prefix.
        Assert.Equal("int:111", received.DepositId);
        Assert.True(received.IsInternal);
        Assert.Equal("USDT", received.Asset);
        Assert.Equal(12.5m, received.Amount);
        Assert.Equal(DepositState.Settled, received.State);
        Assert.Equal("RECEIVED", received.RawStatus);
        Assert.Null(received.Chain);
        Assert.Null(received.NetworkId);
        Assert.Null(received.Address);
        Assert.Null(received.TxId);
        Assert.Equal("4567", received.From);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797071000), received.Timestamp);

        // Waits for the account owner to accept it on Gate's website.
        Assert.Equal("int:112", deposits[1].DepositId);
        Assert.Equal("USDC", deposits[1].Asset);
        Assert.Equal(DepositState.Held, deposits[1].State);

        var req = http.Requests[1];
        Assert.Equal("/api/v4/wallet/push", req.Uri.AbsolutePath);
        Assert.Equal("deposit", req.Query("transaction_type"));
        Assert.Equal(Now.AddHours(-3).ToUnixTimeSeconds().ToString(), req.Query("from"));
        Assert.Equal("100", req.Query("limit"));
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/wallet/push", req.Uri.Query.TrimStart('?'), "", Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
    }

    [Theory]
    [InlineData("RECEIVED", DepositState.Settled)]
    [InlineData("PENDING", DepositState.Held)]
    [InlineData("CREATING", DepositState.Pending)]
    [InlineData("RECEIVING", DepositState.Pending)]
    [InlineData("CANCELLING", DepositState.Pending)]
    [InlineData("REFUSING", DepositState.Pending)]
    [InlineData("CANCELLED", DepositState.Failed)]
    [InlineData("REFUSED", DepositState.Failed)]
    [InlineData("BRAND_NEW", DepositState.Pending)]
    public void Maps_every_transfer_status(string status, DepositState expected) =>
        Assert.Equal(expected, GateClient.MapPushStatus(status));

    [Fact]
    public async Task Splits_long_ranges_into_windows_under_30_days()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/deposits", "[]").On("/wallet/push", "[]"));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-60), To = Now });
        var deposits = http.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/wallet/deposits")).ToArray();
        var transfers = http.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/wallet/push")).ToArray();
        Assert.Equal(3, deposits.Length);
        Assert.Equal(3, transfers.Length);
        Assert.Equal(Now.AddDays(-60).ToUnixTimeSeconds().ToString(), deposits[0].Query("from"));
        Assert.Equal(Now.ToUnixTimeSeconds().ToString(), deposits[2].Query("to"));
        for (var i = 0; i < deposits.Length; i++)
        {
            var span = long.Parse(deposits[i].Query("to")) - long.Parse(deposits[i].Query("from"));
            Assert.True(span < TimeSpan.FromDays(30).TotalSeconds);
            Assert.Equal(deposits[i].Query("from"), transfers[i].Query("from"));
            Assert.Equal(deposits[i].Query("to"), transfers[i].Query("to"));
            if (i > 0)
                Assert.Equal(deposits[i - 1].Query("to"), deposits[i].Query("from"));
        }
    }

    [Fact]
    public async Task Pages_with_offset_until_a_short_page()
    {
        static string Rows(int count, int firstId) => "[" + string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":"d{{i}}","currency":"USDT","amount":"1","chain":"TRX","timestamp":"1797069600","status":"DONE"}""")) + "]";
        static string Pushes(int count, int firstId) => "[" + string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":{{i}},"push_uid":1,"currency":"USDT","amount":"1","create_time":1797069600,"status":"RECEIVED","transaction_type":"deposit"}""")) + "]";

        var http = new FakeHttp().On(r =>
        {
            var firstPage = r.RequestUri!.Query.EndsWith("offset=0", StringComparison.Ordinal);
            return r.RequestUri.AbsolutePath.EndsWith("/wallet/push", StringComparison.Ordinal)
                ? firstPage ? Pushes(GateClient.PushPageSize, 0) : Pushes(2, GateClient.PushPageSize)
                : firstPage ? Rows(GateClient.DepositPageSize, 0) : Rows(3, GateClient.DepositPageSize);
        });
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.Equal(GateClient.DepositPageSize + 3 + GateClient.PushPageSize + 2, deposits.Count);
        Assert.Equal(["0", "500", "0", "100"], http.Requests.Select(r => r.Query("offset")));
    }

    [Fact]
    public async Task On_chain_deposits_are_read_where_the_transfer_log_does_not_exist()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/deposits", """[{"id":"d1","currency":"USDT","amount":"5","chain":"TRX","timestamp":"1797069600","status":"DONE"}]""")
            .On("/wallet/push", """{"label":"NOT_FOUND","message":"Not found"}""", HttpStatusCode.NotFound), "tr");
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-60), To = Now });
        Assert.Equal("d1", Assert.Single(deposits).DepositId);
        Assert.All(http.Requests, r => Assert.Equal("api.gate.tr", r.Uri.Host));
        // The log is asked once, not again for every window.
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath.EndsWith("/wallet/push"));
        Assert.Equal(3, http.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/wallet/deposits")));
    }

    [Theory]
    // An answer that is no list, and a list of something else than records.
    [InlineData("{}")]
    [InlineData("""{"deposits":[]}""")]
    [InlineData("""{"label":"SOMETHING","message":"went wrong"}""")]
    [InlineData("null")]
    [InlineData("\"none\"")]
    [InlineData("""["d33361395"]""")]
    public async Task A_deposit_list_that_cannot_be_read_is_an_error_and_not_an_empty_history(string answer)
    {
        var (deposits, _) = Create(new FakeHttp().On("/wallet/deposits", answer).On("/wallet/push", "[]"));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => deposits.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Equal(ExchangeKind.Gate, ex.Exchange);
        // A read moves nothing: there is no outcome to leave open.
        Assert.False(ex.OutcomeUnknown);

        var (transfers, _) = Create(new FakeHttp().On("/wallet/deposits", Deposits).On("/wallet/push", answer));
        await Assert.ThrowsAsync<ExchangeApiException>(() => transfers.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>OK</body></html>")]
    [InlineData("""[{"id":"d1","currency":"USDT","amount":"5","chain":"TRX","timestamp":"1797069600","status":"DONE"}""")]
    public async Task A_deposit_answer_that_is_no_json_is_an_error(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/deposits", answer).On("/wallet/push", "[]"));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_move_on_or_does_not_end_is_an_error()
    {
        static string Rows(int count, int firstId) => "[" + string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":"d{{i}}","currency":"USDT","amount":"1","chain":"TRX","timestamp":"1797069600","status":"DONE"}""")) + "]";

        // The same full page whatever offset is asked for.
        var stuck = new FakeHttp().On("/wallet/deposits", Rows(GateClient.DepositPageSize, 0)).On("/wallet/push", "[]");
        var (client, _) = Create(stuck);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("did not move on", ex.Message);
        Assert.Equal(["0", "500"], stuck.Requests.Select(r => r.Query("offset")));

        // Full pages without end: the history is not handed out cut short.
        var endless = new FakeHttp().On(r => Rows(GateClient.DepositPageSize, int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["offset"]!)));
        var (reader, _) = Create(endless);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => reader.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("did not end", ex.Message);
        Assert.Equal(GateClient.MaxDepositPages, endless.Requests.Count);
    }

    [Fact]
    public async Task A_failing_transfer_log_is_not_mistaken_for_an_empty_one()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/wallet/deposits", "[]")
            .On("/wallet/push", """{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
    }

    [Fact]
    public async Task Turns_error_answers_into_exceptions()
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/", """{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Equal(ExchangeKind.Gate, ex.Exchange);
        Assert.Equal("INVALID_KEY", ex.Code);
        Assert.Equal("Invalid key provided", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain("secret456", ex.Message);
    }

    [Fact]
    public async Task A_rate_limit_answer_is_recognised()
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/", """{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.True(ex.IsRateLimited);
        Assert.Equal("TOO_MANY_REQUESTS", ex.Code);
    }

    [Fact]
    public async Task Reads_account_id_and_what_the_key_is_bound_to()
    {
        var (client, http) = Create(new FakeHttp().On("/account/detail",
            """{"ip_whitelist":["127.0.0.1"],"currency_pairs":["USDT_BTC"],"user_id":1234,"tier":2,"key":{"mode":1},"copy_trading_role":1}"""));
        var account = await client.GetAccountAsync();
        Assert.Equal("1234", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        // Gate does not say what a key may do.
        Assert.Null(account.Permissions.CanTrade);
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.True(account.Permissions.IpRestricted);
        Assert.Empty(account.Permissions.Notes);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v4/account/detail", req.Uri.PathAndQuery);
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/account/detail", "", "", Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
    }

    [Fact]
    public async Task A_key_without_an_ip_whitelist_gets_a_note_about_its_expiry()
    {
        var (client, _) = Create(new FakeHttp().On("/account/detail", """{"ip_whitelist":[],"user_id":1234,"key":{"mode":1}}"""));
        var account = await client.GetAccountAsync();
        Assert.False(account.Permissions.IpRestricted);
        Assert.Contains(account.Permissions.Notes, n => n.Contains("90 days"));
    }

    [Fact]
    public async Task Account_id_is_optional()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/account/detail", """{"label":"FORBIDDEN","message":"Request forbidden"}""", HttpStatusCode.Forbidden)
            .On("/wallet/deposits", "[]"));
        var account = await client.GetAccountAsync();
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.Null(account.Permissions.IpRestricted);
        Assert.Equal("1", http.Requests[1].Query("limit"));
    }

    [Fact]
    public async Task A_key_the_exchange_rejects_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/", """{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(ex.IsAuthenticationError);
    }

    private const string Currencies = """
        [
          {"currency":"USDT","name":"Tether","delisted":false,"withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false,"trade_disabled":false,"chain":"ETH","chains":[
            {"name":"ETH","addr":"0xdAC17F958D2ee523a2206206994597C13D831ec7","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"TRX","addr":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"TON","addr":"EQCxE6mUtQJKFnGfaROTKOt1lZbDiiX1kCixRv7Nw2Id_sDs","withdraw_disabled":true,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"GRAM","addr":"EQCxE6mUtQJKFnGfaROTKOt1lZbDiiX1kCixRv7Nw2Id_sDs","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"ARBEVM","addr":"0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"XPL","addr":"0xB8CE","withdraw_disabled":true,"withdraw_delayed":false,"deposit_disabled":true},
            {"name":"NEWCHAIN1","addr":"","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false}
          ]},
          {"currency":"USDT_TRX","delisted":false,"withdraw_disabled":true,"withdraw_delayed":false,"deposit_disabled":false,"trade_disabled":true,"chain":"TRX"},
          {"currency":"BTC","name":"Bitcoin","delisted":false,"withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false,"trade_disabled":false,"chain":"BTC","chains":[
            {"name":"BTC","addr":"","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false},
            {"name":"LIGHTNING","addr":"","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false}
          ]},
          {"currency":"OLDCOIN_ETH","delisted":false,"withdraw_disabled":true,"withdraw_delayed":false,"deposit_disabled":false,"trade_disabled":false,"chain":"ETH"},
          {"currency":"MY_TOKEN","name":"My Token","delisted":false,"chain":"BSC","chains":[
            {"name":"BSC","addr":"0x1234","withdraw_disabled":false,"withdraw_delayed":false,"deposit_disabled":false}
          ]},
          {"currency":"EUR","name":"Euro","delisted":false,"withdraw_disabled":false,"deposit_disabled":false,"trade_disabled":false,"chain":"SEPA"},
          {"currency":"POINT","name":"Point","delisted":false,"withdraw_disabled":true,"deposit_disabled":true,"trade_disabled":false,"chain":""}
        ]
        """;

    private const string WithdrawStatus = """
        [
          {"currency":"USDT","name":"Tether","name_cn":"","deposit":"0","withdraw_percent":"0%","withdraw_fix":"10","withdraw_day_limit":"20000","withdraw_day_limit_remain":"20000","withdraw_amount_mini":"1.5","withdraw_eachtime_limit":"20000",
           "withdraw_fix_on_chains":{"ETH":"5.5","TRX":"1","GRAM":"0.3","ARBEVM":"0.2"},
           "withdraw_percent_on_chains":{"ETH":"0%","TRX":"0%","GRAM":"0%","ARBEVM":"0.1%"}},
          {"currency":"BTC","name":"Bitcoin","deposit":"0","withdraw_percent":"0%","withdraw_fix":"0.0005","withdraw_amount_mini":"0.001"},
          {"currency":"MY_TOKEN","name":"My Token","deposit":"0","withdraw_percent":"0.5%","withdraw_fix":"2","withdraw_amount_mini":"10"}
        ]
        """;

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_the_figure_of_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/spot/currencies", Currencies).On("/wallet/withdraw_status", WithdrawStatus));
        var networks = await client.GetAssetNetworksAsync();

        // Gate names one figure for an asset, so every network of the asset carries it.
        var usdt = networks.Where(n => n.Asset == "USDT").ToList();
        Assert.Equal(6, usdt.Count);
        Assert.All(usdt, n => Assert.Equal(20000m, n.WithdrawMax));
        // An asset whose row has no figure has no limit.
        Assert.Null(Assert.Single(networks, n => n.Asset == "BTC").WithdrawMax);
    }

    [Fact]
    public async Task No_limit_is_made_up_where_the_fees_cannot_be_read_or_the_figure_is_zero()
    {
        var (unread, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", """{"label":"FORBIDDEN","message":"Request forbidden"}""", HttpStatusCode.Forbidden));
        Assert.All(await unread.GetAssetNetworksAsync(), n => Assert.Null(n.WithdrawMax));

        var (zero, _) = Create(new FakeHttp().On("/spot/currencies", Currencies).On("/wallet/withdraw_status", """
            [{"currency":"USDT","name":"Tether","withdraw_percent":"0%","withdraw_fix":"10","withdraw_amount_mini":"1.5","withdraw_eachtime_limit":"0",
              "withdraw_fix_on_chains":{"ETH":"5.5","TRX":"1"}}]
            """));
        Assert.All((await zero.GetAssetNetworksAsync()).Where(n => n.Asset == "USDT"), n => Assert.Null(n.WithdrawMax));
    }

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, http) = Create(new FakeHttp().On("/spot/currencies", Currencies).On("/wallet/withdraw_status", WithdrawStatus));
        var networks = await client.GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["arbitrum", "ethereum", "plasma", "ton", "tron", "x-newchain1"], usdt.Keys.Order());
        var tron = usdt["tron"];
        Assert.Equal("TRX", tron.Chain);
        // Where an old entry and the current list describe one network, the current list is used.
        Assert.Null(tron.ExchangeAsset);
        Assert.True(tron.DepositEnabled);
        Assert.True(tron.WithdrawEnabled);
        Assert.Equal(1m, tron.WithdrawFee);
        Assert.Equal(1.5m, tron.WithdrawMin);
        Assert.Equal("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", tron.ContractAddress);
        // The bulk catalogue has no memo flag, precision, deposit minimum or confirmations. The precision
        // is told one asset per call, and no asset was named here.
        Assert.Null(tron.MemoRequired);
        Assert.Null(tron.WithdrawPrecision);
        Assert.Null(tron.MinDeposit);
        Assert.Null(tron.Confirmations);
        Assert.Equal(2, http.Requests.Count);

        Assert.Equal(5.5m, usdt["ethereum"].WithdrawFee);
        // "GRAM" and "TON" are one network; the code that can also be withdrawn on is the one offered.
        Assert.Equal("GRAM", usdt["ton"].Chain);
        Assert.Equal(0.3m, usdt["ton"].WithdrawFee);
        // A percentage fee grows with the amount, so no flat figure is given.
        Assert.Null(usdt["arbitrum"].WithdrawFee);
        Assert.False(usdt["plasma"].DepositEnabled);
        Assert.False(usdt["plasma"].WithdrawEnabled);
        // A network the fee list does not name has no known fee.
        Assert.Null(usdt["x-newchain1"].WithdrawFee);

        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal(0.0005m, btc.WithdrawFee);
        Assert.Equal(0.001m, btc.WithdrawMin);

        // The older shape: one entry per network with the network appended to the code.
        var old = Assert.Single(networks, n => n.Asset == "OLDCOIN");
        Assert.Equal("OLDCOIN_ETH", old.ExchangeAsset);
        Assert.Equal("ETH", old.Chain);
        Assert.Equal("ethereum", old.NetworkId);
        Assert.True(old.DepositEnabled);
        Assert.False(old.WithdrawEnabled);
        Assert.Null(old.WithdrawFee);

        // An underscore that is not a network suffix belongs to the asset's own code.
        var token = Assert.Single(networks, n => n.Asset == "MY_TOKEN");
        Assert.Equal("bsc", token.NetworkId);
        Assert.Null(token.WithdrawFee);
        Assert.Equal(10m, token.WithdrawMin);

        Assert.DoesNotContain(networks, n => n.Asset == "EUR");
        Assert.DoesNotContain(networks, n => n.Asset == "POINT");
        Assert.DoesNotContain(networks, n => n.NetworkId == "lightning");

        // The list is public; only the fees need the key.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("/api/v4/spot/currencies", http.Requests[0].Uri.PathAndQuery);
        Assert.False(http.Requests[0].Headers.ContainsKey("KEY"));
        Assert.False(http.Requests[0].Headers.ContainsKey("SIGN"));
        Assert.Equal("/api/v4/wallet/withdraw_status", http.Requests[1].Uri.PathAndQuery);
        Assert.Equal("key123", http.Requests[1].Headers["KEY"]);
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/spot/currencies", Currencies).On("/wallet/withdraw_status", WithdrawStatus));
        var networks = await client.GetAssetNetworksAsync();

        // On a currency "name" is the asset's name; on one of its chains the same field is the network's code.
        Assert.All(networks.Where(n => n.Asset == "USDT"), n => Assert.Equal("Tether", n.AssetName));
        Assert.Equal(6, networks.Count(n => n.Asset == "USDT"));
        Assert.Equal("Bitcoin", Assert.Single(networks, n => n.Asset == "BTC").AssetName);
        Assert.Equal("My Token", Assert.Single(networks, n => n.Asset == "MY_TOKEN").AssetName);
        // The older one-entry-per-network shape here has no name, and none is made up.
        Assert.Null(Assert.Single(networks, n => n.Asset == "OLDCOIN").AssetName);
        // The bulk list has no name of a network: that comes one asset per call, for the assets the caller names.
        Assert.All(networks, n => Assert.Null(n.ChainName));
    }

    [Fact]
    public async Task The_catalogue_is_listed_without_fees_when_the_key_may_not_read_them()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", """{"label":"FORBIDDEN","message":"Request forbidden"}""", HttpStatusCode.Forbidden));
        var networks = await client.GetAssetNetworksAsync();
        Assert.Contains(networks, n => n is { Asset: "USDT", NetworkId: "tron", DepositEnabled: true });
        Assert.All(networks, n => Assert.Null(n.WithdrawFee));
    }

    [Fact]
    public async Task A_rate_limited_fee_request_fails_the_catalogue_instead_of_hiding_the_fees()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", """{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.True(ex.IsRateLimited);
    }

    private const string Address = """
        {"currency":"USDT","address":"0x359a697945E79C7e17b634675BD73B33324E9408","min_deposit_amount":"0.01","multichain_addresses":[
          {"chain":"ETH","address":"0x359a697945E79C7e17b634675BD73B33324E9408","payment_id":"","payment_name":"","obtain_failed":0,"min_confirms":12},
          {"chain":"TRX","address":"TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z","payment_id":"","payment_name":"","obtain_failed":"0","min_confirms":20},
          {"chain":"GRAM","address":"UQBX63RAdgShn34EAFMV73Cut7Z15lUZd1hnVva68SEl7sxi","payment_id":"100123","payment_name":"Memo","obtain_failed":0},
          {"chain":"SOL","address":"","payment_id":"","payment_name":"","obtain_failed":1},
          {"chain":"BSC","address":"New address is being generated for you, please wait a moment and refresh this page. ","payment_id":"","payment_name":"","obtain_failed":0}
        ]}
        """;

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/deposit_address", Address));
        var address = await client.GetDepositAddressAsync("usdt", "TRX");
        Assert.Equal("USDT", address.Asset);
        Assert.Equal("TRX", address.Chain);
        Assert.Equal("tron", address.NetworkId);
        Assert.Equal("TErdnxenuLtXfnMafLbfappYdHtnXQ5U4z", address.Address);
        Assert.Null(address.Memo);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v4/wallet/deposit_address?currency=USDT", req.Uri.PathAndQuery);
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/wallet/deposit_address", "currency=USDT", "", Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);

        var ton = await client.GetDepositAddressAsync("USDT", "GRAM");
        Assert.Equal("UQBX63RAdgShn34EAFMV73Cut7Z15lUZd1hnVva68SEl7sxi", ton.Address);
        Assert.Equal("100123", ton.Memo);
        Assert.Equal("ton", ton.NetworkId);
    }

    [Theory]
    // Still being generated.
    [InlineData("SOL")]
    // A sentence where the address should be.
    [InlineData("BSC")]
    // Not offered for this asset.
    [InlineData("MATIC")]
    public async Task A_network_without_a_usable_address_is_an_error(string chain)
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/deposit_address", Address));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", chain));
        Assert.Contains(chain, ex.Message);
        Assert.DoesNotContain("refresh this page", ex.Message);
    }

    [Fact]
    public async Task Reads_the_spot_account_balances()
    {
        var (client, http) = Create(new FakeHttp().On("/spot/accounts",
            """[{"currency":"USDT","available":"120.5","locked":"0","update_id":98},{"currency":"ETH","available":"0","locked":"1","update_id":99},{"currency":"BTC","available":"0.01","locked":"0","update_id":100}]"""));
        var balances = await client.GetBalancesAsync(["USDT", "ETH"]);
        Assert.Equal(new AssetBalance("USDT", 120.5m), Assert.Single(balances));
        Assert.Equal("/api/v4/spot/accounts", Assert.Single(http.Requests).Uri.PathAndQuery);

        Assert.Equal(2, (await client.GetBalancesAsync(null)).Count);
        await client.GetBalancesAsync(["usdt"]);
        Assert.Equal("USDT", http.Requests[2].Query("currency"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"label":"SOMETHING","message":"went wrong"}""")]
    [InlineData("null")]
    public async Task A_balance_answer_that_is_no_list_is_an_error_and_not_an_empty_account(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/spot/accounts", answer));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetBalancesAsync(null));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTradingBalancesAsync(["USDT"]));

        var (empty, _) = Create(new FakeHttp().On("/spot/accounts", "[]"));
        Assert.Empty(await empty.GetBalancesAsync(null));
    }

    // The public per-asset list; "decimal" is the number of decimals a withdrawal may have on that network.
    private const string Chains = """
        [
          {"chain":"ETH","name_cn":"","name_en":"ETH/ERC20","contract_address":"0xdAC17F958D2ee523a2206206994597C13D831ec7","is_disabled":0,"is_deposit_disabled":0,"is_withdraw_disabled":0,"decimal":"6","is_tag":0},
          {"chain":"TRX","name_cn":"","name_en":"Tron/TRC20","contract_address":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","is_disabled":0,"is_deposit_disabled":0,"is_withdraw_disabled":0,"decimal":"6","is_tag":0},
          {"chain":"BSC","name_cn":"","name_en":"BSC/BEP20","contract_address":"0x55d3","is_disabled":0,"is_deposit_disabled":0,"is_withdraw_disabled":0,"decimal":8,"is_tag":0},
          {"chain":"ODD","name_en":"Odd","decimal":"n/a"}
        ]
        """;

    private static readonly WithdrawalRequest Sweep = new()
    {
        Asset = "usdt", Chain = "TRX", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc"
    };

    [Fact]
    public async Task Withdraw_sends_client_id_and_network()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", Chains)
            .On("/api/v4/withdrawals", """{"id":"w64413318","currency":"USDT","amount":"150.5","address":"TXdest","memo":null,"status":"REQUEST","chain":"TRX","withdraw_order_id":"xp1abc","fee_amount":"1"}"""));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(Sweep);
        Assert.Equal("w64413318", result.WithdrawalId);

        Assert.Equal(2, http.Requests.Count);
        var req = http.Requests[1];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v4/withdrawals", req.Uri.PathAndQuery);
        using var body = JsonDocument.Parse(req.Body);
        var root = body.RootElement;
        // The client id is Gate's own order id of the withdrawal, which the list can be asked for.
        Assert.Equal("xp1abc", root.GetProperty("withdraw_order_id").GetString());
        Assert.Equal("USDT", root.GetProperty("currency").GetString());
        // The amount is sent as text, so no digit is lost on the way.
        Assert.Equal("150.5", root.GetProperty("amount").GetString());
        Assert.Equal("TXdest", root.GetProperty("address").GetString());
        Assert.Equal("TRX", root.GetProperty("chain").GetString());
        Assert.False(root.TryGetProperty("memo", out _));
        // The body is part of the signature, exactly as sent.
        Assert.Equal(RequestSigner.Gate("secret456", "POST", "/api/v4/withdrawals", "", req.Body, Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
    }

    [Theory]
    // Six decimals on Tron and eight on BSC. An amount with more is turned down before anything is asked
    // of Gate that could move funds: cut here, less would leave the account than the caller books.
    [InlineData("TRX", "150.123456789", 6)]
    [InlineData("TRX", "0.9999999", 6)]
    [InlineData("BSC", "150.123456789", 8)]
    public async Task A_withdrawal_with_more_decimals_than_the_network_takes_is_refused_and_never_cut(string chain, string amount, int decimals)
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", Chains)
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.WithdrawAsync(Sweep with { Chain = chain, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) }));

        // The figure comes from a public call: asked per asset, without the key.
        var lookup = Assert.Single(http.Requests);
        Assert.Equal("/api/v4/wallet/currency_chains?currency=USDT", lookup.Uri.PathAndQuery);
        Assert.False(lookup.Headers.ContainsKey("KEY"));
        // The withdrawal never left: a refusal, not an open outcome, and it says why.
        Assert.False(ex.OutcomeUnknown);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.Contains($"at most {decimals} decimals", ex.Message);
        Assert.Contains(amount, ex.Message);
    }

    [Theory]
    // As many decimals as the network takes, or fewer.
    [InlineData("TRX", "150.123456")]
    [InlineData("TRX", "150.5")]
    [InlineData("BSC", "150.12345678")]
    // A network the list does not name, or names without a usable figure: nothing is known that speaks
    // against the amount, and Gate has the last word on it.
    [InlineData("SOL", "150.123456789")]
    [InlineData("ODD", "150.123456789")]
    public async Task A_withdrawal_goes_out_with_exactly_the_amount_that_was_asked_for(string chain, string amount)
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", Chains)
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}"""));
        await client.WithdrawAsync(Sweep with { Chain = chain, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) });

        Assert.Equal(2, http.Requests.Count);
        using var body = JsonDocument.Parse(http.Requests[1].Body);
        Assert.Equal(amount, body.RootElement.GetProperty("amount").GetString());
    }

    [Fact]
    public async Task Withdraw_goes_out_as_asked_for_when_the_decimals_cannot_be_read()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", """{"label":"INVALID_CURRENCY","message":"Invalid currency"}""", HttpStatusCode.BadRequest)
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}"""));
        await client.WithdrawAsync(Sweep with { Amount = 1.123456789m });
        using var body = JsonDocument.Parse(http.Requests[1].Body);
        Assert.Equal("1.123456789", body.RootElement.GetProperty("amount").GetString());
    }

    [Fact]
    public async Task The_catalogue_carries_the_withdrawal_decimals_of_the_assets_the_caller_names()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", WithdrawStatus)
            .On("/wallet/currency_chains?currency=USDT", Chains), assets: ["usdt", "USDT", "DOGE"]);
        var networks = await client.GetAssetNetworksAsync();

        // One more call, public and without the key, for the one named asset Gate lists. DOGE is not in
        // the list, so nothing is asked about it.
        Assert.Equal(3, http.Requests.Count);
        var lookup = http.Requests[2];
        Assert.Equal("/api/v4/wallet/currency_chains?currency=USDT", lookup.Uri.PathAndQuery);
        Assert.False(lookup.Headers.ContainsKey("KEY"));

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(6, usdt["tron"].WithdrawPrecision);
        Assert.Equal(6, usdt["ethereum"].WithdrawPrecision);
        // A network the per-asset list does not name stays without a figure, and nothing else changes.
        Assert.Null(usdt["ton"].WithdrawPrecision);
        Assert.Null(usdt["arbitrum"].WithdrawPrecision);
        Assert.Equal(1m, usdt["tron"].WithdrawFee);
        Assert.Equal(1.5m, usdt["tron"].WithdrawMin);
        // Naming assets does not narrow the catalogue: the others are listed as before, without the figure.
        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Null(btc.WithdrawPrecision);
        Assert.Contains(networks, n => n.Asset == "OLDCOIN");
    }

    [Fact]
    public async Task The_catalogue_carries_the_exchanges_network_names_and_tag_flags_of_the_assets_the_caller_names()
    {
        const string chains = """
            [
              {"chain":"TRX","name_en":"Tron/TRC20","decimal":"6","is_tag":0},
              {"chain":"GRAM","name_en":" The Open\tNetwork ","decimal":"6","is_tag":1},
              {"chain":"ETH","name_en":"","decimal":"6"},
              {"chain":"ARBEVM","decimal":"oops","is_tag":"maybe"}
            ]
            """;
        var (client, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", WithdrawStatus)
            .On("/wallet/currency_chains?currency=USDT", chains), assets: ["USDT"]);
        var usdt = (await client.GetAssetNetworksAsync()).Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);

        Assert.Equal("Tron/TRC20", usdt["tron"].ChainName);
        Assert.False(usdt["tron"].MemoRequired);
        // Kept as one clean line.
        Assert.Equal("The Open Network", usdt["ton"].ChainName);
        Assert.True(usdt["ton"].MemoRequired);
        // What the list does not say stays unsaid: no name, no flag, no figure.
        Assert.Null(usdt["ethereum"].ChainName);
        Assert.Null(usdt["ethereum"].MemoRequired);
        Assert.Equal(6, usdt["ethereum"].WithdrawPrecision);
        Assert.Null(usdt["arbitrum"].ChainName);
        Assert.Null(usdt["arbitrum"].MemoRequired);
        Assert.Null(usdt["arbitrum"].WithdrawPrecision);
        // A network the per-asset list does not name is left as the bulk list gave it.
        Assert.Null(usdt["plasma"].ChainName);
        Assert.Null(usdt["plasma"].MemoRequired);
    }

    [Fact]
    public void The_details_of_an_assets_networks_are_read_by_network_code()
    {
        using var doc = JsonDocument.Parse(Chains);
        var details = GateClient.ParseChainDetails(doc.RootElement);
        Assert.Equal(["BSC", "ETH", "ODD", "TRX"], details.Keys.Order());
        Assert.Equal(new GateClient.GateChainDetails(6, "Tron/TRC20", false), details["trx"]);
        Assert.Equal(new GateClient.GateChainDetails(8, "BSC/BEP20", false), details["BSC"]);
        // A row whose decimals are no number still gives its name; a flag it does not carry is unknown.
        Assert.Equal(new GateClient.GateChainDetails(null, "Odd", null), details["ODD"]);

        using var none = JsonDocument.Parse("""{"label":"INVALID_CURRENCY"}""");
        Assert.Empty(GateClient.ParseChainDetails(none.RootElement));
    }

    [Fact]
    public void The_withdrawal_decimals_are_read_by_network_code_and_only_when_they_are_a_number()
    {
        using var doc = JsonDocument.Parse(Chains);
        var decimals = GateClient.ParseWithdrawDecimals(doc.RootElement);
        Assert.Equal(["BSC", "ETH", "TRX"], decimals.Keys.Order());
        Assert.Equal(6, decimals["TRX"]);
        Assert.Equal(6, decimals["trx"]);
        // Sent as a number here and as text above.
        Assert.Equal(8, decimals["BSC"]);
        Assert.False(decimals.ContainsKey("ODD"));
    }

    [Fact]
    public async Task The_catalogue_is_read_without_the_decimals_of_an_asset_gate_will_not_tell_them_for()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", WithdrawStatus)
            .On("/wallet/currency_chains", """{"label":"INVALID_CURRENCY","message":"Invalid currency"}""", HttpStatusCode.BadRequest), assets: ["USDT"]);
        var networks = await client.GetAssetNetworksAsync();
        var tron = Assert.Single(networks, n => n.Asset == "USDT" && n.NetworkId == "tron");
        Assert.Null(tron.WithdrawPrecision);
        Assert.Equal(1m, tron.WithdrawFee);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"label":"SERVER_ERROR","message":"Internal server error"}""")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""")]
    public async Task A_catalogue_whose_decimals_could_not_be_read_for_a_passing_reason_is_not_handed_out(HttpStatusCode status, string answer)
    {
        // A catalogue that has lost the figure would replace one that still has it, and an amount would
        // then be planned with decimals the network does not take.
        var (client, _) = Create(new FakeHttp()
            .On("/spot/currencies", Currencies)
            .On("/wallet/withdraw_status", WithdrawStatus)
            .On("/wallet/currency_chains", answer, status), assets: ["USDT"]);
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
    }

    [Fact]
    public void Gate_is_marked_as_telling_the_withdrawal_decimals_one_asset_per_call()
    {
        Assert.True(GateExchange.Descriptor.WithdrawPrecisionByAsset);
        // No other exchange is: their catalogues carry the figure, or the exchange does not tell it at all.
        Assert.Equal(["gate"], ExchangeRegistry.All.Where(d => d.WithdrawPrecisionByAsset).Select(d => d.Id));
    }

    [Fact]
    public async Task Nothing_is_withdrawn_while_gate_is_not_answering()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", """{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Sweep));
        Assert.DoesNotContain(http.Requests, r => r.Method == HttpMethod.Post);
        // The withdrawal never left: a refusal, not an open outcome.
        Assert.False(ex.OutcomeUnknown);
        Assert.Contains("Nothing was sent", ex.Message);
    }

    [Fact]
    public async Task Withdraw_sends_the_memo_when_there_is_one()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/wallet/currency_chains", "[]")
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}"""));
        await client.WithdrawAsync(Sweep with { Asset = "XRP", Chain = "XRP", Address = "rDest", Memo = "101764890", Amount = 25m });
        using var body = JsonDocument.Parse(http.Requests[1].Body);
        Assert.Equal("101764890", body.RootElement.GetProperty("memo").GetString());
        Assert.Equal("XRP", body.RootElement.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task A_refused_withdrawal_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/wallet/currency_chains", Chains)
            .On("/api/v4/withdrawals", """{"label":"ADDRESS_NOT_USED","message":"Address never being used in web console"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Sweep));
        Assert.Equal("ADDRESS_NOT_USED", ex.Code);
        Assert.False(ex.OutcomeUnknown);
    }

    [Fact]
    public void Descriptor_describes_the_exchange()
    {
        var d = GateExchange.Descriptor;
        Assert.Equal(ExchangeKind.Gate, d.Kind);
        Assert.Equal("gate", d.Id);
        Assert.False(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.Hint, d.Push);
        Assert.NotNull(d.CreatePushClient);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Equal("gate", d.Tickers!.Id);
        Assert.Null(d.Webhook);
        Assert.NotEmpty(d.KeyHints);

        Assert.Equal(["global", "tr", "eu"], d.Regions.Select(r => r.Id));
        Assert.Equal(new Uri("https://api.gateio.ws"), d.Regions[0].RestBase);
        Assert.Equal(new Uri("wss://api.gateio.ws/ws/v4/"), d.Regions[0].WebSocketBase);
        Assert.Equal(new Uri("https://api.gate.tr"), d.ResolveRegion("TR").RestBase);
        Assert.Equal(new Uri("https://api.gateeu.com"), d.ResolveRegion("eu").RestBase);
        Assert.All(d.Regions, r =>
        {
            Assert.Equal(Uri.UriSchemeHttps, r.RestBase.Scheme);
            if (r.WebSocketBase is not null)
                Assert.Equal(Uri.UriSchemeWss, r.WebSocketBase.Scheme);
        });
        Assert.Throws<ArgumentException>(() => d.ResolveRegion("us"));

        Assert.Equal("tron", d.Chains.Resolve("USDT", "TRX"));
        Assert.Equal("arbitrum", d.Chains.Resolve("USDT", "ARBEVM"));
        Assert.Equal("optimism", d.Chains.Resolve("USDT", "OPETH"));
        Assert.Equal("base", d.Chains.Resolve("USDC", "BASEEVM"));
        Assert.Equal("avalanche-c", d.Chains.Resolve("USDT", "AVAX_C"));
        Assert.Equal("ton", d.Chains.Resolve("USDT", "GRAM"));
        Assert.Equal("ton", d.Chains.Resolve("USDT", "TON"));
        Assert.Equal("plasma", d.Chains.Resolve("USDT", "XPL"));
        // Which Avalanche chain the bare code means is not documented, so it is not guessed.
        Assert.Equal("x-avax", d.Chains.Resolve("AVAX", "AVAX"));
    }

    [Fact]
    public void Descriptor_builds_a_working_client()
    {
        var d = GateExchange.Descriptor;
        var options = new ExchangeConnectionOptions { Exchange = ExchangeKind.Gate, Credentials = new ExchangeCredentials("k", "s") };
        var client = d.CreateClient(new FakeHttp().Client(), options, TimeProvider.System);
        Assert.IsType<GateClient>(client);
        Assert.Equal(ExchangeKind.Gate, client.Exchange);
        Assert.True(client.SupportsWithdrawal);
        Assert.IsType<GatePushClient>(d.CreatePushClient!(new PushClientContext(options, new FakeConnector(), new FakeHttp().Client(), TimeProvider.System)));
        Assert.Throws<ArgumentException>(() => d.CreateClient(new FakeHttp().Client(),
            options with { Credentials = new ExchangeCredentials("k", "") }, TimeProvider.System));
        Assert.Throws<ArgumentException>(() => d.CreateClient(new FakeHttp().Client(),
            options with { BaseUri = new Uri("http://example.test") }, TimeProvider.System));
    }

    [Fact]
    public async Task A_custom_address_keeps_the_api_path()
    {
        var http = new FakeHttp().On("/spot/accounts", "[]");
        var client = new GateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Gate,
            Credentials = new ExchangeCredentials("k", "s"),
            BaseUri = new Uri("https://proxy.example.test/api/v4")
        }, new FixedTime(Now));
        await client.GetBalancesAsync(null);
        Assert.Equal("https://proxy.example.test/api/v4/spot/accounts", Assert.Single(http.Requests).Uri.ToString());
    }
}
