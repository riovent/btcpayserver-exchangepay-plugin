using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

public class WhiteBitClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string HistoryPath = "/api/v4/main-account/history";

    private static (WhiteBitClient, FakeHttp) Create(FakeHttp http, string? region = null, TimeProvider? time = null) =>
        (new WhiteBitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit,
            Credentials = new ExchangeCredentials("key123", Secret),
            Region = region
        }, time ?? new FixedTime(Now)), http);

    private static long Seconds(DateTimeOffset t) => t.ToUnixTimeSeconds();

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>Checks the three headers against the body and returns the body.</summary>
    private static JsonElement AssertSigned(RecordedRequest req, string path)
    {
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(path, req.Uri.PathAndQuery);
        Assert.Equal("key123", req.Headers["X-TXC-APIKEY"]);
        // The payload is the body as sent, and the signature covers the base64 text.
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(req.Body));
        Assert.Equal(payload, req.Headers["X-TXC-PAYLOAD"]);
        var expected = Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(payload)));
        Assert.Equal(expected, req.Headers["X-TXC-SIGNATURE"]);
        // WhiteBIT refuses a body with white space in it.
        Assert.DoesNotContain(' ', req.Body);
        Assert.DoesNotContain('\n', req.Body);
        var body = Json(req.Body);
        Assert.Equal(path, body.GetProperty("request").GetString());
        Assert.Equal(JsonValueKind.Number, body.GetProperty("nonce").ValueKind);
        Assert.True(body.GetProperty("nonceWindow").GetBoolean());
        return body;
    }

    private static string Body(HttpRequestMessage request) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.GetValues("X-TXC-PAYLOAD").Single()));

    private static string Page(IEnumerable<string> records, int total = 300) =>
        $$"""{"limit":100,"offset":0,"records":[{{string.Join(",", records)}}],"total":{{total}}}""";

    private static string Row(string id, DateTimeOffset created, string ticker = "USDT", string? network = "TRC20", int status = 3, string amount = "1", int method = 1) =>
        $$$"""{"address":"TXabc","unique_id":null,"createdAt":{{{Seconds(created)}}},"currency":"Tether US","ticker":"{{{ticker}}}","method":{{{method}}},"amount":"{{{amount}}}","description":"","memo":"","fee":"0","status":{{{status}}},"network":{{{(network is null ? "null" : $"\"{network}\"")}}},"transactionHash":"hash{{{id}}}","transaction_id":"{{{id}}}","confirmations":{"actual":20,"required":20}}""";

    // The record of WhiteBIT's docs.
    private const string SampleRecord = """
        {
          "address": "3ApEASLcrQtZpg1TsssFgYF5V5YQJAKvuE",
          "unique_id": null,
          "createdAt": 1593437922,
          "currency": "Bitcoin",
          "ticker": "BTC",
          "method": 1,
          "amount": "0.0006",
          "description": "",
          "memo": "",
          "fee": "0",
          "status": 15,
          "network": null,
          "transactionHash": "a275a514013e4e0f927fd0d1bed215e7f6f2c4c6ce762836fe135ec22529d886",
          "transaction_id": "5e112b38-9652-11ed-a1eb-0242ac120002",
          "details": { "partial": { "requestAmount": "50000", "processedAmount": "39000", "processedFee": "273", "normalizeTransaction": "" } },
          "confirmations": { "actual": 1, "required": 2 }
        }
        """;

    [Fact]
    public async Task Checks_the_key_with_a_signed_request()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, """{"limit":1,"offset":0,"records":[],"total":0}""", HttpStatusCode.Created));
        var account = await client.GetAccountAsync();

        // WhiteBIT has no call that names the account or lists what the key may do.
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.Null(account.Permissions.CanTrade);
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.IpRestricted);

        var req = Assert.Single(http.Requests);
        Assert.Equal("whitebit.com", req.Uri.Host);
        var body = AssertSigned(req, HistoryPath);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), body.GetProperty("nonce").GetInt64());
        Assert.Equal(1, body.GetProperty("transactionMethod").GetInt32());
        Assert.Equal(1, body.GetProperty("limit").GetInt32());
    }

    [Fact]
    public void The_body_starts_with_the_path_and_the_nonce()
    {
        Assert.Equal(
            """{"request":"/api/v4/main-account/balance","nonce":1594297865000,"nonceWindow":true}""",
            WhiteBitClient.BuildBody("/api/v4/main-account/balance", 1594297865000, null));
        Assert.Equal(
            """{"request":"/api/v4/main-account/address","nonce":7,"nonceWindow":true,"ticker":"BTC","network":"BTC"}""",
            WhiteBitClient.BuildBody("/api/v4/main-account/address", 7, w =>
            {
                w.WriteString("ticker", "BTC");
                w.WriteString("network", "BTC");
            }));
    }

    [Fact]
    public async Task A_nonce_is_the_time_and_never_repeats()
    {
        var time = new FixedTime(Now);
        var (client, http) = Create(new FakeHttp().On(HistoryPath, """{"limit":1,"offset":0,"records":[],"total":0}"""), time: time);
        await client.GetAccountAsync();
        await client.GetAccountAsync();
        time.Now = Now.AddSeconds(3);
        await client.GetAccountAsync();
        // A clock that was set back is followed, or every later request would be outside WhiteBIT's window.
        time.Now = Now.AddMinutes(-10);
        await client.GetAccountAsync();

        var nonces = http.Requests.Select(r => Json(r.Body).GetProperty("nonce").GetInt64()).ToArray();
        var ms = Now.ToUnixTimeMilliseconds();
        Assert.Equal([ms, ms + 1, ms + 3000, ms - 600_000], nonces);
    }

    private const string Assets = """
        {
          "BTC": {"name":"Bitcoin","unified_cryptoasset_id":1,"can_withdraw":true,"can_deposit":true,"min_withdraw":"0.001","max_withdraw":"2","maker_fee":"0.1","taker_fee":"0.1","min_deposit":"0.0001","max_deposit":"0","currency_precision":8,"is_memo":false,"memo":{"deposit":false,"withdraw":false},
            "networks":{"deposits":["BTC","LIGHTNING"],"withdraws":["BTC","LIGHTNING"],"default":"BTC"},
            "limits":{"deposit":{"BTC":{"min":"0.0002"},"LIGHTNING":{"min":"0.000001"}},"withdraw":{"BTC":{"min":"0.001","max":"2"}}},
            "confirmations":{"BTC":2,"LIGHTNING":0},"confirmations_for_trading":{"BTC":1,"LIGHTNING":0}},
          "USDT": {
            "name": "Tether US",
            "unified_cryptoasset_id": 825,
            "can_withdraw": true,
            "can_deposit": true,
            "min_withdraw": "5",
            "max_withdraw": "0",
            "maker_fee": "0.1",
            "taker_fee": "0.1",
            "min_deposit": "0",
            "max_deposit": "0",
            "currency_precision": 6,
            "is_memo": false,
            "memo": { "deposit": false, "withdraw": false },
            "networks": {
              "deposits": ["ERC20", "TRC20", "OMNI", "BEP20"],
              "withdraws": ["ERC20", "TRC20", "OMNI", "BEP20"],
              "default": "ERC20"
            },
            "limits": {
              "deposit": { "ERC20": { "min": "5", "max": "1000" }, "TRC20": { "min": "5" } },
              "withdraw": { "ERC20": { "min": "10", "max": "1000" }, "TRC20": { "min": "10" } }
            },
            "confirmations": { "ERC20": 20, "TRC20": 20 },
            "confirmations_for_trading": { "ERC20": 6, "TRC20": 6 }
          },
          "XLM": {"name":"Stellar","can_withdraw":true,"can_deposit":true,"min_withdraw":"2","max_withdraw":"0","min_deposit":"1","max_deposit":"0","currency_precision":7,"is_memo":true,"memo":{"deposit":true,"withdraw":true},
            "networks":{"deposits":["XLM"],"withdraws":["XLM"],"default":"XLM"},
            "limits":{"deposit":{"XLM":{"min":"1"}},"withdraw":{"XLM":{"min":"2"}}},
            "confirmations":{"XLM":1}},
          "eth": {"name":"Ethereum","can_withdraw":true,"can_deposit":true,"min_withdraw":"0.01","max_withdraw":"0","min_deposit":"0.001","max_deposit":"0","currency_precision":8,"is_memo":false,"memo":{"deposit":false,"withdraw":false},
            "networks":{"deposits":["ERC20","ARBITRUM","ZKSYNC"],"withdraws":["ERC20","ARBITRUM"],"default":"ERC20"},
            "limits":{"deposit":{"ERC20":{"min":"0.001"}},"withdraw":{"ERC20":{"min":"0.01"}}},
            "confirmations":{"ERC20":64,"ARBITRUM":1075,"ZKSYNC":100,"BASE":400},"confirmations_for_trading":{"ERC20":6,"ARBITRUM":100,"ZKSYNC":30,"BASE":30}},
          "EUR": {"name":"Euro","can_withdraw":true,"can_deposit":true,"min_withdraw":"10","max_withdraw":"0","min_deposit":"10","max_deposit":"0","currency_precision":2,"is_memo":false,
            "networks":{"deposits":["EUR"],"withdraws":["EUR"],"default":"EUR"},
            "providers":{"deposits":["ADVCASH"],"withdraws":["ADVCASH"]}},
          "EUR_ADVCASH": {"name":"EUR Advcash","can_withdraw":true,"can_deposit":true,"min_withdraw":"10","max_withdraw":"0","min_deposit":"10","max_deposit":"0","currency_precision":2,"is_memo":false}
        }
        """;

    private const string Fees = """
        {
          "BTC": {"ticker":"BTC","name":"Bitcoin","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
            "deposit":{"min_amount":"0.0005","max_amount":"0","fixed":"0","flex":null},
            "withdraw":{"min_amount":"0.0003","max_amount":"0","fixed":"0.0002","flex":null}},
          "USDT (TRC20)": {"ticker":"USDT","name":"Tether US","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
            "deposit":{"min_amount":"5","max_amount":"0","fixed":"0","flex":null},
            "withdraw":{"min_amount":"10","max_amount":"0","fixed":"1","flex":null}},
          "USDT (ERC20)": {"ticker":"USDT","name":"Tether US","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
            "deposit":{"min_amount":"5","max_amount":"0","fixed":"0","flex":null},
            "withdraw":{"min_amount":"10","max_amount":"0","fixed":"2","flex":{"percent":"0.1","min_fee":"2","max_fee":"50"}}},
          "USDT": {"ticker":"USDT","name":"Tether US","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
            "withdraw":{"min_amount":"7","max_amount":"0","fixed":"9","flex":null}},
          "XLM": {"ticker":"XLM","name":"Stellar","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":false,"is_api_depositable":true,
            "withdraw":{"min_amount":"2","max_amount":"0","fixed":"0.01","flex":null}}
        }
        """;

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_the_network_s_own_figure_before_the_asset_s()
    {
        var (documented, _) = Create(new FakeHttp().On("/api/v4/public/assets", Assets).On("/api/v4/public/fee", Fees));
        var networks = (await documented.GetAssetNetworksAsync()).ToDictionary(n => $"{n.Asset}/{n.Chain}");

        Assert.Equal(2m, networks["BTC/BTC"].WithdrawMax);
        Assert.Equal(1000m, networks["USDT/ERC20"].WithdrawMax);
        // No figure of its own, and zero everywhere else: no limit.
        Assert.Null(networks["USDT/TRC20"].WithdrawMax);
        Assert.Null(networks["XLM/XLM"].WithdrawMax);
        Assert.Null(networks["ETH/ARBITRUM"].WithdrawMax);

        const string assets = """
            {
              "LTC": {"name":"Litecoin","can_withdraw":true,"can_deposit":true,"min_withdraw":"0.01","max_withdraw":"40","min_deposit":"0.001","max_deposit":"0","currency_precision":8,
                "is_memo":false,"memo":{"deposit":false,"withdraw":false},"networks":{"deposits":["LTC"],"withdraws":["LTC"],"default":"LTC"},"confirmations":{"LTC":6}},
              "DOGE": {"name":"Dogecoin","can_withdraw":true,"can_deposit":true,"min_withdraw":"5","max_withdraw":"900000","min_deposit":"1","max_deposit":"0","currency_precision":8,
                "is_memo":false,"memo":{"deposit":false,"withdraw":false},"networks":{"deposits":["DOGE"],"withdraws":["DOGE"],"default":"DOGE"},"confirmations":{"DOGE":20}},
              "DASH": {"name":"Dash","can_withdraw":true,"can_deposit":true,"min_withdraw":"0.01","max_withdraw":"300","min_deposit":"0.001","max_deposit":"0","currency_precision":8,
                "is_memo":false,"memo":{"deposit":false,"withdraw":false},"networks":{"deposits":["DASH"],"withdraws":["DASH"],"default":"DASH"},
                "limits":{"deposit":{"DASH":{"min":"0.001"}},"withdraw":{"DASH":{"min":"0.01","max":"75"}}},"confirmations":{"DASH":6}}
            }
            """;
        const string fees = """
            {
              "DOGE": {"ticker":"DOGE","name":"Dogecoin","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
                "withdraw":{"min_amount":"5","max_amount":"250000","fixed":"2","flex":null}},
              "DASH": {"ticker":"DASH","name":"Dash","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":true,"is_api_depositable":true,
                "withdraw":{"min_amount":"0.01","max_amount":"150","fixed":"0.002","flex":null}}
            }
            """;
        var (client, _) = Create(new FakeHttp().On("/api/v4/public/assets", assets).On("/api/v4/public/fee", fees));
        var read = (await client.GetAssetNetworksAsync()).ToDictionary(n => n.Asset);

        // Only the asset names a figure.
        Assert.Equal(40m, read["LTC"].WithdrawMax);
        // The fee list names one too, and it is the nearer one.
        Assert.Equal(250000m, read["DOGE"].WithdrawMax);
        // The network's own figure comes before both.
        Assert.Equal(75m, read["DASH"].WithdrawMax);
    }

    [Fact]
    public async Task Lists_every_crypto_asset_and_network()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/public/assets", Assets).On("/api/v4/public/fee", Fees));
        var networks = await client.GetAssetNetworksAsync();

        // Lightning, the fiat currency and its payment method are left out.
        Assert.Equal(
        [
            "BTC/BTC/bitcoin",
            "USDT/ERC20/ethereum", "USDT/TRC20/tron", "USDT/OMNI/x-omni", "USDT/BEP20/bsc",
            "XLM/XLM/stellar",
            "ETH/ERC20/ethereum", "ETH/ARBITRUM/arbitrum", "ETH/ZKSYNC/x-zksync", "ETH/BASE/base"
        ], networks.Select(n => $"{n.Asset}/{n.Chain}/{n.NetworkId}"));

        var btc = networks[0];
        Assert.True(btc.DepositEnabled);
        Assert.True(btc.WithdrawEnabled);
        Assert.Equal(0.0002m, btc.MinDeposit);
        // Credited after the count "for trading"; the higher count only unlocks the withdrawal.
        Assert.Equal(1, btc.Confirmations);
        Assert.Equal(0.0002m, btc.WithdrawFee);
        Assert.Equal(0.001m, btc.WithdrawMin);
        Assert.Equal(8, btc.WithdrawPrecision);
        Assert.False(btc.MemoRequired);
        Assert.Null(btc.ContractAddress);

        var erc20 = networks[1];
        Assert.Equal(5m, erc20.MinDeposit);
        Assert.Equal(6, erc20.Confirmations);
        Assert.Equal(10m, erc20.WithdrawMin);
        // A percentage fee is not a flat fee.
        Assert.Null(erc20.WithdrawFee);
        // The memo flag is per asset, which says nothing about one network of several.
        Assert.Null(erc20.MemoRequired);

        var trc20 = networks[2];
        Assert.Equal(1m, trc20.WithdrawFee);
        Assert.Equal(6, trc20.WithdrawPrecision);

        var omni = networks[3];
        Assert.True(omni.DepositEnabled);
        Assert.Null(omni.MinDeposit);
        Assert.Null(omni.Confirmations);
        // The asset-wide minimum, and no fee: the entry without a network cannot be told to belong to this one.
        Assert.Equal(5m, omni.WithdrawMin);
        Assert.Null(omni.WithdrawFee);

        var xlm = networks[5];
        Assert.True(xlm.MemoRequired);
        Assert.Equal(1, xlm.Confirmations);
        Assert.True(xlm.DepositEnabled);
        // Withdrawals of this asset are closed to the API.
        Assert.False(xlm.WithdrawEnabled);
        Assert.Equal(0.01m, xlm.WithdrawFee);

        Assert.True(networks[8].DepositEnabled);
        Assert.False(networks[8].WithdrawEnabled);
        // Known to WhiteBIT but switched off in both directions.
        Assert.False(networks[9].DepositEnabled);
        Assert.False(networks[9].WithdrawEnabled);
        Assert.Equal(30, networks[9].Confirmations);

        Assert.Equal(["/api/v4/public/assets", "/api/v4/public/fee"], http.Requests.Select(r => r.Uri.PathAndQuery));
        Assert.All(http.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.False(r.Headers.ContainsKey("X-TXC-APIKEY"));
            Assert.False(r.Headers.ContainsKey("X-TXC-SIGNATURE"));
        });
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/public/assets", Assets).On("/api/v4/public/fee", Fees));
        var networks = await client.GetAssetNetworksAsync();

        Assert.All(networks.Where(n => n.Asset == "USDT"), n => Assert.Equal("Tether US", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "ETH"), n => Assert.Equal("Ethereum", n.AssetName));
        Assert.Equal("Bitcoin", Assert.Single(networks, n => n.Asset == "BTC").AssetName);
        Assert.Equal("Stellar", Assert.Single(networks, n => n.Asset == "XLM").AssetName);
        Assert.Equal(4, networks.Count(n => n.Asset == "USDT"));
    }

    [Fact]
    public void An_asset_closed_to_the_api_is_listed_as_closed()
    {
        var assets = Json("""
            {"DOGE":{"name":"Dogecoin","can_withdraw":true,"can_deposit":true,"min_withdraw":"10","min_deposit":"1","currency_precision":8,"is_memo":false,
              "networks":{"deposits":["DOGE"],"withdraws":["DOGE"],"default":"DOGE"},"confirmations":{"DOGE":40}}}
            """);
        var fees = Json("""
            {"DOGE":{"ticker":"DOGE","name":"Dogecoin","providers":[],"is_depositable":true,"is_withdrawal":true,"is_api_withdrawal":false,"is_api_depositable":false,
              "withdraw":{"min_amount":"12","max_amount":"0","fixed":"4","flex":null}}}
            """);
        var chains = WhiteBitExchange.Descriptor.Chains;

        var open = Assert.Single(WhiteBitClient.ParseAssetNetworks(assets, null, chains));
        Assert.True(open.DepositEnabled);
        Assert.True(open.WithdrawEnabled);
        Assert.Equal("dogecoin", open.NetworkId);
        Assert.Equal(40, open.Confirmations);
        Assert.Equal(10m, open.WithdrawMin);

        var closed = Assert.Single(WhiteBitClient.ParseAssetNetworks(assets, fees, chains));
        Assert.False(closed.DepositEnabled);
        Assert.False(closed.WithdrawEnabled);
        Assert.Equal(4m, closed.WithdrawFee);
        // No limit per network: the fee list's minimum comes before the asset-wide one.
        Assert.Equal(12m, closed.WithdrawMin);
    }

    [Fact]
    public async Task Lists_networks_without_the_fee_list()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v4/public/assets", Assets)
            .On("/api/v4/public/fee", """{"success":false,"message":"Service unavailable","params":[]}""", HttpStatusCode.ServiceUnavailable));
        var networks = await client.GetAssetNetworksAsync();

        Assert.Equal(10, networks.Count);
        Assert.All(networks, n => Assert.Null(n.WithdrawFee));
        Assert.True(networks.Single(n => n.Asset == "XLM").WithdrawEnabled);
    }

    [Fact]
    public async Task A_failure_in_a_successful_answer_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/public/assets", """{"success":false,"message":"ERROR MESSAGE","params":[]}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());

        Assert.Equal(ExchangeKind.WhiteBit, ex.Exchange);
        Assert.Equal("ERROR MESSAGE", ex.ExchangeMessage);
    }

    [Theory]
    [InlineData("USDT", "TRC20", "tron")]
    [InlineData("USDT", "ERC20", "ethereum")]
    [InlineData("BNB", "BEP20", "bsc")]
    [InlineData("ETH", "ARBITRUM", "arbitrum")]
    [InlineData("ETH", "OPTIMISM", "optimism")]
    [InlineData("ETH", "BASE", "base")]
    [InlineData("ETH", "SCROLL", "scroll")]
    [InlineData("ETH", "STARKNET", "starknet")]
    [InlineData("BTC", "BTC", "bitcoin")]
    [InlineData("BTC", "LIGHTNING", "lightning")]
    [InlineData("DOGE", "DOGE", "dogecoin")]
    [InlineData("LTC", "LTC", "litecoin")]
    [InlineData("XRP", "xrp", "xrp")]
    [InlineData("ETH", "ZKSYNC", "x-zksync")]
    public void Maps_network_codes_to_networks(string asset, string code, string expected) =>
        Assert.Equal(expected, WhiteBitExchange.Descriptor.Chains.Resolve(asset, code));

    [Fact]
    public async Task Reads_or_creates_the_deposit_address()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/address", """
            {"account":{"address":"GDTSOI56XNVAKJNJBLJGRNZIVOCIZJRBIDKTWSCYEYNFAZEMBLN75RMN","memo":"48565488244493"},"required":{"fixedFee":"0","flexFee":{"maxFee":"0","minFee":"0","percent":"0"},"maxAmount":"0","minAmount":"1"}}
            """, HttpStatusCode.Created));
        var address = await client.GetDepositAddressAsync("xlm", "XLM");

        Assert.Equal("XLM", address.Asset);
        Assert.Equal("XLM", address.Chain);
        Assert.Equal("stellar", address.NetworkId);
        Assert.Equal("GDTSOI56XNVAKJNJBLJGRNZIVOCIZJRBIDKTWSCYEYNFAZEMBLN75RMN", address.Address);
        Assert.Equal("48565488244493", address.Memo);

        var body = AssertSigned(Assert.Single(http.Requests), "/api/v4/main-account/address");
        Assert.Equal("XLM", body.GetProperty("ticker").GetString());
        Assert.Equal("XLM", body.GetProperty("network").GetString());
    }

    [Fact]
    public async Task An_address_without_a_memo_has_none()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/address",
            """{"account":{"address":"TXabc","memo":""},"required":{"fixedFee":"0","maxAmount":"0","minAmount":"5"}}"""));
        var address = await client.GetDepositAddressAsync("USDT", "TRC20");

        Assert.Equal("TXabc", address.Address);
        Assert.Null(address.Memo);
        Assert.Equal("tron", address.NetworkId);
        Assert.Equal("TRC20", Json(http.Requests[0].Body).GetProperty("network").GetString());
    }

    [Fact]
    public async Task An_answer_without_an_address_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/main-account/address", """{"account":{"address":""},"required":{}}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRC20"));
        Assert.Contains("no deposit address", ex.ExchangeMessage);
    }

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_signs_it()
    {
        var records = new[]
        {
            Row("id-6", Now.AddMinutes(-5), status: 15),
            Row("id-5", Now.AddMinutes(-10), ticker: "btc", network: null, status: 7, amount: "0.25"),
            Row("id-4", Now.AddMinutes(-20), ticker: "USDC", network: "ERC20", status: 27),
            // A withdrawal, should the method filter ever be ignored.
            Row("id-3", Now.AddMinutes(-30), method: 2),
            Row("id-2", Now.AddMinutes(-40), amount: "10.27"),
            Row("id-1", Now.AddHours(-3))
        };
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Page(records, total: 6), HttpStatusCode.Created));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        // The withdrawal and the record older than the range are dropped.
        Assert.Equal(["id-2", "id-4", "id-5", "id-6"], deposits.Select(d => d.DepositId));

        var settled = deposits[0];
        Assert.Equal("USDT", settled.Asset);
        Assert.Equal("TRC20", settled.Chain);
        Assert.Equal("tron", settled.NetworkId);
        Assert.Equal(10.27m, settled.Amount);
        Assert.Null(settled.Fee);
        Assert.Equal(DepositState.Settled, settled.State);
        Assert.Equal("3", settled.RawStatus);
        Assert.False(settled.IsInternal);
        Assert.Equal("hashid-2", settled.TxId);
        Assert.Equal("TXabc", settled.Address);
        Assert.Null(settled.Memo);
        Assert.Equal(Now.AddMinutes(-40), settled.Timestamp);

        Assert.Equal(DepositState.Held, deposits[1].State);
        Assert.Equal("USDC", deposits[1].Asset);
        Assert.Equal("ethereum", deposits[1].NetworkId);
        // An asset with one network: the record does not name it, and it is not filled in.
        Assert.Equal("BTC", deposits[2].Asset);
        Assert.Null(deposits[2].Chain);
        Assert.Null(deposits[2].NetworkId);
        Assert.Equal(DepositState.Settled, deposits[2].State);
        Assert.Equal(DepositState.Pending, deposits[3].State);

        var body = AssertSigned(Assert.Single(http.Requests), HistoryPath);
        Assert.Equal(1, body.GetProperty("transactionMethod").GetInt32());
        Assert.Equal(WhiteBitClient.PageSize, body.GetProperty("limit").GetInt32());
        Assert.Equal(0, body.GetProperty("offset").GetInt32());
        Assert.False(body.TryGetProperty("ticker", out _));
    }

    [Fact]
    public void Reads_the_sample_record_of_the_docs()
    {
        var record = WhiteBitClient.ParseDeposit(Json(SampleRecord), WhiteBitExchange.Descriptor.Chains);

        Assert.Equal("5e112b38-9652-11ed-a1eb-0242ac120002", record.DepositId);
        Assert.Equal("BTC", record.Asset);
        Assert.Null(record.Chain);
        Assert.Null(record.NetworkId);
        Assert.Equal(0.0006m, record.Amount);
        Assert.Null(record.Fee);
        Assert.Equal(DepositState.Pending, record.State);
        Assert.Equal("15", record.RawStatus);
        Assert.False(record.IsInternal);
        Assert.Equal("a275a514013e4e0f927fd0d1bed215e7f6f2c4c6ce762836fe135ec22529d886", record.TxId);
        Assert.Equal("3ApEASLcrQtZpg1TsssFgYF5V5YQJAKvuE", record.Address);
        Assert.Null(record.Memo);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1593437922), record.Timestamp);
    }

    [Theory]
    [InlineData(3, DepositState.Settled)]
    [InlineData(7, DepositState.Settled)]
    [InlineData(29, DepositState.Processing)]
    [InlineData(4, DepositState.Failed)]
    [InlineData(9, DepositState.Failed)]
    [InlineData(5, DepositState.Held)]
    [InlineData(21, DepositState.Held)]
    [InlineData(27, DepositState.Held)]
    [InlineData(15, DepositState.Pending)]
    [InlineData(23, DepositState.Pending)]
    [InlineData(22, DepositState.Pending)]
    [InlineData(26, DepositState.Pending)]
    [InlineData(28, DepositState.Pending)]
    [InlineData(99, DepositState.Pending)]
    public void Maps_every_deposit_status(int status, DepositState expected)
    {
        Assert.Equal(expected, WhiteBitClient.MapStatus(status));
        var record = WhiteBitClient.ParseDeposit(Json(Row("x", Now, status: status)), WhiteBitExchange.Descriptor.Chains);
        Assert.Equal(expected, record.State);
        Assert.Equal(status.ToString(), record.RawStatus);
    }

    [Fact]
    public void A_record_without_an_id_gets_one_that_survives_a_status_change()
    {
        string Record(int status, string amount) =>
            $$$"""{"address":"TXabc","createdAt":1797076500,"ticker":"USDT","method":1,"amount":"{{{amount}}}","memo":"","fee":"0","status":{{{status}}},"network":"TRC20","transactionHash":"0xhash","confirmations":{"actual":1,"required":20}}""";
        var chains = WhiteBitExchange.Descriptor.Chains;
        var pending = WhiteBitClient.ParseDeposit(Json(Record(15, "25")), chains);
        var settled = WhiteBitClient.ParseDeposit(Json(Record(3, "25")), chains);
        var other = WhiteBitClient.ParseDeposit(Json(Record(3, "26")), chains);

        Assert.Equal(pending.DepositId, settled.DepositId);
        Assert.NotEqual(pending.DepositId, other.DepositId);
        Assert.Contains("0xhash", pending.DepositId);
    }

    [Fact]
    public void Reads_a_fee_a_memo_and_a_time_in_milliseconds()
    {
        var record = WhiteBitClient.ParseDeposit(Json("""
            {"address":"rEb8","createdAt":"1797076500000","ticker":"XRP","method":1,"amount":"100","memo":"101764890","fee":"0.5","status":3,"network":null,"transactionHash":"AB12","transaction_id":"t-1"}
            """), WhiteBitExchange.Descriptor.Chains);

        Assert.Equal(0.5m, record.Fee);
        Assert.Equal("101764890", record.Memo);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797076500), record.Timestamp);
    }

    [Fact]
    public async Task Pages_with_offset_until_a_page_reaches_back_past_the_range()
    {
        // 250 deposits, one a minute, newest first. The range covers the newest 150.
        string[] PageAt(int offset) => Enumerable.Range(offset, 100).Where(i => i < 250)
            .Select(i => Row($"id-{i}", Now.AddMinutes(-i))).ToArray();
        var http = new FakeHttp().On(r =>
        {
            var offset = Json(Body(r)).GetProperty("offset").GetInt32();
            return Page(PageAt(offset), total: 250);
        });
        var (client, _) = Create(http);

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddMinutes(-149), To = Now });

        Assert.Equal(150, deposits.Count);
        Assert.Equal([0, 100], http.Requests.Select(r => Json(r.Body).GetProperty("offset").GetInt32()));
        Assert.All(http.Requests, r => AssertSigned(r, HistoryPath));
    }

    [Fact]
    public async Task Stops_after_a_short_page()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Page([Row("a", Now.AddMinutes(-1)), Row("b", Now.AddMinutes(-2))])));
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(2, deposits.Count);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Stops_when_the_total_is_reached()
    {
        var records = Enumerable.Range(0, 100).Select(i => Row($"id-{i}", Now.AddSeconds(-i))).ToArray();
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Page(records, total: 100)));
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(100, deposits.Count);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_deposit_that_arrives_between_two_pages_is_not_counted_twice()
    {
        // Between the two requests a new deposit pushed every row down by one: row 99 is listed again.
        var first = Enumerable.Range(0, 100).Select(i => Row($"id-{i}", Now.AddMinutes(-i - 1))).ToArray();
        var second = Enumerable.Range(99, 20).Select(i => Row($"id-{i}", Now.AddMinutes(-i - 1))).ToArray();
        var http = new FakeHttp().On(r =>
            Json(Body(r)).GetProperty("offset").GetInt32() == 0 ? Page(first, total: 119) : Page(second, total: 120));
        var (client, _) = Create(http);

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-1), To = Now });

        Assert.Equal(119, deposits.Count);
        Assert.Equal(119, deposits.Select(d => d.DepositId).Distinct().Count());
    }

    [Fact]
    public async Task The_range_is_compared_in_whole_seconds_and_includes_both_ends()
    {
        var from = Now.AddMinutes(-10);
        var records = new[]
        {
            Row("after", Now.AddSeconds(1)),
            Row("at-end", Now),
            Row("at-start", from),
            Row("before", from.AddSeconds(-1))
        };
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Page(records)));
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = from.AddMilliseconds(400), To = Now.AddMilliseconds(400) });

        Assert.Equal(["at-end", "at-start"], deposits.Select(d => d.DepositId).Order());
    }

    [Fact]
    public async Task An_empty_range_asks_nothing()
    {
        var (client, http) = Create(new FakeHttp());
        Assert.Empty(await client.GetDepositsAsync(new DepositQuery { From = Now, To = Now.AddHours(-1) }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Says_so_when_the_range_reaches_past_what_the_history_returns()
    {
        var page = Page(Enumerable.Range(0, 100).Select(i => Row($"id-{i}", Now.AddMinutes(-1))), total: 50_000);
        var (client, http) = Create(new FakeHttp().On(HistoryPath, page));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-30), To = Now }));

        Assert.Contains("10000", ex.ExchangeMessage);
        // Every request stayed inside what WhiteBIT accepts: offset + limit below 10000.
        Assert.Equal(99, http.Requests.Count);
        Assert.All(http.Requests, r =>
        {
            var body = Json(r.Body);
            Assert.True(body.GetProperty("offset").GetInt32() + body.GetProperty("limit").GetInt32() < WhiteBitClient.MaxOffset);
        });
    }

    [Theory]
    // Not the documented answer: read as an empty history, deposits would go unseen.
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"limit":100,"offset":0,"total":0}""")]
    [InlineData("""{"limit":100,"offset":0,"records":null,"total":0}""")]
    [InlineData("""{"limit":100,"offset":0,"records":{},"total":0}""")]
    [InlineData("\"ok\"")]
    public async Task A_history_answer_without_its_list_is_an_error_not_an_empty_history(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("no list of records", ex.ExchangeMessage);
    }

    [Fact]
    public async Task A_history_record_that_cannot_be_read_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, """{"limit":100,"offset":0,"records":["deposit"],"total":1}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("cannot be read", ex.ExchangeMessage);
    }

    [Fact]
    public async Task An_empty_list_of_records_is_an_empty_history()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, """{"limit":100,"offset":0,"records":[],"total":0}"""));
        Assert.Empty(await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
    }

    [Theory]
    [InlineData("/api/v4/main-account/balance", false)]
    [InlineData("/api/v4/trade-account/balance", true)]
    public async Task A_balance_answer_that_is_no_list_of_balances_is_an_error(string path, bool trading)
    {
        Task<IReadOnlyList<AssetBalance>> Read(WhiteBitClient client) =>
            trading ? client.GetTradingBalancesAsync(null) : client.GetBalancesAsync(null);

        // An account that holds nothing: an object without entries, or an empty list.
        foreach (var empty in new[] { "{}", "[]" })
        {
            var (holdsNothing, _) = Create(new FakeHttp().On(path, empty));
            Assert.Empty(await Read(holdsNothing));
        }
        foreach (var odd in new[] { "\"ok\"", "[1]", "12", "null" })
        {
            var (client, _) = Create(new FakeHttp().On(path, odd));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Read(client));
            Assert.Contains("no balances", ex.ExchangeMessage);
        }
    }

    [Fact]
    public async Task Maps_a_validation_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/main-account/address",
            """{"code":0,"message":"Validation failed","errors":{"ticker":["The selected ticker is invalid."]}}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("NOPE", "NOPE"));

        Assert.Equal(ExchangeKind.WhiteBit, ex.Exchange);
        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
        Assert.Equal("0", ex.Code);
        Assert.Equal("Validation failed (ticker: The selected ticker is invalid.)", ex.ExchangeMessage);
        Assert.False(ex.IsRateLimited);
    }

    [Fact]
    public async Task A_key_that_may_not_call_the_endpoint_is_an_authentication_error()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath,
            """{"code":0,"message":"This action is unauthorized. Enable your key in API settings"}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());

        Assert.True(ex.IsAuthenticationError);
        Assert.Contains("unauthorized", ex.ExchangeMessage);
    }

    [Fact]
    public async Task Too_many_requests_is_a_rate_limit()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, """{"code":0,"message":"Too many requests."}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(ex.IsRateLimited);
    }

    [Fact]
    public async Task A_refused_nonce_keeps_its_status_and_says_what_to_check()
    {
        // WhiteBIT answers a refused nonce and a rate limit with HTTP 429; only the text tells them apart.
        var (client, _) = Create(new FakeHttp().On(HistoryPath,
            """{"code":0,"message":"Nonce must be greater than the previous one."}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.HttpStatus);
        Assert.Equal("0", ex.Code);
        Assert.Contains("Nonce must be greater", ex.ExchangeMessage);
        Assert.Contains("clock", ex.ExchangeMessage);
        // Turned down: nothing happened.
        Assert.False(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("key\n123")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("key 123")]
    [InlineData("k\u00e9y123")]
    [InlineData("key\u0000123")]
    public async Task A_key_that_cannot_travel_in_a_header_is_refused_before_anything_is_sent(string key)
    {
        var http = new FakeHttp();
        var client = new WhiteBitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit,
            Credentials = new ExchangeCredentials(key, Secret)
        }, new FixedTime(Now));

        var read = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        var withdrawal = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx6"
        }));

        foreach (var ex in new[] { read, withdrawal })
        {
            // A refusal: nothing left this server, and the text does not repeat the key.
            Assert.False(ex.OutcomeUnknown);
            Assert.Contains("Nothing was sent", ex.ExchangeMessage);
            Assert.DoesNotContain(key, ex.Message);
            Assert.DoesNotContain("123", ex.Message);
        }
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Never_repeats_the_secret_in_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath,
            $$$"""{"code":0,"message":"Signature {{{Secret}}} is wrong","errors":{"signature":["{{{Secret}}}"]}}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());

        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Secret, ex.ExchangeMessage);
    }

    [Fact]
    public async Task An_answer_that_is_not_json_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, "<html>Bad gateway</html>", HttpStatusCode.BadGateway));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.Equal(HttpStatusCode.BadGateway, ex.HttpStatus);
    }

    [Fact]
    public async Task Reads_what_can_be_withdrawn_from_the_main_balance()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/balance", """
            {
              "BTC": {"main_balance":"0.5","pending_deposit_amount":"0.1"},
              "USDT": {"main_balance":"36.48"},
              "XLM": {"main_balance":"12.5","pending_deposit_amount":"12.5"},
              "ETH": {"main_balance":"0"}
            }
            """, HttpStatusCode.Created));
        var balances = await client.GetBalancesAsync(null);

        // A deposit credited before its last confirmation is in the balance but cannot leave yet.
        Assert.Equal([new AssetBalance("BTC", 0.4m), new AssetBalance("USDT", 36.48m)], balances);
        var body = AssertSigned(Assert.Single(http.Requests), "/api/v4/main-account/balance");
        Assert.False(body.TryGetProperty("ticker", out _));

        Assert.Equal(new AssetBalance("USDT", 36.48m), Assert.Single(await client.GetBalancesAsync(["usdt", "XLM"])));
    }

    [Fact]
    public async Task Withdraw_posts_a_signed_request_tracked_by_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/withdraw", "[]", HttpStatusCode.Created));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "usdt", Chain = "TRC20", Address = "TXdest", Amount = 150.5m, ClientId = "bpx1abc"
        });

        // The answer has no id of its own.
        Assert.Equal("bpx1abc", result.WithdrawalId);
        var body = AssertSigned(Assert.Single(http.Requests), "/api/v4/main-account/withdraw");
        Assert.Equal("USDT", body.GetProperty("ticker").GetString());
        Assert.Equal("150.5", body.GetProperty("amount").GetString());
        Assert.Equal("TXdest", body.GetProperty("address").GetString());
        Assert.Equal("bpx1abc", body.GetProperty("uniqueId").GetString());
        Assert.Equal("TRC20", body.GetProperty("network").GetString());
        Assert.False(body.TryGetProperty("memo", out _));
    }

    [Fact]
    public async Task Withdraw_sends_the_memo_when_there_is_one()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/withdraw", "[]", HttpStatusCode.Created));
        await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "XLM", Chain = "XLM", Address = "GDTSOI56", Memo = "48565488244493", Amount = 20m, ClientId = "bpx2"
        });
        Assert.Equal("48565488244493", Json(http.Requests[0].Body).GetProperty("memo").GetString());
    }

    [Fact]
    public async Task A_withdrawal_answered_without_a_body_is_neither_made_nor_refused()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/withdraw", "", HttpStatusCode.Created));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx3"
        }));

        // The answer that says "taken" is an empty list. Without it the caller looks the withdrawal up.
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":2,"message":"Inner validation failed","errors":{"amount":["Not enough money on the balance."]}}""", "Not enough money")]
    [InlineData(HttpStatusCode.PreconditionFailed, """{"code":0,"message":"Two-factor authentication is required."}""", "Two-factor")]
    public async Task A_refused_withdrawal_is_an_error(HttpStatusCode status, string answer, string expected)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/main-account/withdraw", answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 1m, ClientId = "bpx4"
        }));

        Assert.Equal(status, ex.HttpStatus);
        Assert.Contains(expected, ex.ExchangeMessage);
        Assert.False(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("global", true)]
    [InlineData("ge", true)]
    [InlineData("eu", false)]
    [InlineData("tr", false)]
    public async Task Sites_that_want_more_than_a_sweep_can_say_are_not_swept(string region, bool supported)
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/main-account/withdraw", "[]", HttpStatusCode.Created), region: region);
        var request = new WithdrawalRequest { Asset = "USDC", Chain = "ERC20", Address = "0xdest", Amount = 1m, ClientId = "bpx5" };

        Assert.Equal(supported, client.SupportsWithdrawal);
        if (supported)
        {
            await client.WithdrawAsync(request);
            Assert.Single(http.Requests);
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => client.WithdrawAsync(request));
            Assert.Empty(http.Requests);
        }
    }

    [Fact]
    public async Task Each_site_has_its_own_host()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, """{"limit":1,"offset":0,"records":[],"total":0}"""), region: "eu");
        await client.GetAccountAsync();
        Assert.Equal("whitebit.eu", Assert.Single(http.Requests).Uri.Host);
    }
}
