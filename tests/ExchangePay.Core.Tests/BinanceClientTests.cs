using System.Net;
using ExchangePay.Core.Exchanges.Binance;

namespace ExchangePay.Core.Tests;

public class BinanceClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (BinanceClient, FakeHttp) Create(FakeHttp http) =>
        (new BinanceClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Binance,
            Credentials = new ExchangeCredentials("key123", "secret456")
        }, new FixedTime(Now)), http);

    private const string Deposits = """
        [
          {"id":"769800519366885376","amount":"10.27","coin":"USDT","network":"TRX","status":1,
           "address":"TXabc","addressTag":"","txId":"98A3EA","insertTime":1765540800000,"completeTime":1765540860000,
           "transferType":0,"confirmTimes":"20/20","unlockConfirm":0,"walletType":0,"travelRuleStatus":0},
          {"id":"769800519366885377","amount":"0.5","coin":"ETH","network":"BSC","status":6,
           "address":"0xabc","addressTag":"","txId":"Off-chain transfer 1234","insertTime":1765540900000,
           "transferType":1,"confirmTimes":"1/1","unlockConfirm":0,"walletType":0},
          {"id":"769800519366885378","amount":"3.00","coin":"USDC","network":"ETH","status":8,
           "address":"0xabc","addressTag":"","txId":"0xdead","insertTime":1765540950000,"transferType":0,"travelRuleStatus":1},
          {"id":"769800519366885379","amount":"25","coin":"XRP","network":"XRP","status":0,
           "address":"rEb8","addressTag":"101764890","txId":"AB12","insertTime":1765540960000,"transferType":0,"travelRuleStatus":1}
        ]
        """;

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_signs_it()
    {
        var (client, http) = Create(new FakeHttp().On("/sapi/v1/capital/deposit/hisrec", Deposits));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        Assert.Equal(4, deposits.Length);
        var first = deposits[0];
        Assert.Equal("769800519366885376", first.DepositId);
        Assert.Equal("USDT", first.Asset);
        Assert.Equal(10.27m, first.Amount);
        Assert.Equal(DepositState.Settled, first.State);
        Assert.False(first.IsInternal);
        Assert.Null(first.Memo);
        Assert.Equal("TRX", first.Chain);
        Assert.Equal("tron", first.NetworkId);
        Assert.Equal("TXabc", first.Address);

        Assert.True(deposits[1].IsInternal);
        Assert.Equal(DepositState.Processing, deposits[1].State);
        Assert.Equal("bsc", deposits[1].NetworkId);
        Assert.Equal(DepositState.Held, deposits[2].State);
        Assert.Equal("ethereum", deposits[2].NetworkId);
        // Pending and waiting for travel-rule information: held until the account owner answers.
        Assert.Equal(DepositState.Held, deposits[3].State);
        Assert.Equal("101764890", deposits[3].Memo);
        Assert.Equal("xrp", deposits[3].NetworkId);

        var req = Assert.Single(http.Requests);
        Assert.Equal("key123", req.Headers["X-MBX-APIKEY"]);
        Assert.DoesNotContain("coin=", req.Uri.Query);
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), req.Query("timestamp"));
        var query = req.Uri.Query.TrimStart('?');
        var unsigned = query[..query.IndexOf("&signature=", StringComparison.Ordinal)];
        Assert.Equal(RequestSigner.Binance("secret456", unsigned), req.Query("signature"));
    }

    [Fact]
    public async Task Splits_long_ranges_into_windows_under_90_days()
    {
        var (client, http) = Create(new FakeHttp().On("/sapi/v1/capital/deposit/hisrec", "[]"));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-100), To = Now });
        Assert.Equal(2, http.Requests.Count);
        foreach (var r in http.Requests)
        {
            var span = long.Parse(r.Query("endTime")) - long.Parse(r.Query("startTime"));
            Assert.True(span < TimeSpan.FromDays(90).TotalMilliseconds);
        }
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        // A full page whatever offset is asked for.
        var full = "[" + string.Join(",", Enumerable.Range(0, BinanceClient.PageSize).Select(i =>
            $$"""{"id":"{{i}}","amount":"1","coin":"USDT","network":"TRX","status":1,"insertTime":1765540800000}""")) + "]";
        var http = new FakeHttp().On(_ => full);
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(BinanceClient.PageSize);
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task Pages_with_offset_until_a_short_page()
    {
        var full = "[" + string.Join(",", Enumerable.Range(0, BinanceClient.PageSize).Select(i =>
            $$"""{"id":"{{i}}","amount":"1","coin":"USDT","network":"TRX","status":1,"insertTime":1765540800000}""")) + "]";
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("offset=0&") ? full : "[]");
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.Equal(BinanceClient.PageSize, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("1000", http.Requests[1].Query("offset"));
    }

    private const string Restrictions =
        """{"ipRestrict":false,"createTime":1698645219000,"enableReading":true,"enableWithdrawals":false,"enableInternalTransfer":false,"enableMargin":false,"enableFutures":false,"permitsUniversalTransfer":false,"enableVanillaOptions":false,"enableFixApiTrade":false,"enableFixReadOnly":true,"enableSpotAndMarginTrading":false,"enablePortfolioMarginTrading":false}""";

    [Fact]
    public async Task Reads_account_id_and_key_permissions()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/sapi/v1/account/apiRestrictions", Restrictions)
            .On("/api/v3/account", """{"makerCommission":15,"canTrade":true,"accountType":"SPOT","balances":[],"uid":354937868}"""));
        var account = await client.GetAccountAsync();
        Assert.Equal("354937868", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.False(account.Permissions.CanTrade);
        Assert.False(account.Permissions.IpRestricted);
    }

    [Fact]
    public async Task Account_id_is_optional()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/sapi/v1/account/apiRestrictions", Restrictions)
            .On("/api/v3/account", """{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", HttpStatusCode.Unauthorized));
        var account = await client.GetAccountAsync();
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
    }

    [Fact]
    public async Task Turns_error_answers_into_exceptions()
    {
        var (client, _) = Create(new FakeHttp().On("/sapi/", """{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.Equal("-2015", ex.Code);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain("secret456", ex.Message);
    }

    private const string Config = """
        [
          {"coin":"USDT","name":"TetherUS","depositAllEnable":true,"withdrawAllEnable":true,"isLegalMoney":false,"networkList":[
            {"network":"BSC","coin":"USDT","name":"BNB Smart Chain (BEP20)","depositEnable":true,"withdrawEnable":true,"isDefault":false,
             "withdrawIntegerMultiple":"0.00000001","withdrawFee":"0.3","withdrawMin":"10","depositDust":"0.01","minConfirm":15,"unLockConfirm":0,"withdrawTag":false,"contractAddress":"0x55d3"},
            {"network":"TRX","coin":"USDT","name":"Tron (TRC20)","depositEnable":true,"withdrawEnable":true,"isDefault":true,
             "withdrawIntegerMultiple":"0.000001","withdrawFee":"1","withdrawMin":"2","depositDust":"0","minConfirm":1,"withdrawTag":false},
            {"network":"ETH","coin":"USDT","name":"Ethereum (ERC20)","depositEnable":false,"withdrawEnable":false,"isDefault":false,
             "withdrawIntegerMultiple":"0.000001","withdrawFee":"4","withdrawMin":"10","minConfirm":6},
            {"network":"NEWCHAIN1","coin":"USDT","name":"Brand New Chain","depositEnable":true,"withdrawEnable":true,"isDefault":false,"withdrawFee":"0.1"}
          ]},
          {"coin":"BTC","name":" Bitcoin\n","networkList":[
            {"network":"SEGWITBTC","name":"BTC(SegWit)","depositEnable":true,"withdrawEnable":true,"isDefault":false,"withdrawFee":"0.00002"},
            {"network":"BTC","name":"Bitcoin","depositEnable":true,"withdrawEnable":true,"isDefault":true,"withdrawFee":"0.00003"},
            {"network":"LIGHTNING","name":"Lightning Network","depositEnable":true,"withdrawEnable":true,"isDefault":false}
          ]},
          {"coin":"XRP","networkList":[{"network":"XRP","name":"Ripple","depositEnable":true,"withdrawEnable":true,"isDefault":true,"withdrawTag":true,"withdrawFee":"0.2"}]},
          {"coin":"EUR","isLegalMoney":true,"networkList":[{"network":"FIAT_MONEY","name":"Fiat","depositEnable":true}]}
        ]
        """;

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_read_for_each_network()
    {
        var (client, _) = Create(new FakeHttp().On("/sapi/v1/capital/config/getall", """
            [{"coin":"USDT","name":"TetherUS","networkList":[
              {"network":"BSC","name":"BNB Smart Chain (BEP20)","depositEnable":true,"withdrawEnable":true,"withdrawFee":"0.3","withdrawMin":"10","withdrawMax":"9999999"},
              {"network":"TRX","name":"Tron (TRC20)","depositEnable":true,"withdrawEnable":true,"withdrawFee":"1","withdrawMin":"2","withdrawMax":"0"},
              {"network":"ETH","name":"Ethereum (ERC20)","depositEnable":true,"withdrawEnable":true,"withdrawFee":"4","withdrawMin":"10"}
            ]}]
            """));
        var usdt = (await client.GetAssetNetworksAsync()).ToDictionary(n => n.NetworkId);

        Assert.Equal(9999999m, usdt["bsc"].WithdrawMax);
        // Zero and no figure at all both say that the exchange names no limit.
        Assert.Null(usdt["tron"].WithdrawMax);
        Assert.Null(usdt["ethereum"].WithdrawMax);
    }

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, _) = Create(new FakeHttp().On("/sapi/v1/capital/config/getall", Config));
        var networks = await client.GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["bsc", "ethereum", "tron", "x-newchain1"], usdt.Keys.Order());
        Assert.Equal("BSC", usdt["bsc"].Chain);
        Assert.Equal(0.3m, usdt["bsc"].WithdrawFee);
        Assert.Equal(10m, usdt["bsc"].WithdrawMin);
        Assert.Equal(8, usdt["bsc"].WithdrawPrecision);
        Assert.Equal(0.01m, usdt["bsc"].MinDeposit);
        Assert.Equal(15, usdt["bsc"].Confirmations);
        Assert.Equal("0x55d3", usdt["bsc"].ContractAddress);
        Assert.Null(usdt["tron"].MinDeposit);
        Assert.Equal(6, usdt["tron"].WithdrawPrecision);
        Assert.False(usdt["ethereum"].DepositEnabled);
        Assert.False(usdt["ethereum"].WithdrawEnabled);
        Assert.Equal("Brand New Chain", usdt["x-newchain1"].ChainName);

        // BTC and SEGWITBTC are one network; the account's default code is the one that is offered.
        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal("BTC", btc.Chain);

        Assert.True(Assert.Single(networks, n => n.Asset == "XRP").MemoRequired);
        Assert.DoesNotContain(networks, n => n.Asset == "EUR");
        Assert.DoesNotContain(networks, n => n.Chain == "LIGHTNING");
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/sapi/v1/capital/config/getall", Config));
        var networks = await client.GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToList();
        Assert.Equal(4, usdt.Count);
        Assert.All(usdt, n => Assert.Equal("TetherUS", n.AssetName));
        // Kept as one clean line.
        Assert.Equal("Bitcoin", Assert.Single(networks, n => n.Asset == "BTC").AssetName);
        // A coin the list gives no name for has none: nothing is made up.
        Assert.Null(Assert.Single(networks, n => n.Asset == "XRP").AssetName);
        // The network's name is the exchange's own wording too.
        Assert.Equal("BNB Smart Chain (BEP20)", usdt.Single(n => n.NetworkId == "bsc").ChainName);
        Assert.Equal("Tron (TRC20)", usdt.Single(n => n.NetworkId == "tron").ChainName);
    }

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        var (client, http) = Create(new FakeHttp().On("/sapi/v1/capital/deposit/address",
            """{"address":"rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh","coin":"XRP","tag":"101764890","url":"https://bithomp.com/explorer/rEb8"}"""));
        var address = await client.GetDepositAddressAsync("XRP", "XRP");
        Assert.Equal("rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh", address.Address);
        Assert.Equal("101764890", address.Memo);
        Assert.Equal("xrp", address.NetworkId);
        var req = Assert.Single(http.Requests);
        Assert.Equal("XRP", req.Query("coin"));
        Assert.Equal("XRP", req.Query("network"));
    }

    [Fact]
    public async Task An_empty_address_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/sapi/v1/capital/deposit/address", """{"address":"","coin":"USDT","tag":"","url":""}"""));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRX"));
    }

    [Fact]
    public async Task Reads_balances()
    {
        var (client, http) = Create(new FakeHttp().On("/sapi/v3/asset/getUserAsset",
            """[{"asset":"USDT","free":"120.5","locked":"0"},{"asset":"ETH","free":"0","locked":"1"},{"asset":"BTC","free":"0.01","locked":"0"}]"""));
        var balances = await client.GetBalancesAsync(["USDT", "ETH"]);
        var only = Assert.Single(balances);
        Assert.Equal(new AssetBalance("USDT", 120.5m), only);
        Assert.Equal(HttpMethod.Post, Assert.Single(http.Requests).Method);
    }

    [Fact]
    public async Task Withdraw_sends_client_id_and_network()
    {
        var (client, http) = Create(new FakeHttp().On("/sapi/v1/capital/withdraw/apply", """{"id":"7213fea8e94b4a5593d507237e5a555b"}"""));
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc"
        });
        Assert.Equal("7213fea8e94b4a5593d507237e5a555b", result.WithdrawalId);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("xp1abc", req.Query("withdrawOrderId"));
        Assert.Equal("150.5", req.Query("amount"));
        Assert.Equal("TRX", req.Query("network"));
        Assert.DoesNotContain("addressTag", req.Uri.Query);
    }

    [Fact]
    public void Credentials_do_not_print_the_secret()
    {
        var c = new ExchangeCredentials("abcdefghij", "topsecret", "pass");
        Assert.DoesNotContain("topsecret", c.ToString());
        Assert.DoesNotContain("pass", c.ToString());
    }

    [Fact]
    public void Custom_address_must_be_https()
    {
        Assert.Throws<ArgumentException>(() => new BinanceClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Binance,
            Credentials = new ExchangeCredentials("k", "s"),
            BaseUri = new Uri("http://example.test")
        }));
    }
}
