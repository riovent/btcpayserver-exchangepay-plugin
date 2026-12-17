using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.CryptoCom;

namespace ExchangePay.Core.Tests;

public class CryptoComClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static ExchangeConnectionOptions Options(Uri? baseUri = null) => new()
    {
        Exchange = ExchangeKind.CryptoCom,
        Credentials = new ExchangeCredentials("key123", "secret456"),
        BaseUri = baseUri
    };

    private static (CryptoComClient, FakeHttp) Create(FakeHttp http) =>
        (new CryptoComClient(http.Client(), Options(), new FixedTime(Now)), http);

    private static string Ok(string method, string result) =>
        $$"""{"id":1,"method":"{{method}}","code":0,"result":{{result}}}""";

    private static JsonElement Body(RecordedRequest request)
    {
        using var doc = JsonDocument.Parse(request.Body);
        return doc.RootElement.Clone();
    }

    private static string Param(RecordedRequest request, string name) =>
        Body(request).GetProperty("params").GetProperty(name).GetString()!;

    private static int PageOf(HttpRequestMessage request)
    {
        using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return int.Parse(doc.RootElement.GetProperty("params").GetProperty("page").GetString()!);
    }

    private const string Deposits = """
        {"deposit_list":[
          {"currency":"XRP","fee":1.0,"create_time":1607063412000,"id":"2220","update_time":1607063460000,"amount":100,
           "address":"2NBqqD5GRJ8wHy1PYyCXTe9ke5226FhavBf?1234567890","status":"1"},
          {"currency":"BTC","fee":0,"create_time":1607063500000,"id":"2221","update_time":1607063600000,"amount":"0.5",
           "address":"3N9afggxTSmJ3H4jaMQuWyEiLBzZdAbK6d","status":"3",
           "txid":"f0ae4202b76eb999c301eccdde44dc639bee42d1fdd5974105286ca3393f6065/2"},
          {"currency":"USDT","fee":"0","create_time":1607063700000,"id":"2222","update_time":1607063800000,"amount":"25.5",
           "address":"0xabc","status":"0"},
          {"currency":"USDT","fee":"0","create_time":1607063900000,"id":"2223","update_time":1607064000000,"amount":"7",
           "address":"0xabc","status":"2"},
          {"currency":"ATOM","fee":"0","create_time":1607064100000,"id":"2224","update_time":1607064200000,"amount":"3",
           "address":"cosmos1xyz?memo=778899","status":"9","network_id":"ATOM"}
        ]}
        """;

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_maps_every_status()
    {
        var (client, http) = Create(new FakeHttp().On("private/get-deposit-history", Ok("private/get-deposit-history", Deposits)));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        Assert.Equal(5, deposits.Length);
        var arrived = deposits[0];
        Assert.Equal("2220", arrived.DepositId);
        Assert.Equal("XRP", arrived.Asset);
        Assert.Equal(100m, arrived.Amount);
        Assert.Equal(1.0m, arrived.Fee);
        Assert.Equal(DepositState.Settled, arrived.State);
        Assert.Equal("1", arrived.RawStatus);
        // The address comes with its tag after a question mark.
        Assert.Equal("2NBqqD5GRJ8wHy1PYyCXTe9ke5226FhavBf", arrived.Address);
        Assert.Equal("1234567890", arrived.Memo);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1607063412000), arrived.Timestamp);
        Assert.False(arrived.IsInternal);
        // The record names no network and none is guessed.
        Assert.Null(arrived.Chain);
        Assert.Null(arrived.NetworkId);
        Assert.Null(arrived.TxId);

        Assert.Equal(DepositState.Pending, deposits[1].State);
        Assert.Equal("f0ae4202b76eb999c301eccdde44dc639bee42d1fdd5974105286ca3393f6065", deposits[1].TxId);
        Assert.Null(deposits[1].Memo);
        Assert.Equal(DepositState.Pending, deposits[2].State);
        Assert.Equal("0", deposits[2].RawStatus);
        Assert.Equal(DepositState.Failed, deposits[3].State);
        // A status nobody documented is not treated as paid, and a network is used when the exchange sends one.
        Assert.Equal(DepositState.Pending, deposits[4].State);
        Assert.Equal("cosmos1xyz", deposits[4].Address);
        Assert.Equal("778899", deposits[4].Memo);
        Assert.Equal("ATOM", deposits[4].Chain);
        Assert.Equal("cosmos", deposits[4].NetworkId);

        var req = Assert.Single(http.Requests);
        var p = Body(req).GetProperty("params");
        Assert.False(p.TryGetProperty("currency", out _));
        Assert.Equal(Now.AddHours(-2).ToUnixTimeMilliseconds().ToString(), p.GetProperty("start_ts").GetString());
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), p.GetProperty("end_ts").GetString());
        Assert.Equal("200", p.GetProperty("page_size").GetString());
        Assert.Equal("0", p.GetProperty("page").GetString());
    }

    [Fact]
    public async Task Private_calls_are_signed_json_posts()
    {
        var (client, http) = Create(new FakeHttp().On("private/get-deposit-history", Ok("private/get-deposit-history", """{"deposit_list":[]}""")));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://api.crypto.com/exchange/v1/private/get-deposit-history", req.Uri.AbsoluteUri);
        var body = Body(req);
        var nonce = Now.ToUnixTimeMilliseconds();
        Assert.Equal("private/get-deposit-history", body.GetProperty("method").GetString());
        Assert.Equal("key123", body.GetProperty("api_key").GetString());
        Assert.Equal(nonce, body.GetProperty("nonce").GetInt64());
        var id = body.GetProperty("id").GetInt64();
        // Every parameter travels as text, and the signature covers the same texts sorted by name.
        var parameters = body.GetProperty("params").EnumerateObject()
            .Select(p => new KeyValuePair<string, string>(p.Name, p.Value.GetString()!)).ToArray();
        Assert.All(body.GetProperty("params").EnumerateObject(), p => Assert.Equal(JsonValueKind.String, p.Value.ValueKind));
        Assert.Equal(
            CryptoComSigner.Sign("secret456", "private/get-deposit-history", id, "key123", parameters, nonce),
            body.GetProperty("sig").GetString());
        Assert.DoesNotContain("secret456", req.Body);
    }

    [Fact]
    public async Task Splits_long_ranges_into_windows_of_90_days()
    {
        var (client, http) = Create(new FakeHttp().On("private/get-deposit-history", Ok("private/get-deposit-history", """{"deposit_list":[]}""")));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-100), To = Now });
        Assert.Equal(2, http.Requests.Count);
        foreach (var r in http.Requests)
        {
            var span = long.Parse(Param(r, "end_ts")) - long.Parse(Param(r, "start_ts"));
            Assert.True(span <= TimeSpan.FromDays(90).TotalMilliseconds);
        }
        Assert.Equal(Param(http.Requests[0], "end_ts"), Param(http.Requests[1], "start_ts"));
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        // A full page whatever page is asked for.
        var full = Ok("private/get-deposit-history", """{"deposit_list":[""" + string.Join(",", Enumerable.Range(0, CryptoComClient.PageSize).Select(i =>
            $$"""{"currency":"USDT","id":"{{i}}","amount":"1","address":"0xabc","create_time":1607063412000,"status":"1"}""")) + "]}");
        var http = new FakeHttp().On(_ => full);
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(CryptoComClient.PageSize);
        Assert.Equal(ExchangeKind.CryptoCom, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task Pages_until_a_short_page()
    {
        var full = Ok("private/get-deposit-history", """{"deposit_list":[""" + string.Join(",", Enumerable.Range(0, CryptoComClient.PageSize).Select(i =>
            $$"""{"currency":"USDT","id":"{{i}}","amount":"1","address":"0xabc","create_time":1607063412000,"status":"1"}""")) + "]}");
        var last = Ok("private/get-deposit-history",
            """{"deposit_list":[{"currency":"USDT","id":"last","amount":"1","address":"0xabc","create_time":1607063412000,"status":"1"}]}""");
        var http = new FakeHttp().On(r => PageOf(r) == 0 ? full : last);
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.Equal(CryptoComClient.PageSize + 1, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("1", Param(http.Requests[1], "page"));
    }

    private const string Accounts = """
        {"this_account":{"uuid":"243d3f39-b193-4eb9-1d60-e98f2fc17707","hierarchy":"MASTER"},
         "master_account":{"uuid":"243d3f39-b193-4eb9-1d60-e98f2fc17707","hierarchy":"MASTER","enabled":true,"tradable":true,
           "margin_access":"DEFAULT","derivatives_access":"DISABLED","create_time":1620962543792,"update_time":1622019525960,
           "two_fa_enabled":true,"kyc_level":"ADVANCED","suspended":false,"terminated":false},
         "sub_account_list":[{"uuid":"4e6d39e9-1e5a-4f0f-b5b6-1d2f6c0e1a11","hierarchy":"SUB_ACCOUNT",
           "master_account_uuid":"243d3f39-b193-4eb9-1d60-e98f2fc17707","label":"Sub Account","enabled":true}]}
        """;

    [Fact]
    public async Task Reads_the_account_id_of_the_master_account()
    {
        var (client, http) = Create(new FakeHttp()
            .On("private/get-deposit-history", Ok("private/get-deposit-history", """{"deposit_list":[]}"""))
            .On("private/get-accounts", Ok("private/get-accounts", Accounts)));
        var account = await client.GetAccountAsync();
        Assert.Equal("243d3f39-b193-4eb9-1d60-e98f2fc17707", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        // Crypto.com has no call that tells what else a key may do.
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.CanTrade);
        Assert.Null(account.Permissions.IpRestricted);
        Assert.Empty(account.Permissions.Notes);
        Assert.Equal("1", Param(http.Requests[0], "page_size"));
    }

    [Fact]
    public async Task A_sub_account_key_reports_its_own_id_and_a_warning()
    {
        var accounts = """
            {"this_account":{"uuid":"4e6d39e9-1e5a-4f0f-b5b6-1d2f6c0e1a11","hierarchy":"SUB_ACCOUNT"},
             "master_account":{"uuid":"243d3f39-b193-4eb9-1d60-e98f2fc17707","hierarchy":"MASTER"},
             "sub_account_list":[]}
            """;
        var (client, _) = Create(new FakeHttp()
            .On("private/get-deposit-history", Ok("private/get-deposit-history", """{"deposit_list":[]}"""))
            .On("private/get-accounts", Ok("private/get-accounts", accounts)));
        var account = await client.GetAccountAsync();
        Assert.Equal("4e6d39e9-1e5a-4f0f-b5b6-1d2f6c0e1a11", account.AccountId);
        Assert.Contains("sub-account", Assert.Single(account.Permissions.Notes));
    }

    [Fact]
    public async Task Account_id_is_optional()
    {
        var (client, _) = Create(new FakeHttp()
            .On("private/get-deposit-history", Ok("private/get-deposit-history", """{"deposit_list":[]}"""))
            .On("private/get-accounts", """{"id":1,"method":"private/get-accounts","code":40101,"message":"UNAUTHORIZED"}""", HttpStatusCode.Unauthorized));
        var account = await client.GetAccountAsync();
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
    }

    [Fact]
    public async Task A_key_that_cannot_read_deposits_is_rejected()
    {
        var (client, _) = Create(new FakeHttp()
            .On("private/", """{"id":1,"method":"private/get-deposit-history","code":40101,"message":"UNAUTHORIZED"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(ex.IsAuthenticationError);
    }

    [Fact]
    public async Task Turns_error_answers_into_exceptions()
    {
        var (client, _) = Create(new FakeHttp()
            .On("private/get-currency-networks", """{"id":1,"method":"private/get-currency-networks","code":40103,"message":"IP_ILLEGAL"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.Equal("40103", ex.Code);
        Assert.Equal("IP_ILLEGAL", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain("secret456", ex.Message);
    }

    [Theory]
    [InlineData("40101", true, false)]
    [InlineData("42901", false, true)]
    [InlineData("40401", false, false)]
    public async Task An_error_code_in_a_successful_answer_is_an_error_too(string code, bool authentication, bool rateLimited)
    {
        var (client, _) = Create(new FakeHttp()
            .On("private/user-balance", $$"""{"id":1,"method":"private/user-balance","code":{{code}},"message":"FAILED"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetBalancesAsync(null));
        Assert.Equal(code, ex.Code);
        Assert.Equal(authentication, ex.IsAuthenticationError);
        Assert.Equal(rateLimited, ex.IsRateLimited);
    }

    private const string Networks = """
        {"update_time":1641151604000,"currency_map":{
          "USDT":{"full_name":"Tether","default_network":"ETH","network_list":[
            {"network_id":"CRONOS","withdrawal_fee":"0.18","withdraw_enabled":true,"min_withdrawal_amount":"0.35","deposit_enabled":true,"confirmation_required":15},
            {"network_id":"ETH","withdrawal_fee":"10.0","withdraw_enabled":true,"min_withdrawal_amount":"20.0","deposit_enabled":true,"confirmation_required":32},
            {"network_id":"SOL","withdrawal_fee":"5.31","withdraw_enabled":false,"min_withdrawal_amount":"10.62","deposit_enabled":false,"confirmation_required":1},
            {"network_id":"ARB","withdrawal_fee":null,"withdraw_enabled":false,"min_withdrawal_amount":null,"deposit_enabled":true,"confirmation_required":120},
            {"network_id":"NEWCHAIN1","withdrawal_fee":"0.1","min_withdrawal_amount":"1","confirmation_required":10}
          ]},
          "CRO":{"full_name":"Cronos","default_network":"CRO","network_list":[
            {"network_id":"CRONOS","withdrawal_fee":"0.2","withdraw_enabled":true,"min_withdrawal_amount":"1","deposit_enabled":true,"confirmation_required":15},
            {"network_id":"CRO","withdrawal_fee":"0.001","withdraw_enabled":true,"min_withdrawal_amount":"0.01","deposit_enabled":true,"confirmation_required":1},
            {"network_id":"ETH","withdrawal_fee":"20","withdraw_enabled":true,"min_withdrawal_amount":"40","deposit_enabled":true,"confirmation_required":32}
          ]},
          "BTC":{"full_name":"Bitcoin","default_network":"BTC","network_list":[
            {"network_id":"LIGHTNING","withdrawal_fee":"0","withdraw_enabled":true,"min_withdrawal_amount":"0.00001","deposit_enabled":true,"confirmation_required":0},
            {"network_id":"BTC","withdrawal_fee":"0.0005","withdraw_enabled":true,"min_withdrawal_amount":"0.001","deposit_enabled":true,"confirmation_required":2}
          ]},
          "USD":{"full_name":"US Dollar","default_network":null,"network_list":[
            {"network_id":"WIRE","withdrawal_fee":"0","withdraw_enabled":true,"min_withdrawal_amount":"100","deposit_enabled":true,"confirmation_required":0}
          ]}
        }}
        """;

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, http) = Create(new FakeHttp().On("private/get-currency-networks", Ok("private/get-currency-networks", Networks)));
        var networks = await client.GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["arbitrum", "cronos", "ethereum", "solana", "x-newchain1"], usdt.Keys.Order());
        Assert.Equal("ETH", usdt["ethereum"].Chain);
        Assert.Equal(10.0m, usdt["ethereum"].WithdrawFee);
        Assert.Equal(20.0m, usdt["ethereum"].WithdrawMin);
        Assert.Equal(32, usdt["ethereum"].Confirmations);
        Assert.True(usdt["ethereum"].DepositEnabled);
        Assert.Equal("CRONOS", usdt["cronos"].Chain);
        Assert.False(usdt["solana"].DepositEnabled);
        Assert.False(usdt["solana"].WithdrawEnabled);
        Assert.True(usdt["arbitrum"].DepositEnabled);
        Assert.False(usdt["arbitrum"].WithdrawEnabled);
        Assert.Null(usdt["arbitrum"].WithdrawFee);
        // A network without the two switches counts as open, and an unknown code keeps a stable id.
        Assert.True(usdt["x-newchain1"].DepositEnabled);
        Assert.Equal("NEWCHAIN1", usdt["x-newchain1"].Chain);
        // The catalogue has neither of these.
        Assert.Null(usdt["ethereum"].MinDeposit);
        Assert.Null(usdt["ethereum"].ContractAddress);
        Assert.Null(usdt["ethereum"].MemoRequired);

        // CRO is the coin's own chain, CRONOS the EVM chain.
        var cro = networks.Where(n => n.Asset == "CRO").ToDictionary(n => n.NetworkId);
        Assert.Equal(["cronos", "cronos-pos", "ethereum"], cro.Keys.Order());
        Assert.Equal("CRO", cro["cronos-pos"].Chain);

        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.DoesNotContain(networks, n => n.Chain == "LIGHTNING");
        Assert.DoesNotContain(networks, n => n.Asset == "USD");

        var req = Assert.Single(http.Requests);
        Assert.Equal(JsonValueKind.Object, Body(req).GetProperty("params").ValueKind);
        Assert.Empty(Body(req).GetProperty("params").EnumerateObject());
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("private/get-currency-networks", Ok("private/get-currency-networks", Networks)));
        var networks = await client.GetAssetNetworksAsync();

        Assert.All(networks.Where(n => n.Asset == "USDT"), n => Assert.Equal("Tether", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "CRO"), n => Assert.Equal("Cronos", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "BTC"), n => Assert.Equal("Bitcoin", n.AssetName));
        Assert.Equal(5, networks.Count(n => n.Asset == "USDT"));

        // An asset the map gives no name for has none.
        var (bare, _) = Create(new FakeHttp().On("private/get-currency-networks", Ok("private/get-currency-networks", """
            {"currency_map":{"SOL":{"default_network":"SOL","network_list":[{"network_id":"SOL","withdrawal_fee":"0.01","withdraw_enabled":true,"deposit_enabled":true}]}}}
            """)));
        Assert.Null(Assert.Single(await bare.GetAssetNetworksAsync()).AssetName);
    }

    private const string Addresses = """
        {"deposit_address_list":[
          {"currency":"USDT","create_time":1686730755000,"id":"3737377","address":"0xNEWER","status":"1","network":"ETH"},
          {"currency":"USDT","create_time":1686000000000,"id":"3737001","address":"0xOLDEST","status":"1","network":"ETH"},
          {"currency":"USDT","create_time":1685000000000,"id":"3736000","address":"0xINACTIVE","status":"0","network":"ETH"},
          {"currency":"USDT","create_time":1686730755000,"id":"3737378","address":"So1anaAddress","status":"1","network":"SOL"}
        ]}
        """;

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        var (client, http) = Create(new FakeHttp().On("private/get-deposit-address", Ok("private/get-deposit-address", Addresses)));
        var address = await client.GetDepositAddressAsync("usdt", "ETH");
        // Of several addresses made by hand the oldest active one is the account's address.
        Assert.Equal("0xOLDEST", address.Address);
        Assert.Null(address.Memo);
        Assert.Equal("USDT", address.Asset);
        Assert.Equal("ETH", address.Chain);
        Assert.Equal("ethereum", address.NetworkId);
        Assert.Equal("USDT", Param(Assert.Single(http.Requests), "currency"));

        Assert.Equal("So1anaAddress", (await client.GetDepositAddressAsync("USDT", "sol")).Address);
    }

    [Fact]
    public async Task The_address_tag_is_returned_as_memo()
    {
        var (client, _) = Create(new FakeHttp().On("private/get-deposit-address", Ok("private/get-deposit-address",
            """{"deposit_address_list":[{"currency":"XRP","create_time":1686730755000,"id":"1","address":"rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh?memo=101764890","status":"1","network":"XRP"}]}""")));
        var address = await client.GetDepositAddressAsync("XRP", "XRP");
        Assert.Equal("rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh", address.Address);
        Assert.Equal("101764890", address.Memo);
        Assert.Equal("xrp", address.NetworkId);
    }

    [Theory]
    [InlineData("3N9afggxTSmJ3H4jaMQuWyEiLBzZdAbK6d", "3N9afggxTSmJ3H4jaMQuWyEiLBzZdAbK6d", null)]
    [InlineData("rEb8?memo=123", "rEb8", "123")]
    [InlineData("rEb8?dt=123", "rEb8", "123")]
    [InlineData("rEb8?123", "rEb8", "123")]
    [InlineData("rEb8?", "rEb8", null)]
    [InlineData("", null, null)]
    public void Splits_the_tag_from_the_address(string raw, string? address, string? memo) =>
        Assert.Equal((address, memo), CryptoComClient.SplitAddress(raw));

    [Fact]
    public async Task A_network_without_an_address_is_an_error()
    {
        // Only an Ethereum address exists; it is not handed out for another network.
        var (client, _) = Create(new FakeHttp().On("private/get-deposit-address", Ok("private/get-deposit-address", Addresses)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "CRONOS"));
        Assert.Contains("wallet page", ex.Message);
        var (empty, _) = Create(new FakeHttp().On("private/get-deposit-address", Ok("private/get-deposit-address", """{"deposit_address_list":[]}""")));
        await Assert.ThrowsAsync<ExchangeApiException>(() => empty.GetDepositAddressAsync("BTC", "BTC"));
    }

    [Fact]
    public async Task Reads_balances_that_can_be_withdrawn()
    {
        var (client, http) = Create(new FakeHttp().On("private/user-balance", Ok("private/user-balance", """
            {"data":[{"total_available_balance":"4721.05","total_cash_balance":"7890.89","instrument_name":"USD","position_balances":[
              {"instrument_name":"USDT","quantity":"150.5","market_value":"150.5","collateral_eligible":"true","haircut":"0.01","collateral_amount":"149","max_withdrawal_balance":"120.5","reserved_qty":"30"},
              {"instrument_name":"CRO","quantity":"500","market_value":"50","max_withdrawal_balance":"0","reserved_qty":"0"},
              {"instrument_name":"BTC","quantity":"0.02","market_value":"1800","reserved_qty":"0.005"},
              {"instrument_name":"ETH","quantity":"1","market_value":"3000","max_withdrawal_balance":"1","reserved_qty":"0"},
              {"instrument_name":"USD","quantity":"20","market_value":"20","max_withdrawal_balance":"20","reserved_qty":"0"}
            ]}]}
            """)));
        var balances = (await client.GetBalancesAsync(["USDT", "BTC", "CRO"])).OrderBy(b => b.Asset).ToArray();
        Assert.Equal([new AssetBalance("BTC", 0.015m), new AssetBalance("USDT", 120.5m)], balances);
        Assert.Equal(HttpMethod.Post, Assert.Single(http.Requests).Method);

        var all = await client.GetBalancesAsync(null);
        Assert.Equal(["BTC", "ETH", "USDT"], all.Select(b => b.Asset).Order());
    }

    [Fact]
    public async Task Withdraw_sends_client_id_and_network()
    {
        var (client, http) = Create(new FakeHttp().On("private/create-withdrawal", Ok("private/create-withdrawal",
            """{"id":2220,"amount":150.5,"fee":1,"symbol":"USDT","address":"0xdest","client_wid":"xp1abc","create_time":1607063412000}""")));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "CRONOS", Address = "0xdest", Amount = 150.5m, ClientId = "xp1abc"
        });
        Assert.Equal("2220", result.WithdrawalId);
        var req = Assert.Single(http.Requests);
        Assert.Equal("https://api.crypto.com/exchange/v1/private/create-withdrawal", req.Uri.AbsoluteUri);
        Assert.Equal("xp1abc", Param(req, "client_wid"));
        Assert.Equal("USDT", Param(req, "currency"));
        Assert.Equal("150.5", Param(req, "amount"));
        Assert.Equal("0xdest", Param(req, "address"));
        Assert.Equal("CRONOS", Param(req, "network_id"));
        Assert.False(Body(req).GetProperty("params").TryGetProperty("address_tag", out _));
    }

    [Fact]
    public async Task Withdraw_sends_the_memo_as_address_tag()
    {
        var (client, http) = Create(new FakeHttp().On("private/create-withdrawal", Ok("private/create-withdrawal", """{"id":2221}""")));
        await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "XRP", Chain = "XRP", Address = "rDest", Memo = "445566", Amount = 25m, ClientId = "xp2"
        });
        Assert.Equal("445566", Param(Assert.Single(http.Requests), "address_tag"));
    }

    [Fact]
    public void Descriptor_describes_the_exchange()
    {
        var d = CryptoComExchange.Descriptor;
        Assert.Equal(ExchangeKind.CryptoCom, d.Kind);
        Assert.Equal("cryptocom", d.Id);
        Assert.False(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.Hint, d.Push);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Null(d.InternalTransferIdLabel);
        Assert.NotEmpty(d.KeyHints);
        Assert.Null(d.Webhook);
        Assert.NotNull(d.CreatePushClient);
        Assert.Equal("cryptocom", d.Tickers!.Id);

        var region = Assert.Single(d.Regions);
        Assert.Equal("global", region.Id);
        Assert.Equal(new Uri("https://api.crypto.com/exchange/v1/"), region.RestBase);
        Assert.Equal(new Uri("wss://stream.crypto.com/exchange/v1/user"), region.WebSocketBase);

        var client = d.CreateClient(new FakeHttp().Client(), Options(), TimeProvider.System);
        Assert.IsType<CryptoComClient>(client);
        Assert.Equal(ExchangeKind.CryptoCom, client.Exchange);
    }

    [Fact]
    public async Task A_custom_address_works_with_or_without_a_trailing_slash()
    {
        foreach (var custom in new[] { "https://uat-api.3ona.co/exchange/v1", "https://uat-api.3ona.co/exchange/v1/" })
        {
            var http = new FakeHttp().On("private/user-balance", Ok("private/user-balance", """{"data":[]}"""));
            var client = new CryptoComClient(http.Client(), Options(new Uri(custom)), new FixedTime(Now));
            await client.GetBalancesAsync(null);
            Assert.Equal("https://uat-api.3ona.co/exchange/v1/private/user-balance", Assert.Single(http.Requests).Uri.AbsoluteUri);
        }
        Assert.Throws<ArgumentException>(() => new CryptoComClient(new FakeHttp().Client(), Options(new Uri("http://example.test"))));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"deposit_list":null}""")]
    [InlineData("""{"deposit_list":{}}""")]
    [InlineData("""{"deposit_list":"none"}""")]
    [InlineData("""{"data":[]}""")]
    [InlineData("null")]
    public async Task A_deposit_history_without_its_list_is_an_error_and_no_empty_history(string result)
    {
        // "No deposits" is what a missed payment looks like, so only a list may say it.
        var (client, _) = Create(new FakeHttp().On("private/get-deposit-history", Ok("private/get-deposit-history", result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("no list of deposits", ex.ExchangeMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>ok</html>")]
    [InlineData("""{"id":1,"method":"private/get-deposit-history","code":0}""")]
    [InlineData("""{"id":1,"method":"private/get-deposit-history"}""")]
    [InlineData("[]")]
    public async Task A_deposit_history_answer_that_cannot_be_read_is_an_error(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("private/get-deposit-history", answer));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
    }

    [Theory]
    [InlineData("\"2220\"")]
    [InlineData("null")]
    [InlineData("[]")]
    // Without its id, and with an amount that is no number.
    [InlineData("""{"currency":"USDT","amount":"1","address":"0xabc","status":"1"}""")]
    [InlineData("""{"id":"","currency":"USDT","amount":"1","address":"0xabc","status":"1"}""")]
    [InlineData("""{"id":"2220","currency":"USDT","amount":"one","address":"0xabc","status":"1"}""")]
    [InlineData("""{"id":"2220","currency":"USDT","amount":"1e999","address":"0xabc","status":"1"}""")]
    public async Task A_deposit_that_cannot_be_read_is_an_error_and_is_not_left_out(string entry)
    {
        var (client, _) = Create(new FakeHttp().On("private/get-deposit-history", Ok("private/get-deposit-history",
            $$"""{"deposit_list":[{"currency":"USDT","id":"2219","amount":"1","address":"0xabc","create_time":1607063412000,"status":"1"},{{entry}}]}""")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("cannot be read", ex.ExchangeMessage);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":["BTC"]}""")]
    [InlineData("null")]
    public async Task A_balance_answer_without_its_list_is_an_error_and_no_empty_account(string result)
    {
        var (client, _) = Create(new FakeHttp().On("private/user-balance", Ok("private/user-balance", result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetBalancesAsync(null));
        Assert.Contains("no balances", ex.ExchangeMessage);
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTradingBalancesAsync(null));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"currency_map":null}""")]
    [InlineData("""{"currency_map":[]}""")]
    [InlineData("null")]
    public async Task A_catalogue_answer_without_its_map_is_an_error_and_no_empty_catalogue(string result)
    {
        var (client, _) = Create(new FakeHttp().On("private/get-currency-networks", Ok("private/get-currency-networks", result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.Contains("no list of currencies", ex.ExchangeMessage);
    }

    [Theory]
    [InlineData("key\n123")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("k\u00e9y 123")]
    public async Task The_key_travels_in_the_body_so_no_character_of_it_can_break_a_header(string key)
    {
        var http = new FakeHttp().On("private/user-balance", Ok("private/user-balance", """{"data":[]}"""));
        var client = new CryptoComClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.CryptoCom,
            Credentials = new ExchangeCredentials(key, "secret456")
        }, new FixedTime(Now));
        await client.GetBalancesAsync(null);

        var req = Assert.Single(http.Requests);
        Assert.Equal(key, Body(req).GetProperty("api_key").GetString());
        Assert.DoesNotContain(req.Headers, h => h.Value.Contains("123", StringComparison.Ordinal) || h.Value.Contains("Injected", StringComparison.Ordinal));
    }
}
