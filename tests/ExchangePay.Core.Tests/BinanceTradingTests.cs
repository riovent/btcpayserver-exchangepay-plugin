using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;

namespace ExchangePay.Core.Tests;

public class BinanceTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string InfoPath = "/api/v3/exchangeInfo";
    private const string AccountPath = "/api/v3/account";
    private const string OrderPath = "/api/v3/order";
    private const string TradesPath = "/api/v3/myTrades";
    private const string WithdrawalsPath = "/sapi/v1/capital/withdraw/history";

    private static (BinanceClient, FakeHttp) Create(FakeHttp http, string apiKey = "key123") =>
        (new BinanceClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Binance,
            Credentials = new ExchangeCredentials(apiKey, "secret456")
        }, new FixedTime(Now)), http);

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket BtcUsdt = new()
    {
        Symbol = "BTCUSDT", Base = "BTC", Quote = "USDT", MinAmount = 0.001m, MinValue = 10m, AmountStep = 0.001m
    };

    private static void AssertSigned(RecordedRequest req)
    {
        Assert.Equal("key123", req.Headers["X-MBX-APIKEY"]);
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), req.Query("timestamp"));
        var query = req.Uri.Query.TrimStart('?');
        var unsigned = query[..query.IndexOf("&signature=", StringComparison.Ordinal)];
        Assert.Equal(RequestSigner.Binance("secret456", unsigned), req.Query("signature"));
    }

    // Filters as filters.md prints them.
    private const string LotSize = """{"filterType":"LOT_SIZE","minQty":"0.00100000","maxQty":"100000.00000000","stepSize":"0.00100000"}""";
    private const string NotionalSample = """{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":false,"maxNotional":"10000.00000000","applyMaxToMarket":false,"avgPriceMins":5}""";
    private const string MinNotionalSample = """{"filterType":"MIN_NOTIONAL","minNotional":"0.00100000","applyToMarket":true,"avgPriceMins":5}""";
    // The same filters the way a symbol usually carries them: no market lot size set, and the minimum value
    // counts for market orders too.
    private const string MarketLotSizeUnset = """{"filterType":"MARKET_LOT_SIZE","minQty":"0.00000000","maxQty":"120.00000000","stepSize":"0.00000000"}""";
    private const string NotionalForMarket = """{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":true,"maxNotional":"10000.00000000","applyMaxToMarket":false,"avgPriceMins":5}""";

    private const string UsualOrderTypes = """["LIMIT","LIMIT_MAKER","MARKET","STOP_LOSS_LIMIT","TAKE_PROFIT_LIMIT"]""";

    private static string Symbol(string filters, string status = "TRADING", bool spotAllowed = true, string orderTypes = UsualOrderTypes) =>
        $$"""
        {"symbol":"BTCUSDT","status":"{{status}}","baseAsset":"BTC","baseAssetPrecision":8,"quoteAsset":"USDT","quotePrecision":8,
         "quoteAssetPrecision":8,"orderTypes":{{orderTypes}},"quoteOrderQtyMarketAllowed":true,
         "isSpotTradingAllowed":{{(spotAllowed ? "true" : "false")}},"isMarginTradingAllowed":true,
         "filters":[{"filterType":"PRICE_FILTER","minPrice":"0.01000000","maxPrice":"1000000.00000000","tickSize":"0.01000000"},{{filters}}],
         "permissions":[],"permissionSets":[["SPOT","MARGIN"]]}
        """;

    private static string Info(params string[] symbols) =>
        $$"""{"timezone":"UTC","serverTime":1765540800000,"rateLimits":[],"exchangeFilters":[],"symbols":[{{string.Join(",", symbols)}}]}""";

    private const string SpotAccount =
        """{"makerCommission":10,"takerCommission":10,"canTrade":true,"canWithdraw":true,"canDeposit":true,"accountType":"SPOT","balances":[],"permissions":["SPOT"],"uid":354937868}""";

    [Fact]
    public void Trades_from_the_wallet_that_receives_deposits()
    {
        var (client, _) = Create(new FakeHttp());
        Assert.True(client.SupportsTrading);
        Assert.False(client.HasSeparateTradingWallet);
    }

    [Fact]
    public async Task Finds_a_market_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp()
            .On(InfoPath, Info(Symbol($"{LotSize},{MarketLotSizeUnset},{NotionalForMarket}")))
            .On(AccountPath, SpotAccount));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        Assert.NotNull(market);
        Assert.Equal("BTCUSDT", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.001m, market.MinAmount);
        Assert.Equal(0.001m, market.AmountStep);
        Assert.Equal(10m, market.MinValue);
        // The smaller of the two lot filters' maxima. The largest value does not apply to market orders here.
        Assert.Equal(120m, market.MaxAmount);
        Assert.Null(market.MaxValue);
        // The step is known, so the decimals are not needed.
        Assert.Null(market.AmountDecimals);

        Assert.Equal(2, http.Requests.Count);
        // Market data is public: no key and no signature are sent with it.
        var info = http.Requests[0];
        Assert.Equal(HttpMethod.Get, info.Method);
        Assert.Equal("/api/v3/exchangeInfo?symbol=BTCUSDT", info.Uri.PathAndQuery);
        Assert.False(info.Headers.ContainsKey("X-MBX-APIKEY"));
        // The account's permissions are read with the key.
        Assert.Equal(AccountPath, http.Requests[1].Uri.AbsolutePath);
        AssertSigned(http.Requests[1]);
    }

    [Fact]
    public void A_minimum_value_that_does_not_apply_to_market_orders_is_left_out()
    {
        var market = BinanceClient.ParseMarket(Json(Symbol($"{LotSize},{NotionalSample}")));
        Assert.NotNull(market);
        Assert.Null(market.MinValue);
        Assert.Equal(0.001m, market.MinAmount);
        Assert.Equal(0.001m, market.AmountStep);
    }

    [Fact]
    public void Reads_the_older_minimum_value_filter()
    {
        var market = BinanceClient.ParseMarket(Json(Symbol($"{LotSize},{MinNotionalSample}")));
        Assert.NotNull(market);
        Assert.Equal(0.001m, market.MinValue);

        var notForMarket = BinanceClient.ParseMarket(Json(Symbol(
            LotSize + ",{\"filterType\":\"MIN_NOTIONAL\",\"minNotional\":\"0.00100000\",\"applyToMarket\":false,\"avgPriceMins\":5}")));
        Assert.NotNull(notForMarket);
        Assert.Null(notForMarket.MinValue);
    }

    [Fact]
    public void A_market_order_has_to_pass_both_lot_filters()
    {
        var market = BinanceClient.ParseMarket(Json(Symbol(
            """{"filterType":"LOT_SIZE","minQty":"0.00010000","maxQty":"9000.00000000","stepSize":"0.00010000"},{"filterType":"MARKET_LOT_SIZE","minQty":"0.00100000","maxQty":"100000.00000000","stepSize":"0.00100000"}""")));
        Assert.NotNull(market);
        Assert.Equal(0.001m, market.MinAmount);
        Assert.Equal(0.001m, market.AmountStep);

        // Steps that do not divide each other: the amount has to be a multiple of both.
        var odd = BinanceClient.ParseMarket(Json(Symbol(
            """{"filterType":"LOT_SIZE","minQty":"0.2","maxQty":"9000","stepSize":"0.2"},{"filterType":"MARKET_LOT_SIZE","minQty":"0.3","maxQty":"9000","stepSize":"0.3"}""")));
        Assert.Equal(0.6m, odd!.AmountStep);
        Assert.Equal(0.3m, odd.MinAmount);
    }

    [Fact]
    public void The_largest_order_is_the_smaller_maximum_of_the_two_lot_filters()
    {
        var market = BinanceClient.ParseMarket(Json(Symbol(
            """{"filterType":"LOT_SIZE","minQty":"0.00010000","maxQty":"9000.00000000","stepSize":"0.00010000"},{"filterType":"MARKET_LOT_SIZE","minQty":"0.00100000","maxQty":"100000.00000000","stepSize":"0.00100000"}""")));
        Assert.Equal(9000m, market!.MaxAmount);

        // filters.md prints the same sample for both.
        Assert.Equal(100000m, BinanceClient.ParseMarket(Json(Symbol(LotSize)))!.MaxAmount);
        Assert.Equal(100000m, BinanceClient.ParseMarket(Json(Symbol(
            $"{LotSize},{LotSize.Replace("\"LOT_SIZE\"", "\"MARKET_LOT_SIZE\"")}")))!.MaxAmount);

        // A zero is a limit that is not set, not a market on which nothing may be sold.
        var unset = BinanceClient.ParseMarket(Json(Symbol(
            """{"filterType":"LOT_SIZE","minQty":"0.00100000","maxQty":"0.00000000","stepSize":"0.00100000"},{"filterType":"MARKET_LOT_SIZE","minQty":"0.00000000","maxQty":"0.00000000","stepSize":"0.00000000"}""")));
        Assert.NotNull(unset);
        Assert.Null(unset.MaxAmount);

        // No lot filter at all: no limit is known.
        Assert.Null(BinanceClient.ParseMarket(Json(Symbol(NotionalForMarket)))!.MaxAmount);
    }

    [Theory]
    // The sample of filters.md: the largest value does not apply to market orders.
    [InlineData("""{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":false,"maxNotional":"10000.00000000","applyMaxToMarket":false,"avgPriceMins":5}""", null, null)]
    [InlineData("""{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":true,"maxNotional":"10000.00000000","applyMaxToMarket":true,"avgPriceMins":5}""", "10", "10000")]
    [InlineData("""{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":false,"maxNotional":"9000000.00000000","applyMaxToMarket":true,"avgPriceMins":5}""", null, "9000000")]
    // A filter that does not say whether it applies is taken to apply: a limit too many costs nothing.
    [InlineData("""{"filterType":"NOTIONAL","minNotional":"10.00000000","maxNotional":"10000.00000000","avgPriceMins":5}""", "10", "10000")]
    // A zero is no limit.
    [InlineData("""{"filterType":"NOTIONAL","minNotional":"10.00000000","applyMinToMarket":true,"maxNotional":"0.00000000","applyMaxToMarket":true,"avgPriceMins":5}""", "10", null)]
    // The older filter knows no largest value.
    [InlineData("""{"filterType":"MIN_NOTIONAL","minNotional":"10.00000000","applyToMarket":true,"avgPriceMins":5}""", "10", null)]
    public void The_largest_value_only_counts_when_it_applies_to_market_orders(string filter, string? minValue, string? maxValue)
    {
        var market = BinanceClient.ParseMarket(Json(Symbol($"{LotSize},{filter}")));
        Assert.NotNull(market);
        Assert.Equal(minValue is null ? null : decimal.Parse(minValue, System.Globalization.CultureInfo.InvariantCulture), market.MinValue);
        Assert.Equal(maxValue is null ? null : decimal.Parse(maxValue, System.Globalization.CultureInfo.InvariantCulture), market.MaxValue);
    }

    [Fact]
    public void Without_a_step_the_precision_of_the_asset_is_given()
    {
        var market = BinanceClient.ParseMarket(Json(Symbol(NotionalForMarket)));
        Assert.NotNull(market);
        Assert.Null(market.AmountStep);
        Assert.Null(market.MinAmount);
        Assert.Equal(8, market.AmountDecimals);
    }

    [Fact]
    public async Task An_unknown_symbol_is_no_market()
    {
        var (client, http) = Create(new FakeHttp()
            .On(InfoPath, """{"code":-1121,"msg":"Invalid symbol."}""", HttpStatusCode.BadRequest));
        Assert.Null(await client.GetSpotMarketAsync("NOPE", "USDT"));
        // Nothing to ask the account about.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Another_error_of_the_symbol_list_is_not_read_as_no_market()
    {
        var (client, _) = Create(new FakeHttp()
            .On(InfoPath, """{"code":-1003,"msg":"Too many requests."}""", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.True(ex.IsRateLimited);
    }

    [Theory]
    [InlineData("BREAK", true, true)]
    [InlineData("HALT", true, true)]
    [InlineData("END_OF_DAY", true, true)]
    [InlineData("CANCEL_ONLY", true, true)]
    [InlineData("TRADING", false, true)]
    [InlineData("TRADING", true, false)]
    public async Task A_market_that_is_not_trading_is_no_market(string status, bool spotAllowed, bool takesMarketOrders)
    {
        var symbol = Symbol(LotSize, status, spotAllowed, takesMarketOrders ? UsualOrderTypes : """["LIMIT","LIMIT_MAKER"]""");
        var (client, http) = Create(new FakeHttp().On(InfoPath, Info(symbol)).On(AccountPath, SpotAccount));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        // The account is not asked about a market that is closed anyway.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_symbol_of_another_pair_with_the_same_spelling_is_no_market()
    {
        // BT + CUSDT spells BTCUSDT as well.
        var (client, _) = Create(new FakeHttp().On(InfoPath, Info(Symbol(LotSize))).On(AccountPath, SpotAccount));
        Assert.Null(await client.GetSpotMarketAsync("BT", "CUSDT"));
    }

    [Theory]
    // One permission of every inner list is needed.
    [InlineData("""["SPOT"]""", """[["SPOT","MARGIN"]]""", true)]
    [InlineData("""["TRD_GRP_002"]""", """[["SPOT","MARGIN","TRD_GRP_004","TRD_GRP_005"]]""", false)]
    [InlineData("""["TRD_GRP_005"]""", """[["SPOT","MARGIN","TRD_GRP_004","TRD_GRP_005"]]""", true)]
    [InlineData("""["SPOT"]""", """[["SPOT"],["TRD_GRP_010","TRD_GRP_011"]]""", false)]
    [InlineData("""["SPOT","TRD_GRP_011"]""", """[["SPOT"],["TRD_GRP_010","TRD_GRP_011"]]""", true)]
    // Nothing demanded: the order call decides.
    [InlineData("""["SPOT"]""", "[]", true)]
    [InlineData("[]", "[]", true)]
    // An account that reports an empty list holds no permission, and the symbol demands one.
    [InlineData("[]", """[["SPOT","MARGIN"]]""", false)]
    [InlineData("[]", """[["SPOT"],["TRD_GRP_010","TRD_GRP_011"]]""", false)]
    [InlineData("""[17,null]""", """[["SPOT","MARGIN"]]""", false)]
    public void An_account_needs_the_permissions_of_the_symbol(string held, string sets, bool expected)
    {
        var account = Json($$"""{"canTrade":true,"permissions":{{held}}}""");
        var symbol = Json($$"""{"symbol":"BTCUSDT","permissions":[],"permissionSets":{{sets}}}""");
        Assert.Equal(expected, BinanceClient.AccountMayTrade(account, symbol));
    }

    [Fact]
    public void Reads_the_older_flat_permission_list_and_the_trading_switch()
    {
        var symbol = Json("""{"symbol":"BTCUSDT","permissions":["SPOT","MARGIN"]}""");
        Assert.True(BinanceClient.AccountMayTrade(Json("""{"canTrade":true,"permissions":["SPOT"]}"""), symbol));
        Assert.False(BinanceClient.AccountMayTrade(Json("""{"canTrade":true,"permissions":["TRD_GRP_002"]}"""), symbol));
        Assert.False(BinanceClient.AccountMayTrade(Json("""{"canTrade":true,"permissions":[]}"""), symbol));
        Assert.False(BinanceClient.AccountMayTrade(Json("""{"canTrade":false,"permissions":["SPOT"]}"""), symbol));
    }

    [Theory]
    // Only an answer that does not report the permissions at all leaves the question to the order call.
    [InlineData("""{"canTrade":true}""", true)]
    [InlineData("""{"canTrade":true,"permissions":null}""", true)]
    [InlineData("""{"canTrade":true,"permissions":"SPOT"}""", true)]
    [InlineData("""{"permissions":["SPOT"]}""", true)]
    // The trading switch counts whatever else is reported.
    [InlineData("""{"canTrade":false}""", false)]
    [InlineData("""{"canTrade":false,"permissions":null}""", false)]
    public void An_account_that_does_not_report_its_permissions_is_left_to_the_order_call(string account, bool expected)
    {
        var symbol = Json("""{"symbol":"BTCUSDT","permissions":[],"permissionSets":[["SPOT","MARGIN"]]}""");
        Assert.Equal(expected, BinanceClient.AccountMayTrade(Json(account), symbol));
    }

    [Fact]
    public async Task An_account_without_any_permission_is_offered_no_market()
    {
        var (client, _) = Create(new FakeHttp()
            .On(InfoPath, Info(Symbol(LotSize)))
            .On(AccountPath, """{"canTrade":true,"accountType":"SPOT","balances":[],"permissions":[],"uid":354937868}"""));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
    }

    [Fact]
    public async Task A_market_the_account_may_not_trade_is_no_market()
    {
        // The public list has the market, but the account is in a trading group that is not allowed on it.
        var (client, http) = Create(new FakeHttp()
            .On(InfoPath, Info(Symbol(LotSize)))
            .On(AccountPath, """{"canTrade":true,"accountType":"SPOT","balances":[],"permissions":["TRD_GRP_002"],"uid":354937868}"""));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_failed_account_call_is_not_read_as_no_market()
    {
        var (client, _) = Create(new FakeHttp()
            .On(InfoPath, Info(Symbol(LotSize)))
            .On(AccountPath, """{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.True(ex.IsAuthenticationError);
    }

    // rest-api.md, "New order (TRADE)", response type FULL.
    private const string FullOrder = """
        {
          "symbol": "BTCUSDT", "orderId": 28, "orderListId": -1, "clientOrderId": "6gCrw2kRUAF9CvJDGP16IP",
          "transactTime": 1507725176595, "price": "1.00000000", "origQty": "10.00000000", "executedQty": "10.00000000",
          "origQuoteOrderQty": "0.000000", "cummulativeQuoteQty": "10.00000000", "status": "FILLED", "timeInForce": "GTC",
          "type": "MARKET", "side": "SELL", "workingTime": 1507725176595, "selfTradePreventionMode": "NONE",
          "fills": [
            {"price": "4000.00000000", "qty": "1.00000000", "commission": "4.00000000", "commissionAsset": "USDT", "tradeId": 56},
            {"price": "3999.00000000", "qty": "5.00000000", "commission": "19.99500000", "commissionAsset": "USDT", "tradeId": 57},
            {"price": "3998.00000000", "qty": "2.00000000", "commission": "7.99600000", "commissionAsset": "USDT", "tradeId": 58},
            {"price": "3997.00000000", "qty": "1.00000000", "commission": "3.99700000", "commissionAsset": "USDT", "tradeId": 59},
            {"price": "3995.00000000", "qty": "1.00000000", "commission": "3.99500000", "commissionAsset": "USDT", "tradeId": 60}
          ]
        }
        """;

    [Fact]
    public async Task Sells_an_exact_base_amount_at_market()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, FullOrder));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 10m, ClientId = "xp7sell1" });

        Assert.Equal("28", result.OrderId);
        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal("FILLED", result.RawStatus);
        Assert.Equal(10m, result.Sold);
        Assert.Equal(10m, result.Received);
        // The commission of the five fills.
        Assert.Equal(39.983m, result.Fee);
        Assert.Equal("USDT", result.FeeAsset);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(OrderPath, req.Uri.AbsolutePath);
        Assert.Equal("", req.Body);
        Assert.Equal(
            "symbol=BTCUSDT&side=SELL&type=MARKET&quantity=10&newClientOrderId=xp7sell1&newOrderRespType=FULL" +
            $"&recvWindow=5000&timestamp={Now.ToUnixTimeMilliseconds()}&signature={req.Query("signature")}",
            req.Uri.Query.TrimStart('?'));
        // Neither a price nor a quote amount: the base amount is what is sold.
        Assert.DoesNotContain("quoteOrderQty", req.Uri.Query);
        AssertSigned(req);
    }

    [Theory]
    [InlineData("0.123456789", "0.123456789")]
    [InlineData("1.50000000", "1.5")]
    [InlineData("0.00000001", "0.00000001")]
    [InlineData("25000", "25000")]
    public async Task Sends_the_amount_as_it_is(string amount, string sent)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, FullOrder));
        await client.SellMarketAsync(new SpotSellRequest
        {
            Market = BtcUsdt, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "xp7sell2"
        });
        Assert.Equal(sent, Assert.Single(http.Requests).Query("quantity"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Refuses_to_sell_an_amount_that_is_not_positive(string amount)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, FullOrder));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SellMarketAsync(new SpotSellRequest
        {
            Market = BtcUsdt, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "xp7sell3"
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_refused_order_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath,
            """{"code":-2010,"msg":"Account has insufficient balance for requested action."}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell4" }));
        Assert.Equal("-2010", ex.Code);
        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
        Assert.Contains("insufficient balance", ex.ExchangeMessage);
        Assert.DoesNotContain("secret456", ex.Message);
        // Binance said no: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
    }

    [Fact]
    public async Task A_sale_needs_a_market_and_a_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, FullOrder));
        await Assert.ThrowsAsync<ArgumentNullException>(() => client.SellMarketAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => client.SellMarketAsync(new SpotSellRequest { Market = null!, Amount = 1m, ClientId = "xp7sell0" }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SellMarketAsync(new SpotSellRequest
        {
            Market = new SpotMarket { Symbol = " ", Base = "BTC", Quote = "USDT" }, Amount = 1m, ClientId = "xp7sell0"
        }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = " " }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task An_order_the_book_could_only_fill_in_part_is_done_with_what_it_sold()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, """
            {"symbol":"BTCUSDT","orderId":29,"clientOrderId":"xp7sell5","origQty":"10.00000000","executedQty":"4.00000000",
             "cummulativeQuoteQty":"15996.00000000","status":"EXPIRED","type":"MARKET","side":"SELL",
             "fills":[{"price":"3999.00000000","qty":"4.00000000","commission":"0.00210000","commissionAsset":"BNB","tradeId":61}]}
            """));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 10m, ClientId = "xp7sell5" });

        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal("EXPIRED", result.RawStatus);
        Assert.Equal(4m, result.Sold);
        Assert.Equal(15996m, result.Received);
        // Paid with BNB: nothing is taken from the proceeds.
        Assert.Equal(0.0021m, result.Fee);
        Assert.Equal("BNB", result.FeeAsset);
    }

    [Fact]
    public async Task An_answer_without_fills_is_still_pending()
    {
        // The short answer types name no status.
        var (client, _) = Create(new FakeHttp().On(OrderPath,
            """{"symbol":"BTCUSDT","orderId":30,"orderListId":-1,"clientOrderId":"xp7sell6","transactTime":1507725176595}"""));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell6" });
        Assert.Equal("30", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Null(result.Fee);
    }

    [Theory]
    // No order id.
    [InlineData("""{"symbol":"BTCUSDT","status":"NEW"}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":"","status":"FILLED","executedQty":"1.00000000","cummulativeQuoteQty":"4000.00000000"}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":null,"status":"NEW"}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"ok\"")]
    // Figures that are no numbers.
    [InlineData("""{"symbol":"BTCUSDT","orderId":31,"status":"FILLED","executedQty":"a lot","cummulativeQuoteQty":"4000.00000000"}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":31,"status":"FILLED","executedQty":"1.00000000","cummulativeQuoteQty":"n/a"}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":31,"status":"FILLED","executedQty":"1e400","cummulativeQuoteQty":"4000.00000000"}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":31,"status":"FILLED","executedQty":"1.00000000","cummulativeQuoteQty":"4000.00000000","fills":[{"price":"4000.00000000","qty":"one","commission":"4.00000000","commissionAsset":"USDT"}]}""")]
    [InlineData("""{"symbol":"BTCUSDT","orderId":31,"status":"FILLED","executedQty":"1.00000000","cummulativeQuoteQty":"4000.00000000","fills":[{"price":"4000.00000000","qty":"1.00000000","commission":"?","commissionAsset":"USDT"}]}""")]
    public async Task An_accepted_order_whose_answer_cannot_be_read_leaves_the_outcome_open(string answer)
    {
        // Binance took the order (HTTP 200). What its answer lacks is no refusal, and no reason to sell again.
        var (client, http) = Create(new FakeHttp().On(OrderPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell7" }));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        Assert.Contains("client id", ex.Message);
        Assert.Single(http.Requests);
    }

    [Theory]
    // Still working.
    [InlineData("NEW", "0.00000000", SpotOrderState.Pending)]
    [InlineData("PENDING_NEW", "0.00000000", SpotOrderState.Pending)]
    [InlineData("PARTIALLY_FILLED", "0.40000000", SpotOrderState.Pending)]
    [InlineData("PENDING_CANCEL", "0.40000000", SpotOrderState.Pending)]
    // Ended with something sold.
    [InlineData("FILLED", "1.00000000", SpotOrderState.Done)]
    [InlineData("EXPIRED", "0.40000000", SpotOrderState.Done)]
    [InlineData("CANCELED", "0.40000000", SpotOrderState.Done)]
    [InlineData("EXPIRED_IN_MATCH", "0.40000000", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("EXPIRED", "0.00000000", SpotOrderState.Failed)]
    [InlineData("CANCELED", "0.00000000", SpotOrderState.Failed)]
    [InlineData("REJECTED", "0.00000000", SpotOrderState.Failed)]
    [InlineData("EXPIRED_IN_MATCH", "0.00000000", SpotOrderState.Failed)]
    // Not to be placed: never an end, and never "nothing sold" without a figure.
    [InlineData("SOMETHING_NEW", "1.00000000", SpotOrderState.Pending)]
    [InlineData("FILLED", "0.00000000", SpotOrderState.Pending)]
    [InlineData("EXPIRED", null, SpotOrderState.Pending)]
    [InlineData("REJECTED", null, SpotOrderState.Pending)]
    [InlineData(null, "1.00000000", SpotOrderState.Pending)]
    public void Maps_order_statuses(string? status, string? executed, SpotOrderState expected)
    {
        decimal? sold = executed is null ? null : decimal.Parse(executed, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, BinanceClient.MapOrderStatus(status, sold));
    }

    [Fact]
    public async Task Reads_the_order_sample_of_the_docs()
    {
        // rest-api.md, "Query order (USER_DATA)".
        var (client, http) = Create(new FakeHttp().On(OrderPath, """
            {"symbol":"LTCBTC","orderId":1,"orderListId":-1,"clientOrderId":"myOrder1","price":"0.1","origQty":"1.0","executedQty":"0.0",
             "origQuoteOrderQty":"0.000000","cummulativeQuoteQty":"0.0","status":"NEW","timeInForce":"GTC","type":"LIMIT","side":"BUY",
             "stopPrice":"0.00000000","icebergQty":"0.00000000","time":1499827319559,"updateTime":1499827319559,"isWorking":true,
             "workingTime":1499827319559,"selfTradePreventionMode":"NONE"}
            """));
        var market = new SpotMarket { Symbol = "LTCBTC", Base = "LTC", Quote = "BTC" };
        var order = await client.GetOrderAsync(market, "1", "myOrder1");

        Assert.NotNull(order);
        Assert.Equal("1", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal("NEW", order.RawStatus);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Null(order.Fee);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(OrderPath, req.Uri.AbsolutePath);
        Assert.Equal("LTCBTC", req.Query("symbol"));
        Assert.Equal("1", req.Query("orderId"));
        // The exchange's id is used when there is one.
        Assert.DoesNotContain("origClientOrderId", req.Uri.Query);
        AssertSigned(req);
    }

    private const string FilledOrder = """
        {"symbol":"BTCUSDT","orderId":28,"orderListId":-1,"clientOrderId":"xp7sell8","price":"0.00000000","origQty":"10.00000000",
         "executedQty":"10.00000000","origQuoteOrderQty":"0.000000","cummulativeQuoteQty":"39983.00000000","status":"FILLED",
         "timeInForce":"GTC","type":"MARKET","side":"SELL","time":1507725176595,"updateTime":1507725176595,"isWorking":true}
        """;

    private const string Trades = """
        [
          {"symbol":"BTCUSDT","id":56,"orderId":28,"orderListId":-1,"price":"4000.00000000","qty":"1.00000000","quoteQty":"4000.00000000",
           "commission":"4.00000000","commissionAsset":"USDT","time":1507725176595,"isBuyer":false,"isMaker":false,"isBestMatch":true},
          {"symbol":"BTCUSDT","id":57,"orderId":28,"orderListId":-1,"price":"3998.11111111","qty":"9.00000000","quoteQty":"35983.00000000",
           "commission":"35.98300000","commissionAsset":"USDT","time":1507725176595,"isBuyer":false,"isMaker":false,"isBestMatch":true}
        ]
        """;

    [Fact]
    public async Task Looks_an_order_up_by_the_client_id_and_reads_its_cost_from_the_trades()
    {
        var (client, http) = Create(new FakeHttp().On(TradesPath, Trades).On(OrderPath, FilledOrder));
        var order = await client.GetOrderAsync(BtcUsdt, null, "xp7sell8");

        Assert.NotNull(order);
        Assert.Equal("28", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(10m, order.Sold);
        Assert.Equal(39983m, order.Received);
        Assert.Equal(39.983m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);

        Assert.Equal(2, http.Requests.Count);
        var byClientId = http.Requests[0];
        Assert.Equal(OrderPath, byClientId.Uri.AbsolutePath);
        Assert.Equal("BTCUSDT", byClientId.Query("symbol"));
        Assert.Equal("xp7sell8", byClientId.Query("origClientOrderId"));
        Assert.DoesNotContain("&orderId=", byClientId.Uri.Query);
        AssertSigned(byClientId);
        // The trades are asked for by the id the order answer gave.
        var trades = http.Requests[1];
        Assert.Equal(HttpMethod.Get, trades.Method);
        Assert.Equal(TradesPath, trades.Uri.AbsolutePath);
        Assert.Equal("BTCUSDT", trades.Query("symbol"));
        Assert.Equal("28", trades.Query("orderId"));
        AssertSigned(trades);
    }

    [Fact]
    public async Task Trades_are_only_read_for_an_order_that_sold_something_and_ended()
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath,
            """{"symbol":"BTCUSDT","orderId":32,"clientOrderId":"xp7sell9","origQty":"10.00000000","executedQty":"0.00000000","cummulativeQuoteQty":"0.00000000","status":"EXPIRED","type":"MARKET","side":"SELL"}"""));
        var order = await client.GetOrderAsync(BtcUsdt, "32", "xp7sell9");
        Assert.Equal(SpotOrderState.Failed, order!.State);
        Assert.Equal(0m, order.Sold);
        Assert.Single(http.Requests);
    }

    [Fact]
    public void A_fee_is_only_given_when_the_trades_add_up_to_the_order()
    {
        var order = Json(FilledOrder);
        // One of the two trades is missing: the sum would be too low.
        var partial = Json(Trades).EnumerateArray().Take(1);
        var result = BinanceClient.ParseOrder(order, partial, BtcUsdt);
        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal(39983m, result.Received);
        Assert.Null(result.Fee);
        Assert.Null(result.FeeAsset);
    }

    [Fact]
    public async Task A_finished_order_without_its_fills_still_says_what_it_brought_in()
    {
        // The answer of a sale that lists no fills (the shorter answer type): the order's own total counts.
        var (client, _) = Create(new FakeHttp().On(OrderPath, """
            {"symbol":"BTCUSDT","orderId":33,"clientOrderId":"xp7sell10","origQty":"10.00000000","executedQty":"10.00000000",
             "cummulativeQuoteQty":"39983.00000000","status":"FILLED","type":"MARKET","side":"SELL"}
            """));
        var sold = await client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 10m, ClientId = "xp7sell10" });
        Assert.Equal(SpotOrderState.Done, sold.State);
        Assert.Equal(10m, sold.Sold);
        Assert.Equal(39983m, sold.Received);
        Assert.Null(sold.Fee);

        // The same for a lookup whose trades are not listed (yet).
        var (lookup, _) = Create(new FakeHttp().On(TradesPath, "[]").On(OrderPath, FilledOrder));
        var order = await lookup.GetOrderAsync(BtcUsdt, "28", "xp7sell8");
        Assert.Equal(SpotOrderState.Done, order!.State);
        Assert.Equal(39983m, order.Received);
        Assert.Null(order.Fee);
    }

    [Theory]
    // No total at all, and the total Binance reports for an order whose figure it no longer has: the
    // trades can stand in for it.
    [InlineData("", true)]
    [InlineData("\"cummulativeQuoteQty\":\"-1.00000000\",", true)]
    // A total of zero for an order that sold something contradicts itself, and it is Binance's own figure.
    [InlineData("\"cummulativeQuoteQty\":\"0.00000000\",", false)]
    public async Task A_sale_is_never_reported_as_done_with_nothing_received(string total, bool tradesStandIn)
    {
        var filled = FilledOrder.Replace("\"cummulativeQuoteQty\":\"39983.00000000\",", total);
        Assert.DoesNotContain("39983", filled);

        // Without the trades nothing says what came in: the order is not booked as done with a zero.
        var (client, http) = Create(new FakeHttp().On(TradesPath, "[]").On(OrderPath, filled));
        var order = await client.GetOrderAsync(BtcUsdt, null, "xp7sell8");
        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(10m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal("FILLED", order.RawStatus);
        // The trades were asked for.
        Assert.Equal(2, http.Requests.Count);

        // The sale itself answers the same way.
        var (seller, _) = Create(new FakeHttp().On(OrderPath, filled));
        var sold = await seller.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 10m, ClientId = "xp7sell8" });
        Assert.Equal(SpotOrderState.Pending, sold.State);
        Assert.Equal("28", sold.OrderId);

        // With all the trades a missing total is known after all: their value is what the sale brought in.
        var (complete, _) = Create(new FakeHttp().On(TradesPath, Trades).On(OrderPath, filled));
        var done = await complete.GetOrderAsync(BtcUsdt, null, "xp7sell8");
        Assert.NotNull(done);
        Assert.Equal(tradesStandIn ? SpotOrderState.Done : SpotOrderState.Pending, done.State);
        Assert.Equal(tradesStandIn ? 39983m : 0m, done.Received);
    }

    [Fact]
    public void A_fee_paid_in_two_assets_is_given_as_the_part_taken_from_the_proceeds()
    {
        var order = Json(FilledOrder);
        var fills = Json("""
            [{"price":"4000.00000000","qty":"1.00000000","commission":"0.00050000","commissionAsset":"BNB","tradeId":56},
             {"price":"3998.11111111","qty":"9.00000000","commission":"35.98300000","commissionAsset":"USDT","tradeId":57}]
            """).EnumerateArray();
        var result = BinanceClient.ParseOrder(order, fills, BtcUsdt);
        Assert.Equal(35.983m, result.Fee);
        Assert.Equal("USDT", result.FeeAsset);
    }

    [Fact]
    public void A_total_binance_no_longer_has_is_taken_from_the_trades()
    {
        var order = Json(FilledOrder.Replace("\"cummulativeQuoteQty\":\"39983.00000000\"", "\"cummulativeQuoteQty\":\"-1.00000000\""));
        var withTrades = BinanceClient.ParseOrder(order, Json(Trades).EnumerateArray(), BtcUsdt);
        Assert.Equal(39983m, withTrades.Received);
        Assert.Equal(SpotOrderState.Done, withTrades.State);
        // Without them the figure is not known, and the order is not called done.
        var without = BinanceClient.ParseOrder(order, [], BtcUsdt);
        Assert.Equal(0m, without.Received);
        Assert.Equal(SpotOrderState.Pending, without.State);
    }

    [Fact]
    public void An_order_without_an_id_cannot_be_read()
    {
        Assert.Throws<FormatException>(() => BinanceClient.ParseOrder(Json("""{"symbol":"BTCUSDT","status":"NEW"}"""), [], BtcUsdt));
    }

    [Fact]
    public async Task An_order_binance_does_not_know_by_its_client_id_is_null()
    {
        // Binance's documented answer for an order it does not have, asked for exactly this client id.
        var (client, http) = Create(new FakeHttp().On(OrderPath, """{"code":-2013,"msg":"Order does not exist."}""", HttpStatusCode.BadRequest));
        Assert.Null(await client.GetOrderAsync(BtcUsdt, null, "xp7never"));
        Assert.Null(await client.GetOrderAsync(BtcUsdt, "  ", "xp7never"));
        Assert.All(http.Requests, r => Assert.Equal("xp7never", r.Query("origClientOrderId")));
    }

    [Fact]
    public async Task An_order_id_binance_gave_out_is_never_no_order()
    {
        // The id comes from Binance's own answer to the sale. "Does not exist" for it cannot mean that
        // nothing was sold, and null would tell the caller that it may sell again.
        var (client, http) = Create(new FakeHttp().On(OrderPath, """{"code":-2013,"msg":"Order does not exist."}""", HttpStatusCode.BadRequest));
        var order = await client.GetOrderAsync(BtcUsdt, "28", "xp7sell8");

        Assert.NotNull(order);
        Assert.Equal("28", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal("not listed", order.RawStatus);
        Assert.Equal("28", Assert.Single(http.Requests).Query("orderId"));
    }

    [Fact]
    public async Task An_answer_about_another_order_is_not_taken_for_the_one_asked_about()
    {
        static async Task<ExchangeApiException> CannotTellAsync(string answer, string? orderId, string clientId)
        {
            var (client, http) = Create(new FakeHttp().On(TradesPath, Trades).On(OrderPath, answer));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, orderId, clientId));
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            // Its trades are not even asked for.
            Assert.Single(http.Requests);
            return ex;
        }

        // Asked by the client id: the order has to carry it.
        await CannotTellAsync(FilledOrder, null, "xp7other");
        await CannotTellAsync(FilledOrder, null, "XP7SELL8");
        await CannotTellAsync(FilledOrder.Replace("\"clientOrderId\":\"xp7sell8\",", ""), null, "xp7sell8");
        // Asked by the order id: that id, and the client id when the order names one.
        await CannotTellAsync(FilledOrder, "29", "xp7sell8");
        await CannotTellAsync(FilledOrder, "28", "xp7other");
        // An answer without an order id is no order.
        await CannotTellAsync(FilledOrder.Replace("\"orderId\":28,", ""), "28", "xp7sell8");
        await CannotTellAsync(FilledOrder.Replace("\"orderId\":28,", ""), null, "xp7sell8");

        // By its order id an order that names no client id is taken on the word of that id.
        var (plain, _) = Create(new FakeHttp().On(TradesPath, Trades).On(OrderPath, FilledOrder.Replace("\"clientOrderId\":\"xp7sell8\",", "")));
        Assert.Equal(SpotOrderState.Done, (await plain.GetOrderAsync(BtcUsdt, "28", "xp7sell8"))!.State);
    }

    [Theory]
    [InlineData("\"executedQty\":\"10.00000000\"", "\"executedQty\":\"ten\"")]
    [InlineData("\"cummulativeQuoteQty\":\"39983.00000000\"", "\"cummulativeQuoteQty\":\"1e400\"")]
    public async Task An_order_that_is_listed_but_cannot_be_read_is_unknown(string field, string broken)
    {
        var (client, _) = Create(new FakeHttp().On(TradesPath, Trades).On(OrderPath, FilledOrder.Replace(field, broken)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, "28", "xp7sell8"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("could not be read", ex.Message);

        // Trades that cannot be read: the same.
        var (trades, _) = Create(new FakeHttp()
            .On(TradesPath, """[{"symbol":"BTCUSDT","id":56,"orderId":28,"price":"4000.00000000","qty":"all of it","quoteQty":"4000.00000000","commission":"4.00000000","commissionAsset":"USDT"}]""")
            .On(OrderPath, FilledOrder));
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => trades.GetOrderAsync(BtcUsdt, "28", "xp7sell8"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Another_error_of_the_order_lookup_is_not_read_as_unknown_order()
    {
        var (client, _) = Create(new FakeHttp().On(OrderPath, """{"code":-1021,"msg":"Timestamp for this request is outside of the recvWindow."}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, null, "xp7sell8"));
        Assert.Equal("-1021", ex.Code);
    }

    [Fact]
    public async Task A_failed_trade_lookup_fails_the_order_lookup()
    {
        // Better no answer than a finished sale without its cost: the caller asks again.
        var (client, _) = Create(new FakeHttp()
            .On(TradesPath, """{"code":-1003,"msg":"Too many requests."}""", HttpStatusCode.TooManyRequests)
            .On(OrderPath, FilledOrder));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsdt, "28", "xp7sell8"));
        Assert.True(ex.IsRateLimited);
    }

    [Fact]
    public async Task There_is_no_second_wallet_to_transfer_to()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move1"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "xp7move1", "ETH"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task What_can_be_sold_is_read_from_the_spot_account()
    {
        // The wallet call would answer with more than the spot account holds; it is not asked.
        var (client, http) = Create(new FakeHttp()
            .On("/sapi/v3/asset/getUserAsset", """[{"asset":"ETH","free":"9.75","locked":"0"},{"asset":"SOL","free":"400","locked":"0"}]""")
            .On(AccountPath, """
                {"makerCommission":15,"takerCommission":15,"canTrade":true,"canWithdraw":true,"canDeposit":true,"accountType":"SPOT",
                 "balances":[{"asset":"BTC","free":"4723846.89208129","locked":"0.00000000"},{"asset":"eth","free":"0.75000000","locked":"1.00000000"},
                             {"asset":"LTC","free":"0.00000000","locked":"2.00000000"},{"asset":"","free":"5"},{"free":"7"}],
                 "permissions":["SPOT"],"uid":354937868}
                """));

        var balances = await client.GetTradingBalancesAsync(["ETH", "LTC", "SOL"]);

        // Free funds only: what an open order holds cannot be sold again, and an asset the spot account
        // does not hold is not there.
        Assert.Equal(new AssetBalance("ETH", 0.75m), Assert.Single(balances));
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(AccountPath, req.Uri.AbsolutePath);
        Assert.Equal("true", req.Query("omitZeroBalances"));
        Assert.Equal("10000", req.Query("recvWindow"));
        AssertSigned(req);

        var all = await client.GetTradingBalancesAsync(null);
        Assert.Equal([new AssetBalance("BTC", 4723846.89208129m), new AssetBalance("ETH", 0.75m)], all);
    }

    [Theory]
    [InlineData("""{"canTrade":true,"accountType":"SPOT","permissions":["SPOT"]}""")]
    [InlineData("""{"canTrade":true,"balances":null}""")]
    [InlineData("""{"canTrade":true,"balances":{"BTC":"1"}}""")]
    [InlineData("[]")]
    public async Task An_account_answer_without_balances_is_an_error_and_not_an_empty_account(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(AccountPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTradingBalancesAsync(["ETH"]));
        Assert.Contains("balances", ex.Message);

        var (empty, _) = Create(new FakeHttp().On(AccountPath, """{"canTrade":true,"balances":[]}"""));
        Assert.Empty(await empty.GetTradingBalancesAsync(["ETH"]));
    }

    private static string Withdrawal(string status, string id = "b6ae22b3aa844210a7041aee7589627c", string clientId = "xp7wd1", string txId = "0xb5ef8c13") =>
        $$"""
        {"id":"{{id}}","amount":"8.91000000","transactionFee":"0.004","coin":"USDT","status":{{status}},
         "address":"0x94df8b352de7f46f64b01d3666bf6e936e44ce60","txId":"{{txId}}","applyTime":"2026-12-12 11:12:02","network":"ETH",
         "transferType":0,"withdrawOrderId":"{{clientId}}","info":"","confirmNo":3,"walletType":0,"txKey":"","completeTime":"2026-12-12 11:22:41"}
        """;

    [Fact]
    public async Task Looks_a_withdrawal_up_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, $"[{Withdrawal("6")}]"));
        var status = await client.GetWithdrawalAsync("b6ae22b3aa844210a7041aee7589627c", "xp7wd1", "USDT");

        Assert.NotNull(status);
        Assert.Equal("b6ae22b3aa844210a7041aee7589627c", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("6", status.RawStatus);
        Assert.Equal("0xb5ef8c13", status.TxId);
        Assert.Equal(0.004m, status.Fee);
        Assert.Equal(8.91m, status.Amount);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(WithdrawalsPath, req.Uri.AbsolutePath);
        Assert.Equal("b6ae22b3aa844210a7041aee7589627c", req.Query("idList"));
        Assert.DoesNotContain("withdrawOrderId", req.Uri.Query);
        // Neither a coin nor a time range narrows the search.
        Assert.DoesNotContain("coin=", req.Uri.Query);
        Assert.DoesNotContain("startTime", req.Uri.Query);
        AssertSigned(req);
    }

    [Fact]
    public async Task Looks_a_withdrawal_up_by_the_client_id_when_there_is_no_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, $"[{Withdrawal("4", txId: "")}]"));
        var status = await client.GetWithdrawalAsync(null, "xp7wd1", "USDT");

        Assert.NotNull(status);
        Assert.Equal("b6ae22b3aa844210a7041aee7589627c", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Null(status.TxId);
        var req = Assert.Single(http.Requests);
        Assert.Equal("xp7wd1", req.Query("withdrawOrderId"));
        Assert.DoesNotContain("idList", req.Uri.Query);
        // No time range: Binance then searches the last seven days, which covers the lookup window with no
        // clock of this machine in the question.
        Assert.True(TimeSpan.FromDays(7) > ExchangeLookup.ClientIdWindow);
        Assert.DoesNotContain("startTime", req.Uri.Query);
        Assert.DoesNotContain("endTime", req.Uri.Query);
        Assert.DoesNotContain("coin=", req.Uri.Query);
        Assert.DoesNotContain("status=", req.Uri.Query);
        AssertSigned(req);
    }

    [Theory]
    [InlineData("0", WithdrawalState.Pending)]   // email sent
    [InlineData("2", WithdrawalState.Pending)]   // awaiting approval
    [InlineData("3", WithdrawalState.Failed)]    // rejected
    [InlineData("4", WithdrawalState.Pending)]   // processing
    [InlineData("6", WithdrawalState.Completed)] // completed
    // Not on the documented list: neither sent nor back on the account as far as anyone can tell.
    [InlineData("1", WithdrawalState.Unknown)]
    [InlineData("5", WithdrawalState.Unknown)]
    [InlineData("7", WithdrawalState.Unknown)]
    [InlineData("\"DONE\"", WithdrawalState.Unknown)]
    [InlineData("null", WithdrawalState.Unknown)]
    public void Maps_withdrawal_statuses(string status, WithdrawalState expected)
    {
        var parsed = BinanceClient.ParseWithdrawal(Json(Withdrawal(status)));
        Assert.Equal(expected, parsed.State);
        Assert.Equal(status is "null" ? null : status.Trim('"'), parsed.RawStatus);
    }

    [Fact]
    public async Task A_client_id_binance_lists_no_withdrawal_for_is_null()
    {
        // Asked for exactly this client id, Binance listed nothing: the one answer that proves absence.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, "[]"));
        Assert.Null(await client.GetWithdrawalAsync(null, "xp7never", "USDT"));
        Assert.Null(await client.GetWithdrawalAsync(" ", "xp7never", "USDT"));
        Assert.All(http.Requests, r => Assert.Equal("xp7never", r.Query("withdrawOrderId")));
    }

    [Fact]
    public async Task A_withdrawal_id_binance_gave_out_is_never_missing()
    {
        // The id comes from Binance's own answer to the withdrawal. A history that does not show it (yet,
        // or any more) is no proof that nothing was sent, and null would let the caller send again.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, "[]"));
        var status = await client.GetWithdrawalAsync(" 0123456789abcdef0123456789abcdef ", "xp7never", "USDT");

        Assert.NotNull(status);
        Assert.Equal("0123456789abcdef0123456789abcdef", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal("not listed", status.RawStatus);
        Assert.Null(status.TxId);
        Assert.Null(status.Amount);
        Assert.Equal("0123456789abcdef0123456789abcdef", Assert.Single(http.Requests).Query("idList"));
    }

    private static async Task<ExchangeApiException> WithdrawalUnknownAsync(string answer, string? withdrawalId, string clientId = "xp7wd1")
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(withdrawalId, clientId, "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        Assert.Single(http.Requests);
        return ex;
    }

    [Fact]
    public async Task Other_withdrawals_are_never_read_as_the_one_asked_for_or_as_no_withdrawal()
    {
        // The filter was not applied: the answer says nothing about the withdrawal that was asked for.
        var others = $"[{Withdrawal("6", clientId: "somethingelse")},{Withdrawal("3", id: "ffff", clientId: "")}]";
        var ex = await WithdrawalUnknownAsync(others, null);
        Assert.Contains("cannot be told", ex.Message);
        await WithdrawalUnknownAsync(others, "0123456789abcdef0123456789abcdef");
        // A client id in other letters is another client id.
        await WithdrawalUnknownAsync($"[{Withdrawal("6", clientId: "XP7WD1")}]", null);
        // Rows that are no withdrawals at all.
        await WithdrawalUnknownAsync("[17,null]", null);

        // Something else than a list is no empty list.
        await WithdrawalUnknownAsync("""{"rows":[]}""", null);
        await WithdrawalUnknownAsync("""{"rows":[]}""", "0123456789abcdef0123456789abcdef");
        await WithdrawalUnknownAsync("null", null);
    }

    [Fact]
    public async Task Two_withdrawals_under_one_client_id_are_unknown()
    {
        // Binance does not refuse a client id it has seen. Which of the two was asked about cannot be told,
        // and that there are two is for a person to look at.
        var ex = await WithdrawalUnknownAsync($"[{Withdrawal("6", id: "aaaa")},{Withdrawal("4", id: "bbbb")}]", null);
        Assert.Contains("More than one", ex.Message);
        await WithdrawalUnknownAsync($"[{Withdrawal("6", id: "aaaa")},{Withdrawal("6", id: "cccc", clientId: "other")},{Withdrawal("4", id: "bbbb")}]", null);

        // One withdrawal that the list shows twice is one withdrawal.
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, $"[{Withdrawal("6", id: "aaaa")},{Withdrawal("6", id: "AAAA")}]"));
        Assert.Equal(WithdrawalState.Completed, (await client.GetWithdrawalAsync(null, "xp7wd1", "USDT"))!.State);
    }

    [Fact]
    public async Task A_withdrawal_that_is_listed_but_cannot_be_read_is_unknown()
    {
        // Found under the client id, but the row names no id of its own.
        var row = Withdrawal("6").Replace("\"id\":\"b6ae22b3aa844210a7041aee7589627c\",", "");
        var ex = await WithdrawalUnknownAsync($"[{row}]", null);
        Assert.Contains("could not be read", ex.Message);
        // Figures that are no numbers.
        await WithdrawalUnknownAsync($"[{Withdrawal("6").Replace("\"amount\":\"8.91000000\"", "\"amount\":\"some\"")}]", null);
        await WithdrawalUnknownAsync($"[{Withdrawal("6").Replace("\"transactionFee\":\"0.004\"", "\"transactionFee\":\"1e400\"")}]", "b6ae22b3aa844210a7041aee7589627c");
    }

    [Fact]
    public async Task Picks_the_asked_withdrawal_out_of_several()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath,
            $"[{Withdrawal("6", id: "aaaa", clientId: "other")},{Withdrawal("3", id: "bbbb", clientId: "xp7wd1")}]"));
        var status = await client.GetWithdrawalAsync(null, "xp7wd1", "USDT");
        Assert.Equal("bbbb", status!.WithdrawalId);
        Assert.Equal(WithdrawalState.Failed, status.State);
    }

    [Fact]
    public async Task A_failed_withdrawal_lookup_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath,
            """{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp7wd1", "USDT"));
        Assert.Equal("-2015", ex.Code);
        Assert.True(ex.IsAuthenticationError);
    }

    // ---------- What an answer says about a request that moves money ----------

    private const string WithdrawPath = "/sapi/v1/capital/withdraw/apply";

    private static readonly WithdrawalRequest Payout = new()
    {
        Asset = "USDT", Chain = "ETH", Address = "0x94df8b352de7f46f64b01d3666bf6e936e44ce60", Amount = 8.91m, ClientId = "xp7wd1"
    };

    /// <summary>The two requests that move money on Binance, each with the path it is posted to. Binance keeps one wallet, so there is no transfer.</summary>
    private static (string Path, Func<BinanceClient, Task> Send) MoneyRequest(string name) => name switch
    {
        "sell" => (OrderPath, c => c.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell1" })),
        "withdraw" => (WithdrawPath, c => c.WithdrawAsync(Payout)),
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

    [Fact]
    public async Task Asks_for_a_withdrawal_from_the_spot_wallet_once()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawPath, """{"id":"7213fea8e94b4a5593d507237e5a555b"}"""));
        var result = await client.WithdrawAsync(Payout);

        Assert.Equal("7213fea8e94b4a5593d507237e5a555b", result.WithdrawalId);
        var req = AssertSentOnce(http, WithdrawPath);
        Assert.Equal("USDT", req.Query("coin"));
        Assert.Equal("xp7wd1", req.Query("withdrawOrderId"));
        Assert.Equal("ETH", req.Query("network"));
        Assert.Equal("8.91", req.Query("amount"));
        Assert.Equal("0", req.Query("walletType"));
        AssertSigned(req);
    }

    [Theory]
    [InlineData("sell")]
    [InlineData("withdraw")]
    public async Task A_request_that_moves_money_is_only_valid_for_a_short_time(string request)
    {
        // Binance takes a client id a second time, so a request must not be able to arrive long after its
        // answer was given up on. Binance itself recommends a window of five seconds or less.
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, request == "sell" ? FullOrder : """{"id":"7213fea8e94b4a5593d507237e5a555b"}"""));
        await send(client);

        Assert.Equal(5_000, BinanceClient.MoneyRecvWindow);
        var sent = AssertSentOnce(http, path);
        Assert.Equal("5000", sent.Query("recvWindow"));
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), sent.Query("timestamp"));
        AssertSigned(sent);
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
    public async Task A_server_error_leaves_the_outcome_open_and_the_request_is_sent_once(string request, HttpStatusCode status)
    {
        // Binance on its 5xx answers: "the execution status is UNKNOWN and could have been a success".
        foreach (var body in new[]
                 {
                     "<html><body>502 Bad Gateway</body></html>",
                     """{"code":-1001,"msg":"Internal error; unable to process your request. Please try again."}""",
                     """{"code":-1008,"msg":"Server is currently overloaded with other requests. Please try again in a few minutes."}""",
                     """{"code":-2010,"msg":"Account has insufficient balance for requested action."}""",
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
            Assert.DoesNotContain("secret456", ex.Message);
            Assert.DoesNotContain("key123", ex.Message);
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("sell", "")]
    [InlineData("sell", "   ")]
    [InlineData("sell", "<html>")]
    [InlineData("sell", "{\"symbol\":\"BTCUSDT\",\"orderId\":28,\"sta")]
    [InlineData("withdraw", "")]
    [InlineData("withdraw", "   ")]
    [InlineData("withdraw", "<html>")]
    [InlineData("withdraw", "{\"id\":\"7213fea8")]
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
    [InlineData("{}")]
    [InlineData("""{"id":""}""")]
    [InlineData("""{"id":null}""")]
    [InlineData("""{"id":{"value":"7213fea8e94b4a5593d507237e5a555b"}}""")]
    [InlineData("""{"msg":"success"}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("true")]
    public async Task An_accepted_withdrawal_without_an_id_leaves_the_outcome_open(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("client id", ex.Message);
        AssertSentOnce(http, WithdrawPath);
    }

    [Theory]
    // errors.md: "Execution status unknown." and "Send status unknown; execution status unknown."
    [InlineData("sell", "-1006", "An unexpected response was received from the message bus. Execution status unknown.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1007", "Timeout waiting for response from backend server. Send status unknown; execution status unknown.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1007", "Timeout waiting for response from backend server. Send status unknown; execution status unknown.", HttpStatusCode.OK)]
    // Errors on Binance's side that do not say the request was turned down.
    [InlineData("sell", "-1000", "An unknown error occurred while processing the request.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1001", "Internal error; unable to process your request. Please try again.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1006", "An unexpected response was received from the message bus. Execution status unknown.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1007", "Timeout waiting for response from backend server. Send status unknown; execution status unknown.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1000", "An unknown error occurred while processing the request.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1001", "Internal error; unable to process your request. Please try again.", HttpStatusCode.Conflict)]
    public async Task Binances_own_codes_for_an_unknown_status_leave_the_outcome_open(string request, string code, string message, HttpStatusCode status)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, $$"""{"code":{{code}},"msg":"{{message}}"}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        // (Binance sends its errors with an error status. Should one ever come with HTTP 200, the answer
        // names no order, and that leaves the outcome open as well.)
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        if (status != HttpStatusCode.OK)
            Assert.Equal(code, ex.Code);
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("sell", "-2010", "Account has insufficient balance for requested action.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1013", "Filter failure: LOT_SIZE", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1021", "Timestamp for this request is outside of the recvWindow.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1022", "Signature for this request is not valid.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-1121", "Invalid symbol.", HttpStatusCode.BadRequest)]
    [InlineData("sell", "-2015", "Invalid API-key, IP, or permissions for action.", HttpStatusCode.Unauthorized)]
    [InlineData("sell", "-1003", "Too many requests.", HttpStatusCode.TooManyRequests)]
    [InlineData("sell", "-1003", "Way too much request weight used; IP banned until 1765540800000.", (HttpStatusCode)418)]
    [InlineData("withdraw", "-4026", "User has insufficient balance", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1021", "Timestamp for this request is outside of the recvWindow.", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "-1002", "You are not authorized to execute this request.", HttpStatusCode.Unauthorized)]
    [InlineData("withdraw", "-2015", "Invalid API-key, IP, or permissions for action.", HttpStatusCode.Unauthorized)]
    [InlineData("withdraw", "-1003", "Too many requests.", HttpStatusCode.TooManyRequests)]
    public async Task A_refusal_is_not_an_open_outcome(string request, string code, string message, HttpStatusCode status)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, $$"""{"code":{{code}},"msg":"{{message}}"}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.Equal(code, ex.Code);
        Assert.Equal(status, ex.HttpStatus);
        // Binance said no: nothing was sold and nothing was sent.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, path);
    }

    [Fact]
    public async Task A_dropped_connection_on_a_request_that_moves_money_is_not_a_refusal()
    {
        foreach (var request in new[] { "sell", "withdraw" })
        {
            var (path, send) = MoneyRequest(request);
            var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("The connection was reset.")));
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => send(client));

            // The request may have arrived. Only a refusal proves that nothing moved, and this is none.
            Assert.False(ExchangeApiException.IsRefusal(ex));
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("key\n123")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("key 123")]
    [InlineData("k\u00e9y123")]
    [InlineData("key\u0000123")]
    public async Task A_key_that_cannot_travel_in_a_header_is_refused_before_anything_is_sent(string apiKey)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, FullOrder).On(WithdrawPath, """{"id":"7213fea8e94b4a5593d507237e5a555b"}"""), apiKey);
        foreach (var send in new Func<Task>[]
                 {
                     () => client.SellMarketAsync(new SpotSellRequest { Market = BtcUsdt, Amount = 1m, ClientId = "xp7sell1" }),
                     () => client.WithdrawAsync(Payout),
                     () => client.GetOrderAsync(BtcUsdt, "28", "xp7sell1"),
                     () => client.GetTradingBalancesAsync(null)
                 })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(send);
            // Nothing left this machine, so this is a refusal, and its words do not repeat the key.
            Assert.False(ex.OutcomeUnknown);
            Assert.Contains("Nothing was sent", ex.Message);
            Assert.DoesNotContain(apiKey, ex.Message);
            Assert.DoesNotContain("123", ex.Message);
        }
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void The_key_hints_name_what_converting_needs()
    {
        Assert.Contains(BinanceExchange.Descriptor.SettlementKeyHints, h => h.Contains("Converting") && h.Contains("Enable Spot & Margin Trading"));
    }
}
