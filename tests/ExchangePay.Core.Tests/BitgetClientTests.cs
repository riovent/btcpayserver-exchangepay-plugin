using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Bitget;

namespace ExchangePay.Core.Tests;

public class BitgetClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Passphrase = "phrase789";
    private const string DepositsPath = "/api/v2/spot/wallet/deposit-records";

    private static ExchangeConnectionOptions Options => new()
    {
        Exchange = ExchangeKind.Bitget,
        Credentials = new ExchangeCredentials("key123", Secret, Passphrase)
    };

    private static (BitgetClient, FakeHttp) Create(FakeHttp http) =>
        (new BitgetClient(http.Client(), Options, new FixedTime(Now)), http);

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static string Ok(string data) =>
        $$"""{"code":"00000","msg":"success","requestTime":{{Ms(Now)}},"data":{{data}}}""";

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>Checks the signature against an HMAC computed here, over the string Bitget documents.</summary>
    private static void AssertSigned(RecordedRequest req)
    {
        Assert.Equal("key123", req.Headers["ACCESS-KEY"]);
        Assert.Equal(Passphrase, req.Headers["ACCESS-PASSPHRASE"]);
        Assert.Equal(Ms(Now).ToString(), req.Headers["ACCESS-TIMESTAMP"]);
        Assert.Equal("en-US", req.Headers["locale"]);
        // timestamp + METHOD + path + ?query + body
        var signed = $"{Ms(Now)}{req.Method.Method}{req.Uri.AbsolutePath}{req.Uri.Query}{req.Body}";
        var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(signed)));
        Assert.Equal(expected, req.Headers["ACCESS-SIGN"]);
    }

    /// <summary>Notes the content type of every request, which the shared fake does not record.</summary>
    private sealed class ContentTypeProbe(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<string?> ContentTypes { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ContentTypes.Add(request.Content?.Headers.ContentType?.MediaType);
            return base.SendAsync(request, cancellationToken);
        }
    }

    // The example of Bitget's deposit records page.
    private const string OfficialDeposit = """
        {"orderId":"1","tradeId":"1","coin":"USDT","type":"deposit","size":"10.00000000","status":"success",
         "toAddress":"0x51xxx","dest":"on_chain","chain":"erc20","fromAddress":"0x52xxx","cTime":"1653290769222","uTime":"1653290769222"}
        """;

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_signs_it()
    {
        var (client, http) = Create(new FakeHttp().On(DepositsPath, Ok($"[{OfficialDeposit}]")));
        var deposit = Assert.Single(await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }));

        Assert.Equal("1", deposit.DepositId);
        Assert.Equal("USDT", deposit.Asset);
        Assert.Equal("erc20", deposit.Chain);
        Assert.Equal("ethereum", deposit.NetworkId);
        Assert.Equal(10m, deposit.Amount);
        Assert.Null(deposit.Fee);
        Assert.Equal(DepositState.Settled, deposit.State);
        Assert.Equal("success", deposit.RawStatus);
        Assert.False(deposit.IsInternal);
        Assert.Equal("1", deposit.TxId);
        Assert.Equal("0x51xxx", deposit.Address);
        Assert.Equal("0x52xxx", deposit.From);
        Assert.Null(deposit.Memo);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1653290769222), deposit.Timestamp);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.bitget.com", req.Uri.Host);
        Assert.Equal(DepositsPath, req.Uri.AbsolutePath);
        // No coin filter: one request covers every asset.
        Assert.DoesNotContain("coin=", req.Uri.Query);
        Assert.DoesNotContain("idLessThan", req.Uri.Query);
        Assert.Equal(Ms(Now.AddHours(-2)).ToString(), req.Query("startTime"));
        Assert.Equal(Ms(Now).ToString(), req.Query("endTime"));
        Assert.Equal("100", req.Query("limit"));
        AssertSigned(req);
    }

    [Fact]
    public void A_transfer_from_another_user_has_no_network_and_no_address()
    {
        // The internal transfer of the example on Bitget's sub-account deposit records page.
        var transfer = BitgetClient.ParseDeposit(Json("""
            {"orderId":"1","tradeId":"1","coin":"USDT","dest":"internal_transfer","clientOid":"123","tag":"","size":"10.00000000",
             "fee":"-1.00000000","status":"success","toAddress":"1","fromAddress":"2","confirm":"100","chain":"erc20",
             "cTime":"1653290769222","uTime":"1653290769222"}
            """), BitgetChains.Map, Now);

        Assert.True(transfer.IsInternal);
        // The row's chain means nothing for a transfer, and its "address" is the receiver's UID.
        Assert.Null(transfer.Chain);
        Assert.Null(transfer.NetworkId);
        Assert.Null(transfer.Address);
        Assert.Equal("2", transfer.From);
        Assert.Equal("1", transfer.TxId);
        Assert.Equal(10m, transfer.Amount);
        Assert.Equal(DepositState.Settled, transfer.State);
        Assert.Null(transfer.Memo);
    }

    [Theory]
    [InlineData("success", DepositState.Settled)]
    [InlineData("SUCCESS", DepositState.Settled)]
    [InlineData("pending", DepositState.Pending)]
    [InlineData("fail", DepositState.Failed)]
    [InlineData("failed", DepositState.Failed)]
    // Nothing is settled on a word Bitget does not document.
    [InlineData("reviewing", DepositState.Pending)]
    [InlineData("", DepositState.Pending)]
    public void Maps_every_deposit_status(string status, DepositState expected)
    {
        Assert.Equal(expected, BitgetClient.MapStatus(status));
        var record = BitgetClient.ParseDeposit(Json(
            $$"""{"orderId":"5","tradeId":"0xabc","coin":"USDT","size":"1","status":"{{status}}","toAddress":"TXabc","dest":"on_chain","chain":"TRC20","cTime":"1653290769222"}"""),
            BitgetChains.Map, Now);
        Assert.Equal(expected, record.State);
        Assert.Equal(status, record.RawStatus);
    }

    [Theory]
    [InlineData("TRC20", "tron")]
    [InlineData("trc20", "tron")]
    [InlineData("BEP20", "bsc")]
    [InlineData("ArbitrumOne", "arbitrum")]
    [InlineData("Polygon", "polygon")]
    [InlineData("POLYGON", "polygon")]
    [InlineData("AVAXC-Chain", "avalanche-c")]
    [InlineData("SOL", "solana")]
    [InlineData("TON", "ton")]
    [InlineData("Plasma", "plasma")]
    [InlineData("Morph", "x-morph")]
    public void A_deposit_names_its_network_in_the_spelling_of_the_coin_list(string chain, string networkId)
    {
        var record = BitgetClient.ParseDeposit(Json(
            $$"""{"orderId":"6","tradeId":"0xabc","coin":"usdt","size":"2.5","status":"pending","toAddress":"addr","dest":"on_chain","chain":"{{chain}}","cTime":"1653290769222"}"""),
            BitgetChains.Map, Now);
        Assert.Equal(chain, record.Chain);
        Assert.Equal(networkId, record.NetworkId);
        // Some answers spell the coin in lower case.
        Assert.Equal("USDT", record.Asset);
    }

    [Fact]
    public void A_deposit_is_dated_by_its_earliest_time()
    {
        const string row = """{"orderId":"7","tradeId":"t","coin":"USDT","size":"1","status":"pending","dest":"on_chain","chain":"TRC20"TIMES}""";
        var created = BitgetClient.ParseDeposit(Json(row.Replace("TIMES", ""","cTime":"1653290769222","uTime":"1653290800000" """)), BitgetChains.Map, Now);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1653290769222), created.Timestamp);
        var updated = BitgetClient.ParseDeposit(Json(row.Replace("TIMES", ""","uTime":"1653290800000" """)), BitgetChains.Map, Now);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1653290800000), updated.Timestamp);
        // Without any time the deposit is at least as old as the read.
        var none = BitgetClient.ParseDeposit(Json(row.Replace("TIMES", "")), BitgetChains.Map, Now);
        Assert.Equal(Now, none.Timestamp);
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        string Row(long id) =>
            $$"""{"orderId":"{{id}}","tradeId":"tx{{id}}","coin":"USDT","type":"deposit","size":"1","status":"success","toAddress":"TXabc","dest":"on_chain","chain":"TRC20","cTime":"{{Ms(Now.AddMinutes(-1))}}","uTime":"{{Ms(Now)}}"}""";
        // Full pages, each older than the id it was asked with: the list moves on and never ends.
        var http = new FakeHttp().On(r =>
        {
            var below = long.TryParse(System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["idLessThan"], out var id) ? id : 10_000_000;
            return Ok($"[{string.Join(",", Enumerable.Range(1, BitgetClient.PageSize).Select(i => Row(below - i)))}]");
        });
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(BitgetClient.PageSize);
        Assert.Equal(ExchangeKind.Bitget, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task Pages_backwards_from_the_oldest_id_until_a_short_page()
    {
        string Row(long id) =>
            $$"""{"orderId":"{{id}}","tradeId":"tx{{id}}","coin":"USDT","type":"deposit","size":"1","status":"success","toAddress":"TXabc","dest":"on_chain","chain":"TRC20","cTime":"{{Ms(Now.AddMinutes(-1))}}","uTime":"{{Ms(Now)}}"}""";
        // Newest first, as Bitget lists them: 1049 down to 950. The ids differ in length, so the oldest is
        // only found when they are compared as numbers.
        var page1 = Ok($"[{string.Join(",", Enumerable.Range(0, BitgetClient.PageSize).Select(i => Row(1049 - i)))}]");
        var oldestOfPage1 = (1049 - (BitgetClient.PageSize - 1)).ToString();
        var page2 = Ok($"[{Row(7)},{Row(5)}]");
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("idLessThan=") ? page2 : page1);
        var (client, _) = Create(http);

        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(BitgetClient.PageSize + 2, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Throws<KeyNotFoundException>(() => http.Requests[0].Query("idLessThan"));
        Assert.Equal(oldestOfPage1, http.Requests[1].Query("idLessThan"));
        // Both pages ask for the same window.
        Assert.Equal(http.Requests[0].Query("startTime"), http.Requests[1].Query("startTime"));
        Assert.Equal(http.Requests[0].Query("endTime"), http.Requests[1].Query("endTime"));
        Assert.All(http.Requests, AssertSigned);
    }

    [Theory]
    [InlineData("99", "100", -1)]
    [InlineData("100", "99", 1)]
    [InlineData("1105842349478273024", "1105842349478273025", -1)]
    [InlineData("42", "42", 0)]
    // Not numbers: the shorter one first, then by characters.
    [InlineData("b", "aa", -1)]
    [InlineData("ab", "aa", 1)]
    public void Record_ids_are_compared_as_numbers(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(BitgetClient.CompareIds(a, b)));

    [Fact]
    public async Task Splits_long_ranges_into_windows_of_30_days()
    {
        var (client, http) = Create(new FakeHttp().On(DepositsPath, Ok("[]")));
        var from = Now.AddDays(-70);
        await client.GetDepositsAsync(new DepositQuery { From = from, To = Now });

        Assert.Equal(3, http.Requests.Count);
        foreach (var r in http.Requests)
        {
            var span = long.Parse(r.Query("endTime")) - long.Parse(r.Query("startTime"));
            Assert.True(span <= TimeSpan.FromDays(30).TotalMilliseconds);
        }
        Assert.Equal(Ms(from).ToString(), http.Requests[0].Query("startTime"));
        Assert.Equal(http.Requests[0].Query("endTime"), http.Requests[1].Query("startTime"));
        Assert.Equal(Ms(Now).ToString(), http.Requests[^1].Query("endTime"));
    }

    private static string Chain(string chain, string fee, string extraFee = "0", string needTag = "false",
        string withdrawable = "true", string rechargeable = "true", string minDeposit = "0.01", string confirm = "12",
        string minWithdraw = "5", string scale = "6", string contract = "") => $$"""
        {"chain":"{{chain}}","needTag":"{{needTag}}","withdrawable":"{{withdrawable}}","rechargeable":"{{rechargeable}}",
         "withdrawFee":"{{fee}}","extraWithdrawFee":"{{extraFee}}","depositConfirm":"{{confirm}}","withdrawConfirm":"96",
         "minDepositAmount":"{{minDeposit}}","minWithdrawAmount":"{{minWithdraw}}","browserUrl":"https://example.com/tx/",
         "contractAddress":"{{contract}}","withdrawStep":"0","withdrawMinScale":"{{scale}}","congestion":"normal"}
        """;

    // The example of Bitget's coin list page first, then rows with the chain names the live list uses.
    private static readonly string Coins = Ok($$"""
        [
          {"coinId":"1","coin":"BTC","transfer":"true","chains":[
            {"chain":"BTC","needTag":"false","withdrawable":"true","rechargeable":"true","withdrawFee":"0.005","extraWithdrawFee":"0",
             "depositConfirm":"1","withdrawConfirm":"1","minDepositAmount":"0.001","minWithdrawAmount":"0.001",
             "browserUrl":"https://blockchair.com/bitcoin/testnet/transaction/","contractAddress":"0xdac17f958d2ee523a2206206994597c13d831ec7",
             "withdrawStep":"0","withdrawMinScale":"8","congestion":"normal"},
            {{Chain("BEP20", "0.000005", scale: "8")}},
            {{Chain("LIGHTNING", "0", withdrawable: "false", rechargeable: "false")}}
          ]},
          {"coinId":"2","coin":"USDT","transfer":"true","areaCoin":"no","chains":[
            {{Chain("ERC20", "1", minDeposit: "0.5", contract: "0xdac17f958d2ee523a2206206994597c13d831ec7")}},
            {{Chain("TRC20", "1.5", confirm: "3")}},
            {{Chain("BEP20", "0.01", scale: "8")}},
            {{Chain("ArbitrumOne", "0.1")}},
            {{Chain("SOL", "0.5")}},
            {{Chain("Optimism", "0.014")}},
            {{Chain("Polygon", "0.07")}},
            {{Chain("AVAXC-Chain", "0.04")}},
            {{Chain("TON", "0.15")}},
            {{Chain("Aptos", "0.03")}},
            {{Chain("Morph", "0.03")}},
            {{Chain("Plasma", "0.012", minDeposit: "0.1")}}
          ]},
          {"coinId":"3","coin":"usdc","transfer":"true","chains":[
            {{Chain("POLYGON", "0.07")}},
            {{Chain("OPTIMISM", "0.014")}},
            {{Chain("BASE", "0.05")}},
            {{Chain("SONIC", "0.02", withdrawable: "false")}},
            {{Chain("SEIEVM", "0.02", minDeposit: "0")}}
          ]},
          {"coinId":"4","coin":"XRP","transfer":"true","chains":[
            {{Chain("XRP", "0.2", needTag: "true")}}
          ]},
          {"coinId":"5","coin":"LUNC","transfer":"true","chains":[
            {{Chain("Terra Classic", "100", extraFee: "0.005")}}
          ]}
        ]
        """);

    [Fact]
    public async Task Lists_every_asset_and_network_from_the_public_coin_list()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/spot/public/coins", Coins));
        var networks = await client.GetAssetNetworksAsync();

        var btc = networks.Where(n => n.Asset == "BTC").ToDictionary(n => n.NetworkId);
        // Lightning has no address to hand out and is left out.
        Assert.Equal(["bitcoin", "bsc"], btc.Keys.Order(StringComparer.Ordinal));
        var bitcoin = btc["bitcoin"];
        Assert.Equal("BTC", bitcoin.Chain);
        Assert.True(bitcoin.DepositEnabled);
        Assert.True(bitcoin.WithdrawEnabled);
        Assert.Equal(0.001m, bitcoin.MinDeposit);
        Assert.Equal(1, bitcoin.Confirmations);
        Assert.Equal(0.005m, bitcoin.WithdrawFee);
        Assert.Equal(0.001m, bitcoin.WithdrawMin);
        Assert.Equal(8, bitcoin.WithdrawPrecision);
        Assert.False(bitcoin.MemoRequired);
        Assert.Equal("0xdac17f958d2ee523a2206206994597c13d831ec7", bitcoin.ContractAddress);

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(
            ["aptos", "arbitrum", "avalanche-c", "bsc", "ethereum", "optimism", "plasma", "polygon", "solana", "ton", "tron", "x-morph"],
            usdt.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("ERC20", usdt["ethereum"].Chain);
        Assert.Equal(0.5m, usdt["ethereum"].MinDeposit);
        Assert.Equal("TRC20", usdt["tron"].Chain);
        Assert.Equal(3, usdt["tron"].Confirmations);
        Assert.Equal(1.5m, usdt["tron"].WithdrawFee);
        Assert.Equal(5m, usdt["tron"].WithdrawMin);
        Assert.Equal("ArbitrumOne", usdt["arbitrum"].Chain);
        Assert.Equal("AVAXC-Chain", usdt["avalanche-c"].Chain);
        Assert.Equal("SOL", usdt["solana"].Chain);
        // The code goes back to Bitget exactly as it lists it for this coin.
        Assert.Equal("Polygon", usdt["polygon"].Chain);
        Assert.Equal("Morph", usdt["x-morph"].Chain);
        Assert.Equal(0.1m, usdt["plasma"].MinDeposit);
        Assert.Null(usdt["ton"].ContractAddress);

        var usdc = networks.Where(n => n.Asset == "USDC").ToDictionary(n => n.NetworkId);
        Assert.Equal(["base", "optimism", "polygon", "sonic", "x-seievm"], usdc.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("POLYGON", usdc["polygon"].Chain);
        Assert.Equal("OPTIMISM", usdc["optimism"].Chain);
        Assert.True(usdc["sonic"].DepositEnabled);
        Assert.False(usdc["sonic"].WithdrawEnabled);
        Assert.Null(usdc["x-seievm"].MinDeposit);

        Assert.True(Assert.Single(networks, n => n.Asset == "XRP").MemoRequired);

        // A fee that is partly a share of the amount cannot be told as one figure.
        var lunc = Assert.Single(networks, n => n.Asset == "LUNC");
        Assert.Equal("x-terra-classic", lunc.NetworkId);
        Assert.Null(lunc.WithdrawFee);
        Assert.True(lunc.WithdrawEnabled);

        // The coin list is public: the key is not sent.
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v2/spot/public/coins", req.Uri.PathAndQuery);
        Assert.False(req.Headers.ContainsKey("ACCESS-KEY"));
        Assert.False(req.Headers.ContainsKey("ACCESS-SIGN"));
        Assert.False(req.Headers.ContainsKey("ACCESS-PASSPHRASE"));
    }

    [Fact]
    public async Task The_coin_list_names_no_asset_so_none_is_made_up()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/spot/public/coins", Coins));
        var networks = await client.GetAssetNetworksAsync();

        // Bitget's list has codes only. A name comes from another account of the store or the built-in list.
        Assert.NotEmpty(networks);
        Assert.All(networks, n => Assert.Null(n.AssetName));
    }

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        // The example of Bitget's deposit address page.
        var (client, http) = Create(new FakeHttp().On("/api/v2/spot/wallet/deposit-address", Ok("""
            {"address":"xxx","chain":"BTC-Bitcoin","coin":"BTC","tag":"","url":"https://btc.com/xxx"}
            """)));
        var address = await client.GetDepositAddressAsync("btc", "BTC");

        Assert.Equal("BTC", address.Asset);
        // The code that was asked for, not the "BTC-Bitcoin" of the answer: the deposit list uses the former.
        Assert.Equal("BTC", address.Chain);
        Assert.Equal("bitcoin", address.NetworkId);
        Assert.Equal("xxx", address.Address);
        Assert.Null(address.Memo);
        var req = Assert.Single(http.Requests);
        Assert.Equal("BTC", req.Query("coin"));
        Assert.Equal("BTC", req.Query("chain"));
        // The query is part of the signed string.
        AssertSigned(req);
    }

    [Fact]
    public async Task Returns_the_tag_with_the_address_and_keeps_the_chain_spelling()
    {
        var (client, http) = Create(new FakeHttp()
            .On("coin=XRP", Ok("""{"address":"rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh","chain":"XRP-Ripple","coin":"XRP","tag":"104552","url":""}"""))
            .On("coin=USDT", Ok("""{"address":"0xabc","chain":"AVAXC-Chain","coin":"USDT","tag":null,"url":""}""")));

        var xrp = await client.GetDepositAddressAsync("XRP", "XRP");
        Assert.Equal("104552", xrp.Memo);
        Assert.Equal("xrp", xrp.NetworkId);

        var usdt = await client.GetDepositAddressAsync("USDT", "AVAXC-Chain");
        Assert.Equal("AVAXC-Chain", usdt.Chain);
        Assert.Equal("avalanche-c", usdt.NetworkId);
        Assert.Null(usdt.Memo);
        Assert.Equal("AVAXC-Chain", http.Requests[1].Query("chain"));
        AssertSigned(http.Requests[1]);
    }

    [Theory]
    [InlineData("""{"address":"","chain":"TRC20","coin":"USDT","tag":"","url":""}""")]
    [InlineData("null")]
    public async Task No_address_is_an_error(string data)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/spot/wallet/deposit-address", Ok(data)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRC20"));
        Assert.Equal(ExchangeKind.Bitget, ex.Exchange);
    }

    [Fact]
    public async Task A_failed_address_generation_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/spot/wallet/deposit-address",
            """{"code":"13005","msg":"Failed to generate address","requestTime":1,"data":null}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "TRC20"));
        Assert.Equal("13005", ex.Code);
        Assert.Equal("Failed to generate address", ex.ExchangeMessage);
        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
    }

    [Fact]
    public async Task Reads_the_account_id_and_what_the_key_may_do()
    {
        // The example of Bitget's account information page: a key that may only read, bound to one address.
        var (client, http) = Create(new FakeHttp().On("/api/v2/spot/account/info", """
            {"code":"00000","msg":"success","requestTime":1695808949356,"data":{"userId":"**********","inviterId":"**********",
             "ips":"127.0.0.1","authorities":["cpor","coor"],"parentId":1,"traderType":"trader","channelCode":"XXX","channel":"YYY",
             "regisTime":"1246566789345"}}
            """));
        var account = await client.GetAccountAsync();

        Assert.Equal("**********", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.False(account.Permissions.CanTrade);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.True(account.Permissions.IpRestricted);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v2/spot/account/info", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public void Reads_a_key_that_may_trade_withdraw_and_transfer()
    {
        var p = BitgetClient.ParsePermissions(Json("""
            {"userId":"8866123456","ips":"","authorities":["stor","stow","wtor","wtow","wwow","chor"],"parentId":8866123456}
            """));
        Assert.True(p.CanRead);
        Assert.True(p.CanTrade);
        Assert.True(p.CanWithdraw);
        Assert.False(p.IpRestricted);
        Assert.Contains(p.Notes, n => n.Contains("move funds between accounts"));
        Assert.DoesNotContain(p.Notes, n => n.Contains("sub-account"));
    }

    [Fact]
    public void Reads_a_sub_account_key()
    {
        var p = BitgetClient.ParsePermissions(Json("""
            {"userId":"9911000001","ips":"203.0.113.5,198.51.100.7","authorities":["stor","wtor"],"parentId":8866123456}
            """));
        Assert.False(p.CanTrade);
        Assert.False(p.CanWithdraw);
        Assert.True(p.IpRestricted);
        Assert.Contains(p.Notes, n => n.Contains("sub-account"));
    }

    [Fact]
    public void An_answer_without_authorities_leaves_them_unknown()
    {
        var p = BitgetClient.ParsePermissions(Json("""{"userId":"8866123456"}"""));
        Assert.True(p.CanRead);
        Assert.Null(p.CanTrade);
        Assert.Null(p.CanWithdraw);
        Assert.Null(p.IpRestricted);
    }

    [Fact]
    public async Task Turns_an_error_code_in_a_200_answer_into_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/", """{"code":"40009","msg":"sign signature error","requestTime":1695808949356,"data":null}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        Assert.Equal(ExchangeKind.Bitget, ex.Exchange);
        Assert.Equal("40009", ex.Code);
        Assert.Equal("sign signature error", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
    }

    [Fact]
    public async Task Turns_an_http_error_into_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/",
            """{"code":"40037","msg":"Apikey does not exist","requestTime":1695808949356,"data":null}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.Equal("40037", ex.Code);
        Assert.Equal("Apikey does not exist", ex.ExchangeMessage);
        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
    }

    [Fact]
    public async Task Too_many_requests_is_reported_as_a_rate_limit()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/",
            """{"code":"429","msg":"Too Many Requests","requestTime":1695808949356,"data":null}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        Assert.True(ex.IsRateLimited);
        Assert.Equal("429", ex.Code);
    }

    [Fact]
    public async Task Never_repeats_the_key_the_secret_or_the_passphrase_in_an_error()
    {
        // In an error answer and in an error that comes with HTTP 200 alike.
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.OK })
        {
            var (client, _) = Create(new FakeHttp().On("/api/v2/",
                $$"""{"code":"40012","message":"apikey/passphrase is incorrect: key123 {{Passphrase}} {{Secret}}","requestTime":1,"data":null}""", status));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
            Assert.Equal("40012", ex.Code);
            // Some answers carry the text under "message" instead of "msg".
            Assert.StartsWith("apikey/passphrase is incorrect", ex.ExchangeMessage);
            foreach (var text in new[] { ex.Message, ex.ExchangeMessage })
            {
                Assert.DoesNotContain("key123", text);
                Assert.DoesNotContain(Passphrase, text);
                Assert.DoesNotContain(Secret, text);
            }
        }
    }

    [Fact]
    public void A_key_without_its_passphrase_is_refused()
    {
        var ex = Assert.Throws<ArgumentException>(() => new BitgetClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Bitget,
            Credentials = new ExchangeCredentials("key123", Secret)
        }));
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public async Task Reads_what_the_spot_account_has_available()
    {
        var http = new FakeHttp().On("/api/v2/spot/account/assets", """
            {"code":"00000","message":"success","requestTime":1695808949356,"data":[
              {"coin":"usdt","available":"12.5","frozen":"3","locked":"0","limitAvailable":"0","uTime":"1622697148"},
              {"coin":"btc","available":"0","frozen":"0","locked":"0","limitAvailable":"0","uTime":"1622697148"},
              {"coin":"eth","available":"0.3","frozen":"0","locked":"0","limitAvailable":"0","uTime":"1622697148"}
            ]}
            """);
        var (client, _) = Create(http);

        // Frozen funds do not count, an empty coin is left out, and the codes come back in upper case.
        Assert.Equal([new AssetBalance("USDT", 12.5m), new AssetBalance("ETH", 0.3m)], await client.GetBalancesAsync(null));
        Assert.Equal([new AssetBalance("USDT", 12.5m)], await client.GetBalancesAsync(["usdt", "BTC"]));
        Assert.Equal([new AssetBalance("ETH", 0.3m)], await client.GetBalancesAsync(["eth"]));

        Assert.Equal("/api/v2/spot/account/assets", http.Requests[0].Uri.PathAndQuery);
        Assert.Equal("/api/v2/spot/account/assets", http.Requests[1].Uri.PathAndQuery);
        // Bitget can only be asked for one coin or for all of them.
        Assert.Equal("ETH", http.Requests[2].Query("coin"));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task An_empty_spot_account_has_no_balances()
    {
        // The example of Bitget's account assets page.
        var (client, _) = Create(new FakeHttp().On("/api/v2/spot/account/assets", """
            {"code":"00000","message":"success","requestTime":1695808949356,"data":[
              {"coin":"usdt","available":"0","frozen":"0","locked":"0","limitAvailable":"0","uTime":"1622697148"}]}
            """));
        Assert.Empty(await client.GetBalancesAsync(null));
    }

    [Fact]
    public async Task Withdraw_posts_a_signed_on_chain_request_with_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/spot/wallet/withdrawal",
            Ok("""{"orderId":"888291686266343424","clientOid":"xp1abc"}""")));
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "usdt", Chain = "TON", Address = "EQdest", Memo = "123456", Amount = 150.5m, ClientId = "xp1abc"
        });

        Assert.Equal("888291686266343424", result.WithdrawalId);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v2/spot/wallet/withdrawal", req.Uri.PathAndQuery);
        var b = Json(req.Body);
        Assert.Equal("USDT", b.GetProperty("coin").GetString());
        Assert.Equal("on_chain", b.GetProperty("transferType").GetString());
        Assert.Equal("EQdest", b.GetProperty("address").GetString());
        Assert.Equal("TON", b.GetProperty("chain").GetString());
        Assert.Equal("123456", b.GetProperty("tag").GetString());
        Assert.Equal("150.5", b.GetProperty("size").GetString());
        Assert.Equal("xp1abc", b.GetProperty("clientOid").GetString());
        // A POST is signed over its body.
        AssertSigned(req);
    }

    [Fact]
    public void Withdraw_leaves_out_an_empty_tag()
    {
        var body = Json(BitgetClient.WithdrawBody(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 20m, ClientId = "xp2"
        }));
        Assert.False(body.TryGetProperty("tag", out _));
        Assert.Equal("20", body.GetProperty("size").GetString());
    }

    [Fact]
    public async Task A_refused_withdrawal_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/spot/wallet/withdrawal",
            """{"code":"47003","msg":"withdraw address is not in addressBook","requestTime":1,"data":null}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 20m, ClientId = "xp3"
        }));
        Assert.Equal("47003", ex.Code);
    }

    [Fact]
    public async Task Every_request_names_the_json_content_type()
    {
        var http = new FakeHttp()
            .On("/api/v2/spot/public/coins", Ok("[]"))
            .On(DepositsPath, Ok("[]"))
            .On("/api/v2/spot/wallet/withdrawal", Ok("""{"orderId":"1","clientOid":"xp4"}"""));
        var probe = new ContentTypeProbe(http);
        var client = new BitgetClient(new HttpClient(probe), Options, new FixedTime(Now));

        await client.GetAssetNetworksAsync();
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        await client.WithdrawAsync(new WithdrawalRequest { Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 20m, ClientId = "xp4" });

        Assert.Equal(["application/json", "application/json", "application/json"], probe.ContentTypes);
        // A request without a body is sent, and signed, with an empty one.
        Assert.Equal("", http.Requests[1].Body);
    }

    [Theory]
    // Readable answers that carry no result code: an empty list, no data, and no object at all.
    [InlineData("""{"msg":"success","requestTime":1,"data":[]}""")]
    [InlineData("""{"code":"","msg":"success","requestTime":1,"data":[]}""")]
    [InlineData("""{"code":null,"data":[]}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task A_read_answered_without_a_result_code_is_an_error_and_no_empty_list(string answer)
    {
        // Every answer Bitget documents carries a code; "00000" is the only success. Without one, an empty
        // list is not "no deposits", "no coins" or "no balance".
        var (client, _) = Create(new FakeHttp().On("/api/v2/", answer));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Contains("no result code", ex.ExchangeMessage);
        Assert.Null(ex.Code);
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAssetNetworksAsync());
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetBalancesAsync(null));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
    }
}
