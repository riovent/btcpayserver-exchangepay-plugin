using System.Globalization;
using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Okx;

namespace ExchangePay.Core.Tests;

public class OkxTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Passphrase = "Phrase!789";
    private const string InstrumentsPath = "/api/v5/account/instruments";
    private const string ConfigPath = "/api/v5/account/config";
    private const string BalancePath = "/api/v5/account/balance";
    private const string TransferPath = "/api/v5/asset/transfer";
    private const string TransferStatePath = "/api/v5/asset/transfer-state";
    private const string OrderPath = "/api/v5/trade/order";
    private const string WithdrawalsPath = "/api/v5/asset/withdrawal-history";
    private const string WithdrawPath = "/api/v5/asset/withdrawal";

    private static (OkxClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new OkxClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Okx,
            Credentials = new ExchangeCredentials("key123", Secret, Passphrase),
            Region = region
        }, new FixedTime(Now)), http);

    private static string Ok(string data) => $$"""{"code":"0","msg":"","data":{{data}}}""";

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static decimal D(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static void AssertSigned(RecordedRequest req, string method)
    {
        Assert.Equal(new HttpMethod(method), req.Method);
        Assert.Equal("key123", req.Headers["OK-ACCESS-KEY"]);
        Assert.Equal(Passphrase, req.Headers["OK-ACCESS-PASSPHRASE"]);
        var ts = req.Headers["OK-ACCESS-TIMESTAMP"];
        Assert.Equal("2026-12-12T12:00:00.000Z", ts);
        Assert.Equal(RequestSigner.Okx(Secret, ts, method, req.Uri.PathAndQuery, req.Body), req.Headers["OK-ACCESS-SIGN"]);
    }

    private static readonly SpotMarket BtcUsdt = new()
    {
        Symbol = "BTC-USDT", Base = "BTC", Quote = "USDT", MinAmount = 0.00001m, AmountStep = 0.00000001m
    };

    // A row of the instrument list with the limits of the BTC-USDT sample in the docs.
    private static string Instrument(string instId = "BTC-USDT", string state = "live", string instType = "SPOT",
        string maxMktAmt = "1000000", string maxMktSz = "")
    {
        var pair = instId.Split('-');
        return $$"""
            {"alias":"","baseCcy":"{{pair[0]}}","category":"1","ctMult":"","ctType":"","ctVal":"","ctValCcy":"","expTime":"","instFamily":"",
             "instId":"{{instId}}","instType":"{{instType}}","lever":"10","listTime":"1606468572000","lotSz":"0.00000001",
             "maxIcebergSz":"9999999999.0000000000000000","maxLmtAmt":"1000000","maxLmtSz":"9999999999","maxMktAmt":"{{maxMktAmt}}","maxMktSz":"{{maxMktSz}}",
             "maxStopSz":"","maxTriggerSz":"9999999999.0000000000000000","maxTwapSz":"9999999999.0000000000000000","minSz":"0.00001",
             "optType":"","quoteCcy":"{{pair[1]}}","ruleType":"normal","settleCcy":"","state":"{{state}}","stk":"","tickSz":"0.1","uly":""}
            """;
    }

    // The account configuration. enableSpotBorrow is written as given, so that a test can leave it out or
    // send something odd.
    private static string Config(string acctLv = "1", string? spotBorrow = "false")
    {
        var borrow = spotBorrow is null ? "" : $"\"enableSpotBorrow\":{spotBorrow},";
        return Ok($$"""
            [{"acctLv":"{{acctLv}}","autoLoan":false,{{borrow}}"ip":"","label":"sweep","level":"Lv1","mainUid":"44705892343619584",
              "perm":"read_only,trade,withdraw","posMode":"net_mode","type":"0","uid":"44705892343619584"}]
            """);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("eea")]
    public void Trades_from_a_wallet_of_its_own(string? region)
    {
        var (client, _) = Create(new FakeHttp(), region);
        Assert.True(client.SupportsTrading);
        Assert.True(client.HasSeparateTradingWallet);
    }

    [Fact]
    public async Task Finds_a_market_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument()}]")).On(ConfigPath, Config()));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        Assert.NotNull(market);
        Assert.Equal("BTC-USDT", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.00001m, market.MinAmount);
        Assert.Equal(0.00000001m, market.AmountStep);
        // OKX has a minimum size only.
        Assert.Null(market.MinValue);
        Assert.Null(market.AmountDecimals);
        // The largest market order is a dollar amount, and there is none in units of the base asset.
        Assert.Equal(1000000m, market.MaxValue);
        Assert.Null(market.MaxAmount);

        Assert.Equal(2, http.Requests.Count);
        // The instruments of the account, not the public list.
        Assert.Equal("/api/v5/account/instruments?instType=SPOT&instId=BTC-USDT", http.Requests[0].Uri.PathAndQuery);
        AssertSigned(http.Requests[0], "GET");
        Assert.Equal(ConfigPath, http.Requests[1].Uri.PathAndQuery);
        AssertSigned(http.Requests[1], "GET");
    }

    [Fact]
    public async Task A_market_the_account_does_not_have_is_no_market()
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, Ok("[]")).On(ConfigPath, Config()));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task The_european_site_has_no_usdt_market()
    {
        // The site's instrument list simply does not have the pair; the same account trades the EUR pair.
        var http = new FakeHttp()
            .On(r => r.RequestUri!.Query.Contains("instId=BTC-USDT", StringComparison.Ordinal) ? Ok("[]") : null)
            .On(InstrumentsPath, Ok($"[{Instrument("BTC-EUR")}]"))
            .On(ConfigPath, Config());
        var (client, _) = Create(http, "eea");

        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        var market = await client.GetSpotMarketAsync("BTC", "EUR");
        Assert.Equal("BTC-EUR", market!.Symbol);
        Assert.Equal("EUR", market.Quote);
        Assert.All(http.Requests, r => Assert.Equal("eea.okx.com", r.Uri.Host));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_instrument_is_looked_for_in_the_whole_list(bool listed)
    {
        // How OKX answers for an instrument an account does not have is not documented. Should it be an error,
        // the whole list decides whether the market is missing.
        var list = listed ? $"[{Instrument("ETH-USDT")},{Instrument()}]" : $"[{Instrument("ETH-USDT")},{Instrument("BTC-EUR")}]";
        var http = new FakeHttp()
            .On(r => r.RequestUri!.Query.Contains("instId=", StringComparison.Ordinal)
                ? """{"code":"51001","msg":"Instrument ID does not exist","data":[]}"""
                : null)
            .On(InstrumentsPath, Ok(list))
            .On(ConfigPath, Config());
        var (client, _) = Create(http);
        var market = await client.GetSpotMarketAsync("BTC", "USDT");

        Assert.Equal(listed ? "BTC-USDT" : null, market?.Symbol);
        Assert.Equal("/api/v5/account/instruments?instType=SPOT&instId=BTC-USDT", http.Requests[0].Uri.PathAndQuery);
        Assert.Equal("/api/v5/account/instruments?instType=SPOT", http.Requests[1].Uri.PathAndQuery);
        AssertSigned(http.Requests[1], "GET");
        Assert.Equal(listed ? 3 : 2, http.Requests.Count);
    }

    [Theory]
    [InlineData("50011", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    [InlineData("50111", "Invalid OK-ACCESS-KEY", HttpStatusCode.Unauthorized)]
    [InlineData("50001", "Service temporarily unavailable", HttpStatusCode.ServiceUnavailable)]
    public async Task A_request_that_went_wrong_is_not_read_as_no_market(string code, string message, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal(code, ex.Code);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_rate_limit_answered_with_http_200_is_not_read_as_no_market()
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, """{"code":"50011","msg":"Too Many Requests","data":[]}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.True(ex.IsRateLimited);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("preopen")]
    [InlineData("post_only")]
    [InlineData("rebase")]
    [InlineData("settling")]
    [InlineData("test")]
    [InlineData("")]
    public async Task A_market_that_is_not_live_is_no_market(string state)
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument(state: state)}]")).On(ConfigPath, Config()));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Single(http.Requests);
    }

    [Fact]
    public void Reads_a_spot_row_only()
    {
        Assert.NotNull(OkxClient.ParseMarket(Json(Instrument())));
        Assert.Null(OkxClient.ParseMarket(Json(Instrument(instType: "MARGIN"))));
        // Limits OKX leaves empty are not limits.
        var bare = OkxClient.ParseMarket(Json("""{"instId":"BTC-USDT","baseCcy":"BTC","quoteCcy":"USDT","lotSz":"","minSz":"0","state":"live"}"""));
        Assert.NotNull(bare);
        Assert.Null(bare.MinAmount);
        Assert.Null(bare.AmountStep);
    }

    [Fact]
    public async Task A_row_of_another_pair_is_no_market()
    {
        var (client, _) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument("BTC-USDC")}]")).On(ConfigPath, Config()));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
    }

    [Theory]
    // The sample of the docs: only the dollar amount is filled.
    [InlineData("BTC-USDT", "1000000", "", "1000000")]
    [InlineData("BTC-USDT", "", "500000", "500000")]
    // Both: the smaller one holds.
    [InlineData("BTC-USDT", "1000000", "250000.5", "250000.5")]
    [InlineData("BTC-USDT", "100000", "250000", "100000")]
    [InlineData("BTC-USD", "1000000", "", "1000000")]
    // Nothing published, or a zero.
    [InlineData("BTC-USDT", "", "", null)]
    [InlineData("BTC-USDT", "0", "0", null)]
    // Dollar figures say nothing in units of another quote asset.
    [InlineData("BTC-EUR", "1000000", "1000000", null)]
    [InlineData("BTC-USDC", "1000000", "1000000", null)]
    [InlineData("ETH-BTC", "1000000", "1000000", null)]
    public void Passes_the_largest_market_order_on_only_where_the_quote_is_dollars(string instId, string maxMktAmt, string maxMktSz, string? expected)
    {
        var market = OkxClient.ParseMarket(Json(Instrument(instId, maxMktAmt: maxMktAmt, maxMktSz: maxMktSz)));
        decimal? wanted = expected is null ? null : D(expected);

        Assert.NotNull(market);
        Assert.Equal(wanted, market.MaxValue);
        // OKX has no limit in units of the base asset for a spot market order.
        Assert.Null(market.MaxAmount);
    }

    [Theory]
    // 1 Spot mode and 2 Futures mode trade spot in cash; 3 and 4 are the margin modes.
    [InlineData("1", true)]
    [InlineData("2", true)]
    [InlineData("3", false)]
    [InlineData("4", false)]
    // A mode this code does not know is not traded on a guess.
    [InlineData("5", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData("spot", false)]
    public async Task Only_the_two_cash_account_modes_are_sold_for(string acctLv, bool expected)
    {
        var (client, http) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument()}]")).On(ConfigPath, Config(acctLv)));
        Assert.Equal(expected, await client.GetSpotMarketAsync("BTC", "USDT") is not null);
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData("""[{"uid":"44705892343619584","perm":"read_only,trade","enableSpotBorrow":false}]""")]
    [InlineData("""[{"acctLv":null,"uid":"44705892343619584","enableSpotBorrow":false}]""")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task An_account_that_does_not_name_its_mode_is_not_sold_for(string config)
    {
        var (client, _) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument()}]")).On(ConfigPath, Ok(config)));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
    }

    [Theory]
    // Borrowing is off, or the account has no such switch.
    [InlineData("1", "false", true)]
    [InlineData("2", "false", true)]
    [InlineData("1", "\"false\"", true)]
    [InlineData("1", "null", true)]
    [InlineData("1", null, true)]
    // Borrowing is on: a sale must never open a loan.
    [InlineData("1", "true", false)]
    [InlineData("2", "true", false)]
    [InlineData("1", "\"true\"", false)]
    // An answer that can't be read is not taken for "off".
    [InlineData("1", "\"yes\"", false)]
    [InlineData("1", "\"\"", false)]
    // Off does not open a margin mode.
    [InlineData("3", "false", false)]
    public async Task An_account_that_may_borrow_in_spot_mode_is_not_sold_for(string acctLv, string? spotBorrow, bool expected)
    {
        var (client, _) = Create(new FakeHttp().On(InstrumentsPath, Ok($"[{Instrument()}]")).On(ConfigPath, Config(acctLv, spotBorrow)));
        Assert.Equal(expected, await client.GetSpotMarketAsync("BTC", "USDT") is not null);
    }

    // docs, "Place order", response example.
    private const string OrderPlaced = """
        {"code":"0","msg":"","data":[{"clOrdId":"oktswap6","ordId":"312269865356374016","tag":"","ts":"1695190491421","sCode":"0","sMsg":"","subCode":""}],
         "inTime":"1695190491421339","outTime":"1695190491423240"}
        """;

    [Fact]
    public async Task Sells_an_exact_base_amount_at_market()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, OrderPlaced));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 0.015m, ClientId = "xp7sell1" });

        Assert.Equal("312269865356374016", result.OrderId);
        // The answer says that the order was taken, not what it sold.
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Equal(0m, result.Received);
        Assert.Null(result.Fee);

        var req = Assert.Single(http.Requests);
        Assert.Equal(OrderPath, req.Uri.PathAndQuery);
        Assert.Equal(
            """{"instId":"BTC-USDT","tdMode":"cash","side":"sell","ordType":"market","sz":"0.015","tgtCcy":"base_ccy","banAmend":true,"clOrdId":"xp7sell1"}""",
            req.Body);
        AssertSigned(req, "POST");
    }

    [Fact]
    public async Task An_order_carries_a_deadline_five_seconds_on()
    {
        // OKX takes a request that is up to 30 seconds old, and a client order id is free again once its
        // order has ended. The deadline keeps a late request from being placed after the caller gave up on it.
        var (client, http) = Create(new FakeHttp().On(OrderPath, OrderPlaced));
        await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 0.015m, ClientId = "xp7sell1" });

        var req = Assert.Single(http.Requests);
        Assert.Equal(TimeSpan.FromSeconds(5), OkxClient.OrderDeadline);
        // 2026-12-12T12:00:05Z in Unix milliseconds.
        Assert.Equal("1797076805000", req.Headers["expTime"]);
        // The header is not part of what is signed.
        AssertSigned(req, "POST");
    }

    [Fact]
    public async Task Only_an_order_carries_a_deadline()
    {
        var http = new FakeHttp()
            .On(TransferStatePath, Ok("[]"))
            .On(TransferPath, Transferred)
            .On(WithdrawalsPath, Ok("[]"))
            .On(WithdrawPath, Ok("""[{"amt":"150.5","wdId":"67485","ccy":"USDT","clientId":"xp7wd1","chain":"USDT-TRC20"}]"""))
            .On(OrderPath, Ok($"[{Order("live", "0", "", "", "")}]"))
            .On(BalancePath, Ok("[]"));
        var (client, _) = Create(http);
        await MoneyRequest("transfer").Send(client);
        await MoneyRequest("withdraw").Send(client);
        await client.GetTransferAsync(null, "xp7move1", "USDT");
        await client.GetWithdrawalAsync(null, "xp7wd1", "USDT");
        await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell1");
        await client.GetTradingBalancesAsync(null);

        Assert.Equal(6, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.False(r.Headers.ContainsKey("expTime")));
    }

    [Fact]
    public async Task Refuses_to_sell_without_a_market_or_a_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, OrderPlaced));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = null!, Amount = 1m, ClientId = "xp7sell1" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt with { Symbol = " " }, Amount = 1m, ClientId = "xp7sell1" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = " " }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("0.123456789", "0.123456789")]
    [InlineData("1.50000000", "1.5")]
    [InlineData("0.00000001", "0.00000001")]
    [InlineData("25000", "25000")]
    public void Sends_the_amount_as_it_is(string amount, string sent)
    {
        var body = Json(OkxClient.SellBody(new SpotSellRequest { Market = BtcUsdt, Amount = D(amount), ClientId = "xp7sell2" }));
        Assert.Equal(sent, body.GetProperty("sz").GetString());
        // A size in the base asset, and no selling less than asked when the balance is short.
        Assert.Equal("base_ccy", body.GetProperty("tgtCcy").GetString());
        Assert.Equal(JsonValueKind.True, body.GetProperty("banAmend").ValueKind);
        Assert.False(body.TryGetProperty("px", out _));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Refuses_to_sell_an_amount_that_is_not_positive(string amount)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, OrderPlaced));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = D(amount), ClientId = "xp7sell3" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    // The top level only says that something failed; the row says what.
    [InlineData("1", "Operation failed.")]
    // The same row under a top level that reports no error.
    [InlineData("0", "")]
    public async Task A_refused_order_is_an_error_with_the_reason_of_its_row(string code, string msg)
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, $$"""
            {"code":"{{code}}","msg":"{{msg}}","data":[{"clOrdId":"xp7sell4","ordId":"","tag":"","ts":"1695190491421",
             "sCode":"51008","sMsg":"Order failed. Insufficient BTC balance in account.","subCode":""}],
             "inTime":"1695190491421339","outTime":"1695190491423240"}
            """));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell4" }));
        Assert.Equal("51008", ex.Code);
        Assert.Contains("Insufficient BTC balance", ex.ExchangeMessage);
        Assert.False(ex.IsRateLimited);
        Assert.False(ex.IsAuthenticationError);
    }

    [Fact]
    public async Task An_error_without_rows_keeps_the_code_of_the_answer()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath,
            """{"code":"50011","msg":"Too Many Requests","data":[]}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell5" }));
        Assert.Equal("50011", ex.Code);
        Assert.Equal("Too Many Requests", ex.ExchangeMessage);
        Assert.True(ex.IsRateLimited);
    }

    [Fact]
    public async Task An_error_never_carries_the_secret_or_the_passphrase()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, $$"""
            {"code":"1","msg":"Operation failed.","data":[{"clOrdId":"xp7sell6","ordId":"","sCode":"51000","sMsg":"Parameter {{Passphrase}} {{Secret}} error"}]}
            """));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell6" }));
        Assert.Equal("51000", ex.Code);
        Assert.DoesNotContain(Passphrase, ex.Message);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.Contains("***", ex.ExchangeMessage);
    }

    [Fact]
    public async Task An_accepted_order_without_an_id_is_an_open_outcome_that_the_client_id_resolves()
    {
        var http = new FakeHttp()
            .On(r => r.Method == HttpMethod.Post ? Ok("""[{"clOrdId":"xp7sell7","sCode":"0","sMsg":""}]""") : null)
            .On(OrderPath, Ok($"[{Order("live", "0", "", "0", "USDT", clOrdId: "xp7sell7")}]"));
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell7" }));
        // OKX took the order. Not knowing its id is no refusal, and the client id is never handed out as one.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);

        var order = await client.GetOrderAsync(BtcUsdt, null, "xp7sell7");
        Assert.Equal("680800019749904384", order!.OrderId);
        Assert.Equal("/api/v5/trade/order?instId=BTC-USDT&clOrdId=xp7sell7", http.Requests[1].Uri.PathAndQuery);
    }

    private static string Order(string state, string accFillSz, string avgPx, string fee, string feeCcy,
        string ordId = "680800019749904384", string clOrdId = "") =>
        $$"""
        {"accFillSz":"{{accFillSz}}","avgPx":"{{avgPx}}","cTime":"1708587373361","category":"normal","ccy":"","clOrdId":"{{clOrdId}}",
         "fee":"{{fee}}","feeCcy":"{{feeCcy}}","fillPx":"{{avgPx}}","fillSz":"{{accFillSz}}","fillTime":"1708587373361","instId":"BTC-USDT",
         "instType":"SPOT","lever":"","ordId":"{{ordId}}","ordType":"market","pnl":"0","posSide":"net","px":"","rebate":"0","rebateCcy":"BTC",
         "reduceOnly":"false","side":"sell","source":"","state":"{{state}}","sz":"1","tag":"","tdMode":"cash","tgtCcy":"base_ccy",
         "tradeId":"744876980","uTime":"1708587373362"}
        """;

    [Fact]
    public async Task Reads_the_filled_order_of_the_docs()
    {
        // docs, "Get order details": a filled market order, here with the fields the client reads.
        var (client, http) = Create(new FakeHttp().On(OrderPath, Ok("""
            [{"accFillSz":"0.00192834","avgPx":"51858","cTime":"1708587373361","category":"normal","ccy":"","clOrdId":"","fee":"-0.00000192834",
              "feeCcy":"BTC","fillPx":"51858","fillSz":"0.00192834","fillTime":"1708587373361","instId":"BTC-USDT","instType":"SPOT","lever":"",
              "ordId":"680800019749904384","ordType":"market","pnl":"0","posSide":"net","px":"","rebate":"0","rebateCcy":"USDT","reduceOnly":"false",
              "side":"buy","source":"","state":"filled","sz":"100","tag":"","tdMode":"cash","tgtCcy":"quote_ccy","tradeId":"744876980","uTime":"1708587373362"}]
            """)));
        var order = await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell8");

        Assert.NotNull(order);
        Assert.Equal("680800019749904384", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal("filled", order.RawStatus);
        Assert.Equal(0.00192834m, order.Sold);
        // Filled size times average price: OKX reports no total.
        Assert.Equal(99.9998557200m, order.Received);
        // A charged fee is written negative.
        Assert.Equal(0.00000192834m, order.Fee);
        Assert.Equal("BTC", order.FeeAsset);

        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/trade/order?instId=BTC-USDT&ordId=680800019749904384", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Looks_an_order_up_by_the_client_id_when_there_is_no_id()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("filled", "1", "60000.5", "-60.0005", "USDT", clOrdId: "xp7sell9")}]")));
        var order = await client.GetOrderAsync(BtcUsdt, null, "xp7sell9");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(1m, order.Sold);
        Assert.Equal(60000.5m, order.Received);
        Assert.Equal(60.0005m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/trade/order?instId=BTC-USDT&clOrdId=xp7sell9", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task An_order_that_is_still_working_is_pending()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("live", "0", "", "", "")}]")));
        var order = await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell10");
        Assert.Equal(SpotOrderState.Pending, order!.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);

        var (partly, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("partially_filled", "0.4", "60000", "-24", "USDT")}]")));
        var filling = await partly.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell10");
        Assert.Equal(SpotOrderState.Pending, filling!.State);
        Assert.Equal(0.4m, filling.Sold);
    }

    [Fact]
    public async Task An_order_the_book_could_only_fill_in_part_is_done_with_what_it_sold()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("canceled", "0.4", "60000", "-24", "USDT")}]")));
        var order = await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell11");
        Assert.Equal(SpotOrderState.Done, order!.State);
        Assert.Equal("canceled", order.RawStatus);
        Assert.Equal(0.4m, order.Sold);
        Assert.Equal(24000m, order.Received);
        Assert.Equal(24m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);
    }

    [Fact]
    public async Task An_order_that_ended_with_nothing_sold_failed()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("canceled", "0", "", "0", "USDT")}]")));
        var order = await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell12");
        Assert.Equal(SpotOrderState.Failed, order!.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal(0m, order.Fee);
    }

    [Theory]
    // Still working.
    [InlineData("live", "0", SpotOrderState.Pending)]
    [InlineData("partially_filled", "0.4", SpotOrderState.Pending)]
    // Ended with something sold.
    [InlineData("filled", "1", SpotOrderState.Done)]
    [InlineData("canceled", "0.4", SpotOrderState.Done)]
    [InlineData("mmp_canceled", "0.4", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("canceled", "0", SpotOrderState.Failed)]
    [InlineData("mmp_canceled", "0", SpotOrderState.Failed)]
    // Not to be placed: never an end, and never "nothing sold" without a figure.
    [InlineData("canceled", null, SpotOrderState.Pending)]
    [InlineData("filled", "0", SpotOrderState.Pending)]
    [InlineData("something_new", "1", SpotOrderState.Pending)]
    [InlineData(null, "1", SpotOrderState.Pending)]
    public void Maps_order_states(string? state, string? filled, SpotOrderState expected)
    {
        decimal? sold = filled is null ? null : D(filled);
        Assert.Equal(expected, OkxClient.MapOrderState(state, sold));
    }

    [Fact]
    public void A_rebate_is_a_negative_fee()
    {
        var order = OkxClient.ParseOrder(Json(Order("filled", "1", "60000", "0.3", "USDT")));
        Assert.Equal(-0.3m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);
    }

    private const string NoSuchOrder = """{"code":"51603","msg":"Order does not exist","data":[]}""";

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task An_order_okx_does_not_know_under_the_client_id_is_null(HttpStatusCode status)
    {
        // The one proof of absence: asked for exactly this client id, OKX says the order does not exist.
        var (client, http) = Create(new FakeHttp().On(OrderPath, NoSuchOrder, status));
        Assert.Null(await client.GetOrderAsync(BtcUsdt, null, "xp7never"));
        Assert.Null(await client.GetOrderAsync(BtcUsdt, "", "xp7never"));
        Assert.All(http.Requests, r => Assert.Equal("/api/v5/trade/order?instId=BTC-USDT&clOrdId=xp7never", r.Uri.PathAndQuery));
    }

    [Fact]
    public async Task An_order_okx_named_itself_is_never_missing()
    {
        // OKX gave the id out, so the order exists. A lookup that does not hold it is "ask again", not
        // "nothing was sold": a null would let the caller sell a second time.
        foreach (var answer in new[] { NoSuchOrder, Ok("[]") })
        {
            var (client, _) = Create(new FakeHttp().On(OrderPath, answer));
            var order = await client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell13");

            Assert.NotNull(order);
            Assert.Equal("680800019749904384", order.OrderId);
            Assert.Equal(SpotOrderState.Pending, order.State);
            Assert.Equal(OkxClient.NotListed, order.RawStatus);
            Assert.Equal(0m, order.Sold);
            Assert.Equal(0m, order.Received);
        }
    }

    [Fact]
    public async Task An_empty_list_is_not_how_okx_says_that_an_order_does_not_exist()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok("[]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7never"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Another_order_is_never_read_as_the_one_asked_for_or_as_unknown()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("filled", "1", "60000", "-60", "USDT", ordId: "111", clOrdId: "other")}]")));
        Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7sell13"))).OutcomeUnknown);
        Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell13"))).OutcomeUnknown);

        foreach (var odd in new[] { Ok("""{"rows":[]}"""), """{"code":"0","msg":""}""", "{}" })
        {
            var (strange, _) = Create(new FakeHttp().On(OrderPath, odd));
            Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => strange.GetOrderAsync(BtcUsdt, null, "xp7sell13"))).OutcomeUnknown);
            Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => strange.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell13"))).OutcomeUnknown);
        }
    }

    [Fact]
    public async Task An_order_under_the_asked_id_with_another_client_id_is_not_the_order_asked_for()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{Order("filled", "1", "60000", "-60", "USDT", clOrdId: "other")}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, "680800019749904384", "xp7sell13"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Two_orders_under_one_client_id_cannot_be_told_apart()
    {
        var two = Ok($"[{Order("filled", "1", "60000", "-60", "USDT", ordId: "111", clOrdId: "xp7sell13")},{Order("canceled", "0", "", "0", "USDT", ordId: "222", clOrdId: "xp7sell13")}]");
        var (client, _) = Create(new FakeHttp().On(OrderPath, two));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7sell13"));
        Assert.True(ex.OutcomeUnknown);

        // The same order listed twice is one order.
        var same = Ok($"[{Order("filled", "1", "60000", "-60", "USDT", ordId: "111", clOrdId: "xp7sell13")},{Order("filled", "1", "60000", "-60", "USDT", ordId: "111", clOrdId: "xp7sell13")}]");
        var (again, _) = Create(new FakeHttp().On(OrderPath, same));
        Assert.Equal("111", (await again.GetOrderAsync(BtcUsdt, null, "xp7sell13"))!.OrderId);
    }

    [Theory]
    [InlineData("accFillSz", "a lot")]
    [InlineData("avgPx", "sixty thousand")]
    [InlineData("fee", "-0,06")]
    [InlineData("accFillSz", "99999999999999999999999999999999999999")]
    [InlineData("ordId", "")]
    public async Task A_listed_order_that_cannot_be_read_is_neither_missing_nor_refused(string field, string value)
    {
        var row = Order("filled", "1", "60000", "-60", "USDT", clOrdId: "xp7sell13");
        var broken = System.Text.RegularExpressions.Regex.Replace(row, $"\"{field}\":\"[^\"]*\"", $"\"{field}\":\"{value}\"");
        var (client, _) = Create(new FakeHttp().On(OrderPath, Ok($"[{broken}]")));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7sell13"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Theory]
    [InlineData("filled", "")]
    [InlineData("filled", "0")]
    [InlineData("canceled", "")]
    public void A_sale_is_never_reported_as_done_with_nothing_received(string state, string avgPx)
    {
        // Something was sold, but OKX gives no price for it yet: the proceeds are not known.
        var order = OkxClient.ParseOrder(Json(Order(state, "0.4", avgPx, "-24", "USDT")));
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0.4m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal(state, order.RawStatus);
    }

    [Fact]
    public async Task Another_error_of_the_order_lookup_is_not_read_as_unknown_order()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, """{"code":"50011","msg":"Too Many Requests","data":[]}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7sell14"));
        Assert.True(ex.IsRateLimited);
    }

    // docs, "Funds transfer", response example.
    private const string Transferred =
        """{"code":"0","msg":"","data":[{"transId":"754147","ccy":"USDT","clientId":"","from":"6","amt":"0.1","to":"18"}]}""";

    [Fact]
    public async Task Moves_funds_to_the_trading_account()
    {
        var (client, http) = Create(new FakeHttp().On(TransferPath, Transferred));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "usdt", Amount = 0.1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move1"
        });

        Assert.Equal("754147", result.TransferId);
        // The answer does not necessarily reflect the result; the state call does.
        Assert.Equal(WalletTransferState.Pending, result.State);

        var req = Assert.Single(http.Requests);
        Assert.Equal(TransferPath, req.Uri.PathAndQuery);
        Assert.Equal("""{"type":"0","ccy":"USDT","amt":"0.1","from":"6","to":"18","clientId":"xp7move1"}""", req.Body);
        AssertSigned(req, "POST");
    }

    [Fact]
    public async Task Moves_funds_back_to_the_funding_account()
    {
        var (client, http) = Create(new FakeHttp().On(TransferPath, Ok("""[{"transId":"754148","ccy":"USDT","clientId":"xp7move2","from":"18","amt":"812.25","to":"6"}]""")));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 812.2500m, From = WalletKind.Trading, To = WalletKind.Funding, ClientId = "xp7move2"
        });

        Assert.Equal(new WalletTransferResult("754148", WalletTransferState.Pending), result);
        Assert.Equal("""{"type":"0","ccy":"USDT","amt":"812.25","from":"18","to":"6","clientId":"xp7move2"}""", Assert.Single(http.Requests).Body);
    }

    [Fact]
    public async Task An_accepted_transfer_without_an_id_is_an_open_outcome_that_the_client_id_resolves()
    {
        var http = new FakeHttp()
            .On(TransferStatePath, Ok("""[{"amt":"5","ccy":"USDT","clientId":"xp7move3","from":"6","state":"success","to":"18","transId":"754149","type":"0"}]"""))
            .On(TransferPath, Ok("""[{"ccy":"USDT","clientId":"xp7move3","from":"6","amt":"5","to":"18"}]"""));
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 5m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move3"
        }));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);

        var state = await client.GetTransferAsync(null, "xp7move3", "USDT");
        Assert.Equal(new WalletTransferResult("754149", WalletTransferState.Done), state);
        Assert.Equal("/api/v5/asset/transfer-state?clientId=xp7move3&type=0", http.Requests[1].Uri.PathAndQuery);
    }

    [Fact]
    public async Task Refuses_a_transfer_that_makes_no_sense()
    {
        var (client, http) = Create(new FakeHttp().On(TransferPath, Transferred));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Funding, ClientId = "xp7move4"
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 0m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move4"
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = -2m, From = WalletKind.Trading, To = WalletKind.Funding, ClientId = "xp7move4"
        }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("58350", "Insufficient balance.", HttpStatusCode.OK)]
    [InlineData("58112", "Your fund transfer failed. Please try again later", HttpStatusCode.OK)]
    [InlineData("51000", "Parameter amt error", HttpStatusCode.BadRequest)]
    [InlineData("50102", "Timestamp request expired", HttpStatusCode.BadRequest)]
    [InlineData("1", "Operation failed.", HttpStatusCode.OK)]
    public async Task A_failure_answer_to_a_transfer_is_no_proof_that_nothing_moved(string code, string message, HttpStatusCode status)
    {
        // OKX on this call: "The success or failure of the request does not necessarily reflect the actual
        // transfer result." The error keeps its code and text, but it is not a refusal.
        var (client, http) = Create(new FakeHttp().On(TransferPath, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => MoneyRequest("transfer").Send(client));

        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.Equal(status, ex.HttpStatus);
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, TransferPath);
    }

    [Fact]
    public async Task Reads_the_state_of_a_transfer_by_its_id()
    {
        // docs, "Get funds transfer state", response example.
        var (client, http) = Create(new FakeHttp().On(TransferStatePath, Ok("""
            [{"amt":"1.5","ccy":"USDT","clientId":"","from":"18","instId":"","state":"success","subAcct":"test","to":"6","toInstId":"","transId":"1","type":"1"}]
            """)));
        var state = await client.GetTransferAsync("1", "xp7move6", "USDT");

        Assert.Equal(new WalletTransferResult("1", WalletTransferState.Done), state);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/asset/transfer-state?transId=1&type=0", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Reads_the_state_of_a_transfer_by_the_client_id_when_there_is_no_id()
    {
        var (client, http) = Create(new FakeHttp().On(TransferStatePath, Ok("""
            [{"amt":"0.1","ccy":"USDT","clientId":"xp7move7","from":"6","instId":"","state":"pending","subAcct":"","to":"18","toInstId":"","transId":"754147","type":"0"}]
            """)));
        var state = await client.GetTransferAsync(null, "xp7move7", "USDT");

        Assert.Equal(new WalletTransferResult("754147", WalletTransferState.Pending), state);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/asset/transfer-state?clientId=xp7move7&type=0", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Theory]
    [InlineData("success", WalletTransferState.Done)]
    [InlineData("pending", WalletTransferState.Pending)]
    [InlineData("failed", WalletTransferState.Failed)]
    // Not to be placed: the caller looks at the balances.
    [InlineData("canceled", WalletTransferState.Unknown)]
    [InlineData("Success", WalletTransferState.Unknown)]
    [InlineData("", WalletTransferState.Unknown)]
    [InlineData(null, WalletTransferState.Unknown)]
    public void Maps_transfer_states(string? state, WalletTransferState expected) =>
        Assert.Equal(expected, OkxClient.MapTransferState(state));

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"rows":[]}""")]
    [InlineData("null")]
    public async Task A_transfer_okx_lists_nothing_for_is_unknown_and_never_missing(string data)
    {
        // An empty answer is no proof of absence here: OKX documents no answer that means "no such transfer",
        // and a null would let the caller move the funds a second time.
        var (client, _) = Create(new FakeHttp().On(TransferStatePath, Ok(data)));
        Assert.Equal(new WalletTransferResult("754147", WalletTransferState.Unknown), await client.GetTransferAsync("754147", "xp7never", "USDT"));
        Assert.Equal(new WalletTransferResult(null, WalletTransferState.Unknown), await client.GetTransferAsync(null, "xp7never", "USDT"));
    }

    [Fact]
    public async Task A_transfer_lookup_that_does_not_tell_is_unknown()
    {
        // The code for a transfer OKX does not know is not documented, so a refusal is not "no such transfer".
        var (refused, _) = Create(new FakeHttp().On(TransferStatePath, """{"code":"51000","msg":"Parameter transId error","data":[]}"""));
        Assert.Equal(new WalletTransferResult("754147", WalletTransferState.Unknown), await refused.GetTransferAsync("754147", "xp7move8", "USDT"));
        Assert.Equal(new WalletTransferResult(null, WalletTransferState.Unknown), await refused.GetTransferAsync(null, "xp7move8", "USDT"));

        // Rows of other transfers say nothing about the one that was asked for.
        var (others, _) = Create(new FakeHttp().On(TransferStatePath, Ok("""[{"amt":"1.5","ccy":"USDT","clientId":"other","state":"success","transId":"1","type":"0"}]""")));
        Assert.Equal(new WalletTransferResult("754147", WalletTransferState.Unknown), await others.GetTransferAsync("754147", "xp7move8", "USDT"));
        Assert.Equal(new WalletTransferResult(null, WalletTransferState.Unknown), await others.GetTransferAsync(null, "xp7move8", "USDT"));

        // Two transfers under one client id: OKX does not say that it turns a repeated client id down.
        var (two, _) = Create(new FakeHttp().On(TransferStatePath, Ok("""
            [{"amt":"5","ccy":"USDT","clientId":"xp7move8","state":"success","transId":"1","type":"0"},
             {"amt":"5","ccy":"USDT","clientId":"xp7move8","state":"failed","transId":"2","type":"0"}]
            """)));
        Assert.Equal(new WalletTransferResult(null, WalletTransferState.Unknown), await two.GetTransferAsync(null, "xp7move8", "USDT"));
    }

    [Theory]
    [InlineData("50011", HttpStatusCode.TooManyRequests)]
    [InlineData("50011", HttpStatusCode.OK)]
    [InlineData("50111", HttpStatusCode.Unauthorized)]
    [InlineData("50113", HttpStatusCode.OK)]
    [InlineData("50001", HttpStatusCode.ServiceUnavailable)]
    [InlineData("50013", HttpStatusCode.OK)]
    [InlineData("50026", HttpStatusCode.OK)]
    [InlineData("50102", HttpStatusCode.BadRequest)]
    [InlineData("50014", HttpStatusCode.OK)]
    public async Task A_transfer_lookup_that_went_wrong_is_an_error(string code, HttpStatusCode status)
    {
        // The key, the rate limit, a fault at OKX, the request itself: none of these is about the transfer,
        // so the lookup failed and can be asked again. It is not turned into a state.
        var (client, _) = Create(new FakeHttp().On(TransferStatePath, $$"""{"code":"{{code}}","msg":"Request failed","data":[]}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTransferAsync("754147", "xp7move9", "USDT"));
        Assert.Equal(code, ex.Code);
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTransferAsync(null, "xp7move9", "USDT"));
    }

    // docs, "Get balance", response example: the account row with its one currency.
    private const string TradingBalances = """
        [{"adjEq":"55415.624719833286","availEq":"624719833286","borrowFroz":"0","details":[
            {"availBal":"4834.317093622894","availEq":"4834.3170936228935","borrowFroz":"0","cashBal":"4850.435693622894","ccy":"USDT",
             "crossLiab":"0","disEq":"4991.542013297616","eq":"4992.890093622894","eqUsd":"4991.542013297616","fixedBal":"0",
             "frozenBal":"158.573","imr":"","interest":"0","isoEq":"0","isoLiab":"0","isoUpl":"0","liab":"0","maxLoan":"0","mgnRatio":"",
             "mmr":"","notionalLever":"","ordFrozen":"0","spotInUseAmt":"","stgyEq":"150","twap":"0","uTime":"1705449605015","upl":"-7.545600000000006"}
          ],"imr":"8.57068529","isoEq":"0","mgnRatio":"143682.59776662575","mmr":"0.3428274116","notionalUsd":"85.7068529","ordFroz":"0",
          "totalEq":"55837.43556134779","uTime":"1705474164160","upl":"-7.543562688000006"}]
        """;

    [Fact]
    public async Task Reads_the_available_trading_balances()
    {
        var (client, http) = Create(new FakeHttp().On(BalancePath, Ok(TradingBalances)));
        var balances = await client.GetTradingBalancesAsync(null);

        // What is free to sell, not the cash balance with what open orders hold.
        Assert.Equal(new AssetBalance("USDT", 4834.317093622894m), Assert.Single(balances));
        var req = Assert.Single(http.Requests);
        Assert.Equal(BalancePath, req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Asks_only_for_the_wanted_trading_balances()
    {
        var (client, http) = Create(new FakeHttp().On(BalancePath, Ok("""
            [{"details":[{"availBal":"0.25","ccy":"BTC"},{"availBal":"0","ccy":"ETH"},{"availBal":"12","ccy":"USDT"}],"totalEq":"1"}]
            """)));
        var balances = await client.GetTradingBalancesAsync(["btc", "ETH"]);

        // Nothing free of ETH, and USDT was not asked for.
        Assert.Equal(new AssetBalance("BTC", 0.25m), Assert.Single(balances));
        var req = Assert.Single(http.Requests);
        Assert.Equal(BalancePath, req.Uri.AbsolutePath);
        Assert.Equal("BTC,ETH", req.Query("ccy"));
        AssertSigned(req, "GET");
    }

    [Fact]
    public async Task Reads_every_trading_balance_when_more_are_wanted_than_one_request_takes()
    {
        var (client, http) = Create(new FakeHttp().On(BalancePath, Ok("""[{"details":[{"availBal":"3","ccy":"A7"},{"availBal":"4","ccy":"ZZ"}]}]""")));
        var wanted = Enumerable.Range(1, 21).Select(i => $"A{i}").ToArray();
        var balances = await client.GetTradingBalancesAsync(wanted);

        Assert.Equal(new AssetBalance("A7", 3m), Assert.Single(balances));
        Assert.Equal(BalancePath, Assert.Single(http.Requests).Uri.PathAndQuery);
    }

    [Fact]
    public async Task An_empty_trading_account_has_no_balances()
    {
        var (client, _) = Create(new FakeHttp().On(BalancePath, Ok("""[{"details":[],"totalEq":"0"}]""")));
        Assert.Empty(await client.GetTradingBalancesAsync(null));
    }

    // docs, "Get withdrawal history", response example.
    private const string WithdrawalSample = """
        {"note":"","chain":"ETH-Ethereum","fee":"0.007","feeCcy":"ETH","ccy":"ETH","clientId":"","toAddrType":"1","amt":"0.029809",
         "txId":"0x35c******b360a174d","from":"156****359","areaCodeFrom":"86","to":"0xa30d1fab********7CF18C7B6C579","areaCodeTo":"",
         "state":"2","ts":"1655251200000","nonTradableAsset":false,"wdId":"15447421"}
        """;

    private static string Withdrawal(string state, string wdId = "15447421", string clientId = "xp7wd1", string feeCcy = "USDT") =>
        $$"""
        {"note":"","chain":"USDT-TRC20","fee":"1.5","feeCcy":"{{feeCcy}}","ccy":"USDT","clientId":"{{clientId}}","toAddrType":"1","amt":"250",
         "txId":"","from":"","areaCodeFrom":"","to":"TXabc","areaCodeTo":"","state":"{{state}}","ts":"1655251200000","nonTradableAsset":false,"wdId":"{{wdId}}"}
        """;

    [Fact]
    public async Task Looks_a_withdrawal_up_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{WithdrawalSample}]")));
        var status = await client.GetWithdrawalAsync("15447421", "xp7wd1", "ETH");

        Assert.NotNull(status);
        Assert.Equal("15447421", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("2", status.RawStatus);
        Assert.Equal("0x35c******b360a174d", status.TxId);
        Assert.Equal(0.007m, status.Fee);
        Assert.Equal(0.029809m, status.Amount);

        var req = Assert.Single(http.Requests);
        // Neither a currency nor a time range narrows the search.
        Assert.Equal("/api/v5/asset/withdrawal-history?wdId=15447421", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Looks_a_withdrawal_up_by_the_client_id_when_there_is_no_id(string? withdrawalId)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("1")}]")));
        var status = await client.GetWithdrawalAsync(withdrawalId, "xp7wd1", "USDT");

        Assert.NotNull(status);
        Assert.Equal("15447421", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Null(status.TxId);
        Assert.Equal(1.5m, status.Fee);
        Assert.Equal(250m, status.Amount);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v5/asset/withdrawal-history?clientId=xp7wd1", req.Uri.PathAndQuery);
        AssertSigned(req, "GET");
    }

    [Theory]
    // Ends.
    [InlineData("2", WithdrawalState.Completed)]  // success
    [InlineData("-1", WithdrawalState.Failed)]    // failed
    [InlineData("-2", WithdrawalState.Failed)]    // canceled
    // On its way.
    [InlineData("-3", WithdrawalState.Pending)]   // canceling
    [InlineData("0", WithdrawalState.Pending)]    // waiting withdrawal
    [InlineData("1", WithdrawalState.Pending)]    // broadcasting
    [InlineData("4", WithdrawalState.Pending)]    // waiting manual review
    [InlineData("5", WithdrawalState.Pending)]
    [InlineData("6", WithdrawalState.Pending)]
    [InlineData("8", WithdrawalState.Pending)]
    [InlineData("9", WithdrawalState.Pending)]
    [InlineData("12", WithdrawalState.Pending)]
    [InlineData("7", WithdrawalState.Pending)]    // approved
    [InlineData("10", WithdrawalState.Pending)]   // waiting transfer
    [InlineData("15", WithdrawalState.Pending)]   // pending transaction validation
    [InlineData("16", WithdrawalState.Pending)]   // delayed by local law
    [InlineData("17", WithdrawalState.Pending)]   // waiting for the travel-rule vendor
    [InlineData("19", WithdrawalState.Pending)]   // not enough in the hot wallet
    // Not on the list.
    [InlineData("3", WithdrawalState.Unknown)]
    [InlineData("99", WithdrawalState.Unknown)]
    [InlineData("", WithdrawalState.Unknown)]
    public void Maps_withdrawal_states(string state, WithdrawalState expected)
    {
        var parsed = OkxClient.ParseWithdrawal(Json(Withdrawal(state)));
        Assert.Equal(expected, parsed.State);
        Assert.Equal(state, parsed.RawStatus);
    }

    [Fact]
    public void A_fee_in_another_currency_is_not_given_as_the_fee_of_the_asset()
    {
        var parsed = OkxClient.ParseWithdrawal(Json(Withdrawal("2", feeCcy: "TRX")));
        Assert.Null(parsed.Fee);
        Assert.Equal(250m, parsed.Amount);

        var unnamed = OkxClient.ParseWithdrawal(Json(Withdrawal("2", feeCcy: "")));
        Assert.Equal(1.5m, unnamed.Fee);
    }

    [Theory]
    [InlineData("\"wdId\":\"15447421\"", "\"wdId\":\"\"")]
    [InlineData("\"amt\":\"250\"", "\"amt\":\"a lot\"")]
    [InlineData("\"fee\":\"1.5\"", "\"fee\":\"1,5\"")]
    public async Task A_listed_withdrawal_that_cannot_be_read_is_neither_missing_nor_refused(string field, string broken)
    {
        // The withdrawal exists. The client id is never handed out in place of an id OKX did not give.
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("1").Replace(field, broken, StringComparison.Ordinal)}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp7wd1", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Fact]
    public async Task A_withdrawal_okx_lists_nothing_for_under_the_client_id_is_null()
    {
        // Asked for exactly this client id, OKX listed nothing: the one proof that it was never taken.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok("[]")));
        Assert.Null(await client.GetWithdrawalAsync(null, "xp7never", "USDT"));
        Assert.Equal("/api/v5/asset/withdrawal-history?clientId=xp7never", Assert.Single(http.Requests).Uri.PathAndQuery);
    }

    [Fact]
    public async Task A_withdrawal_okx_named_itself_is_never_missing()
    {
        // OKX gave the id out, so the withdrawal exists even when the history does not list it.
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Ok("[]")));
        var status = await client.GetWithdrawalAsync("15447421", "xp7never", "USDT");

        Assert.NotNull(status);
        Assert.Equal("15447421", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal(OkxClient.NotListed, status.RawStatus);
        Assert.Null(status.TxId);
    }

    [Fact]
    public async Task Other_withdrawals_are_never_read_as_the_one_asked_for_or_as_unknown()
    {
        // The filter was not applied: the answer says nothing about the withdrawal that was asked for.
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("2", wdId: "111", clientId: "other")},{WithdrawalSample}]")));
        Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp7wd1", "USDT"))).OutcomeUnknown);
        Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("222", "xp7wd1", "USDT"))).OutcomeUnknown);

        foreach (var odd in new[] { Ok("""{"rows":[]}"""), """{"code":"0","msg":""}""", "{}" })
        {
            var (strange, _) = Create(new FakeHttp().On(WithdrawalsPath, odd));
            Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => strange.GetWithdrawalAsync(null, "xp7wd1", "USDT"))).OutcomeUnknown);
            Assert.True((await Assert.ThrowsAsync<ExchangeApiException>(() => strange.GetWithdrawalAsync("15447421", "xp7wd1", "USDT"))).OutcomeUnknown);
        }
    }

    [Fact]
    public async Task Two_withdrawals_under_one_client_id_cannot_be_told_apart()
    {
        // The client id is a lookup key, not a guard against a second withdrawal.
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("2", wdId: "111")},{Withdrawal("1", wdId: "222")}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp7wd1", "USDT"));
        Assert.True(ex.OutcomeUnknown);

        // By OKX's own id the same two rows are no riddle.
        Assert.Equal(WithdrawalState.Pending, (await client.GetWithdrawalAsync("222", "xp7wd1", "USDT"))!.State);
    }

    [Fact]
    public async Task Picks_the_asked_withdrawal_out_of_several()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath,
            Ok($"[{Withdrawal("2", wdId: "111", clientId: "other")},{Withdrawal("-1", wdId: "222")}]")));
        var status = await client.GetWithdrawalAsync(null, "xp7wd1", "USDT");
        Assert.Equal("222", status!.WithdrawalId);
        Assert.Equal(WithdrawalState.Failed, status.State);
    }

    [Fact]
    public async Task A_failed_withdrawal_lookup_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath,
            """{"code":"50111","msg":"Invalid OK-ACCESS-KEY","data":[]}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("15447421", "xp7wd1", "USDT"));
        Assert.Equal("50111", ex.Code);
        Assert.True(ex.IsAuthenticationError);
    }

    /// <summary>The three requests that move money on OKX, each with the path it is posted to.</summary>
    private static (string Path, Func<OkxClient, Task> Send) MoneyRequest(string name) => name switch
    {
        "sell" => (OrderPath, c => c.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell1" })),
        "withdraw" => (WithdrawPath, c => c.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = 150.5m, ClientId = "xp7wd1"
        })),
        "transfer" => (TransferPath, c => c.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 5m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move1"
        })),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary>The request that moves money went out exactly once, and nothing else did.</summary>
    private static RecordedRequest AssertSentOnce(FakeHttp http, string path)
    {
        var sent = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(path, sent.Uri.AbsolutePath);
        return sent;
    }

    [Theory]
    [InlineData("sell", HttpStatusCode.InternalServerError)]
    [InlineData("sell", HttpStatusCode.BadGateway)]
    [InlineData("sell", HttpStatusCode.ServiceUnavailable)]
    [InlineData("sell", HttpStatusCode.GatewayTimeout)]
    [InlineData("sell", HttpStatusCode.RequestTimeout)]
    [InlineData("withdraw", HttpStatusCode.InternalServerError)]
    [InlineData("withdraw", HttpStatusCode.BadGateway)]
    [InlineData("withdraw", HttpStatusCode.ServiceUnavailable)]
    [InlineData("withdraw", HttpStatusCode.GatewayTimeout)]
    [InlineData("withdraw", HttpStatusCode.RequestTimeout)]
    [InlineData("transfer", HttpStatusCode.InternalServerError)]
    [InlineData("transfer", HttpStatusCode.BadGateway)]
    [InlineData("transfer", HttpStatusCode.ServiceUnavailable)]
    [InlineData("transfer", HttpStatusCode.GatewayTimeout)]
    [InlineData("transfer", HttpStatusCode.RequestTimeout)]
    public async Task A_server_error_leaves_the_outcome_open_and_the_request_is_sent_once(string request, HttpStatusCode status)
    {
        foreach (var body in new[]
                 {
                     "<html><body>502 Bad Gateway</body></html>",
                     """{"code":"50001","msg":"Service temporarily unavailable. Try again later","data":[]}""",
                     """{"code":"50026","msg":"System error. Try again later.","data":[]}""",
                     """{"code":"58350","msg":"Insufficient balance.","data":[]}""",
                     """{"code":"1","msg":"Operation failed.","data":[{"clOrdId":"xp7sell1","ordId":"","sCode":"51008","sMsg":"Order failed. Insufficient BTC balance in account."}]}""",
                     "{}",
                     ""
                 })
        {
            var (path, send) = MoneyRequest(request);
            var (client, http) = Create(new FakeHttp().On(path, body, status));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            Assert.Equal(status, ex.HttpStatus);
            Assert.DoesNotContain(Secret, ex.Message);
            Assert.DoesNotContain(Passphrase, ex.Message);
            Assert.DoesNotContain("key123", ex.Message);
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("sell", "")]
    [InlineData("sell", "   ")]
    [InlineData("sell", "<html>")]
    [InlineData("sell", "{\"code\":\"0\",\"msg\":\"\",\"data\":[{\"clOrdId\":\"xp7sell1\",\"ordId\":\"3122")]
    [InlineData("withdraw", "")]
    [InlineData("withdraw", "   ")]
    [InlineData("withdraw", "<html>")]
    [InlineData("withdraw", "{\"code\":\"0\",\"msg\":\"\",\"data\":[{\"amt\":\"150.5\",\"wdId\":\"674")]
    [InlineData("transfer", "")]
    [InlineData("transfer", "   ")]
    [InlineData("transfer", "<html>")]
    [InlineData("transfer", "{\"code\":\"0\",\"msg\":\"\",\"data\":[{\"transId\":\"7541")]
    public async Task A_success_without_a_readable_body_leaves_the_outcome_open(string request, string body)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, body));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("""{"code":"0","msg":"","data":[]}""")]
    [InlineData("""{"code":"0","msg":"","data":[{}]}""")]
    [InlineData("""{"code":"0","msg":"","data":[{"ordId":"","wdId":"","transId":"","sCode":"0","sMsg":""}]}""")]
    [InlineData("""{"code":"0","msg":"","data":{"rows":[]}}""")]
    [InlineData("""{"code":"0","msg":"","data":null}""")]
    [InlineData("""{"code":"0","msg":""}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task An_accepted_request_whose_answer_names_nothing_leaves_the_outcome_open(string body)
    {
        foreach (var request in new[] { "sell", "withdraw", "transfer" })
        {
            var (path, send) = MoneyRequest(request);
            var (client, http) = Create(new FakeHttp().On(path, body));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

            // OKX answered with success, so this is no refusal. Nothing names what it took: look it up.
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("50004", "Endpoint request timeout (does not indicate success or failure of order, please check order status)")]
    [InlineData("50001", "Service temporarily unavailable. Try again later")]
    [InlineData("50005", "API is offline or unavailable")]
    [InlineData("50013", "System is busy, please try again later")]
    [InlineData("50026", "System error, please try again later.")]
    public async Task Codes_of_okx_that_do_not_say_what_happened_leave_the_outcome_open(string code, string message)
    {
        foreach (var request in new[] { "sell", "withdraw", "transfer" })
        {
            foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest })
            {
                var (path, send) = MoneyRequest(request);
                var (client, http) = Create(new FakeHttp().On(path, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""", status));
                var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

                Assert.Equal(code, ex.Code);
                Assert.True(ex.OutcomeUnknown);
                Assert.False(ExchangeApiException.IsRefusal(ex));
                AssertSentOnce(http, path);
            }
        }
    }

    [Theory]
    [InlineData("sell", "51000", "Parameter sz error", HttpStatusCode.BadRequest)]
    [InlineData("sell", "51121", "Order quantity must be a multiple of the lot size", HttpStatusCode.OK)]
    [InlineData("sell", "50014", "Parameter instId can not be empty", HttpStatusCode.BadRequest)]
    [InlineData("sell", "50102", "Timestamp request expired", HttpStatusCode.BadRequest)]
    [InlineData("sell", "50111", "Invalid OK-ACCESS-KEY", HttpStatusCode.Unauthorized)]
    [InlineData("sell", "50113", "Invalid Sign", HttpStatusCode.OK)]
    [InlineData("sell", "50011", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    [InlineData("sell", "50011", "Too Many Requests", HttpStatusCode.OK)]
    [InlineData("withdraw", "58207", "Withdrawal address is not whitelisted for verification exemption", HttpStatusCode.OK)]
    [InlineData("withdraw", "58350", "Insufficient balance.", HttpStatusCode.OK)]
    [InlineData("withdraw", "58350", "Insufficient balance.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "50111", "Invalid OK-ACCESS-KEY", HttpStatusCode.Unauthorized)]
    [InlineData("withdraw", "50110", "Invalid IP", HttpStatusCode.OK)]
    [InlineData("withdraw", "50011", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    // A transfer: only an answer that shows OKX never took the request up is a refusal.
    [InlineData("transfer", "50111", "Invalid OK-ACCESS-KEY", HttpStatusCode.Unauthorized)]
    [InlineData("transfer", "50113", "Invalid Sign", HttpStatusCode.OK)]
    [InlineData("transfer", "50110", "Invalid IP", HttpStatusCode.OK)]
    [InlineData("transfer", "50030", "No permission to use this API", HttpStatusCode.Forbidden)]
    [InlineData("transfer", "50011", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    [InlineData("transfer", "50011", "Too Many Requests", HttpStatusCode.OK)]
    public async Task A_refusal_is_not_an_open_outcome(string request, string code, string message, HttpStatusCode status)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        // OKX said no: nothing was sold, sent or moved.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, path);
    }

    [Fact]
    public async Task An_order_refused_in_its_row_is_not_an_open_outcome()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, """
            {"code":"1","msg":"Operation failed.","data":[{"clOrdId":"xp7sell1","ordId":"","tag":"","ts":"1695190491421",
             "sCode":"51008","sMsg":"Order failed. Insufficient BTC balance in account.","subCode":""}]}
            """));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => MoneyRequest("sell").Send(client));

        Assert.Equal("51008", ex.Code);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, OrderPath);
    }

    [Fact]
    public async Task A_dropped_connection_on_a_request_that_moves_money_is_not_a_refusal()
    {
        foreach (var request in new[] { "sell", "withdraw", "transfer" })
        {
            var (path, send) = MoneyRequest(request);
            var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("The connection was reset.")));
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => send(client));

            // The request may have arrived. Only a refusal proves that nothing moved, and this is none.
            Assert.False(ExchangeApiException.IsRefusal(ex));
            AssertSentOnce(http, path);
        }
    }

    [Fact]
    public async Task An_error_never_carries_the_api_key()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, """{"code":"50111","msg":"Invalid OK-ACCESS-KEY key123","data":[]}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => MoneyRequest("sell").Send(client));
        Assert.DoesNotContain("key123", ex.Message);
        Assert.DoesNotContain("key123", ex.ExchangeMessage);
    }

    [Fact]
    public void The_key_hints_say_what_converting_needs()
    {
        var hint = Assert.Single(OkxExchange.Descriptor.SettlementKeyHints, h => h.Contains("Converting", StringComparison.Ordinal));
        Assert.Contains("\"Trade\"", hint);
        Assert.Contains("Spot mode or Futures mode", hint);
        Assert.Contains("borrowing switched off", hint);
    }
}
