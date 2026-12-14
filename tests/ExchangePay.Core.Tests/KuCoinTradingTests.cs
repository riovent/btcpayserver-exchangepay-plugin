using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.KuCoin;

namespace ExchangePay.Core.Tests;

public class KuCoinTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (KuCoinClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new KuCoinClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.KuCoin,
            Credentials = new ExchangeCredentials("key123", "secret456", "pass789"),
            Region = region
        }, new FixedTime(Now)), http);

    private static KuCoinClient Client(HttpClient http) =>
        new(http, new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.KuCoin,
            Credentials = new ExchangeCredentials("key123", "secret456", "pass789")
        }, new FixedTime(Now));

    private static string Page(string items, int totalPage = 1) =>
        $$$"""{"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":1,"totalPage":{{{totalPage}}},"items":[{{{items}}}]}}""";

    // The key's own data. It is read once before the first request that moves money, to learn which key
    // version the key answers to.
    private const string KeyInfo =
        """{"code":"200000","data":{"remark":"account1","apiKey":"6705f5c311545b000157d3eb","apiVersion":3,"permission":"General,Spot,Transfer","ipWhitelist":"","createdAt":1728443843000,"uid":165111215,"isMaster":true}}""";

    private const string KeyInfoPath = "/api/v1/user/api-key";

    /// <summary>A fake that answers the read of the key's own data.</summary>
    private static FakeHttp Http() => new FakeHttp().On(KeyInfoPath, KeyInfo);

    private static string KeyVersion(HttpRequestMessage request) => request.Headers.GetValues("KC-API-KEY-VERSION").Single();

    private const string Empty = """{"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":0,"totalPage":0,"items":[]}}""";

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket Market = new() { Symbol = "BTC-USDT", Base = "BTC", Quote = "USDT" };

    // The official response example of GET /api/v2/symbols/{symbol}.
    private const string BtcUsdt = """
        {"code":"200000","data":{"symbol":"BTC-USDT","name":"BTC-USDT","baseCurrency":"BTC","quoteCurrency":"USDT","feeCurrency":"USDT","market":"USDS",
         "baseMinSize":"0.00001","quoteMinSize":"0.1","baseMaxSize":"10000000000","quoteMaxSize":"99999999","baseIncrement":"0.00000001",
         "quoteIncrement":"0.000001","priceIncrement":"0.1","priceLimitRate":"0.1","minFunds":"0.1","isMarginEnabled":true,"enableTrading":true,
         "feeCategory":1,"makerFeeCoefficient":"1.00","takerFeeCoefficient":"1.00","st":false,"callauctionIsEnabled":false,
         "callauctionPriceFloor":null,"callauctionPriceCeiling":null,"callauctionFirstStageStartTime":null,
         "callauctionSecondStageStartTime":null,"callauctionThirdStageStartTime":null,"tradingStartTime":null}}
        """;

    // The official response example of the order lookup by client id: a market buy by funds whose remainder was
    // too small to trade and was cancelled (cancelReason 11).
    private const string OrderByClientId = """
        {"code":"200000","data":{"id":"695f59478203450007f77322","symbol":"BTC-USDT","opType":"DEAL","type":"market","side":"buy","price":"0",
         "size":"0","funds":"0.1","dealSize":"0.00000111","dealFunds":"0.099942957","fee":"0.000099942957","feeCurrency":"USDT","stp":null,
         "timeInForce":"GTC","postOnly":false,"hidden":false,"iceberg":false,"visibleSize":"0","cancelAfter":0,"channel":"API",
         "clientOid":"9a1840ed0b5746459ede8e6f232daf2d","remark":null,"tags":null,"cancelExist":true,"createdAt":1767856455976,
         "tradeType":"TRADE","inOrderBook":false,"cancelReason":11,"active":false}}
        """;

    // The official response example of the order lookup by order id: a limit buy the user cancelled unfilled.
    private const string OrderById = """
        {"code":"200000","data":{"id":"68a3e81d2a090d00070575f7","symbol":"BTC-USDT","opType":"DEAL","type":"limit","side":"buy","price":"100000",
         "size":"0.00001","funds":"1","dealSize":"0","dealFunds":"0","fee":"0","feeCurrency":"USDT","stp":null,"timeInForce":"GTC","postOnly":false,
         "hidden":false,"iceberg":false,"visibleSize":"0","cancelAfter":0,"channel":"API","clientOid":"5c52e11203aa677f33e493fb",
         "remark":"order remarks","tags":null,"cancelExist":true,"createdAt":1755572253338,"lastUpdatedAt":1755572263485,"tradeType":"TRADE",
         "inOrderBook":false,"cancelledSize":"0.00001","cancelledFunds":"1","remainSize":"0","remainFunds":"0","tax":"0","cancelReason":0,"active":false}}
        """;

    // The official response example of GET /api/v1/accounts.
    private const string Accounts = """
        {"code":"200000","data":[
          {"id":"548674591753","currency":"USDT","type":"trade","balance":"26.66759503","available":"26.66759503","holds":"0"},
          {"id":"63355cd156298d0001b66e61","currency":"USDT","type":"main","balance":"0.01","available":"0.01","holds":"0"}]}
        """;

    // The official response example of GET /api/v1/withdrawals/{withdrawalId}: a transfer inside KuCoin, so no chain transaction.
    private const string WithdrawalById = """
        {"code":"200000","data":{"id":"67e6515f7960ba0007b42025","uid":165111215,"currency":"USDT","chainId":"trx","chainName":"TRC20",
         "currencyName":"USDT","status":"SUCCESS","failureReason":"","failureReasonMsg":null,"address":"TKFRQXSDcY4kd3QLzw7uK16GmLrjJggwX8",
         "memo":"","isInner":true,"amount":"3.00000000","fee":"0.00000000","walletTxId":null,"addressRemark":"test","remark":"this is Remark",
         "createdAt":1743147359000,"cancelType":"NON_CANCELABLE","taxes":null,"taxDescription":null,"txId":null,"returnStatus":"NOT_RETURN",
         "returnAmount":null,"returnCurrency":"KCS"}}
        """;

    [Fact]
    public void Trading_is_offered_with_a_separate_wallet_except_on_KuCoin_TR()
    {
        var (global, _) = Create(new FakeHttp());
        Assert.True(global.SupportsTrading);
        Assert.True(global.HasSeparateTradingWallet);
        var (australia, _) = Create(new FakeHttp(), "au");
        Assert.True(australia.SupportsTrading);
        Assert.True(australia.HasSeparateTradingWallet);
        var (turkey, _) = Create(new FakeHttp(), "tr");
        Assert.False(turkey.SupportsTrading);
        Assert.False(turkey.HasSeparateTradingWallet);
    }

    [Fact]
    public async Task KuCoin_TR_refuses_every_trading_call_without_a_request()
    {
        var (client, http) = Create(new FakeHttp(), "tr");
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 1m, ClientId = "xp1abc" }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetOrderAsync(Market, "1", "xp1abc"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync("1", "xp1abc", "BTC"));
        // Withdrawals are not offered there either, so there is nothing to look up.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetWithdrawalAsync("1", "xp1abc", "USDT"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Reads_a_market_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/symbols/BTC-USDT", BtcUsdt));
        var market = await client.GetSpotMarketAsync(" btc", "usdt");

        Assert.NotNull(market);
        Assert.Equal("BTC-USDT", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.00001m, market.MinAmount);
        Assert.Equal(0.1m, market.MinValue);
        Assert.Equal(0.00000001m, market.AmountStep);
        Assert.Null(market.AmountDecimals);
        // The documented upper limits of an order's base amount and quote amount.
        Assert.Equal(10000000000m, market.MaxAmount);
        Assert.Equal(99999999m, market.MaxValue);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v2/symbols/BTC-USDT", req.Uri.PathAndQuery);
        Assert.Equal("api.kucoin.com", req.Uri.Host);
        // Public: asked without the key.
        Assert.False(req.Headers.ContainsKey("KC-API-KEY"));
        Assert.False(req.Headers.ContainsKey("X-SITE-TYPE"));
    }

    [Fact]
    public async Task KuCoin_Australia_asks_for_its_own_markets()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/symbols/BTC-USDT", BtcUsdt), "au");
        Assert.NotNull(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal("australia", Assert.Single(http.Requests).Headers["X-SITE-TYPE"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_symbol_KuCoin_does_not_know_is_no_market(HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/symbols/", """{"code":"900001","msg":"symbol does not exist"}""", status));
        Assert.Null(await client.GetSpotMarketAsync("NOPE", "USDT"));
        Assert.Equal("/api/v2/symbols/NOPE-USDT", Assert.Single(http.Requests).Uri.PathAndQuery);
    }

    [Fact]
    public async Task An_empty_answer_is_no_market()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/symbols/", """{"code":"200000","data":null}"""));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
    }

    [Fact]
    public async Task Another_error_is_not_mistaken_for_a_missing_market()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/symbols/", """{"code":"500000","msg":"Internal Server Error"}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal("500000", ex.Code);
    }

    [Theory]
    // Trading is switched off.
    [InlineData("""{"symbol":"BTC-USDT","baseCurrency":"BTC","quoteCurrency":"USDT","baseMinSize":"0.00001","minFunds":"0.1","baseIncrement":"0.00000001","enableTrading":false}""")]
    // The answer does not say whether it trades.
    [InlineData("""{"symbol":"BTC-USDT","baseCurrency":"BTC","quoteCurrency":"USDT","baseMinSize":"0.00001","minFunds":"0.1","baseIncrement":"0.00000001"}""")]
    // Another market than the one asked for.
    [InlineData("""{"symbol":"XBT-USDT","baseCurrency":"XBT","quoteCurrency":"USDT","enableTrading":true}""")]
    [InlineData("""{"symbol":"BTC-USDC","baseCurrency":"BTC","quoteCurrency":"USDC","enableTrading":true}""")]
    [InlineData("""{"baseCurrency":"BTC","quoteCurrency":"USDT","enableTrading":true}""")]
    public void A_symbol_that_is_not_trading_or_not_the_one_asked_for_is_no_market(string symbol) =>
        Assert.Null(KuCoinClient.ParseSpotMarket(Parse(symbol), "BTC", "USDT"));

    [Fact]
    public void Limits_the_symbol_does_not_state_stay_unknown()
    {
        var market = KuCoinClient.ParseSpotMarket(Parse("""{"symbol":"KCS-USDT","baseCurrency":"KCS","quoteCurrency":"USDT","baseMinSize":"0","baseIncrement":"0.0001","enableTrading":true}"""), "KCS", "USDT");
        Assert.NotNull(market);
        Assert.Null(market.MinAmount);
        Assert.Null(market.MinValue);
        Assert.Equal(0.0001m, market.AmountStep);
        Assert.Null(market.MaxAmount);
        Assert.Null(market.MaxValue);
    }

    [Fact]
    public void An_upper_limit_whose_unit_is_not_documented_is_not_used()
    {
        // "maxMarketOrderSize" was added to the symbol without a word on whether it counts the base or the quote asset.
        var market = KuCoinClient.ParseSpotMarket(Parse("""
            {"symbol":"KCS-USDT","baseCurrency":"KCS","quoteCurrency":"USDT","baseMinSize":"0.01","baseMaxSize":"5000","quoteMaxSize":"0",
             "maxMarketOrderSize":"100","baseIncrement":"0.0001","enableTrading":true}
            """), "KCS", "USDT");
        Assert.NotNull(market);
        Assert.Equal(5000m, market.MaxAmount);
        Assert.Null(market.MaxValue);
    }

    [Fact]
    public async Task Sells_an_exact_base_amount_at_market()
    {
        // The official response example of POST /api/v1/hf/orders.
        var (client, http) = Create(Http().On("/api/v1/hf/orders",
            """{"code":"200000","data":{"orderId":"670fd33bf9406e0007ab3945","clientOid":"5c52e11203aa677f33e493fb"}}"""));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 0.12345678m, ClientId = "5c52e11203aa677f33e493fb" });

        Assert.Equal("670fd33bf9406e0007ab3945", result.OrderId);
        // Accepted, not matched yet: what it sold is read with the order lookup.
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Equal(0m, result.Received);

        // A read of the key's own data goes first on a client that has not made a signed call yet; the order goes out once.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.Equal(KeyInfoPath, http.Requests[0].Uri.PathAndQuery);
        var req = http.Requests[1];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v1/hf/orders", req.Uri.PathAndQuery);
        Assert.Equal("""{"clientOid":"5c52e11203aa677f33e493fb","symbol":"BTC-USDT","type":"market","side":"sell","size":"0.12345678"}""", req.Body);
        Assert.Equal("key123", req.Headers["KC-API-KEY"]);
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), req.Headers["KC-API-TIMESTAMP"]);
        // The body is part of the signature, exactly as sent.
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "POST", "/api/v1/hf/orders", req.Body), req.Headers["KC-API-SIGN"]);
    }

    [Fact]
    public async Task The_amount_to_sell_is_not_rounded()
    {
        var (client, http) = Create(Http().On("/api/v1/hf/orders", """{"code":"200000","data":{"orderId":"o1"}}"""));
        await client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 0.123456789012345678m, ClientId = "xp1abc" });
        using var body = JsonDocument.Parse(http.Requests[^1].Body);
        Assert.Equal("0.123456789012345678", body.RootElement.GetProperty("size").GetString());
        // A market order names the base amount or the quote amount, never both.
        Assert.False(body.RootElement.TryGetProperty("funds", out _));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.5")]
    public async Task An_amount_that_is_not_positive_is_refused_before_any_request(string amount)
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SellMarketAsync(new SpotSellRequest
        {
            Market = Market, Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "xp1abc"
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_sale_without_a_client_id_is_refused_before_any_request()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 1m, ClientId = " " }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("""{"code":"200004","msg":"Balance insufficient!"}""", HttpStatusCode.OK, "200004")]
    [InlineData("""{"code":"400100","msg":"account.available.amount -- Insufficient balance"}""", HttpStatusCode.BadRequest, "400100")]
    [InlineData("""{"code":"600203","msg":"Symbol BTC-USDT cant be traded"}""", HttpStatusCode.OK, "600203")]
    public async Task A_refused_sale_is_an_exception(string answer, HttpStatusCode status, string code)
    {
        var (client, _) = Create(Http().On("/api/v1/hf/orders", answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 1m, ClientId = "xp1abc" }));
        Assert.Equal(code, ex.Code);
        // KuCoin said no: nothing was sold.
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.DoesNotContain("secret456", ex.Message);
        Assert.DoesNotContain("pass789", ex.Message);
    }

    [Theory]
    [InlineData("""{"code":"200000","data":{}}""")]
    [InlineData("""{"code":"200000","data":null}""")]
    [InlineData("""{"code":"200000"}""")]
    [InlineData("""{"code":"200000","data":{"orderId":""}}""")]
    [InlineData("""{"code":"200000","data":{"orderId":{"value":"o1"}}}""")]
    [InlineData("""{"code":"200000","data":["o1"]}""")]
    public async Task A_sale_answer_without_an_order_id_leaves_open_what_happened(string answer)
    {
        var (client, http) = Create(Http().On("/api/v1/hf/orders", answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 1m, ClientId = "xp1abc" }));
        // KuCoin took the request: this is no refusal, and the order is not asked for a second time.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Reads_an_order_by_its_client_id()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/hf/orders/client-order/9a1840ed0b5746459ede8e6f232daf2d", OrderByClientId));
        var order = await client.GetOrderAsync(Market, null, "9a1840ed0b5746459ede8e6f232daf2d");

        Assert.NotNull(order);
        Assert.Equal("695f59478203450007f77322", order.OrderId);
        // Ended with a part filled: what was left was too small to trade.
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.00000111m, order.Sold);
        Assert.Equal(0.099942957m, order.Received);
        Assert.Equal(0.000099942957m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);
        Assert.Equal("done/cancelled:11", order.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/hf/orders/client-order/9a1840ed0b5746459ede8e6f232daf2d?symbol=BTC-USDT", req.Uri.PathAndQuery);
        // The query is signed as part of the endpoint.
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "GET",
            "/api/v1/hf/orders/client-order/9a1840ed0b5746459ede8e6f232daf2d?symbol=BTC-USDT", ""), req.Headers["KC-API-SIGN"]);
    }

    [Fact]
    public async Task Reads_an_order_by_its_order_id_when_there_is_one()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/hf/orders/68a3e81d2a090d00070575f7", OrderById));
        var order = await client.GetOrderAsync(Market, "68a3e81d2a090d00070575f7", "5c52e11203aa677f33e493fb");

        Assert.NotNull(order);
        Assert.Equal("68a3e81d2a090d00070575f7", order.OrderId);
        // Ended with nothing filled.
        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal(0m, order.Fee);
        Assert.Equal("done/cancelled:0", order.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v1/hf/orders/68a3e81d2a090d00070575f7?symbol=BTC-USDT", req.Uri.PathAndQuery);
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "GET",
            "/api/v1/hf/orders/68a3e81d2a090d00070575f7?symbol=BTC-USDT", ""), req.Headers["KC-API-SIGN"]);
    }

    [Theory]
    // Accepted, nothing matched yet.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","fee":"0","feeCurrency":"USDT","cancelExist":false,"active":true}""", SpotOrderState.Pending, "0", "0", "active")]
    // Partly filled and still working.
    [InlineData("""{"id":"o1","dealSize":"0.4","dealFunds":"40000","fee":"40","feeCurrency":"USDT","cancelExist":false,"active":true}""", SpotOrderState.Pending, "0.4", "40000", "active")]
    // Filled in full.
    [InlineData("""{"id":"o1","dealSize":"1","dealFunds":"100000","fee":"100","feeCurrency":"USDT","cancelExist":false,"active":false}""", SpotOrderState.Done, "1", "100000", "done")]
    // Partly filled, then the rest was cancelled because the book had no counterparty.
    [InlineData("""{"id":"o1","dealSize":"0.4","dealFunds":"40000","fee":"40","feeCurrency":"USDT","cancelExist":true,"cancelReason":10,"active":false}""", SpotOrderState.Done, "0.4", "40000", "done/cancelled:10")]
    // Rejected over the balance: ended with nothing sold, and the order says that it was cancelled.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","fee":"0","feeCurrency":"USDT","cancelExist":true,"cancelReason":9,"active":false}""", SpotOrderState.Failed, "0", "0", "done/cancelled:9")]
    // The same from an order placed a moment ago: a cancellation is final at once.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","cancelExist":true,"cancelReason":9,"createdAt":1797076799000,"active":false}""", SpotOrderState.Failed, "0", "0", "done/cancelled:9")]
    // Ended with nothing sold and no cancellation, one second after it was placed: its fills may not be booked yet.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","cancelExist":false,"createdAt":1797076799000,"active":false}""", SpotOrderState.Pending, "0", "0", "done")]
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","createdAt":1797076741000,"active":false}""", SpotOrderState.Pending, "0", "0", "done")]
    // The same once the order has had its time to settle: nothing was sold.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","cancelExist":false,"createdAt":1797076740000,"active":false}""", SpotOrderState.Failed, "0", "0", "done")]
    // An order that does not say when it was placed has not provably settled.
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","cancelExist":false,"active":false}""", SpotOrderState.Pending, "0", "0", "done")]
    [InlineData("""{"id":"o1","dealSize":"0","dealFunds":"0","createdAt":0,"active":false}""", SpotOrderState.Pending, "0", "0", "done")]
    // An answer that does not say whether the order is still working, or what it sold, is not called either way.
    [InlineData("""{"id":"o1","dealSize":"1","dealFunds":"100000"}""", SpotOrderState.Pending, "1", "100000", null)]
    [InlineData("""{"id":"o1","cancelExist":true,"cancelReason":99,"active":false}""", SpotOrderState.Pending, "0", "0", "done/cancelled:99")]
    public void Maps_every_order_state(string order, SpotOrderState state, string sold, string received, string? rawStatus)
    {
        var result = KuCoinClient.ParseOrder(Parse(order), Now);
        Assert.Equal("o1", result.OrderId);
        Assert.Equal(state, result.State);
        Assert.Equal(decimal.Parse(sold, System.Globalization.CultureInfo.InvariantCulture), result.Sold);
        Assert.Equal(decimal.Parse(received, System.Globalization.CultureInfo.InvariantCulture), result.Received);
        Assert.Equal(rawStatus, result.RawStatus);
    }

    [Fact]
    public void A_fee_paid_in_another_asset_is_reported_with_that_asset()
    {
        var result = KuCoinClient.ParseOrder(Parse("""{"id":"o1","dealSize":"1","dealFunds":"100","fee":"0.01","feeCurrency":"kcs","active":false}"""), Now);
        Assert.Equal(0.01m, result.Fee);
        Assert.Equal("KCS", result.FeeAsset);
    }

    [Theory]
    // KuCoin documents no answer for an order it does not have. None of these shapes is therefore proof that
    // the order was never placed, whatever their words say.
    [InlineData("""{"code":"200000","data":null}""", HttpStatusCode.OK, null)]
    [InlineData("""{"code":"200000","data":{}}""", HttpStatusCode.OK, null)]
    [InlineData("""{"code":"200000","data":[]}""", HttpStatusCode.OK, null)]
    [InlineData("""{"code":"400100","msg":"The order does not exist."}""", HttpStatusCode.OK, "400100")]
    [InlineData("""{"code":"400100","msg":"order_not_exist"}""", HttpStatusCode.BadRequest, "400100")]
    [InlineData("""{"code":"404000","msg":"Order not found"}""", HttpStatusCode.NotFound, "404000")]
    [InlineData("""{"code":"400100","msg":"Parameter Error"}""", HttpStatusCode.BadRequest, "400100")]
    [InlineData("""{"code":"500000","msg":"Internal Server Error"}""", HttpStatusCode.InternalServerError, "500000")]
    public async Task An_answer_without_the_order_is_no_proof_that_there_is_none(string answer, HttpStatusCode status, string? code)
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/hf/orders/", answer, status));
        var byId = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, "670fd33bf9406e0007ab3945", "xp1abc"));
        Assert.True(byId.OutcomeUnknown);
        Assert.Equal(code, byId.Code);
        var byClientId = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
        Assert.True(byClientId.OutcomeUnknown);
        Assert.Equal(code, byClientId.Code);
        // One read each: a lookup is not repeated behind the caller's back either.
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    // The caller has to slow down, or to look at its key: these stay what they are.
    [InlineData("""{"code":"429000","msg":"Too Many Requests"}""", HttpStatusCode.TooManyRequests)]
    [InlineData("""{"code":"429000","msg":"Too Many Requests"}""", HttpStatusCode.OK)]
    [InlineData("""{"code":"400003","msg":"KC-API-KEY not exists"}""", HttpStatusCode.Unauthorized)]
    [InlineData("""{"code":"400007","msg":"Access denied, require more permission"}""", HttpStatusCode.Forbidden)]
    public async Task A_rate_limit_or_a_rejected_key_is_reported_as_such_by_the_order_lookup(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/hf/orders/", answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
        Assert.True(ex.IsRateLimited || ex.IsAuthenticationError);
        Assert.False(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task An_answer_about_another_order_is_not_taken_for_the_one_asked_for()
    {
        var (byId, _) = Create(new FakeHttp().On("/api/v1/hf/orders/", OrderById));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => byId.GetOrderAsync(Market, "670fd33bf9406e0007ab3945", "xp1abc"));
        Assert.True(ex.OutcomeUnknown);

        var (byClientId, _) = Create(new FakeHttp().On("/api/v1/hf/orders/client-order/", OrderByClientId));
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => byClientId.GetOrderAsync(Market, null, "xp1abc"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("""{"code":"200000","data":{"id":"o1","dealSize":"a lot","active":false}}""")]
    [InlineData("""{"code":"200000","data":{"id":"o1","dealSize":"0","dealFunds":"0","createdAt":"yesterday","active":false}}""")]
    [InlineData("""{"code":"200000","data":{"id":"o1","dealSize":"0","dealFunds":"0","createdAt":99999999999999999,"active":false}}""")]
    [InlineData("""{"code":"200000","data":{"id":"o1","dealSize":"1","dealFunds":"1e400","active":false}}""")]
    public async Task An_order_that_cannot_be_read_leaves_open_where_it_stands(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/hf/orders/", answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, "o1", "xp1abc"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task An_order_that_ended_without_a_fill_is_believed_once_it_has_settled()
    {
        // Placed one second ago, ended, nothing sold, not cancelled.
        var http = new FakeHttp().On("/api/v1/hf/orders/",
            """{"code":"200000","data":{"id":"o1","clientOid":"xp1abc","dealSize":"0","dealFunds":"0","cancelExist":false,"createdAt":1797076799000,"active":false}}""");
        var time = new FixedTime(Now);
        var client = new KuCoinClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.KuCoin,
            Credentials = new ExchangeCredentials("key123", "secret456", "pass789")
        }, time);
        Assert.Equal(SpotOrderState.Pending, (await client.GetOrderAsync(Market, null, "xp1abc"))!.State);

        time.Now = Now + KuCoinClient.OrderSettleTime - TimeSpan.FromSeconds(2);
        Assert.Equal(SpotOrderState.Pending, (await client.GetOrderAsync(Market, null, "xp1abc"))!.State);

        time.Now = Now + KuCoinClient.OrderSettleTime;
        Assert.Equal(SpotOrderState.Failed, (await client.GetOrderAsync(Market, null, "xp1abc"))!.State);
    }

    [Fact]
    public async Task Moves_an_asset_to_the_spot_account_before_a_sale()
    {
        // The official response example of POST /api/v3/accounts/universal-transfer.
        var (client, http) = Create(Http().On("/api/v3/accounts/universal-transfer", """{"code":"200000","data":{"orderId":"6705f7248c6954000733ecac"}}"""));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "btc", Amount = 0.0003m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "53666633336123"
        });

        Assert.Equal("6705f7248c6954000733ecac", result.TransferId);
        // The answer does not say whether the amount has arrived.
        Assert.Equal(WalletTransferState.Pending, result.State);

        // A read of the key's own data goes first on a client that has not made a signed call yet; the transfer goes out once.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.Equal(KeyInfoPath, http.Requests[0].Uri.PathAndQuery);
        var req = http.Requests[1];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v3/accounts/universal-transfer", req.Uri.PathAndQuery);
        Assert.Equal("""{"clientOid":"53666633336123","type":"INTERNAL","currency":"BTC","amount":"0.0003","fromAccountType":"MAIN","toAccountType":"TRADE"}""", req.Body);
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "POST", "/api/v3/accounts/universal-transfer", req.Body), req.Headers["KC-API-SIGN"]);
    }

    [Fact]
    public async Task Moves_the_proceeds_back_to_the_funding_account()
    {
        var (client, http) = Create(Http().On("/api/v3/accounts/universal-transfer", """{"code":"200000","data":{"orderId":"t2"}}"""));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 99.942957m, From = WalletKind.Trading, To = WalletKind.Funding, ClientId = "xp1back"
        });
        Assert.Equal("t2", result.TransferId);
        using var body = JsonDocument.Parse(http.Requests[^1].Body);
        Assert.Equal("TRADE", body.RootElement.GetProperty("fromAccountType").GetString());
        Assert.Equal("MAIN", body.RootElement.GetProperty("toAccountType").GetString());
        Assert.Equal("USDT", body.RootElement.GetProperty("currency").GetString());
        Assert.Equal("99.942957", body.RootElement.GetProperty("amount").GetString());
    }

    [Fact]
    public async Task A_transfer_that_makes_no_sense_is_refused_before_any_request()
    {
        var (client, http) = Create(new FakeHttp());
        var transfer = new WalletTransferRequest { Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc" };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(transfer with { Amount = 0m }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(transfer with { Amount = -1m }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(transfer with { To = WalletKind.Funding }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(transfer with { ClientId = "" }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(transfer with { Asset = " " }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_refused_transfer_is_an_exception()
    {
        var (client, _) = Create(Http().On("/api/v3/accounts/universal-transfer",
            """{"code":"400100","msg":"account.available.amount -- Insufficient balance"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        Assert.Equal("400100", ex.Code);
        Assert.True(ExchangeApiException.IsRefusal(ex));
    }

    [Theory]
    [InlineData("""{"code":"200000","data":{}}""")]
    [InlineData("""{"code":"200000","data":null}""")]
    [InlineData("""{"code":"200000","data":{"orderId":null}}""")]
    [InlineData("""{"code":"200000","data":{"orderId":["t1"]}}""")]
    public async Task A_transfer_answer_without_an_order_id_leaves_open_what_happened(string answer)
    {
        var (client, http) = Create(Http().On("/api/v3/accounts/universal-transfer", answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task A_transfer_cannot_be_looked_up_and_says_so()
    {
        var (client, http) = Create(new FakeHttp());
        var byId = await client.GetTransferAsync("6705f7248c6954000733ecac", "53666633336123", "BTC");
        Assert.Equal(new WalletTransferResult("6705f7248c6954000733ecac", WalletTransferState.Unknown), byId);
        var byClientId = await client.GetTransferAsync(null, "53666633336123", "BTC");
        Assert.Equal(new WalletTransferResult(null, WalletTransferState.Unknown), byClientId);
        // KuCoin has no call for it, so none is made.
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Reads_the_spot_account_balances_for_trading()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/accounts", Accounts));
        var trading = await client.GetTradingBalancesAsync(["usdt"]);
        Assert.Equal(new AssetBalance("USDT", 26.66759503m), Assert.Single(trading));
        var req = Assert.Single(http.Requests);
        Assert.Equal("trade", req.Query("type"));
        Assert.Equal("USDT", req.Query("currency"));
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "GET", "/api/v1/accounts?currency=USDT&type=trade", ""), req.Headers["KC-API-SIGN"]);

        // The funding account is still what deposits and withdrawals use.
        var funding = await client.GetBalancesAsync(["USDT"]);
        Assert.Equal(new AssetBalance("USDT", 0.01m), Assert.Single(funding));
        Assert.Equal("main", http.Requests[1].Query("type"));

        var all = await client.GetTradingBalancesAsync(null);
        Assert.Equal(new AssetBalance("USDT", 26.66759503m), Assert.Single(all));
        Assert.DoesNotContain("currency=", http.Requests[2].Uri.Query);
    }

    [Fact]
    public async Task Reads_a_withdrawal_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/withdrawals/67e6515f7960ba0007b42025", WithdrawalById));
        var status = await client.GetWithdrawalAsync("67e6515f7960ba0007b42025", "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("67e6515f7960ba0007b42025", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Null(status.TxId);
        Assert.Equal(0m, status.Fee);
        Assert.Equal(3m, status.Amount);
        Assert.Equal("SUCCESS", status.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/withdrawals/67e6515f7960ba0007b42025", req.Uri.PathAndQuery);
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "GET", "/api/v1/withdrawals/67e6515f7960ba0007b42025", ""), req.Headers["KC-API-SIGN"]);
    }

    [Theory]
    [InlineData("SUCCESS", WithdrawalState.Completed)]
    [InlineData("FAILURE", WithdrawalState.Failed)]
    [InlineData("PROCESSING", WithdrawalState.Pending)]
    [InlineData("REVIEW", WithdrawalState.Pending)]
    [InlineData("WALLET_PROCESSING", WithdrawalState.Pending)]
    [InlineData("success", WithdrawalState.Completed)]
    // A status KuCoin has not documented is not guessed at.
    [InlineData("SOMETHING_NEW", WithdrawalState.Unknown)]
    [InlineData("", WithdrawalState.Unknown)]
    public void Maps_every_withdrawal_status(string status, WithdrawalState expected) =>
        Assert.Equal(expected, KuCoinClient.MapWithdrawalStatus(status));

    [Fact]
    public void A_failed_withdrawal_says_why()
    {
        // Built from the documented fields of the lookup by id.
        var status = KuCoinClient.ParseWithdrawal(Parse("""
            {"id":"w2","currency":"USDT","chainId":"trx","status":"FAILURE","failureReason":"REJECTED","failureReasonMsg":"rejected",
             "amount":"150.50000000","fee":"1.50000000","walletTxId":null,"txId":null,"returnStatus":"NOT_RETURN"}
            """));
        Assert.Equal(WithdrawalState.Failed, status.State);
        Assert.Equal("FAILURE/REJECTED", status.RawStatus);
        Assert.Equal(150.5m, status.Amount);
        Assert.Equal(1.5m, status.Fee);
        Assert.Null(status.TxId);
    }

    [Theory]
    [InlineData("""{"id":"w3","status":"SUCCESS","walletTxId":"3e2f1a9c8b7d@TXdest","txId":null}""", "3e2f1a9c8b7d")]
    [InlineData("""{"id":"w3","status":"SUCCESS","walletTxId":"0xabc"}""", "0xabc")]
    // The lookup by id also names the field "txId".
    [InlineData("""{"id":"w3","status":"SUCCESS","walletTxId":null,"txId":"0xdef"}""", "0xdef")]
    [InlineData("""{"id":"w3","status":"WALLET_PROCESSING","walletTxId":""}""", null)]
    public void Reads_the_transaction_id_of_a_withdrawal(string item, string? txId) =>
        Assert.Equal(txId, KuCoinClient.ParseWithdrawal(Parse(item)).TxId);

    [Theory]
    // What KuCoin answers for an id it does not know is not documented, and an id only ever comes from KuCoin.
    [InlineData("""{"code":"200000","data":null}""")]
    [InlineData("""{"code":"200000"}""")]
    [InlineData("""{"code":"200000","data":[]}""")]
    // A record of another withdrawal.
    [InlineData("""{"code":"200000","data":{"id":"other","currency":"USDT","status":"SUCCESS","amount":"5"}}""")]
    // A record whose amounts can't be read.
    [InlineData("""{"code":"200000","data":{"id":"67e6515f7960ba0007b42025","currency":"USDT","status":"SUCCESS","amount":"five"}}""")]
    public async Task A_withdrawal_answer_without_the_record_is_no_proof_that_there_is_none(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals/", answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("67e6515f7960ba0007b42025", "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    // KuCoin is sending the amount back, or has sent it back: the names and the meaning of these values are
    // not documented, so the withdrawal is not called completed and not called failed.
    [InlineData("SUCCESS", "PROCESSING", WithdrawalState.Unknown, "SUCCESS/return:PROCESSING")]
    [InlineData("SUCCESS", "SUCCESS", WithdrawalState.Unknown, "SUCCESS/return:SUCCESS")]
    [InlineData("SUCCESS", "SOMETHING_NEW", WithdrawalState.Unknown, "SUCCESS/return:SOMETHING_NEW")]
    // Nothing is coming back.
    [InlineData("SUCCESS", "NOT_RETURN", WithdrawalState.Completed, "SUCCESS")]
    [InlineData("SUCCESS", "not_return", WithdrawalState.Completed, "SUCCESS")]
    [InlineData("SUCCESS", "", WithdrawalState.Completed, "SUCCESS")]
    [InlineData("SUCCESS", null, WithdrawalState.Completed, "SUCCESS")]
    // A withdrawal that failed or is still under way is that, whatever comes back.
    [InlineData("FAILURE", "SUCCESS", WithdrawalState.Failed, "FAILURE/return:SUCCESS")]
    [InlineData("WALLET_PROCESSING", "PROCESSING", WithdrawalState.Pending, "WALLET_PROCESSING/return:PROCESSING")]
    public void A_withdrawal_that_is_coming_back_is_not_called_completed(string status, string? returnStatus, WithdrawalState state, string rawStatus)
    {
        var item = new System.Text.Json.Nodes.JsonObject { ["id"] = "w1", ["status"] = status, ["returnStatus"] = returnStatus, ["amount"] = "3" };
        var result = KuCoinClient.ParseWithdrawal(Parse(item.ToJsonString()));
        Assert.Equal(state, result.State);
        Assert.Equal(rawStatus, result.RawStatus);
    }

    [Fact]
    public async Task A_withdrawal_record_without_an_id_keeps_the_id_it_was_asked_by()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals/", """{"code":"200000","data":{"currency":"USDT","status":"PROCESSING","amount":"5","fee":"1"}}"""));
        var status = await client.GetWithdrawalAsync("w9", "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal("w9", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
    }

    [Fact]
    public async Task An_error_from_the_withdrawal_lookup_is_no_proof_that_nothing_was_sent()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals/", """{"code":"400100","msg":"Parameter Error"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("nope", "xp1abc", "USDT"));
        Assert.Equal("400100", ex.Code);
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Finds_a_withdrawal_by_the_client_id_in_its_remark()
    {
        // Built from the documented fields of the withdrawal list.
        var (client, http) = Create(new FakeHttp().On("/api/v1/withdrawals", Page("""
            {"id":"other","currency":"USDT","chain":"trx","status":"SUCCESS","address":"TXdest","memo":"","isInner":false,"amount":"1","fee":"1",
             "walletTxId":"aaa","createdAt":1797069600000,"updatedAt":1797069600000,"remark":"xp1zzz"},
            {"id":"670deec84d64da0007d7c946","currency":"USDT","chain":"trx","status":"WALLET_PROCESSING","address":"TXdest","memo":"","isInner":false,
             "amount":"150.5","fee":"1.5","walletTxId":"3e2f1a9c8b7d@TXdest","createdAt":1797069700000,"updatedAt":1797069760000,"remark":"xp1abc"}
            """)));
        var status = await client.GetWithdrawalAsync(null, "xp1abc", "usdt");

        Assert.NotNull(status);
        Assert.Equal("670deec84d64da0007d7c946", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Equal("3e2f1a9c8b7d", status.TxId);
        Assert.Equal(1.5m, status.Fee);
        Assert.Equal(150.5m, status.Amount);
        Assert.Equal("WALLET_PROCESSING", status.RawStatus);

        // The list can't be asked for a remark: it is read from the start of the lookup window.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/withdrawals", req.Uri.AbsolutePath);
        Assert.Equal("USDT", req.Query("currency"));
        Assert.Equal((Now - ExchangeLookup.ClientIdWindow).ToUnixTimeMilliseconds().ToString(), req.Query("startAt"));
        Assert.Equal("1", req.Query("currentPage"));
        Assert.Equal("500", req.Query("pageSize"));
    }

    [Fact]
    public async Task A_client_id_no_withdrawal_carries_is_no_withdrawal_once_the_list_was_read_to_its_end()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/withdrawals", Empty));
        Assert.Null(await client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Null(await client.GetWithdrawalAsync("", "xp1abc", "USDT"));
        Assert.Equal(2, http.Requests.Count);

        var (other, _) = Create(new FakeHttp().On("/api/v1/withdrawals",
            Page("""{"id":"other","currency":"USDT","status":"SUCCESS","amount":"1","remark":"xp1zzz"}""")));
        Assert.Null(await other.GetWithdrawalAsync(null, "xp1abc", "USDT"));

        // A list that does not say how many pages it has ends with a page that is not full.
        var (plain, _) = Create(new FakeHttp().On("/api/v1/withdrawals",
            """{"code":"200000","data":{"items":[{"id":"other","currency":"USDT","status":"SUCCESS","amount":"1","remark":"xp1zzz"}]}}"""));
        Assert.Null(await plain.GetWithdrawalAsync(null, "xp1abc", "USDT"));
    }

    private const string OtherWithdrawal = """{"id":"other","currency":"USDT","status":"SUCCESS","amount":"1","remark":"xp1zzz"}""";
    private const string TheWithdrawal = """{"id":"w7","currency":"USDT","status":"PROCESSING","amount":"150.5","fee":"1.5","remark":"xp1abc"}""";

    [Fact]
    public async Task The_withdrawal_list_is_read_to_its_last_page_before_a_client_id_counts_as_unknown()
    {
        // KuCoin hands out a smaller page than asked for: the page count, not the short page, says where the list ends.
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("currentPage=1&") ? Page(OtherWithdrawal, totalPage: 3)
            : r.RequestUri.Query.Contains("currentPage=2&") ? Page(OtherWithdrawal, totalPage: 3)
            : Page(TheWithdrawal, totalPage: 3));
        var (client, _) = Create(http);
        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal("w7", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Equal(["1", "2", "3"], http.Requests.Select(r => r.Query("currentPage")));

        var (none, noneHttp) = Create(new FakeHttp().On(_ => Page(OtherWithdrawal, totalPage: 3)));
        Assert.Null(await none.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Equal(3, noneHttp.Requests.Count);
    }

    [Theory]
    // No list at all.
    [InlineData("""{"code":"200000","data":null}""")]
    [InlineData("""{"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":0,"totalPage":0}}""")]
    [InlineData("""{"code":"200000","data":{"totalPage":1,"items":{"id":"w7"}}}""")]
    // A page count that can't be read.
    [InlineData("""{"code":"200000","data":{"totalPage":"many","items":[]}}""")]
    // More pages promised than delivered.
    [InlineData("""{"code":"200000","data":{"totalPage":2,"items":[]}}""")]
    public async Task A_withdrawal_list_that_cannot_be_read_to_its_end_is_no_proof_that_nothing_was_sent(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals", answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task A_withdrawal_list_without_an_end_stops_without_an_answer()
    {
        var full = string.Join(",", Enumerable.Range(0, KuCoinClient.PageSize).Select(i =>
            $$"""{"id":"o{{i}}","currency":"USDT","status":"SUCCESS","amount":"1","remark":"xp1zzz"}"""));
        var (client, http) = Create(new FakeHttp().On(_ => """{"code":"200000","data":{"items":[""" + full + "]}}"));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(KuCoinClient.MaxLookupPages, http.Requests.Count);
    }

    [Fact]
    public async Task Two_withdrawals_with_one_client_id_cannot_be_told_apart()
    {
        // The remark is no key: KuCoin would take a second withdrawal with the same one.
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals", Page(TheWithdrawal + "," + TheWithdrawal.Replace("w7", "w8"))));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);

        // One withdrawal seen on two pages, because the list moved while it was read, is one withdrawal.
        var (moved, _) = Create(new FakeHttp().On(_ => Page(TheWithdrawal, totalPage: 2)));
        Assert.Equal("w7", (await moved.GetWithdrawalAsync(null, "xp1abc", "USDT"))!.WithdrawalId);
    }

    [Theory]
    [InlineData("""{"code":"400100","msg":"Invalid currency"}""", HttpStatusCode.BadRequest, true)]
    [InlineData("""{"code":"500000","msg":"Internal Server Error"}""", HttpStatusCode.InternalServerError, true)]
    // The caller has to slow down, or to look at its key.
    [InlineData("""{"code":"429000","msg":"Too Many Requests"}""", HttpStatusCode.TooManyRequests, false)]
    [InlineData("""{"code":"400003","msg":"KC-API-KEY not exists"}""", HttpStatusCode.Unauthorized, false)]
    public async Task An_error_from_the_withdrawal_list_is_no_proof_that_nothing_was_sent(string answer, HttpStatusCode status, bool unknown)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/withdrawals", answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Equal(unknown, ex.OutcomeUnknown);
        Assert.Equal(!unknown, ex.IsRateLimited || ex.IsAuthenticationError);
    }

    [Fact]
    public async Task A_lookup_by_client_id_needs_the_client_id_and_the_asset()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetWithdrawalAsync(null, "", "USDT"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetWithdrawalAsync(null, "xp1abc", ""));
        Assert.Empty(http.Requests);
    }

    // ---- Requests that move money: sent once, and never called refused when nobody knows ----

    public enum Move
    {
        Sell,
        Withdraw,
        Transfer
    }

    private static string MovePath(Move move) => move switch
    {
        Move.Sell => "/api/v1/hf/orders",
        Move.Withdraw => "/api/v3/withdrawals",
        _ => "/api/v3/accounts/universal-transfer"
    };

    private static string Accepted(Move move) => move switch
    {
        Move.Withdraw => """{"code":"200000","data":{"withdrawalId":"w1"}}""",
        _ => """{"code":"200000","data":{"orderId":"o1"}}"""
    };

    // The read that goes before the request on a client that has not made a signed call yet: the key's own
    // data, or, for a withdrawal, the list in which an earlier one with the same client id would show.
    private static string ReadBefore(Move move) => move == Move.Withdraw ? "/api/v1/withdrawals" : KeyInfoPath;

    private static FakeHttp MoveHttp() => Http().On("/api/v1/withdrawals", Empty);

    private static Task Send(KuCoinClient client, Move move, CancellationToken cancellationToken = default) => move switch
    {
        Move.Sell => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 1m, ClientId = "xp1abc" }, cancellationToken),
        Move.Withdraw => client.WithdrawAsync(new WithdrawalRequest { Asset = "USDT", Chain = "trx", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc" }, cancellationToken),
        _ => client.TransferAsync(new WalletTransferRequest { Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc" }, cancellationToken)
    };

    /// <summary>One read, then the request itself, once.</summary>
    private static RecordedRequest AssertSentOnce(FakeHttp http, Move move)
    {
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.Equal(ReadBefore(move), http.Requests[0].Uri.AbsolutePath);
        var post = http.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal(MovePath(move), post.Uri.PathAndQuery);
        return post;
    }

    [Theory]
    [InlineData(Move.Sell, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Sell, HttpStatusCode.BadGateway)]
    [InlineData(Move.Sell, HttpStatusCode.GatewayTimeout)]
    [InlineData(Move.Withdraw, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Withdraw, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Move.Transfer, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Transfer, HttpStatusCode.GatewayTimeout)]
    public async Task A_server_error_on_a_request_that_moves_money_leaves_the_outcome_open(Move move, HttpStatusCode status)
    {
        var (client, http) = Create(MoveHttp().On(MovePath(move), """{"code":"500000","msg":"Internal Server Error"}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, move);
    }

    [Theory]
    [InlineData(Move.Sell, "")]
    [InlineData(Move.Sell, "<html>502 Bad Gateway</html>")]
    [InlineData(Move.Withdraw, "")]
    [InlineData(Move.Withdraw, "   ")]
    [InlineData(Move.Transfer, "")]
    [InlineData(Move.Transfer, "{")]
    public async Task A_success_code_without_a_readable_answer_leaves_the_outcome_open(Move move, string body)
    {
        var (client, http) = Create(MoveHttp().On(MovePath(move), body));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, move);
    }

    [Theory]
    [InlineData(Move.Sell, """{"code":"400100","msg":"account.available.amount -- Insufficient balance"}""", HttpStatusCode.BadRequest)]
    [InlineData(Move.Sell, """{"code":"400200","msg":"Forbidden to place an order"}""", HttpStatusCode.Forbidden)]
    [InlineData(Move.Sell, """{"code":"200004","msg":"Balance insufficient!"}""", HttpStatusCode.OK)]
    [InlineData(Move.Withdraw, """{"code":"260325","msg":"Already set withdraw whitelist, this address is not favorite address"}""", HttpStatusCode.BadRequest)]
    [InlineData(Move.Withdraw, """{"code":"400100","msg":"Insufficient balance"}""", HttpStatusCode.OK)]
    [InlineData(Move.Transfer, """{"code":"400100","msg":"account.available.amount -- Insufficient balance"}""", HttpStatusCode.BadRequest)]
    [InlineData(Move.Transfer, """{"code":"429000","msg":"Too Many Requests"}""", HttpStatusCode.TooManyRequests)]
    public async Task A_refusal_of_a_request_that_moves_money_proves_that_nothing_moved(Move move, string answer, HttpStatusCode status)
    {
        var (client, http) = Create(MoveHttp().On(MovePath(move), answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, move);
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task A_request_that_moves_money_goes_out_once_when_it_is_accepted(Move move)
    {
        var (client, http) = Create(MoveHttp().On(MovePath(move), Accepted(move)));
        await Send(client, move);
        var post = AssertSentOnce(http, move);
        Assert.Equal("3", post.Headers["KC-API-KEY-VERSION"]);
    }

    [Theory]
    // KuCoin could not verify the passphrase or the signature, or names the key version: these are the answers
    // a read is tried a second time on, as an older key. A request that moves money is not.
    [InlineData(Move.Sell, """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}""")]
    [InlineData(Move.Sell, """{"code":"400005","msg":"Invalid KC-API-SIGN"}""")]
    [InlineData(Move.Sell, """{"code":"400006","msg":"Invalid KC-API-KEY-VERSION"}""")]
    [InlineData(Move.Withdraw, """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}""")]
    [InlineData(Move.Withdraw, """{"code":"400005","msg":"Invalid KC-API-SIGN"}""")]
    [InlineData(Move.Withdraw, """{"code":"400006","msg":"Invalid KC-API-KEY-VERSION"}""")]
    [InlineData(Move.Transfer, """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}""")]
    [InlineData(Move.Transfer, """{"code":"400005","msg":"Invalid KC-API-SIGN"}""")]
    [InlineData(Move.Transfer, """{"code":"400006","msg":"Invalid KC-API-KEY-VERSION"}""")]
    public async Task A_request_that_moves_money_is_not_tried_again_with_another_key_version(Move move, string answer)
    {
        // The read before it goes through, the request itself is answered with the error. Both as an error
        // code in a successful answer and as an error status.
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized })
        {
            var (client, http) = Create(MoveHttp().On(MovePath(move), answer, status));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
            Assert.True(ExchangeApiException.IsRefusal(ex));
            var post = AssertSentOnce(http, move);
            Assert.Equal("3", post.Headers["KC-API-KEY-VERSION"]);

            // Asked again by the caller, it goes out again once, and again with the version the read was accepted with.
            http.Requests.Clear();
            await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
            var posts = http.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
            Assert.Equal("3", Assert.Single(posts).Headers["KC-API-KEY-VERSION"]);
        }
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task The_key_version_is_learned_with_a_read_and_the_request_is_then_sent_once(Move move)
    {
        // A key made as version 2: KuCoin refuses everything that is signed as version 3.
        var http = new FakeHttp().On(r => KeyVersion(r) == "3" ? """{"code":"400005","msg":"Invalid KC-API-SIGN"}"""
            : r.Method == HttpMethod.Post ? Accepted(move)
            : r.RequestUri!.AbsolutePath == KeyInfoPath ? KeyInfo
            : Empty);
        var (client, _) = Create(http);
        await Send(client, move);

        // The read is what gets tried both ways. The request that moves money goes out once, the way that worked.
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal([HttpMethod.Get, HttpMethod.Get, HttpMethod.Post], http.Requests.Select(r => r.Method));
        Assert.Equal(["3", "2", "2"], http.Requests.Select(r => r.Headers["KC-API-KEY-VERSION"]));
        Assert.Equal(ReadBefore(move), http.Requests[0].Uri.AbsolutePath);
        Assert.Equal(ReadBefore(move), http.Requests[1].Uri.AbsolutePath);
        Assert.Equal(MovePath(move), http.Requests[2].Uri.PathAndQuery);
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task Nothing_is_sent_with_credentials_KuCoin_rejects_either_way(Move move)
    {
        // A wrong passphrase: refused as version 3 and as version 2.
        var http = new FakeHttp().On(r => KeyVersion(r) == "3"
            ? """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}"""
            : """{"code":"400005","msg":"Invalid KC-API-SIGN"}""");
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        Assert.Equal("400004", ex.Code);
        // Nothing went out that moves money, and the caller is told so.
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.DoesNotContain("pass789", ex.Message);
        Assert.DoesNotContain("secret456", ex.Message);
    }

    [Theory]
    [InlineData(Move.Sell, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Sell, HttpStatusCode.TooManyRequests)]
    [InlineData(Move.Withdraw, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Withdraw, HttpStatusCode.TooManyRequests)]
    [InlineData(Move.Transfer, HttpStatusCode.InternalServerError)]
    [InlineData(Move.Transfer, HttpStatusCode.TooManyRequests)]
    public async Task Nothing_is_sent_when_the_read_before_it_fails_and_that_is_no_open_outcome(Move move, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp()
            .On(ReadBefore(move), """{"code":"500000","msg":"Try again later"}""", status)
            .On(MovePath(move), Accepted(move)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        // The request never left, so there is nothing to look up afterwards: it is as good as refused.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(status == HttpStatusCode.TooManyRequests, ex.IsRateLimited);
        var read = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, read.Method);
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Transfer)]
    public async Task A_client_that_knows_its_key_version_sends_the_request_and_nothing_else(Move move)
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/accounts", Accounts)
            .On(MovePath(move), """{"code":"500000","msg":"Internal Server Error"}""", HttpStatusCode.InternalServerError));
        // Any signed read tells which key version the key answers to.
        await client.GetTradingBalancesAsync(["USDT"]);
        http.Requests.Clear();

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        Assert.True(ex.OutcomeUnknown);
        var only = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, only.Method);
        Assert.Equal(MovePath(move), only.Uri.PathAndQuery);
    }

    /// <summary>Drops the connection on every request to one path, after counting it, and passes the others on.</summary>
    private sealed class DroppedOn(string path, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Dropped { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != path)
                return base.SendAsync(request, cancellationToken);
            Dropped++;
            throw new HttpRequestException("Connection reset by peer");
        }
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task A_dropped_connection_on_a_request_that_moves_money_is_not_followed_by_a_second_try(Move move)
    {
        var http = MoveHttp();
        var dropping = new DroppedOn(MovePath(move), http);
        var client = Client(new HttpClient(dropping));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Send(client, move));
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(1, dropping.Dropped);
        // Only the read before it reached KuCoin.
        Assert.Equal(HttpMethod.Get, Assert.Single(http.Requests).Method);
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task A_dropped_connection_on_the_read_before_it_means_nothing_was_sent(Move move)
    {
        var http = new FakeHttp().On(MovePath(move), Accepted(move));
        var dropping = new DroppedOn(ReadBefore(move), http);
        var client = Client(new HttpClient(dropping));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, move));
        // The request that moves money never left: the caller has nothing to look up and may ask again.
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Nothing was sent", ex.ExchangeMessage);
        Assert.Equal(1, dropping.Dropped);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(Move.Sell)]
    [InlineData(Move.Withdraw)]
    [InlineData(Move.Transfer)]
    public async Task A_caller_that_cancels_during_the_read_before_it_gets_its_cancellation_back(Move move)
    {
        using var cancelled = new CancellationTokenSource();
        var http = new FakeHttp().On(r =>
        {
            cancelled.Cancel();
            cancelled.Token.ThrowIfCancellationRequested();
            return null;
        });
        var client = Client(http.Client());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(client, move, cancelled.Token));
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task A_withdrawal_is_not_sent_when_the_list_of_earlier_ones_cannot_be_read()
    {
        foreach (var list in new[]
                 {
                     """{"code":"200000","data":null}""",
                     """{"code":"200000","data":{"totalPage":"many","items":[]}}""",
                     """{"code":"200000","data":{"totalPage":2,"items":[]}}"""
                 })
        {
            var (client, http) = Create(new FakeHttp()
                .On("/api/v1/withdrawals", list)
                .On("/api/v3/withdrawals", Accepted(Move.Withdraw)));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, Move.Withdraw));
            // An earlier withdrawal with this client id could not be ruled out, so nothing was sent.
            Assert.True(ExchangeApiException.IsRefusal(ex));
            Assert.DoesNotContain(http.Requests, r => r.Method == HttpMethod.Post);
        }
    }

    [Fact]
    public async Task A_withdrawal_that_shows_on_a_later_page_of_the_list_is_not_sent_again()
    {
        var http = new FakeHttp().On(r => r.Method == HttpMethod.Post ? Accepted(Move.Withdraw)
            : r.RequestUri!.Query.Contains("currentPage=1&") ? Page(OtherWithdrawal, totalPage: 2)
            : Page(TheWithdrawal, totalPage: 2));
        var (client, _) = Create(http);
        var result = await client.WithdrawAsync(new WithdrawalRequest { Asset = "USDT", Chain = "trx", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc" });
        Assert.Equal("w7", result.WithdrawalId);
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task An_earlier_withdrawal_without_a_readable_id_is_neither_sent_again_nor_called_refused()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/withdrawals", Page("""{"currency":"USDT","status":"PROCESSING","amount":"150.5","remark":"xp1abc"}"""))
            .On("/api/v3/withdrawals", Accepted(Move.Withdraw)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, Move.Withdraw));
        Assert.True(ex.OutcomeUnknown);
        Assert.DoesNotContain(http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("""{"code":"200000","data":{}}""")]
    [InlineData("""{"code":"200000","data":null}""")]
    [InlineData("""{"code":"200000","data":{"withdrawalId":""}}""")]
    [InlineData("""{"code":"200000","data":{"withdrawalId":{"id":"w1"}}}""")]
    public async Task A_withdrawal_answer_without_an_id_leaves_open_what_happened(string answer)
    {
        var (client, http) = Create(MoveHttp().On(MovePath(Move.Withdraw), answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Send(client, Move.Withdraw));
        Assert.True(ex.OutcomeUnknown);
        AssertSentOnce(http, Move.Withdraw);
    }

    [Fact]
    public void The_key_hints_say_which_account_mode_selling_is_written_for()
    {
        // The API does not tell a classic from a unified account in any documented way, so the merchant is told.
        Assert.Contains(KuCoinExchange.Descriptor.SettlementKeyHints, h => h.Contains("classic", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(KuCoinExchange.Descriptor.SettlementKeyHints, h => h.Contains("FlexTransfers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("key\n123")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("key 123")]
    [InlineData("k\u00e9y123")]
    [InlineData("key\u0000123")]
    public async Task A_key_that_cannot_travel_in_a_header_is_refused_before_anything_is_sent(string apiKey)
    {
        // No request is answered: one that left this machine would end the test with another error.
        var http = new FakeHttp();
        var client = new KuCoinClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.KuCoin,
            Credentials = new ExchangeCredentials(apiKey, "secret456", "pass789")
        }, new FixedTime(Now));
        foreach (var send in new Func<Task>[]
                 {
                     () => client.SellMarketAsync(new SpotSellRequest { Market = Market, Amount = 0.01m, ClientId = "xp1abc" }),
                     () => client.WithdrawAsync(new WithdrawalRequest { Asset = "USDT", Chain = "trx", Address = "TDest", Amount = 25m, ClientId = "xp1abc" }),
                     () => client.TransferAsync(new WalletTransferRequest { Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc" }),
                     () => client.GetTradingBalancesAsync(null),
                     () => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }),
                     () => client.GetAccountAsync()
                 })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(send);
            // Nothing left this machine, so this is a refusal, and its words do not repeat the key.
            Assert.False(ex.OutcomeUnknown);
            AssertSaysNothingWasSent(ex, apiKey);
        }
        // A lookup that could not be made proves nothing about the order, the withdrawal or the transfer.
        foreach (var lookup in new Func<Task>[]
                 {
                     () => client.GetOrderAsync(Market, "5c52e11203aa677f33e493fb", "xp1abc"),
                     () => client.GetOrderAsync(Market, null, "xp1abc"),
                     () => client.GetWithdrawalAsync(null, "xp1abc", "USDT")
                 })
            AssertSaysNothingWasSent(await Assert.ThrowsAsync<ExchangeApiException>(lookup), apiKey);
        Assert.Equal(WalletTransferState.Unknown, (await client.GetTransferAsync(null, "xp1abc", "BTC"))?.State);
        Assert.Empty(http.Requests);
    }

    private static void AssertSaysNothingWasSent(ExchangeApiException ex, string apiKey)
    {
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain(apiKey, ex.Message);
        Assert.DoesNotContain("123", ex.Message);
        Assert.DoesNotContain("Injected", ex.Message);
    }
}
