using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Okx;

namespace ExchangePay.Core.Tests;

public class OkxClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Passphrase = "Phrase!789";
    private const string HistoryPath = "/api/v5/asset/deposit-history";
    private const string LockedPath = "/api/v5/asset/travel-rule/get-locked";

    private static (OkxClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new OkxClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Okx,
            Credentials = new ExchangeCredentials("key123", Secret, Passphrase),
            Region = region
        }, new FixedTime(Now)), http);

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static string Ok(string data) => $$"""{"code":"0","msg":"","data":{{data}}}""";

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static RecordedRequest[] HistoryRequests(FakeHttp http) =>
        http.Requests.Where(r => r.Uri.AbsolutePath == HistoryPath).ToArray();

    private static void AssertSigned(RecordedRequest req, string method)
    {
        Assert.Equal("key123", req.Headers["OK-ACCESS-KEY"]);
        Assert.Equal(Passphrase, req.Headers["OK-ACCESS-PASSPHRASE"]);
        var ts = req.Headers["OK-ACCESS-TIMESTAMP"];
        Assert.Equal("2026-12-12T12:00:00.000Z", ts);
        Assert.Equal(RequestSigner.Okx(Secret, ts, method, req.Uri.PathAndQuery, req.Body), req.Headers["OK-ACCESS-SIGN"]);
    }

    private static readonly string Deposits = Ok($$"""
        [
          {"actualDepBlkConfirm":"0","amt":"7","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"151000007",
           "from":"","fromWdId":"","state":"99","to":"TXabc","ts":"{{Ms(Now.AddMinutes(-5))}}","txId":"0xunknown"},
          {"actualDepBlkConfirm":"1","amt":"0.004","areaCodeFrom":"","ccy":"BTC","chain":"BTC-Bitcoin","depId":"151000006",
           "from":"","fromWdId":"","state":"0","to":"39XNxK1Ryqgg3Bsyn6HzoqV4Xji25pNkv6","ts":"{{Ms(Now.AddMinutes(-10))}}","txId":"btcpending"},
          {"actualDepBlkConfirm":"64","amt":"500","areaCodeFrom":"","ccy":"USDC","chain":"USDC-ERC20","depId":"151000005",
           "from":"","fromWdId":"","state":"17","to":"0xabc","ts":"{{Ms(Now.AddMinutes(-20))}}","txId":"0xtravel"},
          {"actualDepBlkConfirm":"0","amt":"12.5","areaCodeFrom":"90","ccy":"USDT","chain":"","depId":"151000004",
           "from":"532****12","fromWdId":"21877745","state":"1","to":"","ts":"{{Ms(Now.AddMinutes(-30))}}","txId":""},
          {"actualDepBlkConfirm":"0","amt":"25","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"151000003",
           "from":"j***@example.com","fromWdId":"21877744","state":"2","to":"m***@example.com","ts":"{{Ms(Now.AddMinutes(-60))}}","txId":""},
          {"actualDepBlkConfirm":"20","amt":"10.27","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"151000002",
           "from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{Ms(Now.AddMinutes(-100))}}","txId":"7a1b2c3d"},
          {"actualDepBlkConfirm":"20","amt":"3","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"151000001",
           "from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{Ms(Now.AddHours(-3))}}","txId":"older"}
        ]
        """);

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_signs_it()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Deposits).On(LockedPath, Ok("[]")));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        // The row older than the range is dropped.
        Assert.Equal(["151000002", "151000003", "151000004", "151000005", "151000006", "151000007"], deposits.Select(d => d.DepositId));

        var onChain = deposits[0];
        Assert.Equal("USDT", onChain.Asset);
        Assert.Equal("USDT-TRC20", onChain.Chain);
        Assert.Equal("tron", onChain.NetworkId);
        Assert.Equal(10.27m, onChain.Amount);
        Assert.Null(onChain.Fee);
        Assert.Equal(DepositState.Settled, onChain.State);
        Assert.Equal("2", onChain.RawStatus);
        Assert.False(onChain.IsInternal);
        Assert.Equal("7a1b2c3d", onChain.TxId);
        Assert.Equal("TXabc", onChain.Address);
        Assert.Null(onChain.Memo);
        Assert.Null(onChain.From);
        Assert.Equal(Now.AddMinutes(-100), onChain.Timestamp);

        var internalByEmail = deposits[1];
        Assert.True(internalByEmail.IsInternal);
        Assert.Equal(DepositState.Settled, internalByEmail.State);
        Assert.Equal("j***@example.com", internalByEmail.From);
        Assert.Null(internalByEmail.TxId);
        Assert.Null(internalByEmail.Address);
        // OKX named the network of this transfer, so it is passed on.
        Assert.Equal("tron", internalByEmail.NetworkId);

        var internalByPhone = deposits[2];
        Assert.True(internalByPhone.IsInternal);
        Assert.Equal(DepositState.Processing, internalByPhone.State);
        Assert.Equal("+90 532****12", internalByPhone.From);
        // No network in the record: it stays unknown.
        Assert.Null(internalByPhone.Chain);
        Assert.Null(internalByPhone.NetworkId);

        Assert.Equal(DepositState.Held, deposits[3].State);
        Assert.Equal("USDC", deposits[3].Asset);
        Assert.Equal("ethereum", deposits[3].NetworkId);
        Assert.False(deposits[3].IsInternal);
        Assert.Equal(DepositState.Pending, deposits[4].State);
        Assert.Equal("BTC", deposits[4].Asset);
        Assert.Equal("bitcoin", deposits[4].NetworkId);
        Assert.Equal(DepositState.Pending, deposits[5].State);
        Assert.Equal("99", deposits[5].RawStatus);

        var req = Assert.Single(HistoryRequests(http));
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("openapi.okx.com", req.Uri.Host);
        Assert.DoesNotContain("ccy=", req.Uri.Query);
        Assert.Equal("100", req.Query("limit"));
        Assert.Equal((Ms(Now) + 1).ToString(), req.Query("after"));
        Assert.Equal((Ms(Now.AddHours(-2)) - 1).ToString(), req.Query("before"));
        AssertSigned(req, "GET");
    }

    [Theory]
    [InlineData("0", DepositState.Pending)]
    [InlineData("1", DepositState.Processing)]
    [InlineData("2", DepositState.Settled)]
    [InlineData("8", DepositState.Pending)]
    [InlineData("11", DepositState.Held)]
    [InlineData("12", DepositState.Held)]
    [InlineData("13", DepositState.Held)]
    [InlineData("14", DepositState.Held)]
    [InlineData("17", DepositState.Held)]
    [InlineData("42", DepositState.Pending)]
    [InlineData("", DepositState.Pending)]
    public void Maps_deposit_states(string state, DepositState expected) =>
        Assert.Equal(expected, OkxClient.MapState(state));

    [Fact]
    public void Reads_the_sample_record_of_the_docs()
    {
        var record = OkxClient.ParseDeposit(Json("""
            {"actualDepBlkConfirm":"2","amt":"1","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"88****33","from":"","fromWdId":"","state":"2","to":"TN4hGjVXMzy*********9b4N1aGizqs","ts":"1674038705000","txId":"fee235b3e812********857d36bb0426917f0df1802"}
            """), OkxExchange.Descriptor.Chains);

        Assert.Equal("88****33", record.DepositId);
        Assert.Equal("USDT", record.Asset);
        Assert.Equal("USDT-TRC20", record.Chain);
        Assert.Equal("tron", record.NetworkId);
        Assert.Equal(1m, record.Amount);
        Assert.Equal(DepositState.Settled, record.State);
        Assert.False(record.IsInternal);
        Assert.Equal("TN4hGjVXMzy*********9b4N1aGizqs", record.Address);
        Assert.Equal("fee235b3e812********857d36bb0426917f0df1802", record.TxId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1674038705000), record.Timestamp);
    }

    [Fact]
    public void A_transfer_from_another_user_without_a_chain_has_no_network()
    {
        var record = OkxClient.ParseDeposit(Json("""
            {"amt":"0.01044408","txId":"1915737_3_0_0_asset","ccy":"BTC","from":"13801825426","to":"","ts":"1597026383085","state":"2","depId":"4703879"}
            """), OkxExchange.Descriptor.Chains);

        Assert.True(record.IsInternal);
        Assert.Null(record.Chain);
        Assert.Null(record.NetworkId);
        Assert.Null(record.Address);
        Assert.Equal("13801825426", record.From);
        Assert.Equal(0.01044408m, record.Amount);
        Assert.Equal(DepositState.Settled, record.State);
    }

    [Theory]
    [InlineData("4", "", false)]
    [InlineData("3", "TXabc", true)]
    public void Uses_the_type_field_when_present(string type, string to, bool expected)
    {
        var record = OkxClient.ParseDeposit(Json($$"""
            {"amt":"1","ccy":"USDT","chain":"USDT-TRC20","depId":"9","from":"","fromWdId":"","state":"2","to":"{{to}}","ts":"1797033600000","txId":"","type":"{{type}}"}
            """), OkxExchange.Descriptor.Chains);
        Assert.Equal(expected, record.IsInternal);
    }

    [Fact]
    public void A_record_without_an_id_is_refused()
    {
        Assert.Throws<FormatException>(() => OkxClient.ParseDeposit(
            Json("""{"amt":"1","ccy":"USDT","chain":"USDT-TRC20","state":"2","to":"TXabc","ts":"1797033600000"}"""),
            OkxExchange.Descriptor.Chains));
    }

    [Fact]
    public async Task Pages_backwards_with_after_until_a_short_page()
    {
        string Row(int i) =>
            $$"""{"amt":"1","ccy":"USDT","chain":"USDT-TRC20","depId":"{{i}}","from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{Ms(Now.AddMinutes(-1).AddSeconds(-i))}}","txId":"tx{{i}}"}""";
        // Page 1: the 100 newest rows. Page 2 starts again at the oldest row's millisecond (row 99) and goes on.
        var page1 = Ok("[" + string.Join(",", Enumerable.Range(0, OkxClient.PageSize).Select(Row)) + "]");
        var page2 = Ok("[" + string.Join(",", Enumerable.Range(99, 21).Select(Row)) + "]");
        var http = new FakeHttp()
            .On(LockedPath, Ok("[]"))
            .On(r => r.RequestUri!.Query.Contains($"after={Ms(Now) + 1}&") ? page1 : page2);
        var (client, _) = Create(http);

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(120, deposits.Count);
        Assert.Equal(120, deposits.Select(d => d.DepositId).Distinct().Count());
        var requests = HistoryRequests(http);
        Assert.Equal(2, requests.Length);
        Assert.Equal((Ms(Now.AddMinutes(-1).AddSeconds(-99)) + 1).ToString(), requests[1].Query("after"));
        Assert.Equal(requests[0].Query("before"), requests[1].Query("before"));
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        string Row(int i, long ts) =>
            $$"""{"amt":"1","ccy":"USDT","chain":"USDT-TRC20","depId":"{{i}}","from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{ts}}","txId":"tx{{i}}"}""";
        // Full pages of new rows, each a little older than what was asked for: the list moves on, a
        // millisecond a page, and never ends.
        var row = 0;
        var (client, http) = Create(new FakeHttp().On(LockedPath, Ok("[]")).On(r =>
        {
            var after = long.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["after"]!);
            return Ok("[" + string.Join(",", Enumerable.Range(0, OkxClient.PageSize).Select(_ => Row(row++, after - 2))) + "]");
        }));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(OkxClient.PageSize);
        Assert.Equal(ExchangeKind.Okx, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, HistoryRequests(http).Length);
    }

    [Fact]
    public async Task Paging_ends_when_the_cursor_is_not_applied()
    {
        string Row(int i) =>
            $$"""{"amt":"1","ccy":"USDT","chain":"USDT-TRC20","depId":"{{i}}","from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{Ms(Now.AddMinutes(-1))}}","txId":"tx{{i}}"}""";
        // The same full page whatever is asked: 100 rows in one millisecond.
        var page = Ok("[" + string.Join(",", Enumerable.Range(0, OkxClient.PageSize).Select(Row)) + "]");
        var (client, http) = Create(new FakeHttp().On(HistoryPath, page).On(LockedPath, Ok("[]")));

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(100, deposits.Count);
        Assert.True(HistoryRequests(http).Length <= 3);
    }

    [Fact]
    public async Task Stops_paging_once_rows_are_older_than_the_range()
    {
        string Row(int i) =>
            $$"""{"amt":"1","ccy":"USDT","chain":"USDT-TRC20","depId":"{{i}}","from":"","fromWdId":"","state":"2","to":"TXabc","ts":"{{Ms(Now.AddMinutes(-i))}}","txId":"tx{{i}}"}""";
        var page = Ok("[" + string.Join(",", Enumerable.Range(0, OkxClient.PageSize).Select(Row)) + "]");
        var (client, http) = Create(new FakeHttp().On(HistoryPath, page).On(LockedPath, Ok("[]")));

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddMinutes(-30), To = Now });

        Assert.Equal(31, deposits.Count);
        Assert.Single(HistoryRequests(http));
    }

    [Fact]
    public async Task Splits_long_ranges_into_windows()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Ok("[]")).On(LockedPath, Ok("[]")));
        var from = Now.AddDays(-70);
        await client.GetDepositsAsync(new DepositQuery { From = from, To = Now });

        var requests = HistoryRequests(http);
        Assert.Equal(3, requests.Length);
        foreach (var r in requests)
        {
            var span = long.Parse(r.Query("after")) - long.Parse(r.Query("before"));
            Assert.True(span <= OkxClient.MaxWindow.TotalMilliseconds + 2);
        }
        Assert.Equal((Ms(from) - 1).ToString(), requests[0].Query("before"));
        Assert.Equal((Ms(Now) + 1).ToString(), requests[^1].Query("after"));
        for (var i = 1; i < requests.Length; i++)
            Assert.Equal(long.Parse(requests[i - 1].Query("after")) - 2, long.Parse(requests[i].Query("before")));
        // The travel-rule list is asked for once, not once per window.
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath == LockedPath);
    }

    [Fact]
    public async Task Adds_deposits_that_only_the_travel_rule_list_shows()
    {
        var history = Ok($$"""
            [{"amt":"500","ccy":"USDC","chain":"USDC-ERC20","depId":"7001","from":"","fromWdId":"","state":"17","to":"0xabc","ts":"{{Ms(Now.AddMinutes(-20))}}","txId":"0xtravel"}]
            """);
        var locked = Ok($$"""
            [
              {"depId":"7001","txId":"0xtravel","addr":"0xabc","ccy":"USDC","chain":"ERC20","amt":"500","ts":"{{Ms(Now.AddMinutes(-20))}}"},
              {"depId":"7002","txId":"0xlocked","addr":"0xabc","ccy":"USDT","chain":"ERC20","amt":"1200","ts":"{{Ms(Now.AddMinutes(-40))}}"},
              {"depId":"7003","txId":"0xold","addr":"0xabc","ccy":"USDT","chain":"ERC20","amt":"9","ts":"{{Ms(Now.AddDays(-9))}}"}
            ]
            """);
        var (client, http) = Create(new FakeHttp().On(HistoryPath, history).On(LockedPath, locked));

        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        Assert.Equal(["7001", "7002"], deposits.Select(d => d.DepositId));
        // The history's own record wins over the list's.
        Assert.Equal("17", deposits[0].RawStatus);
        Assert.Equal("USDC-ERC20", deposits[0].Chain);

        var onlyLocked = deposits[1];
        Assert.Equal(DepositState.Held, onlyLocked.State);
        Assert.Equal(OkxClient.LockedStatus, onlyLocked.RawStatus);
        Assert.Equal("USDT", onlyLocked.Asset);
        Assert.Equal("ERC20", onlyLocked.Chain);
        Assert.Equal("ethereum", onlyLocked.NetworkId);
        Assert.Equal(1200m, onlyLocked.Amount);
        Assert.Equal("0xabc", onlyLocked.Address);
        Assert.Equal("0xlocked", onlyLocked.TxId);
        Assert.Equal(Now.AddMinutes(-40), onlyLocked.Timestamp);
        AssertSigned(http.Requests.Single(r => r.Uri.AbsolutePath == LockedPath), "GET");
    }

    [Theory]
    [InlineData("50013", "System is busy, please try again later", HttpStatusCode.OK)]
    [InlineData("50026", "System error, please try again later.", HttpStatusCode.OK)]
    [InlineData("50001", "Service temporarily unavailable. Try again later", HttpStatusCode.ServiceUnavailable)]
    [InlineData("50011", "Too Many Requests", HttpStatusCode.OK)]
    public async Task A_fault_at_okx_does_not_switch_the_travel_rule_list_off(string code, string message, HttpStatusCode status)
    {
        // The site has the list, it just could not answer this time: the next read asks again.
        var (client, http) = Create(new FakeHttp()
            .On(HistoryPath, Deposits)
            .On(LockedPath, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""", status));
        var query = new DepositQuery { From = Now.AddHours(-2), To = Now };

        Assert.Equal(6, (await client.GetDepositsAsync(query)).Count);
        Assert.Equal(6, (await client.GetDepositsAsync(query)).Count);
        Assert.Equal(2, http.Requests.Count(r => r.Uri.AbsolutePath == LockedPath));
    }

    [Fact]
    public async Task A_site_without_the_travel_rule_list_still_reads_the_history()
    {
        var (client, http) = Create(new FakeHttp()
            .On(HistoryPath, Deposits)
            .On(LockedPath, """{"code":"50030","msg":"No permission to use this API","data":[]}""", HttpStatusCode.Forbidden));
        var query = new DepositQuery { From = Now.AddHours(-2), To = Now };

        Assert.Equal(6, (await client.GetDepositsAsync(query)).Count);
        Assert.Equal(6, (await client.GetDepositsAsync(query)).Count);
        // Refused once, not asked again.
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath == LockedPath);
        Assert.Equal(2, HistoryRequests(http).Length);
    }

    [Fact]
    public async Task Reads_account_id_and_a_read_only_key()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/account/config", Ok("""
            [{"acctLv":"2","autoLoan":false,"ctIsoMode":"automatic","greeksType":"PA","ip":"","kycLv":"2","label":"btcpay",
              "level":"Lv1","levelTmp":"","mainUid":"44705892343619584","mgnIsoMode":"automatic","perm":"read_only",
              "posMode":"long_short_mode","roleType":"0","traderInsts":[],"type":"0","uid":"44705892343619584"}]
            """)));
        var account = await client.GetAccountAsync();

        Assert.Equal("44705892343619584", account.AccountId);
        var p = account.Permissions;
        Assert.True(p.CanRead);
        Assert.False(p.CanTrade);
        Assert.False(p.CanWithdraw);
        Assert.False(p.IpRestricted);
        Assert.Empty(p.Notes);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/account/config", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Reads_a_withdraw_key_bound_to_ips()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/account/config", Ok("""
            [{"ip":"203.0.113.5,198.51.100.7","kycLv":"2","label":"payout","mainUid":"44705892343619584",
              "perm":"read_only,withdraw","type":"0","uid":"44705892343619584"}]
            """)));
        var p = (await client.GetAccountAsync()).Permissions;

        Assert.True(p.CanRead);
        Assert.False(p.CanTrade);
        Assert.True(p.CanWithdraw);
        Assert.True(p.IpRestricted);
        Assert.Empty(p.Notes);
    }

    [Fact]
    public async Task Reads_an_unrestricted_sub_account_key()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/account/config", Ok("""
            [{"ip":"","kycLv":"2","label":"all","mainUid":"44705892343619584","perm":"read_only,trade,withdraw",
              "type":"1","uid":"55705892343619999"}]
            """)));
        var account = await client.GetAccountAsync();

        // The sub-account's own id, not the main account's.
        Assert.Equal("55705892343619999", account.AccountId);
        Assert.True(account.Permissions.CanTrade);
        Assert.True(account.Permissions.CanWithdraw);
        Assert.False(account.Permissions.IpRestricted);
        Assert.Contains(account.Permissions.Notes, n => n.Contains("14 days"));
        Assert.Contains(account.Permissions.Notes, n => n.Contains("sub-account"));
    }

    [Fact]
    public async Task An_answer_without_permissions_reports_nothing()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/account/config", Ok("[]")));
        var account = await client.GetAccountAsync();

        Assert.Null(account.AccountId);
        Assert.Null(account.Permissions.CanRead);
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.IpRestricted);
    }

    private static readonly string Currencies = Ok("""
        [
          {"burningFeeRate":"","canDep":true,"canInternal":true,"canWd":true,"ccy":"BTC","chain":"BTC-Bitcoin","ctAddr":"","depEstOpenTime":"","depQuotaFixed":"","depQuoteDailyLayer2":"","fee":"0.00005","logoLink":"https://static.coinall.ltd/cdn/oksupport/asset/currency/icon/btc20230419112752.png","mainNet":true,"maxFee":"0.00005","maxFeeForCtAddr":"","maxWd":"500","minDep":"0.0005","minDepArrivalConfirm":"1","minFee":"0.00005","minFeeForCtAddr":"","minInternal":"0.0001","minWd":"0.0005","minWdUnlockConfirm":"2","name":"Bitcoin","needTag":false,"usedDepQuotaFixed":"","usedWdQuota":"0","wdEstOpenTime":"","wdQuota":"10000000","wdTickSz":"8"},
          {"canDep":true,"canWd":true,"ccy":"BTC","chain":"BTC-Lightning","ctAddr":"","fee":"0.000001","minDep":"0.000001","minDepArrivalConfirm":"0","minWd":"0.00001","needTag":false,"wdTickSz":"8"},
          {"canDep":true,"canWd":false,"ccy":"USDT","chain":"USDT-TRC20","ctAddr":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","name":"Tether","fee":"1.5","minDep":"0.01","minDepArrivalConfirm":"38","minWd":"2","needTag":false,"wdTickSz":"6"},
          {"canDep":true,"canWd":true,"ccy":"USDT","chain":"USDT-Arbitrum One","ctAddr":"0xfd086bc7cd5c481dcc9c85ebe478a1c0b69fcbb9","fee":"0.1","minDep":"0.01","minDepArrivalConfirm":"40","minWd":"1","needTag":false,"wdTickSz":"6"},
          {"canDep":false,"canWd":true,"ccy":"usdc","chain":"USDC-Avalanche C-Chain","ctAddr":"","fee":"0.2","minDep":"0","minDepArrivalConfirm":"6","minWd":"1","needTag":false,"wdTickSz":"6"},
          {"canDep":true,"canWd":true,"ccy":"usdc","chain":"USDC-Avalanche C","ctAddr":"","fee":"0.3","minDep":"0","minDepArrivalConfirm":"6","minWd":"1","needTag":false,"wdTickSz":"6"},
          {"canDep":true,"canWd":true,"ccy":"TON","chain":"TON-TON","ctAddr":"","fee":"0.01","minDep":"0.1","minDepArrivalConfirm":"1","minWd":"0.5","needTag":true,"wdTickSz":"4"},
          {"canDep":true,"canWd":true,"ccy":"USDT","chain":"USDT-Newchain","ctAddr":"","fee":"0.5","minDep":"1","minDepArrivalConfirm":"3","minWd":"5","needTag":false,"wdTickSz":"6"},
          {"canDep":true,"canWd":true,"ccy":"EUR","chain":"","fee":""}
        ]
        """);

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_read_for_each_chain()
    {
        var (documented, _) = Create(new FakeHttp().On("/api/v5/asset/currencies", Currencies));
        var networks = await documented.GetAssetNetworksAsync();
        Assert.Equal(500m, Assert.Single(networks, n => n.Asset == "BTC").WithdrawMax);
        // A row without the figure has no limit.
        Assert.All(networks.Where(n => n.Asset != "BTC"), n => Assert.Null(n.WithdrawMax));

        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/currencies", Ok("""
            [
              {"canDep":true,"canWd":true,"ccy":"USDT","chain":"USDT-TRC20","fee":"1.5","minDep":"0.01","minDepArrivalConfirm":"38","minWd":"2","maxWd":"8000000","needTag":false,"wdTickSz":"6"},
              {"canDep":true,"canWd":true,"ccy":"USDT","chain":"USDT-Arbitrum One","fee":"0.1","minDep":"0.01","minDepArrivalConfirm":"40","minWd":"1","maxWd":"","needTag":false,"wdTickSz":"6"},
              {"canDep":true,"canWd":true,"ccy":"TON","chain":"TON-TON","fee":"0.01","minDep":"0.1","minDepArrivalConfirm":"1","minWd":"0.5","maxWd":"0","needTag":true,"wdTickSz":"4"}
            ]
            """)));
        var read = (await client.GetAssetNetworksAsync()).ToDictionary(n => $"{n.Asset}/{n.NetworkId}");

        Assert.Equal(8000000m, read["USDT/tron"].WithdrawMax);
        // An empty figure and zero are no limit.
        Assert.Null(read["USDT/arbitrum"].WithdrawMax);
        Assert.Null(read["TON/ton"].WithdrawMax);
    }

    [Fact]
    public async Task Lists_every_asset_and_network()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/currencies", Currencies));
        var networks = await client.GetAssetNetworksAsync();

        Assert.Equal(
            ["BTC/bitcoin", "USDT/tron", "USDT/arbitrum", "USDC/avalanche-c", "TON/ton", "USDT/x-newchain"],
            networks.Select(n => $"{n.Asset}/{n.NetworkId}"));

        var btc = networks[0];
        Assert.Equal("BTC-Bitcoin", btc.Chain);
        Assert.Equal("Bitcoin", btc.ChainName);
        Assert.True(btc.DepositEnabled);
        Assert.True(btc.WithdrawEnabled);
        Assert.Equal(0.0005m, btc.MinDeposit);
        Assert.Equal(1, btc.Confirmations);
        Assert.Equal(0.00005m, btc.WithdrawFee);
        Assert.Equal(0.0005m, btc.WithdrawMin);
        Assert.Equal(8, btc.WithdrawPrecision);
        Assert.False(btc.MemoRequired);
        Assert.Null(btc.ContractAddress);

        var tron = networks[1];
        Assert.Equal("USDT-TRC20", tron.Chain);
        Assert.False(tron.WithdrawEnabled);
        Assert.Equal("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", tron.ContractAddress);
        Assert.Equal(38, tron.Confirmations);

        Assert.Equal("USDT-Arbitrum One", networks[2].Chain);
        // Two codes for one network: the one that takes deposits is kept.
        Assert.Equal("USDC-Avalanche C", networks[3].Chain);
        Assert.Null(networks[3].MinDeposit);
        Assert.True(networks[4].MemoRequired);

        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/asset/currencies", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task A_network_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/currencies", Currencies));
        var networks = await client.GetAssetNetworksAsync();

        Assert.Equal("Bitcoin", Assert.Single(networks, n => n.Asset == "BTC").AssetName);
        Assert.Equal("Tether", networks.Single(n => n is { Asset: "USDT", NetworkId: "tron" }).AssetName);
        // OKX names the asset on each row; a row without a name has none, and nothing is made up.
        Assert.Null(networks.Single(n => n is { Asset: "USDT", NetworkId: "arbitrum" }).AssetName);
        Assert.Null(Assert.Single(networks, n => n.Asset == "TON").AssetName);
    }

    [Theory]
    [InlineData("USDT", "USDT-TRC20", "tron")]
    [InlineData("USDT", "USDT-ERC20", "ethereum")]
    [InlineData("BTC", "BTC-Bitcoin", "bitcoin")]
    [InlineData("ETH", "ETH-Optimism", "optimism")]
    [InlineData("USDC", "USDC-Polygon", "polygon")]
    [InlineData("SOL", "SOL-Solana", "solana")]
    [InlineData("USDT", "USDT-X Layer", "xlayer")]
    [InlineData("XRP", "XRP-Ripple", "xrp")]
    [InlineData("USDT", "ERC20", "ethereum")]
    [InlineData("usdt", "USDT-trc20", "tron")]
    [InlineData("BTC", "BTC-OKTC", "x-oktc")]
    public void Maps_chain_codes_to_networks(string asset, string chain, string expected) =>
        Assert.Equal(expected, OkxExchange.Descriptor.Chains.Resolve(asset, chain));

    private static readonly string Addresses = Ok("""
        [
          {"chain":"BTC-Bitcoin","ctAddr":"","ccy":"BTC","to":"6","addr":"39XNxK1Ryqgg3Bsyn6HzoqV4Xji25pNkv6","verifiedName":"John Corner","selected":true},
          {"chain":"BTC-OKC","ctAddr":"","ccy":"BTC","to":"6","addr":"0x66d0edc2e63b6b992381ee668fbcb01f20ae0428","verifiedName":"John Corner","selected":true},
          {"chain":"BTC-ERC20","ctAddr":"5807cf","ccy":"BTC","to":"6","addr":"0x66d0edc2e63b6b992381ee668fbcb01f20ae0428","verifiedName":"John Corner","selected":true}
        ]
        """);

    [Fact]
    public async Task Reads_the_address_of_the_chain()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/deposit-address", Addresses));
        var address = await client.GetDepositAddressAsync("btc", "BTC-Bitcoin");

        Assert.Equal("BTC", address.Asset);
        Assert.Equal("BTC-Bitcoin", address.Chain);
        Assert.Equal("bitcoin", address.NetworkId);
        Assert.Equal("39XNxK1Ryqgg3Bsyn6HzoqV4Xji25pNkv6", address.Address);
        Assert.Null(address.Memo);
        var req = Assert.Single(http.Requests);
        Assert.Equal("BTC", req.Query("ccy"));
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Prefers_the_selected_address_and_returns_the_tag()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/deposit-address", Ok("""
            [
              {"chain":"USDT-TRC20","ccy":"USDT","to":"6","addr":"TXold","selected":false},
              {"chain":"USDT-TRC20","ccy":"USDT","to":"6","addr":"TXabc","selected":true},
              {"chain":"USDT-TON","ccy":"USDT","to":"6","addr":"EQabc","memo":"","tag":"104552","selected":true},
              {"chain":"XRP-Ripple","ccy":"XRP","to":"6","addr":"rEb8","addrEx":{"comment":"7788"},"selected":true}
            ]
            """)));

        Assert.Equal("TXabc", (await client.GetDepositAddressAsync("USDT", "USDT-TRC20")).Address);
        var ton = await client.GetDepositAddressAsync("USDT", "USDT-TON");
        Assert.Equal("EQabc", ton.Address);
        Assert.Equal("104552", ton.Memo);
        Assert.Equal("ton", ton.NetworkId);
        Assert.Equal("7788", (await client.GetDepositAddressAsync("XRP", "XRP-Ripple")).Memo);
    }

    [Fact]
    public async Task Says_what_to_do_when_the_chain_has_no_address_yet()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/deposit-address", Addresses));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("BTC", "BTC-Lightning"));

        Assert.Equal(ExchangeKind.Okx, ex.Exchange);
        Assert.Contains("deposit page", ex.ExchangeMessage);
    }

    [Fact]
    public async Task Turns_an_error_code_in_a_200_answer_into_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/", """{"code":"50113","msg":"Invalid Sign","data":[]}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());

        Assert.Equal("50113", ex.Code);
        Assert.Equal("Invalid Sign", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Passphrase, ex.Message);
    }

    [Fact]
    public async Task Maps_an_http_error_with_its_code()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/",
            """{"code":"58305","msg":"The deposit address is not available.","data":[]}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "USDT-TRC20"));

        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
        Assert.Equal("58305", ex.Code);
        Assert.Equal("The deposit address is not available.", ex.ExchangeMessage);
    }

    [Fact]
    public async Task Never_repeats_the_secret_or_passphrase_in_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/",
            $$"""{"code":"50105","msg":"Invalid OK-ACCESS-PASSPHRASE {{Passphrase}} for key signed with {{Secret}}","data":[]}""",
            HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        Assert.Equal("50105", ex.Code);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Passphrase, ex.Message);
    }

    [Fact]
    public async Task Rate_limit_codes_are_reported_as_rate_limits()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/", """{"code":"50011","msg":"Rate limit reached. Please refer to API documentation and throttle requests accordingly.","data":[]}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.True(ex.IsRateLimited);
    }

    /// <summary>The calls of the first round, the ones that were there before orders and transfers.</summary>
    private static Task FirstRound(OkxClient client, string call) => call switch
    {
        "account" => client.GetAccountAsync(),
        "networks" => client.GetAssetNetworksAsync(),
        "address" => client.GetDepositAddressAsync("USDT", "USDT-TRC20"),
        "deposits" => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }),
        "balances" => client.GetBalancesAsync(null),
        "withdraw" => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx9"
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(call))
    };

    [Theory]
    [InlineData("account")]
    [InlineData("networks")]
    [InlineData("address")]
    [InlineData("deposits")]
    [InlineData("balances")]
    [InlineData("withdraw")]
    public async Task A_plain_error_is_mapped_the_same_way_on_every_call_of_the_first_round(string call)
    {
        // Order calls answer per row, in sCode and sMsg. An answer without such rows keeps the code and the
        // text of its top level, with HTTP 200 and with an HTTP error alike.
        foreach (var data in new[] { "\"data\":[]", "\"data\":null", "\"data\":[{\"ccy\":\"USDT\"}]", "\"data\":[{\"sCode\":\"0\",\"sMsg\":\"\"}]", "\"data\":[{\"sCode\":\"\"}]", "\"x\":1" })
        {
            foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest })
            {
                var (client, http) = Create(new FakeHttp().On("/api/v5/", $$"""{"code":"51000","msg":"Parameter ccy error",{{data}}}""", status));
                var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => FirstRound(client, call));

                Assert.Equal("51000", ex.Code);
                Assert.Equal("Parameter ccy error", ex.ExchangeMessage);
                Assert.Equal(status, ex.HttpStatus);
                Assert.False(ex.IsRateLimited);
                Assert.False(ex.IsAuthenticationError);
                Assert.False(ex.OutcomeUnknown);
                Assert.Single(http.Requests);
            }
        }
    }

    [Theory]
    [InlineData("account")]
    [InlineData("networks")]
    [InlineData("address")]
    [InlineData("deposits")]
    [InlineData("balances")]
    [InlineData("withdraw")]
    public async Task Key_and_rate_limit_codes_keep_their_meaning_on_every_call_of_the_first_round(string call)
    {
        var (limited, _) = Create(new FakeHttp().On("/api/v5/", """{"code":"50011","msg":"Too Many Requests","data":[]}"""));
        var tooMany = await Assert.ThrowsAsync<ExchangeApiException>(() => FirstRound(limited, call));
        Assert.Equal("50011", tooMany.Code);
        Assert.True(tooMany.IsRateLimited);
        Assert.False(tooMany.IsAuthenticationError);

        var (badKey, _) = Create(new FakeHttp().On("/api/v5/", """{"code":"50111","msg":"Invalid OK-ACCESS-KEY","data":[]}"""));
        var denied = await Assert.ThrowsAsync<ExchangeApiException>(() => FirstRound(badKey, call));
        Assert.Equal("50111", denied.Code);
        Assert.Equal("Invalid OK-ACCESS-KEY", denied.ExchangeMessage);
        Assert.True(denied.IsAuthenticationError);
        Assert.False(denied.IsRateLimited);

        // No text at all still gives an error, with the code.
        var (silent, _) = Create(new FakeHttp().On("/api/v5/", """{"code":"58305"}"""));
        var bare = await Assert.ThrowsAsync<ExchangeApiException>(() => FirstRound(silent, call));
        Assert.Equal("58305", bare.Code);
        Assert.Equal(ExchangePay.Core.Exchanges.ExchangeWords.NoMessage, bare.ExchangeMessage);
    }

    [Fact]
    public async Task A_row_that_reports_success_does_not_turn_an_answer_into_an_error()
    {
        // sCode "0" is a row that went through; only another code in a row is a failure.
        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/balances",
            Ok("""[{"availBal":"1234.5","bal":"1300","ccy":"USDT","frozenBal":"65.5","sCode":"0","sMsg":""}]""")));
        Assert.Equal(new AssetBalance("USDT", 1234.5m), Assert.Single(await client.GetBalancesAsync(null)));
    }

    [Fact]
    public void Requires_the_passphrase()
    {
        var ex = Assert.Throws<ArgumentException>(() => new OkxClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Okx,
            Credentials = new ExchangeCredentials("key123", Secret)
        }));
        Assert.DoesNotContain(Secret, ex.Message);
    }

    private const string Balances =
        """[{"availBal":"1234.5","bal":"1300","ccy":"USDT","frozenBal":"65.5"},{"availBal":"0.25","bal":"0.25","ccy":"BTC","frozenBal":"0"},{"availBal":"0","bal":"3","ccy":"ETH","frozenBal":"3"}]""";

    [Fact]
    public async Task Reads_the_available_funding_balances()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/balances", Ok(Balances)));
        var balances = await client.GetBalancesAsync(null);

        // What is frozen cannot be withdrawn, so ETH is left out.
        Assert.Equal([new AssetBalance("USDT", 1234.5m), new AssetBalance("BTC", 0.25m)], balances);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/asset/balances", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Asks_only_for_the_wanted_balances()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/balances", Ok(Balances)));
        var balances = await client.GetBalancesAsync(["usdt", "ETH"]);

        Assert.Equal(new AssetBalance("USDT", 1234.5m), Assert.Single(balances));
        var req = Assert.Single(http.Requests);
        Assert.Equal("USDT,ETH", req.Query("ccy"));
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Withdraw_posts_a_signed_on_chain_request_with_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/withdrawal",
            Ok("""[{"amt":"150.5","wdId":"67485","ccy":"USDT","clientId":"bpx1abc","chain":"USDT-TRC20"}]""")));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 150.5m, ClientId = "bpx1abc"
        });

        Assert.Equal("67485", result.WithdrawalId);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v5/asset/withdrawal", req.Uri.PathAndQuery);
        var b = Json(req.Body);
        Assert.Equal("USDT", b.GetProperty("ccy").GetString());
        Assert.Equal("150.5", b.GetProperty("amt").GetString());
        Assert.Equal("4", b.GetProperty("dest").GetString());
        Assert.Equal("TXdest", b.GetProperty("toAddr").GetString());
        Assert.Equal("USDT-TRC20", b.GetProperty("chain").GetString());
        Assert.Equal("bpx1abc", b.GetProperty("clientId").GetString());
        AssertSigned(req, "POST");
    }

    [Fact]
    public void Withdraw_appends_the_memo_to_the_address()
    {
        var body = Json(OkxClient.WithdrawBody(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TON", Address = "EQdest", Memo = "123456", Amount = 20m, ClientId = "bpx2"
        }));
        Assert.Equal("EQdest:123456", body.GetProperty("toAddr").GetString());
    }

    [Fact]
    public async Task An_accepted_withdrawal_without_an_id_is_an_open_outcome()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/withdrawal", Ok("[]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx3"
        }));
        // OKX took the request. Not knowing its id is no refusal, and the client id is never handed out as one.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_withdrawal_without_a_client_id_is_not_sent(string clientId)
    {
        // The client id is what finds the withdrawal again when the answer is lost.
        var (client, http) = Create(new FakeHttp().On("/api/v5/asset/withdrawal", Ok("[]")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 1m, ClientId = clientId
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_refused_withdrawal_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v5/asset/withdrawal",
            """{"code":"58207","msg":"Withdrawal address is not whitelisted for verification exemption","data":[]}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx4"
        }));
        Assert.Equal("58207", ex.Code);
        Assert.False(ex.IsRateLimited);
        Assert.False(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task The_european_site_is_not_swept()
    {
        // No private wallets by API there, and any other address needs the recipient's details.
        var (client, http) = Create(new FakeHttp(), region: "eea");
        Assert.False(client.SupportsWithdrawal);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDC", Chain = "USDC-ERC20", Address = "0xdest", Amount = 1m, ClientId = "bpx5"
        }));
        Assert.Empty(http.Requests);

        Assert.True(Create(new FakeHttp(), region: "us").Item1.SupportsWithdrawal);
        Assert.True(Create(new FakeHttp(), region: "tr").Item1.SupportsWithdrawal);
    }

    [Fact]
    public async Task Each_region_has_its_own_host()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v5/account/config", Ok("[]")), region: "eea");
        await client.GetAccountAsync();
        Assert.Equal("eea.okx.com", Assert.Single(http.Requests).Uri.Host);
    }
}
