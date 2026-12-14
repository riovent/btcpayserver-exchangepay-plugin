using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Bybit;

namespace ExchangePay.Core.Tests;

public class BybitTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string MarketPath = "/v5/market/instruments-info";
    private const string CreateOrderPath = "/v5/order/create";
    private const string OpenOrdersPath = "/v5/order/realtime";
    private const string OrderHistoryPath = "/v5/order/history";
    private const string TransferPath = "/v5/asset/transfer/inter-transfer";
    private const string TransferListPath = "/v5/asset/transfer/query-inter-transfer-list";
    private const string TradingBalancePath = "/v5/account/wallet-balance";
    private const string WithdrawalsPath = "/v5/asset/withdraw/query-record";
    private const string WithdrawPath = "/v5/asset/withdraw/create";

    private static readonly SpotMarket EthUsdt = new() { Symbol = "ETHUSDT", Base = "ETH", Quote = "USDT", MinValue = 5m, AmountStep = 0.00001m };

    private static (BybitClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new BybitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Bybit,
            Credentials = new ExchangeCredentials("key123", Secret),
            Region = region
        }, new FixedTime(Now)), http);

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static string Ok(string result) =>
        $$"""{"retCode":0,"retMsg":"OK","result":{{result}},"retExtInfo":{},"time":{{Ms(Now)}}}""";

    private static string Error(int code, string message) =>
        $$"""{"retCode":{{code}},"retMsg":"{{message}}","result":{},"retExtInfo":{},"time":{{Ms(Now)}}}""";

    private static string List(params string[] rows) => Ok($$"""{"list":[{{string.Join(",", rows)}}],"nextPageCursor":"","category":"spot"}""");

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

    [Fact]
    public void Trades_from_a_wallet_of_its_own()
    {
        var (client, _) = Create(new FakeHttp());
        Assert.True(client.SupportsTrading);
        // Deposits and withdrawals use the Funding wallet, spot orders the Unified Trading Account.
        Assert.True(client.HasSeparateTradingWallet);
        Assert.True(client.SupportsWithdrawal);
    }

    [Theory]
    [InlineData("global")]
    [InlineData("bytick")]
    [InlineData("tr")]
    [InlineData("kz")]
    [InlineData("ge")]
    [InlineData("ae")]
    [InlineData("id")]
    [InlineData("jp")]
    [InlineData("hk")]
    public void Every_site_but_bybit_eu_trades(string region)
    {
        var (client, _) = Create(new FakeHttp(), region);
        Assert.True(client.SupportsTrading);
        Assert.True(client.HasSeparateTradingWallet);
    }

    [Fact]
    public async Task Nothing_is_sold_or_moved_through_bybit_eu()
    {
        // That Bybit EU takes the order and transfer calls the same way is not verified.
        var (client, http) = Create(new FakeHttp(), region: "eu");
        Assert.False(client.SupportsTrading);
        Assert.False(client.HasSeparateTradingWallet);
        // Deposits, balances and withdrawals are not touched by this.
        Assert.True(client.SupportsWithdrawal);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SellMarketAsync(Sale));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetOrderAsync(EthUsdt, null, "cv1abc"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(Move));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "cv1abc", "ETH"));
        // Not one request went out.
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void Bybit_eu_is_told_by_its_host_when_the_address_was_entered_by_hand()
    {
        BybitClient At(string address) => new(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Bybit,
            Credentials = new ExchangeCredentials("key123", Secret),
            BaseUri = new Uri(address)
        }, new FixedTime(Now));

        Assert.False(At("https://api.bybit.eu").SupportsTrading);
        Assert.False(At("https://API.BYBIT.EU/").SupportsTrading);
        Assert.True(At("https://api.bybit.com").SupportsTrading);
    }

    [Fact]
    public async Task On_bybit_eu_the_balances_to_sell_are_those_of_the_funding_wallet()
    {
        // Without trading there is no second wallet to read: the Unified account is never asked.
        var http = new FakeHttp().On("/v5/asset/withdraw/withdrawable-amount", Ok("""
            {"limitAmountUsd":"595051.7","withdrawableAmount":{"FUND":{"coin":"USDC","withdrawableAmount":"20.5","availableBalance":"20.5"}}}
            """));
        var (client, _) = Create(http, region: "eu");
        Assert.Equal([new AssetBalance("USDC", 20.5m)], await client.GetTradingBalancesAsync(["USDC"]));
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == TradingBalancePath);
    }

    // ---- Symbol information ----

    // The spot example of Bybit's instruments info page.
    private const string OfficialInstrument = """
        {"symbolId":9,"symbol":"BTCUSDT","baseCoin":"BTC","quoteCoin":"USDT","innovation":"0","status":"Trading","marginTrading":"utaOnly","stTag":"0",
         "lotSizeFilter":{"basePrecision":"0.000001","quotePrecision":"0.0000001","minOrderQty":"0.000011","maxOrderQty":"83","minOrderAmt":"5",
           "maxOrderAmt":"8000000","maxLimitOrderQty":"83","maxMarketOrderQty":"41.5","postOnlyMaxLimitOrderSize":"60000"},
         "priceFilter":{"tickSize":"0.1"},"riskParameters":{"priceLimitRatioX":"0.005","priceLimitRatioY":"0.01"},"symbolType":""}
        """;

    private static string Instruments(params string[] items) => Ok($$"""{"category":"spot","list":[{{string.Join(",", items)}}]}""");

    [Fact]
    public async Task Reads_a_market_with_its_limits_without_a_key()
    {
        var (client, http) = Create(new FakeHttp().On(MarketPath, Instruments(OfficialInstrument)));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        Assert.NotNull(market);
        Assert.Equal("BTCUSDT", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        // An order has to be worth 5 USDT and its size a multiple of 0.000001 BTC.
        Assert.Equal(5m, market.MinValue);
        Assert.Equal(0.000001m, market.AmountStep);
        Assert.Null(market.AmountDecimals);
        // Bybit still lists a minimum quantity but no longer checks it.
        Assert.Null(market.MinAmount);
        // One market order sells 41.5 BTC at most.
        Assert.Equal(41.5m, market.MaxAmount);
        // maxOrderAmt is listed, but what it limits is not documented: it is not passed on as a limit.
        Assert.Null(market.MaxValue);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.bybit.com", req.Uri.Host);
        Assert.Equal($"{MarketPath}?category=spot&symbol=BTCUSDT", req.Uri.PathAndQuery);
        // Market data is public: neither the key nor a signature goes out.
        Assert.DoesNotContain(req.Headers.Keys, h => h.StartsWith("X-BAPI", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_market_is_asked_of_the_site_the_account_is_on()
    {
        // Every regional site lists its own markets.
        var (client, http) = Create(new FakeHttp().On(MarketPath, Instruments()), region: "tr");
        Assert.Null(await client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Equal("api.bybit.tr", Assert.Single(http.Requests).Uri.Host);
    }

    [Theory]
    // No such symbol: an empty list ...
    [InlineData("""{"retCode":0,"retMsg":"OK","result":{"category":"spot","list":[]},"retExtInfo":{},"time":1}""")]
    // ... or one of the errors that say the symbol is not valid.
    [InlineData("""{"retCode":10001,"retMsg":"params error: symbol invalid","result":{},"retExtInfo":{},"time":1}""")]
    [InlineData("""{"retCode":170121,"retMsg":"Invalid symbol.","result":{},"retExtInfo":{},"time":1}""")]
    public async Task A_market_that_does_not_exist_is_null(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(MarketPath, answer));
        Assert.Null(await client.GetSpotMarketAsync("ETH", "XYZ"));
    }

    [Theory]
    [InlineData("PreLaunch")]
    [InlineData("Closed")]
    [InlineData("")]
    public void A_market_that_is_not_trading_is_null(string status)
    {
        var item = OfficialInstrument.Replace("\"status\":\"Trading\"", $"\"status\":\"{status}\"");
        Assert.Null(BybitClient.ParseSpotMarket(Json($$"""{"list":[{{item}}]}"""), "BTC", "USDT"));
    }

    [Fact]
    public void Only_the_market_of_the_two_coins_is_accepted()
    {
        var list = Json($$"""{"list":[{{OfficialInstrument}}]}""");
        // An answer about another pair is not taken for the one that was asked for.
        Assert.Null(BybitClient.ParseSpotMarket(list, "BTC", "USDC"));
        Assert.Null(BybitClient.ParseSpotMarket(list, "WBTC", "USDT"));
        Assert.NotNull(BybitClient.ParseSpotMarket(list, "BTC", "USDT"));
    }

    [Fact]
    public void Limits_the_site_does_not_publish_stay_empty()
    {
        var market = BybitClient.ParseSpotMarket(Json(
            """{"list":[{"symbol":"SOLUSDC","baseCoin":"SOL","quoteCoin":"USDC","status":"Trading","lotSizeFilter":{"minOrderAmt":"0","basePrecision":""}}]}"""),
            "SOL", "USDC");
        Assert.NotNull(market);
        Assert.Equal("SOLUSDC", market.Symbol);
        Assert.Null(market.MinValue);
        Assert.Null(market.AmountStep);
        Assert.Null(market.AmountDecimals);
        Assert.Null(market.MaxAmount);
        Assert.Null(market.MaxValue);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    public void A_largest_market_order_of_zero_is_no_limit(string maxMarketOrderQty)
    {
        var item = OfficialInstrument.Replace("\"maxMarketOrderQty\":\"41.5\"", $"\"maxMarketOrderQty\":\"{maxMarketOrderQty}\"");
        var market = BybitClient.ParseSpotMarket(Json($$"""{"list":[{{item}}]}"""), "BTC", "USDT");
        Assert.NotNull(market);
        Assert.Null(market.MaxAmount);
    }

    [Fact]
    public async Task Another_market_data_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(MarketPath, Error(10016, "Server error.")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Equal("10016", ex.Code);
    }

    // ---- Selling ----

    [Fact]
    public async Task Sell_posts_a_signed_market_order_for_the_exact_base_amount()
    {
        // The example of Bybit's place order page.
        var (client, http) = Create(new FakeHttp().On(CreateOrderPath, Ok("""{"orderId":"1321003749386327552","orderLinkId":"cv1abc"}""")));
        var order = await client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv1abc" });

        // Bybit only says that it took the order.
        Assert.Equal("1321003749386327552", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(CreateOrderPath, req.Uri.PathAndQuery);
        Assert.Equal(
            """{"category":"spot","symbol":"ETHUSDT","side":"Sell","orderType":"Market","qty":"0.05","marketUnit":"baseCoin","isLeverage":0,"orderLinkId":"cv1abc"}""",
            req.Body);
        // A POST is signed over its body.
        AssertSigned(req);
    }

    [Theory]
    [InlineData("0.0500", "0.05")]
    [InlineData("1", "1")]
    [InlineData("12.000", "12")]
    [InlineData("0.00000001", "0.00000001")]
    // Not rounded and not cut: the caller has done that.
    [InlineData("0.123456789012345678", "0.123456789012345678")]
    [InlineData("1234567.891", "1234567.891")]
    public void Sell_sends_the_amount_as_it_is(string amount, string expected)
    {
        var body = Json(BybitClient.SellBody(new SpotSellRequest
        {
            Market = EthUsdt, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "cv2"
        }));
        Assert.Equal(expected, body.GetProperty("qty").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Sell_refuses_an_amount_that_is_not_positive(int amount)
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = amount, ClientId = "cv3" }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Sell_needs_a_client_id()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 1m, ClientId = " " }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(170131, "Balance insufficient")]
    [InlineData(170140, "Order value exceeded lower limit")]
    [InlineData(170137, "Order volume decimal too long")]
    // A second order with the same client id is refused.
    [InlineData(170141, "Duplicate clientOrderId")]
    [InlineData(110072, "OrderLinkedID is duplicate")]
    public async Task A_refused_order_is_an_exception(int code, string message)
    {
        var (client, _) = Create(new FakeHttp().On(CreateOrderPath, Error(code, message)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv4" }));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
    }

    [Fact]
    public async Task A_key_that_may_not_trade_is_an_authentication_error()
    {
        var (client, _) = Create(new FakeHttp().On(CreateOrderPath, Error(10005, "Permission denied, please check your API key permissions.")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv5" }));
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain(Secret, ex.Message);
    }

    // ---- Orders ----

    // The example of Bybit's open orders page (an order of a linear contract; a spot order has the same fields).
    private const string OfficialOrder = """
        {"orderId":"fd4300ae-7847-404e-b947-b46980a4d140","orderLinkId":"test-000005","blockTradeId":"","symbol":"ETHUSDT","price":"1600.00",
         "qty":"0.10","side":"Buy","isLeverage":"","positionIdx":1,"orderStatus":"New","cancelType":"UNKNOWN","rejectReason":"EC_NoError",
         "avgPrice":"0","leavesQty":"0.10","leavesValue":"160","cumExecQty":"0.00","cumExecValue":"0","cumExecFee":"0","timeInForce":"GTC",
         "orderType":"Limit","stopOrderType":"UNKNOWN","orderIv":"","triggerPrice":"0.00","takeProfit":"2500.00","stopLoss":"1500.00",
         "tpTriggerBy":"LastPrice","slTriggerBy":"LastPrice","triggerDirection":0,"triggerBy":"UNKNOWN","lastPriceOnCreated":"",
         "reduceOnly":false,"closeOnTrigger":false,"smpType":"None","smpGroup":"0","smpOrderId":"","tpslMode":"Full","tpLimitPrice":"",
         "slLimitPrice":"","placeType":"","createdTime":"1684738540559","updatedTime":"1684738540561","cumFeeDetail":{"MNT":"0.00242968"}}
        """;

    /// <summary>A spot market sell of 0.05 ETH as the order lists return it.</summary>
    private static string SellOrder(string status, string sold = "0", string value = "0", string fees = "{}",
        string orderId = "1321003749386327552", string clientId = "cv1abc", string cancelType = "UNKNOWN", string rejectReason = "EC_NoError") => $$"""
        {"orderId":"{{orderId}}","orderLinkId":"{{clientId}}","symbol":"ETHUSDT","price":"0","qty":"0.05","side":"Sell","isLeverage":"0",
         "orderStatus":"{{status}}","cancelType":"{{cancelType}}","rejectReason":"{{rejectReason}}","avgPrice":"","leavesQty":"0","leavesValue":"0",
         "cumExecQty":"{{sold}}","cumExecValue":"{{value}}","cumExecFee":"0","timeInForce":"IOC","orderType":"Market","marketUnit":"baseCoin",
         "createdTime":"1796126400000","updatedTime":"1796126400100","cumFeeDetail":{{fees}}}
        """;

    [Fact]
    public void Reads_the_documented_order_example()
    {
        var order = BybitClient.ParseOrder(Json(OfficialOrder), EthUsdt);
        Assert.Equal("fd4300ae-7847-404e-b947-b46980a4d140", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal("New", order.RawStatus);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        // The fee is passed on in the coin Bybit names.
        Assert.Equal(0.00242968m, order.Fee);
        Assert.Equal("MNT", order.FeeAsset);
    }

    [Theory]
    // Still working.
    [InlineData("New", "0", SpotOrderState.Pending)]
    [InlineData("PartiallyFilled", "0.02", SpotOrderState.Pending)]
    [InlineData("Untriggered", "0", SpotOrderState.Pending)]
    [InlineData("Triggered", "0", SpotOrderState.Pending)]
    // Ended with something sold, all of it or a part.
    [InlineData("Filled", "0.05", SpotOrderState.Done)]
    [InlineData("PartiallyFilledCanceled", "0.02", SpotOrderState.Done)]
    [InlineData("Cancelled", "0.02", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("PartiallyFilledCanceled", "0", SpotOrderState.Failed)]
    [InlineData("Cancelled", "0", SpotOrderState.Failed)]
    [InlineData("Rejected", "0", SpotOrderState.Failed)]
    [InlineData("Deactivated", "0", SpotOrderState.Failed)]
    // A filled order that names no quantity is not believed yet.
    [InlineData("Filled", "0", SpotOrderState.Pending)]
    // Nothing is concluded from a word Bybit does not document.
    [InlineData("Expired", "0.05", SpotOrderState.Pending)]
    [InlineData("", "0", SpotOrderState.Pending)]
    // The spelling does not matter.
    [InlineData("filled", "0.05", SpotOrderState.Done)]
    [InlineData("CANCELLED", "0", SpotOrderState.Failed)]
    public void Maps_every_order_status(string status, string sold, SpotOrderState expected)
    {
        var soldAmount = decimal.Parse(sold, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, BybitClient.MapOrderStatus(status, soldAmount));
        var order = BybitClient.ParseOrder(Json(SellOrder(status, sold, "100")), EthUsdt);
        Assert.Equal(expected, order.State);
        Assert.Equal(status, order.RawStatus);
        Assert.Equal(soldAmount, order.Sold);
    }

    [Fact]
    public async Task Reads_a_filled_order_by_its_order_id()
    {
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath,
            List(SellOrder("Filled", sold: "0.05", value: "152.4155", fees: """{"USDT":"0.1524155"}"""))));
        var order = await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal("1321003749386327552", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.05m, order.Sold);
        // What the sale brought in, before the fee.
        Assert.Equal(152.4155m, order.Received);
        Assert.Equal(0.1524155m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);
        Assert.Equal("Filled", order.RawStatus);

        // Found in the first list: nothing else is asked.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal($"{OpenOrdersPath}?category=spot&orderId=1321003749386327552", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task Reads_an_order_by_its_client_id_when_there_is_no_order_id()
    {
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath, List(SellOrder("New"))));
        var order = await client.GetOrderAsync(EthUsdt, null, "cv1abc");

        Assert.NotNull(order);
        Assert.Equal("1321003749386327552", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        var req = Assert.Single(http.Requests);
        Assert.Equal($"{OpenOrdersPath}?category=spot&orderLinkId=cv1abc", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task A_partly_filled_order_that_ended_is_done_with_what_was_sold()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, List(SellOrder("PartiallyFilledCanceled",
            sold: "0.02", value: "60.9662", fees: """{"USDT":"0.0609662"}""", cancelType: "CancelByUser"))));
        var order = await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.02m, order.Sold);
        Assert.Equal(60.9662m, order.Received);
        Assert.Equal("PartiallyFilledCanceled (cancelType CancelByUser)", order.RawStatus);
    }

    [Fact]
    public async Task A_rejected_order_is_failed_and_says_why()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath,
            List(SellOrder("Rejected", rejectReason: "EC_NoImmediateQtyToFill"))));
        var order = await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);
        Assert.Equal("Rejected (rejectReason EC_NoImmediateQtyToFill)", order.RawStatus);
    }

    [Fact]
    public async Task An_order_that_left_the_first_list_is_read_from_the_history()
    {
        // The first list only holds the open orders and the latest closed ones.
        var http = new FakeHttp()
            .On(OpenOrdersPath, List())
            .On(OrderHistoryPath, List(SellOrder("Filled", sold: "0.05", value: "152.4155", fees: """{"USDT":"0.1524155"}""")));
        var (client, _) = Create(http);
        var order = await client.GetOrderAsync(EthUsdt, null, "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.05m, order.Sold);
        Assert.Equal(
            [$"{OpenOrdersPath}?category=spot&orderLinkId=cv1abc", $"{OrderHistoryPath}?category=spot&orderLinkId=cv1abc"],
            http.Requests.Select(r => r.Uri.PathAndQuery));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task An_order_that_ended_without_a_fill_is_read_from_the_history_without_a_status_filter()
    {
        // A filter by status is not sent: an order that a filter hid would pass for one that was never placed.
        var http = new FakeHttp()
            .On(OpenOrdersPath, List())
            .On(r => r.RequestUri!.AbsolutePath != OrderHistoryPath ? null
                : r.RequestUri.Query.Contains("orderStatus=") ? List() : List(SellOrder("Cancelled", cancelType: "CancelByUser")));
        var (client, _) = Create(http);
        var order = await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal("Cancelled (cancelType CancelByUser)", order.RawStatus);
        // Each list is asked once, by the id alone.
        Assert.Equal(
            [$"{OpenOrdersPath}?category=spot&orderId=1321003749386327552", $"{OrderHistoryPath}?category=spot&orderId=1321003749386327552"],
            http.Requests.Select(r => r.Uri.PathAndQuery));
        Assert.All(http.Requests, r => Assert.Throws<KeyNotFoundException>(() => r.Query("orderStatus")));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task A_client_id_bybit_does_not_list_is_unknown_and_never_no_order()
    {
        // Placing an order is asynchronous: an order that is in neither list may still have been taken.
        // "No such order" would tell the caller that it may sell again.
        var (client, http) = Create(new FakeHttp().On("/v5/order/", List()));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv9never"));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Null(ex.HttpStatus);
        // Both lists were asked before that, each once and by the client id alone.
        Assert.Equal(
            [$"{OpenOrdersPath}?category=spot&orderLinkId=cv9never", $"{OrderHistoryPath}?category=spot&orderLinkId=cv9never"],
            http.Requests.Select(r => r.Uri.PathAndQuery));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task An_order_id_bybit_gave_out_is_pending_until_it_is_listed()
    {
        // Bybit takes an order before it lists it, so an order it confirmed is never reported as unknown.
        var (client, _) = Create(new FakeHttp().On("/v5/order/", List()));
        var order = await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal("1321003749386327552", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Null(order.RawStatus);
    }

    [Fact]
    public async Task A_row_of_another_order_is_not_taken_for_the_one_asked_for()
    {
        var other = SellOrder("Filled", sold: "0.05", value: "152", orderId: "999", clientId: "someoneelse");
        var (client, _) = Create(new FakeHttp().On("/v5/order/", List(other)));
        // Neither its fill nor its absence says anything about the order that was asked for.
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv1abc"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(SpotOrderState.Pending, (await client.GetOrderAsync(EthUsdt, "1321003749386327552", "cv1abc"))!.State);
    }

    [Theory]
    [InlineData("cumExecQty")]
    [InlineData("cumExecValue")]
    public async Task An_order_whose_entry_cannot_be_read_is_unknown(string field)
    {
        // The order exists. What cannot be read is how far it got, and that is not a format error of the caller.
        var row = SellOrder("Filled", sold: "0.05", value: "152.4155").Replace($"\"{field}\":\"", $"\"{field}\":\"n/a ");
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, List(row)));
        foreach (var orderId in new[] { "1321003749386327552", null })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, orderId, "cv1abc"));
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
        }
    }

    [Theory]
    // The fee in the quote coin goes first: it is the one that lowers what the sale brought in.
    [InlineData("""{"MNT":"0.002","USDT":"0.15"}""", "0.15", "USDT")]
    [InlineData("""{"usdt":"0.15"}""", "0.15", "USDT")]
    [InlineData("""{"MNT":"0.00242968"}""", "0.00242968", "MNT")]
    // Numbers are read like texts.
    [InlineData("""{"USDT":0.15}""", "0.15", "USDT")]
    // A text that holds the object.
    [InlineData("\"{\\\"USDT\\\":\\\"0.15\\\"}\"", "0.15", "USDT")]
    [InlineData("{}", null, null)]
    [InlineData("null", null, null)]
    [InlineData("\"\"", null, null)]
    [InlineData("\"not json\"", null, null)]
    [InlineData("""{"USDT":"n/a"}""", null, null)]
    public void Reads_the_fee_from_the_fee_details(string fees, string? fee, string? asset)
    {
        var order = BybitClient.ParseOrder(Json(SellOrder("Filled", "0.05", "152.4155", fees)), EthUsdt);
        Assert.Equal(fee is null ? null : decimal.Parse(fee, System.Globalization.CultureInfo.InvariantCulture), order.Fee);
        Assert.Equal(asset, order.FeeAsset);
        Assert.Equal(SpotOrderState.Done, order.State);
    }

    [Fact]
    public void The_retired_fee_field_is_not_passed_on()
    {
        // cumExecFee names no coin, and Bybit says not to use it for spot.
        var order = BybitClient.ParseOrder(Json(
            """{"orderId":"7","orderStatus":"Filled","cumExecQty":"0.05","cumExecValue":"152.4155","cumExecFee":"0.1524155"}"""), EthUsdt);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);
    }

    [Fact]
    public async Task An_order_lookup_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, Error(10006, "Too many visits. Exceeded the API Rate Limit.")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, "1", "cv1abc"));
        Assert.True(ex.IsRateLimited);
    }

    // ---- Transfers between the two wallets ----

    [Fact]
    public async Task Transfer_posts_a_signed_request_with_a_uuid_made_from_the_client_id()
    {
        const string uuid = "7b8aa5ce-63e0-524d-9f61-a62203b3066d";
        var (client, http) = Create(new FakeHttp().On(TransferPath, Ok($$"""{"transferId":"{{uuid}}","status":"SUCCESS"}""")));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "eth", Amount = 0.0500m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "cv1abc"
        });

        Assert.Equal(uuid, result.TransferId);
        Assert.Equal(WalletTransferState.Done, result.State);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(TransferPath, req.Uri.PathAndQuery);
        Assert.Equal(
            $$"""{"transferId":"{{uuid}}","coin":"ETH","amount":"0.05","fromAccountType":"FUND","toAccountType":"UNIFIED"}""",
            req.Body);
        AssertSigned(req);
    }

    [Fact]
    public void Transfer_back_goes_from_the_unified_account_to_the_funding_wallet()
    {
        var body = Json(BybitClient.TransferBody(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 152.26m, From = WalletKind.Trading, To = WalletKind.Funding, ClientId = "cv2abc"
        }, "3f8040af-046b-5349-8a61-78ac055d6f36"));
        Assert.Equal("UNIFIED", body.GetProperty("fromAccountType").GetString());
        Assert.Equal("FUND", body.GetProperty("toAccountType").GetString());
        Assert.Equal("152.26", body.GetProperty("amount").GetString());
        Assert.Equal("USDT", body.GetProperty("coin").GetString());
    }

    [Theory]
    [InlineData("SUCCESS", WalletTransferState.Done)]
    [InlineData("PENDING", WalletTransferState.Pending)]
    [InlineData("FAILED", WalletTransferState.Failed)]
    [InlineData("STATUS_UNKNOWN", WalletTransferState.Unknown)]
    [InlineData("success", WalletTransferState.Done)]
    // Nothing is concluded from a word Bybit does not document, or from no word at all.
    [InlineData("PROCESSING", WalletTransferState.Unknown)]
    [InlineData("", WalletTransferState.Unknown)]
    [InlineData(null, WalletTransferState.Unknown)]
    public async Task Maps_every_transfer_status(string? status, WalletTransferState expected)
    {
        Assert.Equal(expected, BybitClient.MapTransferStatus(status));
        // The same goes for a row of the transfer list.
        const string uuid = "7b8aa5ce-63e0-524d-9f61-a62203b3066d";
        var row = status is null ? $$"""{"transferId":"{{uuid}}"}""" : $$"""{"transferId":"{{uuid}}","status":"{{status}}"}""";
        var (listing, _) = Create(new FakeHttp().On(TransferListPath, Transfers(row)));
        Assert.Equal(new WalletTransferResult(uuid, expected), await listing.GetTransferAsync(null, "cv1abc", "ETH"));

        // An answer to the transfer itself that names no status is another matter, see below.
        if (string.IsNullOrEmpty(status))
            return;
        var (client, _) = Create(new FakeHttp().On(TransferPath, Ok($$"""{"transferId":"x","status":"{{status}}"}""")));
        var result = await client.TransferAsync(Move);
        Assert.Equal(expected, result.State);
        // The id that was sent is the one to ask by later, whatever the answer repeats.
        Assert.Equal(uuid, result.TransferId);
    }

    [Fact]
    public void A_transfer_id_is_a_uuid_that_only_depends_on_the_client_id()
    {
        // 32 hex digits are a UUID once the dashes are in.
        Assert.Equal("42c0cfb0-6bca-c242-bc76-4e6df6cbcb16", BybitClient.TransferIdOf("42c0cfb06bcac242bc764e6df6cbcb16"));
        Assert.Equal("42c0cfb0-6bca-c242-bc76-4e6df6cbcb16", BybitClient.TransferIdOf("42C0CFB06BCAC242BC764E6DF6CBCB16"));
        Assert.Equal("42c0cfb0-6bca-c242-bc76-4e6df6cbcb16", BybitClient.TransferIdOf("42c0cfb0-6bca-c242-bc76-4e6df6cbcb16"));

        // Any other id gets a name-based one: always the same for the same id, another for another id.
        var id = BybitClient.TransferIdOf("cv1abc");
        Assert.Equal("7b8aa5ce-63e0-524d-9f61-a62203b3066d", id);
        Assert.Equal(id, BybitClient.TransferIdOf("cv1abc"));
        Assert.Equal("3f8040af-046b-5349-8a61-78ac055d6f36", BybitClient.TransferIdOf("cv2abc"));
        Assert.NotEqual(id, BybitClient.TransferIdOf("CV1ABC"));
        Assert.True(Guid.TryParseExact(BybitClient.TransferIdOf("0123456789abcdefghijklmnopqrstuv"), "D", out _));
        Assert.Throws<ArgumentException>(() => BybitClient.TransferIdOf(" "));
    }

    [Fact]
    public void A_name_based_uuid_matches_the_published_example()
    {
        // Version 5 of "python.org" in the DNS namespace, as the Python documentation gives it.
        var dns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        Assert.Equal(new Guid("886313e1-3b8a-5372-9b90-0c9aee199e5d"), BybitClient.NameBasedUuid(dns, "python.org"));
    }

    [Fact]
    public async Task Transfer_refuses_what_cannot_be_a_transfer()
    {
        var (client, http) = Create(new FakeHttp());
        WalletTransferRequest Request(decimal amount, WalletKind from, WalletKind to) =>
            new() { Asset = "ETH", Amount = amount, From = from, To = to, ClientId = "cv1abc" };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(Request(0m, WalletKind.Funding, WalletKind.Trading)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(Request(-1m, WalletKind.Funding, WalletKind.Trading)));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(Request(1m, WalletKind.Funding, WalletKind.Funding)));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(Request(1m, WalletKind.Trading, WalletKind.Trading)));
        Assert.Empty(http.Requests);
    }

    [Theory]
    // A second transfer with the same id is refused.
    [InlineData(131214, "TransferId exist")]
    [InlineData(131212, "Insufficient balance")]
    [InlineData(131210, "Amount accuracy error")]
    public async Task A_refused_transfer_is_an_exception(int code, string message)
    {
        var (client, _) = Create(new FakeHttp().On(TransferPath, Error(code, message)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "cv1abc"
        }));
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
    }

    // The example of Bybit's internal transfer records page.
    private const string OfficialTransferRow = """
        {"transferId":"selfTransfer_a1091cc7-9364-4b74-8de1-18f02c6f2d5c","coin":"USDT","amount":"5000","fromAccountType":"SPOT",
         "toAccountType":"UNIFIED","timestamp":"1667283263000","status":"SUCCESS"}
        """;

    private static string Transfers(params string[] rows) =>
        Ok($$"""{"list":[{{string.Join(",", rows)}}],"nextPageCursor":"eyJtaW5JRCI6MTM1ODQ2OCwibWF4SUQiOjEzNTg0Njh9"}""");

    [Fact]
    public async Task Finds_a_transfer_by_the_id_bybit_confirmed()
    {
        var (client, http) = Create(new FakeHttp().On(TransferListPath, Transfers(OfficialTransferRow)));
        var result = await client.GetTransferAsync("a1091cc7-9364-4b74-8de1-18f02c6f2d5c", "cv1abc", "USDT");

        // The list spells the id with a prefix of its own.
        Assert.Equal(new WalletTransferResult("a1091cc7-9364-4b74-8de1-18f02c6f2d5c", WalletTransferState.Done), result);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal($"{TransferListPath}?transferId=a1091cc7-9364-4b74-8de1-18f02c6f2d5c", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Theory]
    [InlineData("SUCCESS", WalletTransferState.Done)]
    [InlineData("PENDING", WalletTransferState.Pending)]
    [InlineData("FAILED", WalletTransferState.Failed)]
    [InlineData("STATUS_UNKNOWN", WalletTransferState.Unknown)]
    public async Task Finds_a_transfer_by_its_client_id_alone(string status, WalletTransferState expected)
    {
        // The same UUID that TransferAsync sends for this client id.
        const string uuid = "7b8aa5ce-63e0-524d-9f61-a62203b3066d";
        var row = $$"""{"transferId":"{{uuid}}","coin":"ETH","amount":"0.05","fromAccountType":"FUND","toAccountType":"UNIFIED","timestamp":"1796126400000","status":"{{status}}"}""";
        var (client, http) = Create(new FakeHttp().On(TransferListPath, Transfers(row)));
        var result = await client.GetTransferAsync(null, "cv1abc", "ETH");

        Assert.Equal(new WalletTransferResult(uuid, expected), result);
        Assert.Equal(uuid, Assert.Single(http.Requests).Query("transferId"));
    }

    [Fact]
    public async Task A_transfer_bybit_does_not_list_is_unknown_and_never_missing()
    {
        // An empty list can mean never made, not listed yet, or older than the list goes back. "No such
        // transfer" would tell the caller that it may move the funds again.
        const string uuid = "7b8aa5ce-63e0-524d-9f61-a62203b3066d";
        var (client, http) = Create(new FakeHttp().On(TransferListPath, Transfers()));
        Assert.Equal(new WalletTransferResult(uuid, WalletTransferState.Unknown), await client.GetTransferAsync(null, "cv1abc", "ETH"));
        Assert.Equal(new WalletTransferResult(uuid, WalletTransferState.Unknown), await client.GetTransferAsync("", "cv1abc", "ETH"));
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal(uuid, r.Query("transferId")));
    }

    [Fact]
    public async Task A_confirmed_transfer_that_is_not_listed_is_unknown_and_never_missing()
    {
        // The list goes back seven days and may lag. A transfer Bybit confirmed is not called non-existent.
        const string uuid = "7b8aa5ce-63e0-524d-9f61-a62203b3066d";
        var (client, _) = Create(new FakeHttp().On(TransferListPath, Transfers()));
        Assert.Equal(new WalletTransferResult(uuid, WalletTransferState.Unknown), await client.GetTransferAsync(uuid, "cv1abc", "ETH"));
    }

    [Fact]
    public async Task Rows_of_other_transfers_prove_nothing()
    {
        // The list was not narrowed down to the id, so it cannot say that the transfer does not exist.
        var (client, _) = Create(new FakeHttp().On(TransferListPath, Transfers(OfficialTransferRow)));
        var result = await client.GetTransferAsync(null, "cv1abc", "ETH");
        Assert.Equal(new WalletTransferResult("7b8aa5ce-63e0-524d-9f61-a62203b3066d", WalletTransferState.Unknown), result);
    }

    [Fact]
    public async Task A_transfer_lookup_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(TransferListPath, Error(131205, "Query transfer error")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTransferAsync(null, "cv1abc", "ETH"));
        Assert.Equal("131205", ex.Code);
    }

    // ---- Balances of the trading wallet ----

    [Fact]
    public async Task Reads_what_the_unified_account_can_sell()
    {
        // Shaped like the example of Bybit's wallet balance page, with more coins.
        var http = new FakeHttp().On(TradingBalancePath, Ok("""
            {"list":[{"totalEquity":"3.31216591","accountIMRate":"0","totalMarginBalance":"3.00326056","accountType":"UNIFIED","coin":[
              {"availableToBorrow":"3","bonus":"0","accruedInterest":"0","availableToWithdraw":"0","totalOrderIM":"0","equity":"0","totalPositionMM":"0",
               "usdValue":"0","spotHedgingQty":"0.01592413","unrealisedPnl":"0","collateralSwitch":true,"borrowAmount":"0.0","totalPositionIM":"0",
               "walletBalance":"0","cumRealisedPnl":"0","locked":"0","marginCollateral":true,"coin":"BTC","spotBorrow":"0"},
              {"coin":"ETH","walletBalance":"0.75","locked":"0.25","spotBorrow":"0","equity":"0.75"},
              {"coin":"USDT","walletBalance":"152.2630845","locked":"0","spotBorrow":"","equity":"152.2630845"},
              {"coin":"SOL","walletBalance":"3","locked":"1","spotBorrow":"2.5"},
              {"coin":"ton","walletBalance":"4","locked":"","equity":"4"}
            ]}]}
            """));
        var (client, _) = Create(http);
        var balances = await client.GetTradingBalancesAsync(null);

        // What open orders hold and what was borrowed is not counted; an empty coin is left out.
        Assert.Equal([new AssetBalance("ETH", 0.5m), new AssetBalance("USDT", 152.2630845m), new AssetBalance("TON", 4m)], balances);
        Assert.Equal([new AssetBalance("USDT", 152.2630845m)], await client.GetTradingBalancesAsync(["usdt", "BTC"]));

        // One request for every coin, of the Unified account.
        Assert.All(http.Requests, r => Assert.Equal($"{TradingBalancePath}?accountType=UNIFIED", r.Uri.PathAndQuery));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public void Balances_of_another_account_type_are_not_counted()
    {
        var balances = BybitClient.ParseTradingBalances(Json("""
            {"list":[
              {"accountType":"CONTRACT","coin":[{"coin":"USDT","walletBalance":"900","locked":"0"}]},
              {"accountType":"UNIFIED","coin":[{"coin":"USDT","walletBalance":"10","locked":"0"}]}
            ]}
            """), null);
        Assert.Equal([new AssetBalance("USDT", 10m)], balances);
    }

    [Fact]
    public async Task The_funding_wallet_is_still_what_the_plain_balances_read()
    {
        var http = new FakeHttp().On("/v5/asset/withdraw/withdrawable-amount", Ok("""
            {"limitAmountUsd":"595051.7","withdrawableAmount":{
              "FUND":{"coin":"USDT","withdrawableAmount":"20.5","availableBalance":"20.5"},
              "UTA":{"coin":"USDT","withdrawableAmount":"152.26","availableBalance":"152.26"}}}
            """));
        var (client, _) = Create(http);
        Assert.Equal([new AssetBalance("USDT", 20.5m)], await client.GetBalancesAsync(["USDT"]));
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == TradingBalancePath);
    }

    // ---- Withdrawal status ----

    // The first row of the example of Bybit's withdrawal records page.
    private const string OfficialWithdrawal = """
        {"coin":"USDC","chain":"ETH","amount":"41.43008","txID":"0x3d7bddb797f0e86420c982c0723653b8b728fd0ec9953b6b354445848d83a185",
         "status":"success","toAddress":"0xE3De6d711e0951d34777b5Cd93c827F822ee8514","tag":"","withdrawFee":"5","createTime":"1742738305000",
         "updateTime":"1742738340000","withdrawId":"131629076","withdrawType":0,"fee":"","tax":"","taxRate":"","taxType":""}
        """;

    // The second row of the same example.
    private const string OtherOfficialWithdrawal = """
        {"coin":"USDT","chain":"SOL","amount":"951","txID":"53j7mUftUboJ2TVb1q3zjwNi9gNGWyQ8xhEpkFovzqaTf8LzuZKzr83XjbG62TZWBkWbn27km7SD6Sc9e1BuWUfJ",
         "status":"success","toAddress":"DhTEGye1vq2PPr8DPWit4HTDprnvnDiqpVHnHSY1Y82p","tag":"","withdrawFee":"1","createTime":"1742729329000",
         "updateTime":"1742729437000","withdrawId":"131603458","withdrawType":0,"fee":"","tax":"","taxRate":"","taxType":""}
        """;

    private static string Withdrawals(params string[] rows) =>
        Ok($$"""{"rows":[{{string.Join(",", rows)}}],"nextPageCursor":"eyJtaW5JRCI6MTMxNjAzNDU4LCJtYXhJRCI6MTMxNjI5MDc2fQ=="}""");

    [Fact]
    public async Task Reads_a_withdrawal_by_bybits_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Withdrawals(OtherOfficialWithdrawal, OfficialWithdrawal)));
        var status = await client.GetWithdrawalAsync("131629076", "xp1abc", "USDC");

        Assert.NotNull(status);
        // The row with the id that was asked for, not the first one.
        Assert.Equal("131629076", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("0x3d7bddb797f0e86420c982c0723653b8b728fd0ec9953b6b354445848d83a185", status.TxId);
        Assert.Equal(5m, status.Fee);
        Assert.Equal(41.43008m, status.Amount);
        Assert.Equal("success", status.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        // Type 2: withdrawals over a blockchain and transfers inside Bybit alike.
        Assert.Equal($"{WithdrawalsPath}?withdrawID=131629076&withdrawType=2", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Theory]
    // Sent and final.
    [InlineData("BlockchainConfirmed", "0xabc", 0, WithdrawalState.Completed)]
    [InlineData("BlockchainConfirmed", "", 0, WithdrawalState.Completed)]
    [InlineData("success", "0xabc", 0, WithdrawalState.Completed)]
    // A success that names no transaction has not been sent yet ...
    [InlineData("success", "", 0, WithdrawalState.Pending)]
    // ... unless it is a transfer inside Bybit, which has none.
    [InlineData("success", "", 1, WithdrawalState.Completed)]
    // On its way.
    [InlineData("SecurityCheck", "", 0, WithdrawalState.Pending)]
    [InlineData("Pending", "", 0, WithdrawalState.Pending)]
    [InlineData("MoreInformationRequired", "", 0, WithdrawalState.Pending)]
    // Refused, cancelled or failed: the funds are back.
    [InlineData("CancelByUser", "", 0, WithdrawalState.Failed)]
    [InlineData("Reject", "", 0, WithdrawalState.Failed)]
    [InlineData("Fail", "", 0, WithdrawalState.Failed)]
    // Bybit Turkey's review of large withdrawals: only the refund ends a rejection.
    [InlineData("HighValueReviewPending", "", 0, WithdrawalState.Pending)]
    [InlineData("HighValueReviewEDDSubmission", "", 0, WithdrawalState.Pending)]
    [InlineData("HighValueReviewRejected", "", 0, WithdrawalState.Pending)]
    [InlineData("HighValueReviewRejectedRfunding", "", 0, WithdrawalState.Pending)]
    [InlineData("HighValueReviewRejectedRefunded", "", 0, WithdrawalState.Failed)]
    // Bybit's own "Unknown", and any word it adds later.
    [InlineData("Unknown", "", 0, WithdrawalState.Unknown)]
    [InlineData("Unknown", "0xabc", 0, WithdrawalState.Unknown)]
    [InlineData("SomethingNew", "0xabc", 0, WithdrawalState.Unknown)]
    [InlineData("", "", 0, WithdrawalState.Unknown)]
    // The spelling does not matter.
    [InlineData("SUCCESS", "0xabc", 0, WithdrawalState.Completed)]
    [InlineData("pending", "", 0, WithdrawalState.Pending)]
    public void Maps_every_withdrawal_status(string status, string txId, int withdrawType, WithdrawalState expected)
    {
        var row = Json($$"""{"coin":"USDT","chain":"TRX","amount":"20","txID":"{{txId}}","status":"{{status}}","withdrawFee":"1","withdrawId":"77","withdrawType":{{withdrawType}}}""");
        var result = BybitClient.ParseWithdrawal(row);
        Assert.Equal(expected, result.State);
        Assert.Equal(status, result.RawStatus);
        Assert.Equal(txId.Length == 0 ? null : txId, result.TxId);
        Assert.Equal("77", result.WithdrawalId);
        Assert.Equal(20m, result.Amount);
        Assert.Equal(1m, result.Fee);
    }

    [Fact]
    public void A_withdrawal_row_without_a_fee_or_an_amount_leaves_them_empty()
    {
        var result = BybitClient.ParseWithdrawal(Json("""{"withdrawId":"78","status":"SecurityCheck","txID":"","amount":"","withdrawFee":""}"""));
        Assert.Equal(WithdrawalState.Pending, result.State);
        Assert.Null(result.TxId);
        Assert.Null(result.Fee);
        Assert.Null(result.Amount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Without_bybits_id_a_withdrawal_is_unknown_and_never_missing(string? withdrawalId)
    {
        // Bybit's list neither takes nor returns the request id of the withdrawal, so nothing read from it
        // can prove that the withdrawal was not made. "Not found" would let the caller send the funds again.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Withdrawals()));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(withdrawalId, "xp1abc", "USDT"));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Null(ex.HttpStatus);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("withdrawFee")]
    public async Task A_withdrawal_whose_entry_cannot_be_read_is_unknown(string field)
    {
        var row = OfficialWithdrawal.Replace($"\"{field}\":\"", $"\"{field}\":\"n/a ");
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Withdrawals(row)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("131629076", "xp1abc", "USDC"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_withdrawal_bybit_confirmed_but_does_not_list_is_unknown_and_never_missing(bool otherRows)
    {
        // The list goes back 30 days. An id Bybit gave out is not read as "never accepted".
        var answer = otherRows ? Withdrawals(OtherOfficialWithdrawal) : Withdrawals();
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, answer));
        var status = await client.GetWithdrawalAsync("131629076", "xp1abc", "USDC");

        Assert.NotNull(status);
        Assert.Equal("131629076", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Null(status.TxId);
        // Named as every exchange names it, so that a caller can tell it from a listed state nobody can read.
        Assert.Equal(Exchanges.ExchangeLookup.NotListed, status.RawStatus);
    }

    [Fact]
    public async Task A_withdrawal_lookup_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Error(10005, "Permission denied, please check your API key permissions.")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("131629076", "xp1abc", "USDC"));
        Assert.Equal("10005", ex.Code);
        Assert.True(ex.IsAuthenticationError);
    }

    [Fact]
    public void The_key_hints_name_what_converting_needs()
    {
        Assert.Contains(BybitExchange.Descriptor.SettlementKeyHints, h => h.Contains("Spot > Trade") && h.Contains("Account Transfer"));
        // No call tells where Bybit credits deposits, so the hint is all that keeps them in the wallet that is read.
        Assert.Contains(BybitExchange.Descriptor.SettlementKeyHints, h => h.Contains("deposit wallet on Funding") && h.Contains("Unified Trading Account"));
        Assert.Contains(BybitExchange.Descriptor.SettlementKeyHints, h => h.Contains("not available on Bybit EU"));
    }

    // ---- What an answer says about a request that moves money ----

    private static readonly SpotSellRequest Sale = new() { Market = EthUsdt, Amount = 0.05m, ClientId = "cv1abc" };

    private static readonly WalletTransferRequest Move = new()
    {
        Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "cv1abc"
    };

    private static readonly WithdrawalRequest Payout = new()
    {
        Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 20m, ClientId = "xp1abc"
    };

    /// <summary>The three requests that move money, each with the path it is posted to.</summary>
    private static (string Path, Func<BybitClient, Task> Send) MoneyRequest(string name) => name switch
    {
        "sell" => (CreateOrderPath, c => c.SellMarketAsync(Sale)),
        "withdraw" => (WithdrawPath, c => c.WithdrawAsync(Payout)),
        "transfer" => (TransferPath, c => c.TransferAsync(Move)),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Theory]
    [InlineData("sell", HttpStatusCode.InternalServerError)]
    [InlineData("sell", HttpStatusCode.BadGateway)]
    [InlineData("sell", HttpStatusCode.GatewayTimeout)]
    [InlineData("withdraw", HttpStatusCode.InternalServerError)]
    [InlineData("withdraw", HttpStatusCode.ServiceUnavailable)]
    [InlineData("withdraw", HttpStatusCode.RequestTimeout)]
    [InlineData("transfer", HttpStatusCode.InternalServerError)]
    [InlineData("transfer", HttpStatusCode.BadGateway)]
    [InlineData("transfer", HttpStatusCode.GatewayTimeout)]
    public async Task A_server_error_leaves_the_outcome_open_and_the_request_is_sent_once(string request, HttpStatusCode status)
    {
        var (path, send) = MoneyRequest(request);
        foreach (var body in new[] { "<html><body>upstream error</body></html>", Error(10016, "Server error."), "" })
        {
            var (client, http) = Create(new FakeHttp().On(path, body, status));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            Assert.Equal(status, ex.HttpStatus);
            // Bybit may have taken the request all the same: it is not sent a second time.
            var sent = Assert.Single(http.Requests);
            Assert.Equal(HttpMethod.Post, sent.Method);
            Assert.Equal(path, sent.Uri.AbsolutePath);
        }
    }

    [Theory]
    [InlineData("sell", "")]
    [InlineData("sell", "   ")]
    [InlineData("sell", "<html>")]
    [InlineData("withdraw", "")]
    [InlineData("withdraw", "   ")]
    [InlineData("withdraw", "<html>")]
    [InlineData("transfer", "")]
    [InlineData("transfer", "   ")]
    [InlineData("transfer", "<html>")]
    public async Task A_success_without_a_readable_body_leaves_the_outcome_open(string request, string body)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, body));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    // No result at all, an empty one, or one of another shape.
    [InlineData("sell", """{"retCode":0,"retMsg":"OK"}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":{}}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":[]}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":"accepted"}""")]
    [InlineData("sell", "[]")]
    [InlineData("sell", "{}")]
    // The field is there, but it is no id.
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":{"orderId":"","orderLinkId":"cv1abc"}}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":{"orderId":null,"orderLinkId":"cv1abc"}}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":{"orderId":{"id":"1"},"orderLinkId":"cv1abc"}}""")]
    [InlineData("sell", """{"retCode":0,"retMsg":"OK","result":{"orderId":["1"],"orderLinkId":"cv1abc"}}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK"}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":{}}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":[]}""")]
    [InlineData("withdraw", "[]")]
    [InlineData("withdraw", "{}")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":{"id":""}}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":{"id":" "}}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":{"id":null}}""")]
    [InlineData("withdraw", """{"retCode":0,"retMsg":"OK","result":{"id":{"value":"10195"}}}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK"}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":{}}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":[]}""")]
    [InlineData("transfer", "[]")]
    [InlineData("transfer", "{}")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":{"transferId":"x"}}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":{"transferId":"x","status":""}}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":{"transferId":"x","status":null}}""")]
    [InlineData("transfer", """{"retCode":0,"retMsg":"OK","result":{"transferId":"x","status":{"code":1}}}""")]
    public async Task An_accepted_request_whose_answer_cannot_be_read_leaves_the_outcome_open(string request, string body)
    {
        // Bybit answered with a success: the request may well have gone through. That is neither a refusal
        // nor an error in the format of the answer.
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, body));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Single(http.Requests);
    }

    [Theory]
    // Bybit refuses with an error code in an answer that is a success for HTTP ...
    [InlineData("sell", HttpStatusCode.OK, 170131, "Balance insufficient")]
    [InlineData("withdraw", HttpStatusCode.OK, 131083, "Withdraw address chain or destination tag are not equal")]
    [InlineData("transfer", HttpStatusCode.OK, 131212, "Insufficient balance")]
    // ... and a refusal by HTTP status is one as well.
    [InlineData("sell", HttpStatusCode.BadRequest, 10001, "Request parameter error.")]
    [InlineData("withdraw", HttpStatusCode.Forbidden, 10005, "Permission denied, please check your API key permissions.")]
    [InlineData("transfer", HttpStatusCode.Unauthorized, 10003, "API key is invalid.")]
    [InlineData("sell", HttpStatusCode.TooManyRequests, 10006, "Too many visits. Exceeded the API Rate Limit.")]
    public async Task A_refusal_proves_that_nothing_happened(string request, HttpStatusCode status, int code, string message)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, Error(code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("sell")]
    [InlineData("withdraw")]
    [InlineData("transfer")]
    public async Task A_refusal_without_a_body_is_still_a_refusal(string request)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, "", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }
}
