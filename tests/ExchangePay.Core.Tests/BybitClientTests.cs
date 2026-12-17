using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Bybit;

namespace ExchangePay.Core.Tests;

public class BybitClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string OnChainPath = "/v5/asset/deposit/query-record";
    private const string InternalPath = "/v5/asset/deposit/query-internal-record";

    private static (BybitClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new BybitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Bybit,
            Credentials = new ExchangeCredentials("key123", Secret),
            Region = region
        }, new FixedTime(Now)), http);

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static string Ok(string result) =>
        $$"""{"retCode":0,"retMsg":"success","result":{{result}},"retExtInfo":{},"time":{{Ms(Now)}}}""";

    private static string Rows(IEnumerable<string> rows, string cursor = "") =>
        Ok($$"""{"rows":[{{string.Join(",", rows)}}],"nextPageCursor":"{{cursor}}"}""");

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>Checks the signature against an HMAC computed here, over the string Bybit documents.</summary>
    private static void AssertSigned(RecordedRequest req)
    {
        Assert.Equal("key123", req.Headers["X-BAPI-API-KEY"]);
        Assert.Equal("10000", req.Headers["X-BAPI-RECV-WINDOW"]);
        Assert.Equal(Ms(Now).ToString(), req.Headers["X-BAPI-TIMESTAMP"]);
        var payload = req.Method == HttpMethod.Get ? req.Uri.Query.TrimStart('?') : req.Body;
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{Ms(Now)}key12310000{payload}")));
        Assert.Equal(expected, req.Headers["X-BAPI-SIGN"]);
    }

    // The example of Bybit's deposit record page.
    private const string OfficialDeposit = """
        {"coin":"USDT","chain":"TRX","amount":"999.0496","txID":"04bf3fbad2fc85b107a42cfdc5ff83110092b606ca754efa0f032f8b94b3262e",
         "status":3,"toAddress":"TDGYpm5zPacnEqKV34TJPuhJhHom9hcXAy","tag":"","depositFee":"","successAt":"1742728163000",
         "confirmations":"50","txIndex":"0","blockHash":"000000000436ab4dabc8a4a87beb2262d2d87f6761a825494c4f1d5ae11b27e8",
         "batchReleaseLimit":"-1","depositType":"0","fromAddress":"TJ7hhYhVhaxNx6BPyq7yFpqZrQULL3JSdb",
         "taxDepositRecordsId":"0","taxStatus":0,"id":"160237231","requestId":"d54a802dfc364921a68684389a2c72bd"}
        """;

    // The example of Bybit's internal deposit record page.
    private const string OfficialTransfer = """
        {"id":"1103","amount":"0.1","type":1,"coin":"ETH","address":"xxxx***@gmail.com","status":2,"createdTime":"1705393280",
         "fromMemberId":"118027304","txID":"77c37e5c-d9fa-41e5-bd13-c9b59d95","complianceStatus":0,"taxDepositRecordsId":"0","taxStatus":0}
        """;

    [Fact]
    public async Task Reads_both_deposit_lists_for_every_asset_and_signs_the_requests()
    {
        var (client, http) = Create(new FakeHttp()
            .On(OnChainPath, Rows([OfficialDeposit], "eyJtaW5JRCI6MTYwMjM3MjMxLCJtYXhJRCI6MTYwMjM3MjMxfQ=="))
            .On(InternalPath, Rows([OfficialTransfer], "eyJtaW5JRCI6MTEwMywibWF4SUQiOjExMDN9")));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId, StringComparer.Ordinal).ToArray();

        Assert.Equal(["160237231", "int:1103"], deposits.Select(d => d.DepositId));

        var onChain = deposits[0];
        Assert.Equal("USDT", onChain.Asset);
        Assert.Equal("TRX", onChain.Chain);
        Assert.Equal("tron", onChain.NetworkId);
        Assert.Equal(999.0496m, onChain.Amount);
        Assert.Null(onChain.Fee);
        Assert.Equal(DepositState.Settled, onChain.State);
        Assert.Equal("3", onChain.RawStatus);
        Assert.False(onChain.IsInternal);
        Assert.Equal("04bf3fbad2fc85b107a42cfdc5ff83110092b606ca754efa0f032f8b94b3262e", onChain.TxId);
        Assert.Equal("TDGYpm5zPacnEqKV34TJPuhJhHom9hcXAy", onChain.Address);
        Assert.Null(onChain.Memo);
        Assert.Equal("TJ7hhYhVhaxNx6BPyq7yFpqZrQULL3JSdb", onChain.From);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1742728163000), onChain.Timestamp);

        var transfer = deposits[1];
        Assert.Equal("ETH", transfer.Asset);
        Assert.True(transfer.IsInternal);
        // The transfer list names no network and no deposit address.
        Assert.Null(transfer.Chain);
        Assert.Null(transfer.NetworkId);
        Assert.Null(transfer.Address);
        Assert.Equal(0.1m, transfer.Amount);
        Assert.Equal(DepositState.Settled, transfer.State);
        Assert.Equal("2", transfer.RawStatus);
        Assert.Equal("118027304", transfer.From);
        Assert.Equal("77c37e5c-d9fa-41e5-bd13-c9b59d95", transfer.TxId);
        // This list gives its time in seconds.
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1705393280), transfer.Timestamp);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal([OnChainPath, InternalPath], http.Requests.Select(r => r.Uri.AbsolutePath));
        foreach (var req in http.Requests)
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("api.bybit.com", req.Uri.Host);
            // No coin filter: one request per list covers every asset.
            Assert.DoesNotContain("coin=", req.Uri.Query);
            Assert.Equal("50", req.Query("limit"));
            Assert.Equal(Ms(Now.AddHours(-2)).ToString(), req.Query("startTime"));
            Assert.Equal(Ms(Now).ToString(), req.Query("endTime"));
            AssertSigned(req);
        }
    }

    [Theory]
    [InlineData(3L, "0", null, DepositState.Settled)]
    [InlineData(3L, null, null, DepositState.Settled)]
    [InlineData(3L, "0", 0L, DepositState.Settled)]
    [InlineData(0L, "0", null, DepositState.Pending)]
    [InlineData(1L, "0", null, DepositState.Pending)]
    [InlineData(2L, "0", null, DepositState.Pending)]
    [InlineData(4L, "0", null, DepositState.Failed)]
    // Rollbacks of a deposit that had been a success.
    [InlineData(7L, "0", null, DepositState.Processing)]
    [InlineData(70011L, "0", null, DepositState.Failed)]
    [InlineData(70012L, "0", null, DepositState.Settled)]
    [InlineData(70013L, "0", null, DepositState.Held)]
    // "Funding pool" states and anything unknown wait.
    [InlineData(10011L, "0", null, DepositState.Pending)]
    [InlineData(10012L, "0", null, DepositState.Pending)]
    [InlineData(999L, "0", null, DepositState.Pending)]
    // A success that Bybit still holds back.
    [InlineData(3L, "10", null, DepositState.Pending)]
    [InlineData(3L, "20", null, DepositState.Held)]
    [InlineData(3L, "50", null, DepositState.Held)]
    [InlineData(3L, "99", null, DepositState.Pending)]
    [InlineData(1L, "20", null, DepositState.Held)]
    [InlineData(3L, "0", 1L, DepositState.Held)]
    [InlineData(2L, "0", 1L, DepositState.Held)]
    [InlineData(3L, "0", 2L, DepositState.Held)]
    [InlineData(3L, "0", 3L, DepositState.Failed)]
    [InlineData(4L, "20", 1L, DepositState.Failed)]
    public void Maps_every_deposit_status(long status, string? depositType, long? travelRule, DepositState expected) =>
        Assert.Equal(expected, BybitClient.MapStatus(status, depositType, travelRule));

    [Theory]
    [InlineData(1L, null, DepositState.Pending)]
    [InlineData(2L, null, DepositState.Settled)]
    [InlineData(3L, null, DepositState.Failed)]
    [InlineData(0L, null, DepositState.Pending)]
    // Bybit Turkey: information about the sender is still wanted, or not yet through.
    [InlineData(2L, 0L, DepositState.Settled)]
    [InlineData(2L, 1L, DepositState.Held)]
    [InlineData(2L, 2L, DepositState.Held)]
    [InlineData(2L, 3L, DepositState.Settled)]
    [InlineData(1L, 1L, DepositState.Held)]
    [InlineData(3L, 1L, DepositState.Failed)]
    public void Maps_every_transfer_status(long status, long? compliance, DepositState expected) =>
        Assert.Equal(expected, BybitClient.MapInternalStatus(status, compliance));

    [Fact]
    public void A_held_deposit_keeps_the_reason_in_its_raw_status()
    {
        var aml = BybitClient.ParseDeposit(Json(
            """{"coin":"usdt","chain":"ETH","amount":"300","txID":"0xaml","status":3,"toAddress":"0xabc","tag":"","depositFee":"1","successAt":"1742728163000","depositType":"20","id":"7"}"""),
            BybitChains.Map, Now);
        Assert.Equal(DepositState.Held, aml.State);
        Assert.Equal("3 (depositType 20)", aml.RawStatus);
        Assert.Equal("USDT", aml.Asset);
        Assert.Equal("ethereum", aml.NetworkId);
        Assert.Equal(1m, aml.Fee);

        var travelRule = BybitClient.ParseDeposit(Json(
            """{"coin":"XRP","chain":"XRP","amount":"25","txID":"AB12","status":2,"toAddress":"rEb8","tag":"104552","successAt":"1742728163000","depositType":"0","travelRuleStatus":1,"id":"8"}"""),
            BybitChains.Map, Now);
        Assert.Equal(DepositState.Held, travelRule.State);
        Assert.Equal("2 (travelRuleStatus 1)", travelRule.RawStatus);
        Assert.Equal("104552", travelRule.Memo);
        Assert.Equal("xrp", travelRule.NetworkId);

        var turkey = BybitClient.ParseInternalDeposit(Json(
            """{"id":"9","amount":"5","type":1,"coin":"USDT","address":"+90***12","status":2,"createdTime":"1705393280","fromMemberId":"","txID":"t-9","complianceStatus":1}"""), Now);
        Assert.Equal(DepositState.Held, turkey.State);
        Assert.Equal("2 (complianceStatus 1)", turkey.RawStatus);
        // The masked e-mail address or phone number of the row is not passed on as the sender.
        Assert.Null(turkey.From);
        Assert.Null(turkey.Address);
        Assert.Equal("int:9", turkey.DepositId);
    }

    [Fact]
    public void A_deposit_without_a_time_is_dated_at_the_read()
    {
        var pending = BybitClient.ParseDeposit(Json(
            """{"coin":"USDT","chain":"NEWCHAIN","amount":"12","txID":"0xpending","status":1,"toAddress":"0xabc","successAt":"","id":"10"}"""),
            BybitChains.Map, Now);
        Assert.Equal(Now, pending.Timestamp);
        Assert.Equal(DepositState.Pending, pending.State);
        // A chain code nobody knows keeps a stable id of its own.
        Assert.Equal("x-newchain", pending.NetworkId);

        var zero = BybitClient.ParseInternalDeposit(Json("""{"id":"11","amount":"1","coin":"USDT","status":1,"createdTime":"0"}"""), Now);
        Assert.Equal(Now, zero.Timestamp);
    }

    [Fact]
    public void A_row_without_an_id_is_identified_by_its_transaction_output()
    {
        const string row = """{"coin":"USDT","chain":"TRX","amount":"5","txID":"abc123","txIndex":"2","status":STATUS,"toAddress":"TXabc","successAt":"1742728163000"}""";
        var first = BybitClient.ParseDeposit(Json(row.Replace("STATUS", "1")), BybitChains.Map, Now);
        var later = BybitClient.ParseDeposit(Json(row.Replace("STATUS", "3")), BybitChains.Map, Now);
        Assert.Equal("tx:TRX:abc123:2:TXabc", first.DepositId);
        // The id does not move with the status.
        Assert.Equal(first.DepositId, later.DepositId);
        Assert.Throws<FormatException>(() => BybitClient.ParseDeposit(Json("""{"coin":"USDT","amount":"5","status":3}"""), BybitChains.Map, Now));
    }

    [Fact]
    public async Task The_two_lists_cannot_collide_and_a_transfer_listed_twice_is_reported_once()
    {
        var (client, _) = Create(new FakeHttp()
            .On(OnChainPath, Rows(
            [
                """{"coin":"USDT","chain":"TRX","amount":"10","txID":"0xchain","status":3,"toAddress":"TXabc","successAt":"1742728163000","depositType":"0","id":"1103"}""",
                """{"coin":"USDT","chain":"TRX","amount":"7","txID":"same-transfer","status":3,"toAddress":"TXabc","successAt":"1742728163000","depositType":"0","id":"1200"}"""
            ]))
            .On(InternalPath, Rows(
            [
                // Same number as a row of the other list: the prefix keeps them apart.
                """{"id":"1103","amount":"3","type":1,"coin":"USDT","status":2,"createdTime":"1705393280","fromMemberId":"1","txID":"t-1103"}""",
                // Same transfer id as a row of the other list: one deposit, not two.
                """{"id":"1104","amount":"7","type":1,"coin":"USDT","status":2,"createdTime":"1705393280","fromMemberId":"2","txID":"same-transfer"}"""
            ])));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }))
            .OrderBy(d => d.DepositId, StringComparer.Ordinal).ToArray();

        Assert.Equal(["1103", "1200", "int:1103"], deposits.Select(d => d.DepositId));
        Assert.False(deposits[0].IsInternal);
        Assert.True(deposits[1].IsInternal);
        Assert.Equal(7m, deposits[1].Amount);
        Assert.True(deposits[2].IsInternal);
        Assert.Equal(20m, deposits.Sum(d => d.Amount));
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        string Row(int i) =>
            $$"""{"coin":"USDT","chain":"TRX","amount":"1","txID":"tx{{i}}","status":3,"toAddress":"TXabc","successAt":"{{Ms(Now.AddMinutes(-1))}}","depositType":"0","id":"{{i}}"}""";
        // Full pages, each with a cursor that is not the one it was asked with.
        var rows = Enumerable.Range(0, BybitClient.PageSize).Select(Row).ToArray();
        var http = new FakeHttp()
            .On(InternalPath, Rows([]))
            .On(r => Rows(rows, r.RequestUri!.Query.Contains("cursor=first") ? "second" : "first"));
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(BybitClient.PageSize);
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count(r => r.Uri.AbsolutePath == OnChainPath));
    }

    [Fact]
    public async Task Follows_the_cursor_until_a_short_page()
    {
        const string cursor = "eyJtaW5JRCI6MTYwMjM3MjMxLCJtYXhJRCI6MTYwMjM3MjMxfQ==";
        string Row(int i) =>
            $$"""{"coin":"USDT","chain":"TRX","amount":"1","txID":"tx{{i}}","status":3,"toAddress":"TXabc","successAt":"{{Ms(Now.AddMinutes(-1))}}","depositType":"0","id":"{{i}}"}""";
        var page1 = Rows(Enumerable.Range(0, BybitClient.PageSize).Select(Row), cursor);
        // The last page still carries a cursor; being short is what ends the listing.
        var page2 = Rows(Enumerable.Range(BybitClient.PageSize, 5).Select(Row), cursor + "2");
        var http = new FakeHttp()
            .On(InternalPath, Rows([]))
            .On(r => r.RequestUri!.Query.Contains("cursor=") ? page2 : page1);
        var (client, _) = Create(http);

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(BybitClient.PageSize + 5, deposits.Count);
        var onChain = http.Requests.Where(r => r.Uri.AbsolutePath == OnChainPath).ToArray();
        Assert.Equal(2, onChain.Length);
        Assert.Throws<KeyNotFoundException>(() => onChain[0].Query("cursor"));
        Assert.Equal(cursor, onChain[1].Query("cursor"));
        // The cursor is signed the way it is sent.
        AssertSigned(onChain[1]);
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath == InternalPath);
    }

    [Fact]
    public async Task Splits_long_ranges_into_windows_under_30_days()
    {
        var (client, http) = Create(new FakeHttp().On("/v5/asset/deposit/", Rows([])));
        var from = Now.AddDays(-70);
        await client.GetDepositsAsync(new DepositQuery { From = from, To = Now });

        Assert.Equal(6, http.Requests.Count);
        Assert.Equal(3, http.Requests.Count(r => r.Uri.AbsolutePath == OnChainPath));
        Assert.Equal(3, http.Requests.Count(r => r.Uri.AbsolutePath == InternalPath));
        foreach (var r in http.Requests)
        {
            var span = long.Parse(r.Query("endTime")) - long.Parse(r.Query("startTime"));
            Assert.True(span < TimeSpan.FromDays(30).TotalMilliseconds);
        }
        Assert.Equal(Ms(from).ToString(), http.Requests[0].Query("startTime"));
        Assert.Equal(Ms(Now).ToString(), http.Requests[^1].Query("endTime"));
    }

    // The example of Bybit's coin info page, followed by rows that show the special cases.
    private static readonly string CoinInfo = Ok("""
        {"rows":[
          {"name":"MNT","coin":"MNT","remainAmount":"10000000","chains":[
            {"chainType":"Ethereum","confirmation":"6","withdrawFee":"3","depositMin":"0","withdrawMin":"3","chain":"ETH",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0",
             "contractAddress":"0x3c3a81e81dc49a522a592e7622a7e711c06bf354","safeConfirmNumber":"65","withdrawMax":"10000000"},
            {"chainType":"Mantle Network","confirmation":"100","withdrawFee":"0","depositMin":"0","withdrawMin":"10","chain":"MANTLE",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0",
             "contractAddress":"","safeConfirmNumber":"100","withdrawMax":"10000000"}
          ]},
          {"name":"USDT","coin":"USDT","remainAmount":"0","chains":[
            {"chainType":"TRC20","confirmation":"20","withdrawFee":"1","depositMin":"0.01","withdrawMin":"2","chain":"TRX",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","contractAddress":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t"},
            {"chainType":"Arbitrum One","confirmation":"12","withdrawFee":"0.1","depositMin":"0.01","withdrawMin":"1","chain":"ARBI",
             "chainDeposit":"0","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","contractAddress":"0xfd08"},
            {"chainType":"BSC (BEP20)","confirmation":"15","withdrawFee":"","depositMin":"0.01","withdrawMin":"","chain":"BSC",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0","contractAddress":"0x55d3"},
            {"chainType":"Kava EVM","confirmation":"20","withdrawFee":"0.5","depositMin":"1","withdrawMin":"5","chain":"KAVAEVM",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0.022","contractAddress":""},
            {"chainType":"Plasma","confirmation":"10","withdrawFee":"0.02","depositMin":"0.1","withdrawMin":"1","chain":"PLASMA",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","contractAddress":""},
            {"chainType":"Brand New Chain","confirmation":"3","withdrawFee":"0.2","depositMin":"0","withdrawMin":"1","chain":"NEWCHAIN1",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","contractAddress":""}
          ]},
          {"name":"BTC","coin":"BTC","chains":[
            {"chainType":"BTC","confirmation":"1","withdrawFee":"0.0002","depositMin":"0.000006","withdrawMin":"0.001","chain":"BTC",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0","contractAddress":""},
            {"chainType":"Lightning Network","confirmation":"1","withdrawFee":"0","depositMin":"0","withdrawMin":"0","chain":"LIGHTNING",
             "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0","contractAddress":""}
          ]}
        ]}
        """);

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_the_figure_of_the_chain()
    {
        var (documented, _) = Create(new FakeHttp().On("/v5/asset/coin/query-info", CoinInfo));
        var networks = await documented.GetAssetNetworksAsync();
        Assert.All(networks.Where(n => n.Asset == "MNT"), n => Assert.Equal(10000000m, n.WithdrawMax));
        // A chain that names no figure has no limit, whatever the row of its coin says.
        Assert.All(networks.Where(n => n.Asset is "USDT" or "BTC"), n => Assert.Null(n.WithdrawMax));

        var (client, _) = Create(new FakeHttp().On("/v5/asset/coin/query-info", Ok("""
            {"rows":[{"name":"USDT","coin":"USDT","remainAmount":"777","chains":[
              {"chainType":"TRC20","confirmation":"20","withdrawFee":"1","depositMin":"0.01","withdrawMin":"2","chain":"TRX",
               "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","withdrawMax":"50000"},
              {"chainType":"Arbitrum One","confirmation":"12","withdrawFee":"0.1","depositMin":"0.01","withdrawMin":"1","chain":"ARBI",
               "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"6","withdrawPercentageFee":"0","withdrawMax":"-1"},
              {"chainType":"BSC (BEP20)","confirmation":"15","withdrawFee":"0.3","depositMin":"0.01","withdrawMin":"1","chain":"BSC",
               "chainDeposit":"1","chainWithdraw":"1","minAccuracy":"8","withdrawPercentageFee":"0"}
            ]}]}
            """)));
        var usdt = (await client.GetAssetNetworksAsync()).ToDictionary(n => n.NetworkId);

        Assert.Equal(50000m, usdt["tron"].WithdrawMax);
        // -1 is Bybit's word for "no limit".
        Assert.Null(usdt["arbitrum"].WithdrawMax);
        // The figure of the coin is one Bybit asks to ignore: it is not taken where the chain has none.
        Assert.Null(usdt["bsc"].WithdrawMax);
    }

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, http) = Create(new FakeHttp().On("/v5/asset/coin/query-info", CoinInfo));
        var networks = await client.GetAssetNetworksAsync();

        var mnt = networks.Where(n => n.Asset == "MNT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["ethereum", "mantle"], mnt.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("ETH", mnt["ethereum"].Chain);
        Assert.Equal("Ethereum", mnt["ethereum"].ChainName);
        Assert.True(mnt["ethereum"].DepositEnabled);
        Assert.True(mnt["ethereum"].WithdrawEnabled);
        Assert.Equal(6, mnt["ethereum"].Confirmations);
        Assert.Equal(3m, mnt["ethereum"].WithdrawFee);
        Assert.Equal(3m, mnt["ethereum"].WithdrawMin);
        Assert.Equal(8, mnt["ethereum"].WithdrawPrecision);
        Assert.Null(mnt["ethereum"].MinDeposit);
        Assert.Equal("0x3c3a81e81dc49a522a592e7622a7e711c06bf354", mnt["ethereum"].ContractAddress);
        // The catalogue has no memo flag.
        Assert.Null(mnt["ethereum"].MemoRequired);
        Assert.Equal("MANTLE", mnt["mantle"].Chain);
        Assert.Equal(0m, mnt["mantle"].WithdrawFee);
        Assert.Null(mnt["mantle"].ContractAddress);

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["arbitrum", "bsc", "kava-evm", "plasma", "tron", "x-newchain1"], usdt.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("TRX", usdt["tron"].Chain);
        Assert.Equal(0.01m, usdt["tron"].MinDeposit);
        Assert.Equal(6, usdt["tron"].WithdrawPrecision);
        Assert.False(usdt["arbitrum"].DepositEnabled);
        Assert.True(usdt["arbitrum"].WithdrawEnabled);
        // An empty fee means the chain cannot be withdrawn on.
        Assert.True(usdt["bsc"].DepositEnabled);
        Assert.False(usdt["bsc"].WithdrawEnabled);
        Assert.Null(usdt["bsc"].WithdrawFee);
        // A percentage fee cannot be told as one figure, so the fee counts as unknown.
        Assert.True(usdt["kava-evm"].WithdrawEnabled);
        Assert.Null(usdt["kava-evm"].WithdrawFee);
        Assert.Equal("PLASMA", usdt["plasma"].Chain);
        Assert.Equal("NEWCHAIN1", usdt["x-newchain1"].Chain);
        Assert.Equal("Brand New Chain", usdt["x-newchain1"].ChainName);

        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.DoesNotContain(networks, n => n.NetworkId == "lightning");

        var req = Assert.Single(http.Requests);
        Assert.Equal("/v5/asset/coin/query-info", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_what_the_exchange_puts_in_the_assets_name()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/asset/coin/query-info", CoinInfo));
        var networks = await client.GetAssetNetworksAsync();

        // Bybit's examples repeat the code there. It is passed on as it is, and whoever shows names
        // does not take a code for a name.
        Assert.NotEmpty(networks);
        Assert.All(networks, n => Assert.Equal(n.Asset, n.AssetName));
        Assert.All(networks, n => Assert.Null(ExchangePay.Core.Catalog.NameBook.AssetNameOf(n)));

        var (named, _) = Create(new FakeHttp().On("/v5/asset/coin/query-info", Ok("""
            {"rows":[{"name":"Mantle  Token","coin":"MNT","chains":[
              {"chainType":"Mantle Network","chain":"MANTLE","chainDeposit":"1","chainWithdraw":"1","withdrawFee":"0","withdrawPercentageFee":"0"}]}]}
            """)));
        var mnt = Assert.Single(await named.GetAssetNetworksAsync());
        Assert.Equal("Mantle Token", mnt.AssetName);
        Assert.Equal("Mantle Token", ExchangePay.Core.Catalog.NameBook.AssetNameOf(mnt));
        Assert.Equal("Mantle Network", mnt.ChainName);
    }

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        // The example of Bybit's master deposit address page.
        var (client, http) = Create(new FakeHttp().On("/v5/asset/deposit/query-address", Ok("""
            {"coin":"USDT","chains":[
              {"chainType":"Ethereum (ERC20)","addressDeposit":"0x5f3c2a1b9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b","tagDeposit":"","chain":"ETH","batchReleaseLimit":"-1","contractAddress":"831ec7"}
            ]}
            """)));
        var address = await client.GetDepositAddressAsync("usdt", "ETH");

        Assert.Equal("USDT", address.Asset);
        Assert.Equal("ETH", address.Chain);
        Assert.Equal("ethereum", address.NetworkId);
        Assert.Equal("0x5f3c2a1b9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b", address.Address);
        Assert.Null(address.Memo);
        var req = Assert.Single(http.Requests);
        Assert.Equal("USDT", req.Query("coin"));
        // The network goes out under the name "chainType", with the code of the coin list.
        Assert.Equal("ETH", req.Query("chainType"));
        AssertSigned(req);
    }

    [Fact]
    public async Task Picks_the_asked_network_and_returns_the_tag()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/asset/deposit/query-address", Ok("""
            {"coin":"XRP","chains":[
              {"chainType":"BSC (BEP20)","addressDeposit":"0xabc","tagDeposit":"","chain":"BSC","batchReleaseLimit":"-1","contractAddress":""},
              {"chainType":"XRP","addressDeposit":"rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh","tagDeposit":"104552","chain":"XRP","batchReleaseLimit":"-1","contractAddress":""}
            ]}
            """)));
        var address = await client.GetDepositAddressAsync("XRP", "XRP");
        Assert.Equal("rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh", address.Address);
        Assert.Equal("104552", address.Memo);
        Assert.Equal("xrp", address.NetworkId);
    }

    [Fact]
    public async Task Reads_an_address_answer_that_is_a_single_object()
    {
        // The example of the sub-account address page returns "chains" as one object instead of a list.
        var (client, _) = Create(new FakeHttp().On("/v5/asset/deposit/query-address", Ok("""
            {"coin":"USDT","chains":{"chainType":"TRC20","addressDeposit":"TDGYpm5zPacnEqKV34TJPuhJhHom9hcXAy","tagDeposit":"","chain":"TRX","batchReleaseLimit":"-1","contractAddress":"gjLj6t"}}
            """)));
        var address = await client.GetDepositAddressAsync("USDT", "TRX");
        Assert.Equal("TDGYpm5zPacnEqKV34TJPuhJhHom9hcXAy", address.Address);
        Assert.Equal("tron", address.NetworkId);
    }

    [Theory]
    // No address yet.
    [InlineData("""{"coin":"USDT","chains":[{"chainType":"TRC20","addressDeposit":"","tagDeposit":"","chain":"TRX"}]}""")]
    // An address, but of another network than the one asked for.
    [InlineData("""{"coin":"USDT","chains":[{"chainType":"Ethereum (ERC20)","addressDeposit":"0xabc","tagDeposit":"","chain":"ETH"}]}""")]
    [InlineData("""{"coin":"USDT","chains":[]}""")]
    public async Task No_address_for_the_network_is_an_error(string result)
    {
        var (client, _) = Create(new FakeHttp().On("/v5/asset/deposit/query-address", Ok(result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRX"));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
    }

    [Fact]
    public async Task Reads_the_account_id_and_a_read_only_key()
    {
        // A read-only key still lists the areas it may read.
        var (client, http) = Create(new FakeHttp().On("/v5/user/query-api", Ok("""
            {"id":"2208369","note":"btcpay","apiKey":"key123","readOnly":1,"secret":"",
             "permissions":{"ContractTrade":["Order","Position"],"Spot":["SpotTrade"],"Wallet":["AccountTransfer","SubMemberTransfer"],
               "Options":[],"Derivatives":["DerivativesTrade"],"CopyTrading":[],"BlockTrade":[],"Exchange":["ExchangeHistory"],"NFT":[],
               "Earn":["Earn"],"FiatP2P":["FiatP2POrder","Advertising"],"FiatBitPay":["FaitPayOrder"]},
             "ips":["*"],"type":1,"deadlineDay":89,"expiredAt":"2027-03-11T12:00:00Z","createdAt":"2026-12-12T12:00:00Z",
             "unified":0,"uta":1,"userID":1448939,"inviterID":0,"vipLevel":"No VIP","mktMakerLevel":"0","affiliateID":0,
             "rsaPublicKey":"","isMaster":true,"parentUid":"0","kycLevel":"LEVEL_1","kycRegion":"TUR"}
            """)));
        var account = await client.GetAccountAsync();

        Assert.Equal("1448939", account.AccountId);
        var p = account.Permissions;
        Assert.True(p.CanRead);
        Assert.False(p.CanTrade);
        Assert.False(p.CanWithdraw);
        Assert.False(p.IpRestricted);
        Assert.Contains(p.Notes, n => n.Contains("89 days"));
        Assert.DoesNotContain(p.Notes, n => n.Contains("read-write"));
        var req = Assert.Single(http.Requests);
        Assert.Equal("/v5/user/query-api", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task Reads_a_withdraw_key_bound_to_ips()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/user/query-api", Ok("""
            {"id":"2208370","note":"payout","apiKey":"key123","readOnly":0,"secret":"",
             "permissions":{"ContractTrade":[],"Spot":[],"Wallet":["AccountTransfer","Withdraw"],"Options":[],"Derivatives":[],
               "CopyTrading":[],"BlockTrade":[],"Exchange":[],"NFT":[],"Earn":[],"FiatP2P":[]},
             "ips":["203.0.113.5","198.51.100.7"],"type":1,"deadlineDay":-2,"expiredAt":"1970-01-01T00:00:00Z",
             "uta":1,"userID":1448939,"isMaster":true,"parentUid":"0"}
            """)));
        var p = (await client.GetAccountAsync()).Permissions;

        Assert.True(p.CanRead);
        Assert.False(p.CanTrade);
        Assert.True(p.CanWithdraw);
        Assert.True(p.IpRestricted);
        Assert.Contains(p.Notes, n => n.Contains("move funds between accounts"));
        Assert.DoesNotContain(p.Notes, n => n.Contains("disable"));
    }

    [Fact]
    public async Task Reads_an_unrestricted_sub_account_key()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/user/query-api", Ok("""
            {"id":"2208371","note":"bot","apiKey":"key123","readOnly":0,"secret":"",
             "permissions":{"ContractTrade":["Order","Position"],"Spot":["SpotTrade"],"Wallet":[],"Options":[],"Derivatives":[]},
             "ips":["*"],"type":1,"deadlineDay":12,"uta":1,"userID":1500000,"isMaster":false,"parentUid":"1448939"}
            """)));
        var account = await client.GetAccountAsync();

        // The account behind the key is the sub-account, not its parent.
        Assert.Equal("1500000", account.AccountId);
        Assert.True(account.Permissions.CanTrade);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.False(account.Permissions.IpRestricted);
        Assert.Contains(account.Permissions.Notes, n => n.Contains("12 days"));
        Assert.Contains(account.Permissions.Notes, n => n.Contains("sub-account"));
        Assert.Contains(account.Permissions.Notes, n => n.Contains("read-write"));
    }

    [Fact]
    public void An_answer_without_permissions_leaves_them_unknown()
    {
        var p = BybitClient.ParsePermissions(Json("""{"readOnly":0,"userID":1}"""));
        Assert.True(p.CanRead);
        Assert.Null(p.CanTrade);
        Assert.Null(p.CanWithdraw);
        Assert.Null(p.IpRestricted);
    }

    [Fact]
    public async Task Turns_an_error_code_in_a_200_answer_into_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/",
            $$"""{"retCode":10004,"retMsg":"error sign! origin_string[{{Ms(Now)}}key12310000coin=USDT&chainType=TRX]","result":{},"retExtInfo":{},"time":{{Ms(Now)}}}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRX"));

        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Equal("10004", ex.Code);
        Assert.StartsWith("error sign!", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public async Task Never_repeats_the_secret_in_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/",
            $$"""{"retCode":10003,"retMsg":"API key is invalid: {{Secret}}","result":{},"retExtInfo":{},"time":0}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Equal("10003", ex.Code);
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public async Task Rate_limit_codes_are_reported_as_rate_limits()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/", """{"retCode":10006,"retMsg":"Too many visits!","result":{},"retExtInfo":{},"time":0}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(ex.IsRateLimited);
    }

    [Fact]
    public async Task An_http_error_that_is_not_json_becomes_an_exception_too()
    {
        // Bybit answers 403 with a web page to a banned or restricted IP address.
        var (client, _) = Create(new FakeHttp().On("/v5/", "<html><body>403 Forbidden</body></html>", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.Equal(HttpStatusCode.Forbidden, ex.HttpStatus);
        Assert.Null(ex.Code);
        Assert.True(ex.IsAuthenticationError);
    }

    // The example of Bybit's withdrawable amount page.
    private static string Withdrawable(string coin, string fund) => Ok($$"""
        {"limitAmountUsd":"595051.7","withdrawableAmount":{
          "FUND":{"coin":"{{coin}}","withdrawableAmount":"{{fund}}","availableBalance":"155805.847"},
          "UTA":{"coin":"{{coin}}","withdrawableAmount":"498751.0882","availableBalance":"498751.0882"} } }
        """);

    [Fact]
    public async Task Reads_what_can_be_withdrawn_from_the_funding_wallet()
    {
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath != "/v5/asset/withdraw/withdrawable-amount" ? null
            : r.RequestUri.Query.Contains("coin=USDT") ? Withdrawable("USDT", "155805.847") : Withdrawable("ETH", "0"));
        var (client, _) = Create(http);
        var balances = await client.GetBalancesAsync(["usdt", "ETH"]);

        // The trading wallet's amount is not counted, and an empty balance is left out.
        Assert.Equal(new AssetBalance("USDT", 155805.847m), Assert.Single(balances));
        Assert.Equal(["USDT", "ETH"], http.Requests.Select(r => r.Query("coin")));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task Without_a_filter_asks_for_every_coin_the_funding_wallet_holds()
    {
        // The example of Bybit's all coins balance page, with two more coins.
        var http = new FakeHttp()
            .On("/v5/asset/transfer/query-account-coins-balance", Ok("""
                {"memberId":"1448939","accountType":"FUND","balance":[
                  {"coin":"USDC","transferBalance":"0","walletBalance":"0","bonus":""},
                  {"coin":"USDT","transferBalance":"120.5","walletBalance":"120.5","bonus":""},
                  {"coin":"TON","transferBalance":"0","walletBalance":"3","bonus":""}
                ]}
                """))
            .On("coin=USDT", Withdrawable("USDT", "100.5"))
            .On("coin=TON", Withdrawable("TON", "0"));
        var (client, _) = Create(http);
        var balances = await client.GetBalancesAsync(null);

        Assert.Equal(new AssetBalance("USDT", 100.5m), Assert.Single(balances));
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("FUND", http.Requests[0].Query("accountType"));
        // Coins the wallet holds nothing of are not asked about.
        Assert.DoesNotContain(http.Requests, r => r.Uri.Query.Contains("coin=USDC"));
    }

    [Fact]
    public async Task Withdraw_posts_a_signed_on_chain_request_with_the_request_id()
    {
        var (client, http) = Create(new FakeHttp().On("/v5/asset/withdraw/create", Ok("""{"id":"10195"}""")));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TON", Address = "EQdest", Memo = "123456", Amount = 150.5m, ClientId = "xp1abc"
        });

        Assert.Equal("10195", result.WithdrawalId);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/v5/asset/withdraw/create", req.Uri.PathAndQuery);
        var b = Json(req.Body);
        Assert.Equal("USDT", b.GetProperty("coin").GetString());
        Assert.Equal("TON", b.GetProperty("chain").GetString());
        Assert.Equal("EQdest", b.GetProperty("address").GetString());
        Assert.Equal("123456", b.GetProperty("tag").GetString());
        Assert.Equal("150.5", b.GetProperty("amount").GetString());
        Assert.Equal(Ms(Now), b.GetProperty("timestamp").GetInt64());
        Assert.Equal(1, b.GetProperty("forceChain").GetInt32());
        Assert.Equal("FUND", b.GetProperty("accountType").GetString());
        Assert.Equal("xp1abc", b.GetProperty("requestId").GetString());
        // A POST is signed over its body.
        AssertSigned(req);
    }

    [Fact]
    public void Withdraw_leaves_out_an_empty_tag()
    {
        var body = Json(BybitClient.WithdrawBody(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 20m, ClientId = "xp2"
        }, 1));
        Assert.False(body.TryGetProperty("tag", out _));
    }

    [Fact]
    public async Task A_refused_withdrawal_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/v5/asset/withdraw/create",
            """{"retCode":131083,"retMsg":"Withdraw only allowed from address book","result":{},"retExtInfo":{},"time":0}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 20m, ClientId = "xp3"
        }));
        Assert.Equal("131083", ex.Code);
    }

    [Fact]
    public async Task A_regional_account_talks_to_its_own_host()
    {
        var (client, http) = Create(new FakeHttp().On("/v5/asset/deposit/", Rows([])), region: "tr");
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.All(http.Requests, r => Assert.Equal("api.bybit.tr", r.Uri.Host));
    }
}
