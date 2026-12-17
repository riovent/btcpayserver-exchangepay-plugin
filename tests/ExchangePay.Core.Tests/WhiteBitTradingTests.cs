using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

/// <summary>Selling on the Trade balance, the transfers around it, and the status of a withdrawal.</summary>
public class WhiteBitTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string MarketsPath = "/api/v4/public/markets";
    private const string TradeBalancePath = "/api/v4/trade-account/balance";
    private const string SellPath = "/api/v4/order/market";
    private const string OpenOrdersPath = "/api/v4/orders";
    private const string FinishedOrdersPath = "/api/v4/trade-account/order/history";
    private const string TransferPath = "/api/v4/main-account/transfer";
    private const string TransferHistoryPath = "/api/v4/main-account/transfer/history";
    private const string HistoryPath = "/api/v4/main-account/history";
    private const string DealsPath = "/api/v4/trade-account/executed-history";
    private const string WithdrawPath = "/api/v4/main-account/withdraw";
    // How the finished orders and the deals answer for a client id they do not know.
    private const string NotFound = """{"code":30,"message":"Validation failed","errors":{"orderHistory":["OrderHistory was not found."]}}""";

    private static (WhiteBitClient, FakeHttp) Create(FakeHttp http, string? region = null, Uri? address = null) =>
        (new WhiteBitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit,
            Credentials = new ExchangeCredentials("key123", Secret),
            Region = region,
            BaseUri = address
        }, new FixedTime(Now)), http);

    /// <summary>
    /// Bodies a server error comes with. None of them says that the request was turned down.
    /// </summary>
    public static TheoryData<HttpStatusCode, string> ServerFaults()
    {
        var data = new TheoryData<HttpStatusCode, string>();
        foreach (var status in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout, HttpStatusCode.RequestTimeout })
        {
            foreach (var body in new[] { "", "<html>Bad Gateway</html>", """{"code":0,"message":"Service temporarily unavailable"}""", "[]", "{}" })
                data.Add(status, body);
        }
        return data;
    }

    private static SpotSellRequest Sale(string clientId = "bpx7c1") => new() { Market = Market(), Amount = 0.05m, ClientId = clientId };

    private static WithdrawalRequest Payout(string clientId = "bpx1abc") => new()
    {
        Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 150.5m, ClientId = clientId
    };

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

    /// <summary>The names of the parameters a request carries besides the three every request has.</summary>
    private static string[] Parameters(JsonElement body) =>
        body.EnumerateObject().Select(p => p.Name).Where(n => n is not ("request" or "nonce" or "nonceWindow")).ToArray();

    private static JsonElement Body(HttpRequestMessage request) =>
        Json(Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.GetValues("X-TXC-PAYLOAD").Single())));

    private static int Count(FakeHttp http, string path) => http.Requests.Count(r => r.Uri.AbsolutePath == path);

    private static SpotMarket Market(string symbol = "BTC_USDT") => new()
    {
        Symbol = symbol,
        Base = symbol.Split('_')[0],
        Quote = symbol.Split('_')[1]
    };

    // WhiteBIT's page has no complete sample of the list. The first entry carries the page's field examples;
    // the others are the cases the lookup has to tell apart.
    private const string Markets = """
        [
          {"name":"SON_USD","stock":"SON","money":"USD","stockPrec":"3","moneyPrec":"2","feePrec":"4","makerFee":"0.1","takerFee":"0.1",
           "minAmount":"0.001","minTotal":"0.001","maxTotal":"10000000000","tradesEnabled":true,"isCollateral":false,"type":"spot",
           "isTradFiFutures":false,"delistedAt":1786752000,"tickSize":"0.01","stepSize":"0.001"},
          {"name":"BTC_PERP","stock":"BTC","money":"USDT","stockPrec":"3","moneyPrec":"1","feePrec":"6","makerFee":"0.01","takerFee":"0.055",
           "minAmount":"0.001","minTotal":"5","maxTotal":"0","tradesEnabled":true,"isCollateral":true,"type":"futures",
           "isTradFiFutures":false,"delistedAt":null,"tickSize":"0.1","stepSize":"0.001"},
          {"name":"BTC_USDT","stock":"BTC","money":"USDT","stockPrec":"6","moneyPrec":"2","feePrec":"8","makerFee":"0.1","takerFee":"0.1",
           "minAmount":"0.00001","minTotal":"5.05","maxTotal":"0","tradesEnabled":true,"isCollateral":true,"type":"spot",
           "isTradFiFutures":false,"delistedAt":null,"tickSize":"0.01","stepSize":"0.000001"},
          {"name":"ETH_USDT","stock":"ETH","money":"USDT","stockPrec":"4","moneyPrec":"2","feePrec":"8","makerFee":"0.1","takerFee":"0.1",
           "minAmount":"0.0005","minTotal":"5.05","maxTotal":"0","tradesEnabled":true,"isCollateral":true,"type":"spot",
           "isTradFiFutures":false,"delistedAt":null,"tickSize":"0.01","stepSize":""},
          {"name":"DOGE_USDT","stock":"DOGE","money":"USDT","stockPrec":"0","moneyPrec":"5","feePrec":"8","makerFee":"0.1","takerFee":"0.1",
           "minAmount":"10","minTotal":"5.05","maxTotal":"0","tradesEnabled":false,"isCollateral":false,"type":"spot",
           "isTradFiFutures":false,"delistedAt":null,"tickSize":"0.00001","stepSize":"1"}
        ]
        """;

    [Theory]
    [InlineData("global", true)]
    [InlineData("ge", true)]
    // What a sale brings in could not leave these sites again, so nothing is sold there.
    [InlineData("eu", false)]
    [InlineData("tr", false)]
    public void Trades_where_it_sweeps_from_a_wallet_of_its_own(string region, bool trades)
    {
        var (client, _) = Create(new FakeHttp(), region);
        Assert.Equal(trades, client.SupportsWithdrawal);
        Assert.Equal(trades, client.SupportsTrading);
        Assert.True(client.HasSeparateTradingWallet);
    }

    [Theory]
    [InlineData("https://whitebit.com", true)]
    [InlineData("https://whitebit.ge", true)]
    [InlineData("https://WhiteBIT.eu", false)]
    [InlineData("https://whitebit.tr", false)]
    // The Turkish site under the other name WhiteBIT's pages give it, and hosts under a site's name.
    [InlineData("https://whitebit-tr.com", false)]
    [InlineData("https://www.whitebit-tr.com", false)]
    [InlineData("https://api.whitebit.eu", false)]
    // Another name that only ends the same way is not that site.
    [InlineData("https://notwhitebit.eu", true)]
    public void A_site_is_known_by_the_host_the_requests_go_to(string address, bool sweeps)
    {
        var (client, _) = Create(new FakeHttp(), address: new Uri(address));
        Assert.Equal(sweeps, client.SupportsWithdrawal);
        Assert.Equal(sweeps, client.SupportsTrading);
    }

    [Theory]
    [InlineData("eu")]
    [InlineData("tr")]
    public void The_region_that_was_picked_counts_even_with_an_address_typed_in(string region)
    {
        var (client, _) = Create(new FakeHttp(), region, new Uri("https://proxy.example.com"));
        Assert.False(client.SupportsWithdrawal);
        Assert.False(client.SupportsTrading);
    }

    [Theory]
    [InlineData("eu")]
    [InlineData("tr")]
    public async Task Nothing_is_sold_moved_or_looked_up_on_a_site_that_does_not_trade(string region)
    {
        var (client, http) = Create(new FakeHttp(), region);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetSpotMarketAsync("BTC", "USDC"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTradingBalancesAsync(null));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(ToTrading()));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync("main:spot:0.9:-", "bpx8t1", "XLM"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SellMarketAsync(Sale()));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Finds_the_spot_market_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp().On(MarketsPath, Markets));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        // The perpetual on the same two assets stands first in the list and is not the market.
        Assert.Equal(new SpotMarket
        {
            Symbol = "BTC_USDT", Base = "BTC", Quote = "USDT", Enabled = true,
            // "maxTotal" is "0" here: no upper limit.
            MinAmount = 0.00001m, MinValue = 5.05m, AmountStep = 0.000001m, AmountDecimals = 6, MaxAmount = null, MaxValue = null
        }, market);
        // Public: asked without a key, on the account's own site.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://whitebit.com/api/v4/public/markets", req.Uri.ToString());
        Assert.False(req.Headers.ContainsKey("X-TXC-APIKEY"));
        Assert.False(req.Headers.ContainsKey("X-TXC-SIGNATURE"));
    }

    [Fact]
    public async Task Reads_the_documented_market_fields()
    {
        var (client, _) = Create(new FakeHttp().On(MarketsPath, Markets));
        Assert.Equal(new SpotMarket
        {
            Symbol = "SON_USD", Base = "SON", Quote = "USD",
            MinAmount = 0.001m, MinValue = 0.001m, AmountStep = 0.001m, AmountDecimals = 3,
            // The largest order total, in the quote asset. WhiteBIT publishes no largest quantity.
            MaxValue = 10000000000m
        }, await client.GetSpotMarketAsync("SON", "USD"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"result":[]}""")]
    [InlineData("\"ok\"")]
    public async Task An_answer_that_is_no_list_of_markets_is_not_read_as_no_market(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(MarketsPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Contains("no list of markets", ex.ExchangeMessage);
    }

    [Fact]
    public async Task A_market_without_a_step_only_reports_its_decimals()
    {
        var (client, _) = Create(new FakeHttp().On(MarketsPath, Markets));
        var market = await client.GetSpotMarketAsync("ETH", "USDT");
        Assert.NotNull(market);
        Assert.Null(market.AmountStep);
        Assert.Equal(4, market.AmountDecimals);
        Assert.Equal(0.0005m, market.MinAmount);
    }

    [Theory]
    // Not listed at all.
    [InlineData("XLM", "USDT")]
    // Listed the other way round only.
    [InlineData("USDT", "BTC")]
    // Listed, with trading switched off.
    [InlineData("DOGE", "USDT")]
    public async Task A_missing_or_closed_market_is_none(string baseAsset, string quoteAsset)
    {
        var (client, _) = Create(new FakeHttp().On(MarketsPath, Markets));
        Assert.Null(await client.GetSpotMarketAsync(baseAsset, quoteAsset));
    }

    [Fact]
    public async Task A_perpetual_is_never_taken_for_the_spot_market()
    {
        // Without the spot market in the list, and once without the type that tells the two apart.
        var perpOnly = """
            [{"name":"BTC_PERP","stock":"BTC","money":"USDT","stockPrec":"3","minAmount":"0.001","minTotal":"5","tradesEnabled":true,"type":"futures"},
             {"name":"ETH_PERP","stock":"ETH","money":"USDT","stockPrec":"2","minAmount":"0.01","minTotal":"5","tradesEnabled":true},
             {"name":"SOL_USDT","stock":"SOL","money":"USDT","stockPrec":"2","minAmount":"0.01","minTotal":"5","tradesEnabled":true,"type":"futures"}]
            """;
        var (client, _) = Create(new FakeHttp().On(MarketsPath, perpOnly));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Null(await client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Null(await client.GetSpotMarketAsync("SOL", "USDT"));
    }

    [Fact]
    public async Task A_site_without_the_market_has_none()
    {
        // The list of a site that has no USDT markets.
        var ownMarkets = """
            [{"name":"BTC_USDC","stock":"BTC","money":"USDC","stockPrec":"6","moneyPrec":"2","minAmount":"0.00001","minTotal":"5","tradesEnabled":true,"type":"spot","stepSize":"0.000001"}]
            """;
        var (client, http) = Create(new FakeHttp().On(MarketsPath, ownMarkets), region: "ge");

        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal("BTC_USDC", (await client.GetSpotMarketAsync("BTC", "USDC"))?.Symbol);
        Assert.All(http.Requests, r => Assert.Equal("whitebit.ge", r.Uri.Host));
    }

    [Fact]
    public async Task A_refused_market_list_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(MarketsPath, """{"success":false,"message":"Service unavailable","params":[]}""", HttpStatusCode.ServiceUnavailable));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.HttpStatus);
    }

    [Fact]
    public async Task Reads_what_can_be_sold_from_the_trade_balance()
    {
        // The balances of WhiteBIT's own examples, and one asset with nothing free.
        var (client, http) = Create(new FakeHttp().On(TradeBalancePath, """
            {
              "BTC": {"available": "0.123", "freeze": "0.01"},
              "USDT": {"available": "1000.50", "freeze": "100.00"},
              "ETH": {"available": "0", "freeze": "2"}
            }
            """));
        var balances = await client.GetTradingBalancesAsync(null);

        // What open orders hold is not part of it.
        Assert.Equal([new AssetBalance("BTC", 0.123m), new AssetBalance("USDT", 1000.50m)], balances);
        var body = AssertSigned(Assert.Single(http.Requests), TradeBalancePath);
        Assert.Empty(Parameters(body));

        Assert.Equal(new AssetBalance("USDT", 1000.50m), Assert.Single(await client.GetTradingBalancesAsync(["usdt", "XLM"])));
    }

    [Fact]
    public async Task The_trade_balance_is_not_the_main_balance()
    {
        var (client, http) = Create(new FakeHttp()
            .On(TradeBalancePath, """{"USDT":{"available":"1000.00","freeze":"0"}}""")
            .On("/api/v4/main-account/balance", """{"USDT":{"main_balance":"36.48"}}"""));

        Assert.Equal(new AssetBalance("USDT", 1000.00m), Assert.Single(await client.GetTradingBalancesAsync(null)));
        Assert.Equal(new AssetBalance("USDT", 36.48m), Assert.Single(await client.GetBalancesAsync(null)));
        Assert.Equal([TradeBalancePath, "/api/v4/main-account/balance"], http.Requests.Select(r => r.Uri.AbsolutePath));
    }

    // An order as the order calls answer, with the field examples of WhiteBIT's page where it gives one.
    private static string Order(string status, string dealStock, string dealMoney, string dealFee, string clientOrderId = "bpx7c1", long orderId = 4180284841) =>
        $$"""
        {"orderId":{{orderId}},"clientOrderId":"{{clientOrderId}}","market":"BTC_USDT","side":"sell","type":"market","timestamp":1595792396.165973,
         "dealMoney":"{{dealMoney}}","dealStock":"{{dealStock}}","amount":"0.05","left":"0","dealFee":"{{dealFee}}","feeAsset":"USDT",
         "ioc":false,"status":"{{status}}","stp":"no"}
        """;

    [Fact]
    public async Task Sells_at_market_under_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, Order("FILLED", "0.05", "3050.25", "3.05025")));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" });

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "4180284841", State = SpotOrderState.Done, Sold = 0.05m, Received = 3050.25m,
            Fee = 3.05025m, FeeAsset = "USDT", RawStatus = "FILLED"
        }, result);
        var body = AssertSigned(Assert.Single(http.Requests), SellPath);
        Assert.Equal(["market", "side", "amount", "clientOrderId"], Parameters(body));
        Assert.Equal("BTC_USDT", body.GetProperty("market").GetString());
        Assert.Equal("sell", body.GetProperty("side").GetString());
        // As text, in the asset that is sold.
        Assert.Equal(JsonValueKind.String, body.GetProperty("amount").ValueKind);
        Assert.Equal("0.05", body.GetProperty("amount").GetString());
        Assert.Equal("bpx7c1", body.GetProperty("clientOrderId").GetString());
    }

    [Theory]
    [InlineData("0.123456789012", "0.123456789012")]
    [InlineData("1250", "1250")]
    // Zeros at the end that change nothing are not part of the amount.
    [InlineData("0.10", "0.1")]
    [InlineData("1250.000000", "1250")]
    public async Task The_amount_of_a_sale_is_sent_as_given(string amount, string sent)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, Order("FILLED", "1", "1", "0", clientOrderId: "bpx7c2")));
        await client.SellMarketAsync(new SpotSellRequest
        {
            Market = Market(), Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "bpx7c2"
        });
        Assert.Equal(sent, Json(http.Requests[0].Body).GetProperty("amount").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task An_amount_that_is_not_positive_is_not_sold(int amount)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, Order("FILLED", "1", "1", "0")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = amount, ClientId = "bpx7c3" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    // Sold in full.
    [InlineData("FILLED", "0.05", SpotOrderState.Done)]
    // Part sold, the rest still on the book.
    [InlineData("PARTIALLY_FILLED", "0.02", SpotOrderState.Pending)]
    // Part sold, the rest canceled: ended, with something sold.
    [InlineData("CANCELED_TAKER_BAND", "0.02", SpotOrderState.Done)]
    [InlineData("CANCELED", "0.02", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("CANCELED", "0", SpotOrderState.Failed)]
    [InlineData("CANCELED_STP", "0", SpotOrderState.Failed)]
    [InlineData("AUTO_CANCELED_REDUCE_ONLY", "0", SpotOrderState.Failed)]
    [InlineData("AUTO_CANCELED_LIQUIDATION", "0", SpotOrderState.Failed)]
    // A status that says nothing about an end, and a contradiction, are not an end.
    [InlineData("SOMETHING_NEW", "0", SpotOrderState.Pending)]
    [InlineData("", "0.05", SpotOrderState.Pending)]
    [InlineData("FILLED", "0", SpotOrderState.Pending)]
    public async Task The_answer_to_a_sale_says_how_far_the_order_got(string status, string dealStock, SpotOrderState expected)
    {
        var (client, _) = Create(new FakeHttp().On(SellPath, Order(status, dealStock, "10", "0.01")));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" });

        Assert.Equal(expected, result.State);
        Assert.Equal(decimal.Parse(dealStock, System.Globalization.CultureInfo.InvariantCulture), result.Sold);
        Assert.Equal(status.Length == 0 ? null : status, result.RawStatus);
    }

    [Fact]
    public async Task An_answer_without_fill_fields_is_a_pending_order()
    {
        var (client, _) = Create(new FakeHttp().On(SellPath, """{"orderId":4180284841,"clientOrderId":"bpx7c1","market":"BTC_USDT","side":"sell","type":"market","status":"CANCELED"}"""));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" });

        // Canceled, but the answer does not say that nothing was sold.
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Null(result.Fee);
        Assert.Null(result.FeeAsset);
    }

    [Theory]
    // The error examples of WhiteBIT's page.
    [InlineData(HttpStatusCode.BadRequest, """{"code":32,"message":"Validation failed","errors":{"amount":["Not enough balance."]}}""", "32", "amount: Not enough balance.")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":32,"message":"Validation failed","errors":{"amount":["Given amount is less than min amount 0.001","Min amount step = 0.000001"]}}""", "32", "Given amount is less than min amount 0.001")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":31,"message":"Validation failed","errors":{"market":["Market is not available."]}}""", "31", "market: Market is not available.")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":36,"message":"Validation failed","errors":{"clientOrderId":["ClientOrderId field should contain only latin letters, numbers and dashes."]}}""", "36", "clientOrderId:")]
    // An order type the account's site does not offer.
    [InlineData((HttpStatusCode)453, """{"code":30,"message":"This order type is not available."}""", "30", "This order type is not available.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":30,"message":"Validation failed","errors":{"amount":["Amount step is 0.001"]}}""", "30", "amount: Amount step is 0.001")]
    public async Task A_refused_sale_is_an_error(HttpStatusCode status, string answer, string code, string expected)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" }));

        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code, ex.Code);
        Assert.Contains(expected, ex.ExchangeMessage);
        Assert.DoesNotContain(Secret, ex.Message);
        // WhiteBIT said no: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        // Asked once; nothing is tried again.
        Assert.Single(http.Requests);
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_sale_that_met_a_server_error_may_have_been_made(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    // Another order than the one that was asked for says nothing about this one.
    [InlineData("""{"orderId":4180284841,"clientOrderId":"another","market":"BTC_USDT","side":"sell","dealStock":"0.05","dealMoney":"3050.25","status":"FILLED"}""", "another client id")]
    [InlineData("""{"orderId":4180284841,"clientOrderId":"bpx7c1","market":"ETH_USDT","side":"sell","dealStock":"0.05","dealMoney":"3050.25","status":"FILLED"}""", "another market")]
    [InlineData("""{"orderId":4180284841,"clientOrderId":"bpx7c1","market":"BTC_USDT","side":"buy","dealStock":"0.05","dealMoney":"3050.25","status":"FILLED"}""", "not a sale")]
    // The order is there, its figures are not.
    [InlineData("""{"orderId":4180284841,"clientOrderId":"bpx7c1","market":"BTC_USDT","side":"sell","dealStock":"a lot","dealMoney":"3050.25","status":"FILLED"}""", "cannot be read")]
    public async Task A_sale_answered_with_something_else_than_the_order_is_open(string answer, string expected)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains(expected, ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    public async Task A_sale_that_ended_without_saying_what_it_brought_in_is_not_done(string dealMoney)
    {
        var (client, _) = Create(new FakeHttp().On(SellPath, Order("FILLED", "0.05", dealMoney, "0")));
        var result = await client.SellMarketAsync(Sale());

        // Sold, but the proceeds are not there to settle with: the lookup has them later.
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0.05m, result.Sold);
        Assert.Equal(0m, result.Received);
    }

    [Fact]
    public async Task A_sale_whose_connection_dropped_is_not_sent_again()
    {
        var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("connection reset")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.SellMarketAsync(Sale()));

        // Not a refusal: the order may have reached WhiteBIT.
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>ok</html>")]
    // Readable, but no order.
    [InlineData("[]")]
    [InlineData("""{"clientOrderId":"bpx7c1"}""")]
    public async Task A_sale_whose_answer_cannot_be_read_is_not_sent_again(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(SellPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" }));

        // The order may exist: the error leaves the outcome open and tells the caller to look it up.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Look the order up by its client id", ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task An_open_order_is_pending_whatever_it_has_sold()
    {
        var (client, http) = Create(new FakeHttp()
            .On(OpenOrdersPath, $"[{Order("PARTIALLY_FILLED", "0.02", "1220.1", "1.2201")}]"));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "4180284841", State = SpotOrderState.Pending, Sold = 0.02m, Received = 1220.1m,
            Fee = 1.2201m, FeeAsset = "USDT", RawStatus = "PARTIALLY_FILLED"
        }, result);
        // Found among the open orders: the finished ones are not asked for.
        var body = AssertSigned(Assert.Single(http.Requests), OpenOrdersPath);
        Assert.Equal(["market", "clientOrderId", "limit", "offset"], Parameters(body));
        Assert.Equal("BTC_USDT", body.GetProperty("market").GetString());
        Assert.Equal("bpx7c1", body.GetProperty("clientOrderId").GetString());
        Assert.Equal(100, body.GetProperty("limit").GetInt32());
        Assert.Equal(0, body.GetProperty("offset").GetInt32());
    }

    [Fact]
    public async Task The_list_of_open_orders_decides_that_an_order_is_open()
    {
        // The status text of an order that is still listed as open is not taken for its end.
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, $"[{Order("CANCELED", "0", "0", "0")}]"));
        var result = await client.GetOrderAsync(Market(), "4180284841", "bpx7c1");
        Assert.Equal(SpotOrderState.Pending, result?.State);
    }

    // The example of WhiteBIT's page: the finished orders of one market under the market's name.
    private const string FinishedOrders = """
        {
          "BTC_USDT": [
            {"amount":"0.0009","price":"40000","type":"limit","id":4986126152,"clientOrderId":"customId11","side":"sell",
             "ctime":1597486960.311311,"ftime":1597486960.311332,"dealFee":"0.041258268","dealStock":"0.0009","dealMoney":"41.258268",
             "postOnly":false,"ioc":false,"status":"CANCELED","feeAsset":"USDT"},
            {"amount":"0.05","price":"39000","type":"limit","id":4986126890,"clientOrderId":"","side":"buy",
             "ctime":1597486100.100011,"ftime":1597486700.400022,"dealFee":"0","dealStock":"0","dealMoney":"0",
             "postOnly":false,"ioc":false,"status":"MAINTENANCE","feeAsset":"USDT"}
          ]
        }
        """;

    [Fact]
    public async Task A_finished_order_is_read_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, FinishedOrders));
        var result = await client.GetOrderAsync(Market(), "4986126152", "customId11");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "4986126152", State = SpotOrderState.Done, Sold = 0.0009m, Received = 41.258268m,
            Fee = 0.041258268m, FeeAsset = "USDT", RawStatus = "CANCELED"
        }, result);
        Assert.Equal(2, http.Requests.Count);
        // The id is given, so the client id is not part of either lookup, and the id goes as a number.
        var open = AssertSigned(http.Requests[0], OpenOrdersPath);
        Assert.Equal(["market", "orderId", "limit", "offset"], Parameters(open));
        Assert.Equal(JsonValueKind.Number, open.GetProperty("orderId").ValueKind);
        Assert.Equal(4986126152, open.GetProperty("orderId").GetInt64());
        var finished = AssertSigned(http.Requests[1], FinishedOrdersPath);
        Assert.Equal(["market", "orderId"], Parameters(finished));
        Assert.Equal("BTC_USDT", finished.GetProperty("market").GetString());
        Assert.Equal(4986126152, finished.GetProperty("orderId").GetInt64());
    }

    [Fact]
    public async Task A_finished_order_is_read_by_its_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, FinishedOrders));
        var result = await client.GetOrderAsync(Market(), null, "customId11");

        Assert.Equal("4986126152", result?.OrderId);
        Assert.Equal(SpotOrderState.Done, result?.State);
        var finished = AssertSigned(http.Requests[1], FinishedOrdersPath);
        Assert.Equal(["market", "clientOrderId"], Parameters(finished));
        Assert.Equal("customId11", finished.GetProperty("clientOrderId").GetString());
    }

    [Fact]
    public async Task An_order_that_ended_with_nothing_sold_has_failed()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, FinishedOrders));
        var result = await client.GetOrderAsync(Market(), "4986126890", "bpx7c1");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "4986126890", State = SpotOrderState.Failed, Sold = 0m, Received = 0m,
            Fee = 0m, FeeAsset = "USDT", RawStatus = "MAINTENANCE"
        }, result);
    }

    [Theory]
    // Sold in full.
    [InlineData("FILLED", "0.05", SpotOrderState.Done)]
    // Partly filled, then ended: done, with less sold than asked.
    [InlineData("CANCELED", "0.02", SpotOrderState.Done)]
    [InlineData("CANCELED_TAKER_BAND", "0.02", SpotOrderState.Done)]
    [InlineData("CANCELED", "0", SpotOrderState.Failed)]
    [InlineData("CANCELED_STP", "0", SpotOrderState.Failed)]
    // Whatever the status, an order in this list has ended.
    [InlineData("SOMETHING_NEW", "0.02", SpotOrderState.Done)]
    [InlineData("", "0", SpotOrderState.Failed)]
    public async Task A_finished_order_is_done_when_it_sold_something(string status, string dealStock, SpotOrderState expected)
    {
        // As a plain list, the other shape this answer is described with.
        var list = $$"""
            [{"amount":"0.05","price":"0","type":"market","id":4180284841,"clientOrderId":"bpx7c1","side":"sell","ctime":1597486960.311311,
              "ftime":1597486960.311332,"dealFee":"0.02","dealStock":"{{dealStock}}","dealMoney":"20","status":"{{status}}","feeAsset":"USDT"}]
            """;
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, list));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(expected, result?.State);
        Assert.Equal(decimal.Parse(dealStock, System.Globalization.CultureInfo.InvariantCulture), result?.Sold);
        Assert.Equal("4180284841", result?.OrderId);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    // Orders of another market do not answer for this one.
    [InlineData("""{"ETH_USDT":[{"id":4986126152,"clientOrderId":"customId11","dealStock":"1","dealMoney":"1","status":"FILLED"}]}""")]
    // Neither do other orders, should the lookup ever return more than it was asked for.
    [InlineData("""[{"id":77,"clientOrderId":"other","dealStock":"1","dealMoney":"1","status":"FILLED"}]""")]
    public async Task An_order_no_list_and_no_deal_shows_is_not_known_by_its_client_id(string finished)
    {
        var (client, http) = Create(new FakeHttp()
            .On(OpenOrdersPath, """[{"orderId":78,"clientOrderId":"another","market":"BTC_USDT","dealStock":"0","dealMoney":"0","status":"PARTIALLY_FILLED"}]""")
            .On(FinishedOrdersPath, finished)
            .On(DealsPath, NotFound, HttpStatusCode.UnprocessableEntity));

        Assert.Null(await client.GetOrderAsync(Market(), null, "customId11"));
        // Both lists twice, in the order an order moves through them, and then the deals.
        Assert.Equal([OpenOrdersPath, FinishedOrdersPath, OpenOrdersPath, FinishedOrdersPath, DealsPath],
            http.Requests.Select(r => r.Uri.AbsolutePath));
        var deals = AssertSigned(http.Requests[4], DealsPath);
        Assert.Equal(["market", "clientOrderId", "limit", "offset"], Parameters(deals));
        Assert.Equal("BTC_USDT", deals.GetProperty("market").GetString());
        Assert.Equal("customId11", deals.GetProperty("clientOrderId").GetString());
        Assert.Equal(WhiteBitClient.DealPageSize, deals.GetProperty("limit").GetInt32());
        Assert.Equal(0, deals.GetProperty("offset").GetInt32());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task By_its_own_id_an_order_is_never_missing(string finished)
    {
        var (client, http) = Create(new FakeHttp()
            .On(OpenOrdersPath, "[]")
            .On(FinishedOrdersPath, finished)
            .On(DealsPath, NotFound, HttpStatusCode.UnprocessableEntity));

        // WhiteBIT gave the id out: an order that nothing shows is waiting to be listed, not unknown.
        var expected = new SpotOrderResult { OrderId = "4986126152", State = SpotOrderState.Pending, RawStatus = "not listed" };
        Assert.Equal(expected, await client.GetOrderAsync(Market(), "4986126152", "customId11"));
        Assert.Equal(5, http.Requests.Count);

        // Without a client id there are no deals to ask for.
        Assert.Equal(expected, await client.GetOrderAsync(Market(), "4986126152", ""));
        Assert.Equal(9, http.Requests.Count);
    }

    [Theory]
    // The two ways WhiteBIT's page describes the answer for a client id it does not know.
    [InlineData(HttpStatusCode.BadRequest, NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":30,"message":"OrderHistory was not found."}""")]
    public async Task A_client_id_the_history_does_not_know_is_not_an_error(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, answer, status).On(DealsPath, answer, status));
        Assert.Null(await client.GetOrderAsync(Market(), null, "bpx7c9"));
        Assert.Equal(5, http.Requests.Count);
    }

    [Fact]
    public async Task An_order_that_moved_between_the_two_reads_is_found_on_the_second_look()
    {
        // Gone from the open orders, not among the finished ones yet: on the second look it is there.
        var looks = 0;
        var (client, http) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(r =>
            r.RequestUri!.AbsolutePath != FinishedOrdersPath ? null
            : ++looks == 1 ? "[]"
            : """[{"id":4180284841,"clientOrderId":"bpx7c1","side":"sell","dealFee":"0.02","dealStock":"0.05","dealMoney":"20","status":"FILLED","feeAsset":"USDT"}]"""));

        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(SpotOrderState.Done, result?.State);
        Assert.Equal("4180284841", result?.OrderId);
        Assert.Equal([OpenOrdersPath, FinishedOrdersPath, OpenOrdersPath, FinishedOrdersPath], http.Requests.Select(r => r.Uri.AbsolutePath));
    }

    private const string TwoDeals = """
        [{"id":160305483,"clientOrderId":"bpx7c1","time":1594667731.724403,"side":"sell","role":2,"amount":"0.02","price":"61000","deal":"1220","fee":"1.22","orderId":4180284841,"feeAsset":"USDT"},
         {"id":160305484,"clientOrderId":"bpx7c1","time":1594667731.724403,"side":"sell","role":2,"amount":"0.01","price":"60990","deal":"609.9","fee":"0.6099","orderId":4180284841,"feeAsset":"USDT"}]
        """;

    [Theory]
    // As a plain list, and under the market's name.
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_order_only_its_deals_show_is_pending_with_what_they_add_up_to(bool keyedByMarket)
    {
        // A B2B account's cancelled order: WhiteBIT keeps no record of it, but it sold something first.
        var (client, http) = Create(new FakeHttp()
            .On(OpenOrdersPath, "[]")
            .On(FinishedOrdersPath, NotFound, HttpStatusCode.UnprocessableEntity)
            .On(DealsPath, keyedByMarket ? $$"""{"BTC_USDT":{{TwoDeals}},"ETH_USDT":[]}""" : TwoDeals));
        var expected = new SpotOrderResult
        {
            OrderId = "4180284841", State = SpotOrderState.Pending, Sold = 0.03m, Received = 1829.9m,
            Fee = 1.8299m, FeeAsset = "USDT", RawStatus = "not listed"
        };

        Assert.Equal(expected, await client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.Equal(5, http.Requests.Count);
        // By its id the same, with the client id to find the deals by.
        Assert.Equal(expected, await client.GetOrderAsync(Market(), "4180284841", "bpx7c1"));
    }

    [Fact]
    public async Task Deals_of_two_orders_under_one_client_id_are_not_added_up()
    {
        var deals = """
            [{"id":1,"clientOrderId":"bpx7c1","amount":"0.02","deal":"1220","fee":"1.22","orderId":4180284841,"feeAsset":"USDT"},
             {"id":2,"clientOrderId":"bpx7c1","amount":"0.05","deal":"3050","fee":"0.00005","orderId":4180284977,"feeAsset":"BTC"},
             {"id":3,"clientOrderId":"another","amount":"9","deal":"9","fee":"9","orderId":4180284841,"feeAsset":"USDT"}]
            """;
        var (client, _) = Create(new FakeHttp()
            .On(OpenOrdersPath, "[]").On(FinishedOrdersPath, "[]").On(DealsPath, deals));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("more than one order", ex.ExchangeMessage);

        // By its own id each order has its own deals, and a deal under another client id is nobody's here.
        var second = await client.GetOrderAsync(Market(), "4180284977", "bpx7c1");
        Assert.Equal(new SpotOrderResult
        {
            OrderId = "4180284977", State = SpotOrderState.Pending, Sold = 0.05m, Received = 3050m,
            Fee = 0.00005m, FeeAsset = "BTC", RawStatus = "not listed"
        }, second);
    }

    [Fact]
    public async Task Fees_in_two_assets_are_not_added_up()
    {
        var deals = """
            [{"id":1,"clientOrderId":"bpx7c1","amount":"0.02","deal":"1220","fee":"1.22","orderId":4180284841,"feeAsset":"USDT"},
             {"id":2,"clientOrderId":"bpx7c1","amount":"0.01","deal":"610","fee":"0.5","orderId":4180284841,"feeAsset":"WBT"}]
            """;
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, "[]").On(DealsPath, deals));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(0.03m, result?.Sold);
        Assert.Equal(1830m, result?.Received);
        Assert.Null(result?.Fee);
        Assert.Null(result?.FeeAsset);
    }

    [Theory]
    // Deals of other orders only: none of them is this order's.
    [InlineData("""[{"id":3,"clientOrderId":"another","amount":"9","deal":"9","fee":"9","orderId":77,"feeAsset":"USDT"}]""")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"ETH_USDT":[{"id":1,"clientOrderId":"bpx7c1","amount":"1","deal":"1","fee":"0","orderId":5,"feeAsset":"USDT"}]}""")]
    public async Task Deals_that_are_not_the_orders_do_not_make_it_exist(string deals)
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, "[]").On(DealsPath, deals));
        Assert.Null(await client.GetOrderAsync(Market(), null, "bpx7c1"));
    }

    [Theory]
    // Deals that cannot be told to be the order's or not, or cannot be read, do not prove that there is none.
    [InlineData("""{"records":[],"total":0}""", "not a list")]
    [InlineData("\"ok\"", "not a list")]
    [InlineData("""[{"id":1,"amount":"0.02","deal":"1220","fee":"1.22","orderId":4180284841}]""", "does not show its client id")]
    [InlineData("""["deal"]""", "does not show its client id")]
    [InlineData("""[{"id":1,"clientOrderId":"bpx7c1","amount":"0.02","deal":"1220","fee":"1.22"}]""", "do not name their order")]
    [InlineData("""[{"id":1,"clientOrderId":"bpx7c1","amount":"some","deal":"1220","fee":"1.22","orderId":4180284841}]""", "cannot be read")]
    public async Task Deals_that_do_not_settle_it_leave_the_order_open(string deals, string expected)
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, "[]").On(DealsPath, deals));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains(expected, ex.ExchangeMessage);
    }

    [Fact]
    public async Task A_key_that_may_not_read_the_deals_gets_no_proof_of_absence()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, "[]")
            .On(DealsPath, """{"code":0,"message":"This action is unauthorized."}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.True(ex.IsAuthenticationError);
    }

    [Theory]
    // An entry that does not show its client id may be the order.
    [InlineData("""[{"orderId":78,"market":"BTC_USDT","dealStock":"0","dealMoney":"0","status":"PARTIALLY_FILLED"}]""", "[]")]
    [InlineData("[]", """[{"id":77,"dealStock":"1","dealMoney":"1","status":"FILLED"}]""")]
    [InlineData("[]", """["order"]""")]
    public async Task An_entry_that_does_not_show_its_client_id_is_no_proof_of_absence(string open, string finished)
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, open).On(FinishedOrdersPath, finished)
            .On(DealsPath, NotFound, HttpStatusCode.UnprocessableEntity));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("does not show its client id", ex.ExchangeMessage);
    }

    [Fact]
    public async Task An_order_id_that_carries_another_client_id_is_not_the_order_asked_about()
    {
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, FinishedOrders));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), "4986126152", "bpx7c1"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("another client id", ex.ExchangeMessage);
    }

    [Theory]
    // Listed under the client id, but without an id of its own or with figures that are no numbers.
    [InlineData("""[{"clientOrderId":"bpx7c1","dealStock":"0.05","dealMoney":"20","status":"FILLED"}]""", "without an order id")]
    [InlineData("""[{"id":4180284841,"clientOrderId":"bpx7c1","dealStock":"plenty","dealMoney":"20","status":"FILLED"}]""", "cannot be read")]
    public async Task An_order_that_is_listed_but_cannot_be_read_is_open(string list, string expected)
    {
        var (finishedOnly, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, list));
        var ended = await Assert.ThrowsAsync<ExchangeApiException>(() => finishedOnly.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.True(ended.OutcomeUnknown);
        Assert.Contains(expected, ended.ExchangeMessage);

        var (openOnly, http) = Create(new FakeHttp().On(OpenOrdersPath, list));
        var working = await Assert.ThrowsAsync<ExchangeApiException>(() => openOnly.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.True(working.OutcomeUnknown);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    public async Task A_finished_order_without_its_proceeds_is_not_done(string dealMoney)
    {
        var list = $$"""[{"id":4180284841,"clientOrderId":"bpx7c1","side":"sell","dealFee":"0","dealStock":"0.05","dealMoney":"{{dealMoney}}","status":"FILLED","feeAsset":"USDT"}]""";
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, list));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(SpotOrderState.Pending, result?.State);
        Assert.Equal(0.05m, result?.Sold);
    }

    [Theory]
    [InlineData(OpenOrdersPath, HttpStatusCode.BadRequest, """{"code":31,"message":"Validation failed","errors":{"market":["Market is not available"]}}""")]
    [InlineData(FinishedOrdersPath, HttpStatusCode.BadRequest, """{"code":31,"message":"Validation failed","errors":{"market":["Market is not available"]}}""")]
    [InlineData(FinishedOrdersPath, HttpStatusCode.UnprocessableEntity, """{"code":30,"message":"Validation failed","errors":{"orderId":["The order id must be an integer."]}}""")]
    [InlineData(FinishedOrdersPath, HttpStatusCode.ServiceUnavailable, """{"code":0,"message":"Service temporarily unavailable"}""")]
    // A different text under the same status as "not found" is not read as "not found".
    [InlineData(FinishedOrdersPath, HttpStatusCode.NotFound, """{"code":30,"message":"OrderHistory was not found."}""")]
    public async Task A_failed_lookup_is_not_an_unknown_order(string failing, HttpStatusCode status, string answer)
    {
        var http = new FakeHttp();
        if (failing == OpenOrdersPath)
            http.On(OpenOrdersPath, answer, status);
        else
            http.On(OpenOrdersPath, "[]").On(FinishedOrdersPath, answer, status);
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.Equal(status, ex.HttpStatus);
    }

    [Theory]
    // Answers of a shape the lookup is not described with: no order can be read from them, and none ruled out.
    [InlineData(OpenOrdersPath, """{"records":[],"total":0}""")]
    [InlineData(FinishedOrdersPath, """{"records":[],"total":0}""")]
    [InlineData(FinishedOrdersPath, "\"ok\"")]
    public async Task An_answer_that_is_not_a_list_of_orders_is_an_error(string odd, string answer)
    {
        var http = new FakeHttp();
        if (odd == OpenOrdersPath)
            http.On(OpenOrdersPath, answer);
        else
            http.On(OpenOrdersPath, "[]").On(FinishedOrdersPath, answer);
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        // No order can be read from it and none ruled out.
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Two_orders_under_one_client_id_are_not_told_apart_silently()
    {
        // A sale that was sent twice under one id: both orders carry it.
        var twice = """
            [{"id":4180284841,"clientOrderId":"bpx7c1","dealStock":"0.05","dealMoney":"20","dealFee":"0.02","status":"FILLED","feeAsset":"USDT"},
             {"id":4180284977,"clientOrderId":"bpx7c1","dealStock":"0.05","dealMoney":"20","dealFee":"0.02","status":"FILLED","feeAsset":"USDT"}]
            """;
        var (client, _) = Create(new FakeHttp().On(OpenOrdersPath, "[]").On(FinishedOrdersPath, twice));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.Contains("more than one order", ex.ExchangeMessage);
        Assert.True(ex.OutcomeUnknown);
        // By its own id each of them is found.
        Assert.Equal("4180284977", (await client.GetOrderAsync(Market(), "4180284977", "bpx7c1"))?.OrderId);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("12.5")]
    [InlineData("-3")]
    public async Task An_order_id_that_is_not_a_number_is_refused(string orderId)
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetOrderAsync(Market(), orderId, "bpx7c1"));
        Assert.Empty(http.Requests);
    }

    // The example of WhiteBIT's page for the transfer history.
    private const string TransferHistory = """
        {
          "data": [
            {"id":"b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d","currency":"USDT","amount":"150.5","from_balance":"main","to_balance":"spot","created_at":1755000000},
            {"id":"9c8b7a6d-5e4f-4a3b-9c8d-7e6f5a4b3c2d","currency":"USDT","amount":"40","from_balance":"main","to_balance":"collateral","created_at":1754990000},
            {"id":"5f4e3d2c-1b0a-4c9d-8e7f-6a5b4c3d2e1f","currency":"USDT","amount":"40","from_balance":"spot","to_balance":"main","created_at":1754990000}
          ],
          "limit": 50,
          "offset": 0
        }
        """;

    private const string NewestBefore = "b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";

    private static string Transfer(string id, string currency = "XLM", string amount = "0.9", string from = "main", string to = "spot") =>
        $$"""{"id":"{{id}}","currency":"{{currency}}","amount":"{{amount}}","from_balance":"{{from}}","to_balance":"{{to}}","created_at":1755000100}""";

    private static string TransferPage(params string[] records) =>
        $$"""{"data":[{{string.Join(",", records)}}],"limit":100,"offset":0}""";

    private static WalletTransferRequest ToTrading(decimal amount = 0.9m, string asset = "XLM") => new()
    {
        Asset = asset, Amount = amount, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "bpx8t1"
    };

    [Fact]
    public async Task A_transfer_is_sent_once_after_the_newest_record_was_noted()
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferHistory)
            .On(TransferPath, "[]", HttpStatusCode.Created));
        var result = await client.TransferAsync(ToTrading());

        // Queued, not moved yet. The marker is made by the client: WhiteBIT's answer names nothing.
        Assert.Equal(new WalletTransferResult($"main:spot:0.9:{NewestBefore}", WalletTransferState.Pending), result);
        Assert.Equal([TransferHistoryPath, TransferPath], http.Requests.Select(r => r.Uri.AbsolutePath));

        var noted = AssertSigned(http.Requests[0], TransferHistoryPath);
        Assert.Equal(["from_balance", "to_balance", "limit", "offset"], Parameters(noted));
        Assert.Equal("main", noted.GetProperty("from_balance").GetString());
        Assert.Equal("spot", noted.GetProperty("to_balance").GetString());
        Assert.Equal(1, noted.GetProperty("limit").GetInt32());
        Assert.Equal(0, noted.GetProperty("offset").GetInt32());

        // The request of WhiteBIT's page: {"ticker":"XLM","amount":"0.9","from":"main","to":"spot",...}.
        var sent = AssertSigned(http.Requests[1], TransferPath);
        Assert.Equal(["ticker", "amount", "from", "to"], Parameters(sent));
        Assert.Equal("XLM", sent.GetProperty("ticker").GetString());
        Assert.Equal(JsonValueKind.String, sent.GetProperty("amount").ValueKind);
        Assert.Equal("0.9", sent.GetProperty("amount").GetString());
        Assert.Equal("main", sent.GetProperty("from").GetString());
        Assert.Equal("spot", sent.GetProperty("to").GetString());
    }

    [Fact]
    public async Task A_transfer_back_goes_from_the_trade_balance_to_the_main_balance()
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferPage())
            .On(TransferPath, "[]", HttpStatusCode.Created));
        var result = await client.TransferAsync(new WalletTransferRequest
        {
            Asset = "usdt", Amount = 150.5000m, From = WalletKind.Trading, To = WalletKind.Funding, ClientId = "bpx8t2"
        });

        // No transfer in this direction before, and the amount without the zeros that say nothing.
        Assert.Equal(new WalletTransferResult("spot:main:150.5:-", WalletTransferState.Pending), result);
        var noted = Json(http.Requests[0].Body);
        Assert.Equal("spot", noted.GetProperty("from_balance").GetString());
        Assert.Equal("main", noted.GetProperty("to_balance").GetString());
        var sent = Json(http.Requests[1].Body);
        Assert.Equal("USDT", sent.GetProperty("ticker").GetString());
        Assert.Equal("150.5", sent.GetProperty("amount").GetString());
        Assert.Equal("spot", sent.GetProperty("from").GetString());
        Assert.Equal("main", sent.GetProperty("to").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"code":0,"message":"This action is unauthorized."}""")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":0,"message":"Too many requests."}""")]
    // A fault on WhiteBIT's side while reading: the transfer itself never left.
    [InlineData(HttpStatusCode.BadGateway, "<html>Bad Gateway</html>")]
    [InlineData(HttpStatusCode.OK, "")]
    // Readable, but not the documented answer, or without the id the marker is made of.
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{"limit":1,"offset":0}""")]
    [InlineData(HttpStatusCode.OK, """{"data":[{"currency":"XLM","amount":"0.9"}]}""")]
    [InlineData(HttpStatusCode.OK, """{"data":["record"]}""")]
    public async Task Nothing_is_moved_when_the_history_cannot_be_read_first(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, answer, status)
            .On(TransferPath, "[]", HttpStatusCode.Created));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(ToTrading()));

        // Without the newest record the transfer could not be recognised afterwards, so it is not sent,
        // and an error before sending is a refusal whatever the read failed with.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Nothing was sent", ex.ExchangeMessage);
        Assert.Equal(0, Count(http, TransferPath));
        Assert.Equal(1, Count(http, TransferHistoryPath));
    }

    [Fact]
    public async Task Nothing_is_moved_when_the_connection_drops_while_the_history_is_read()
    {
        var (client, http) = Create(new FakeHttp().On(r =>
            r.RequestUri!.AbsolutePath == TransferHistoryPath ? throw new HttpRequestException($"The connection was reset by {Secret}.") : "[]"));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(ToTrading()));

        Assert.False(ex.OutcomeUnknown);
        Assert.Contains("Nothing was sent", ex.ExchangeMessage);
        // The kind of error and nothing of its text.
        Assert.Contains(nameof(HttpRequestException), ex.ExchangeMessage);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.Equal(0, Count(http, TransferPath));
    }

    [Fact]
    public async Task A_caller_that_gives_up_before_the_transfer_gets_its_cancellation_back()
    {
        using var cancelled = new CancellationTokenSource();
        var (client, http) = Create(new FakeHttp().On(r =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TransferAsync(ToTrading(), cancelled.Token));
        Assert.Equal(0, Count(http, TransferPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("accepted")]
    // Readable, but not the empty list that says the transfer was taken.
    [InlineData("{}")]
    [InlineData("""{"code":0,"message":"Something went wrong"}""")]
    [InlineData("[1]")]
    [InlineData("null")]
    public async Task A_transfer_whose_answer_does_not_say_it_was_taken_is_open(string answer)
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferHistory)
            .On(TransferPath, answer, HttpStatusCode.Created));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(ToTrading()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("do not send it again", ex.ExchangeMessage);
        Assert.Equal(1, Count(http, TransferPath));
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_transfer_that_met_a_server_error_may_have_been_made(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferHistory)
            .On(TransferPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(ToTrading()));

        // "After a timeout or a 5xx response, the transfer can still complete."
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(1, Count(http, TransferPath));
    }

    [Fact]
    public async Task A_transfer_whose_connection_dropped_is_not_sent_again()
    {
        var (client, http) = Create(new FakeHttp().On(r =>
            r.RequestUri!.AbsolutePath == TransferHistoryPath ? TransferHistory : throw new HttpRequestException("connection reset")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.TransferAsync(ToTrading()));

        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(1, Count(http, TransferPath));
    }

    [Theory]
    // The error examples of WhiteBIT's page.
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":3,"message":"Inner validation failed","errors":{"amount":["You don't have such amount for transfer (available 34.68, in amount: 1000000)"]}}""", "3", "You don't have such amount for transfer")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":1,"message":"Inner validation failed","errors":{"ticker":["Withdraw from this currency is disabled"]}}""", "1", "Withdraw from this currency is disabled")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":2,"message":"Inner validation failed","errors":{"ticker":["Deposit to this currency is disabled"]}}""", "2", "Deposit to this currency is disabled")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":0,"message":"Validation failed","errors":{"ticker":["The selected ticker is invalid."]}}""", "0", "The selected ticker is invalid.")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":0,"message":"Validation failed","errors":{"amount":["The amount must be at least 0.00000001."]}}""", "0", "The amount must be at least 0.00000001.")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":0,"message":"Your account must be verified"}""", "0", "Your account must be verified")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":0,"message":"Current limit exceeded"}""", "0", "Current limit exceeded")]
    // Turned away before it was looked at.
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":0,"message":"Too many requests."}""", "0", "Too many requests.")]
    [InlineData(HttpStatusCode.Forbidden, """{"code":0,"message":"This action is unauthorized."}""", "0", "unauthorized")]
    public async Task A_refused_transfer_is_an_error_and_is_not_sent_again(HttpStatusCode status, string answer, string? code, string expected)
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferHistory)
            .On(TransferPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.TransferAsync(ToTrading()));

        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code, ex.Code);
        Assert.Contains(expected, ex.ExchangeMessage);
        // WhiteBIT said no: nothing moved.
        Assert.False(ex.OutcomeUnknown);
        Assert.Equal(1, Count(http, TransferPath));
    }

    [Fact]
    public async Task A_transfer_that_cannot_be_asked_for_sends_nothing()
    {
        var (client, http) = Create(new FakeHttp());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(ToTrading(0m)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferAsync(ToTrading(-1m)));
        // More decimals than WhiteBIT moves: cutting them would move another amount.
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(ToTrading(0.123456789m)));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "XLM", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Funding, ClientId = "bpx8t3"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.TransferAsync(ToTrading(asset: " ")));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Eight_decimals_are_moved_as_they_are()
    {
        var (client, http) = Create(new FakeHttp()
            .On(TransferHistoryPath, TransferPage())
            .On(TransferPath, "[]", HttpStatusCode.Created));
        var result = await client.TransferAsync(ToTrading(0.00000001m, "BTC"));

        Assert.Equal("main:spot:0.00000001:-", result.TransferId);
        Assert.Equal("0.00000001", Json(http.Requests[1].Body).GetProperty("amount").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("b1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d")]
    [InlineData("main:main:0.9:-")]
    [InlineData("main:collateral:0.9:-")]
    [InlineData("main:spot:abc:-")]
    [InlineData("main:spot:0:-")]
    [InlineData("main:spot:0.9:")]
    public async Task Without_its_marker_a_transfer_cannot_be_told_and_nothing_is_asked(string? transferId)
    {
        var (client, http) = Create(new FakeHttp());
        var result = await client.GetTransferAsync(transferId, "bpx8t1", "XLM");

        Assert.Equal(new WalletTransferResult(transferId, WalletTransferState.Unknown), result);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_transfer_is_done_when_one_record_above_the_noted_one_matches_it()
    {
        var marker = $"main:spot:0.9:{NewestBefore}";
        var (client, http) = Create(new FakeHttp().On(TransferHistoryPath, TransferPage(
            // Made after the request: another amount, another asset, and the transfer itself.
            Transfer("n3", amount: "5"),
            Transfer("n2", currency: "USDT"),
            Transfer("n1"),
            // The record noted before the request, and one below it that only looks like the transfer.
            Transfer(NewestBefore, currency: "USDT", amount: "150.5"),
            Transfer("o1"))));
        var result = await client.GetTransferAsync(marker, "bpx8t1", "xlm");

        Assert.Equal(new WalletTransferResult(marker, WalletTransferState.Done), result);
        var body = AssertSigned(Assert.Single(http.Requests), TransferHistoryPath);
        Assert.Equal(["from_balance", "to_balance", "limit", "offset"], Parameters(body));
        Assert.Equal("main", body.GetProperty("from_balance").GetString());
        Assert.Equal("spot", body.GetProperty("to_balance").GetString());
        Assert.Equal(100, body.GetProperty("limit").GetInt32());
        Assert.Equal(0, body.GetProperty("offset").GetInt32());
    }

    [Fact]
    public async Task A_transfer_that_is_not_in_the_history_yet_is_pending()
    {
        var marker = $"main:spot:0.9:{NewestBefore}";
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, TransferPage(
            Transfer("n1", amount: "5"),
            Transfer(NewestBefore, currency: "USDT", amount: "150.5"),
            // The same transfer made earlier: it was there before the request and is not this one.
            Transfer("o1"))));

        Assert.Equal(WalletTransferState.Pending, (await client.GetTransferAsync(marker, "bpx8t1", "XLM"))?.State);
    }

    [Fact]
    public async Task Two_records_that_match_cannot_be_told_apart()
    {
        var marker = $"main:spot:0.9:{NewestBefore}";
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, TransferPage(
            Transfer("n2"),
            Transfer("n1"),
            Transfer(NewestBefore, currency: "USDT", amount: "150.5"))));

        Assert.Equal(WalletTransferState.Unknown, (await client.GetTransferAsync(marker, "bpx8t1", "XLM"))?.State);
    }

    [Theory]
    // The sample of WhiteBIT's page, read for transfers of a direction that had none before the request.
    [InlineData("main:spot:150.5:-", "USDT", WalletTransferState.Done)]
    [InlineData("spot:main:40:-", "USDT", WalletTransferState.Done)]
    // Written differently, the same amount.
    [InlineData("main:spot:150.50:-", "USDT", WalletTransferState.Done)]
    // 40 USDT left the main balance, but to another balance than the one asked about.
    [InlineData("main:spot:40:-", "USDT", WalletTransferState.Pending)]
    [InlineData("main:spot:150.5:-", "USDC", WalletTransferState.Pending)]
    [InlineData("main:spot:150.49:-", "USDT", WalletTransferState.Pending)]
    public async Task With_no_record_before_it_the_whole_history_is_newer(string marker, string asset, WalletTransferState expected)
    {
        var (client, http) = Create(new FakeHttp().On(TransferHistoryPath, TransferHistory));
        Assert.Equal(expected, (await client.GetTransferAsync(marker, "bpx8t1", asset))?.State);
        // The page is shorter than a full one: the history ends here.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task When_the_noted_record_is_gone_nothing_can_be_told()
    {
        // The history ends without the record that was noted, so it is not known where "before" begins.
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, TransferPage(Transfer("n1"))));
        var result = await client.GetTransferAsync($"main:spot:0.9:{NewestBefore}", "bpx8t1", "XLM");
        Assert.Equal(WalletTransferState.Unknown, result?.State);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"limit":100,"offset":0}""")]
    // A record that cannot be read may be the transfer, or a second one like it.
    [InlineData("""{"data":["record"]}""")]
    [InlineData("""{"data":[{"id":"n1","currency":"XLM","amount":"some","from_balance":"main","to_balance":"spot"}]}""")]
    [InlineData("""{"data":[{"id":"n1","currency":"XLM","from_balance":"main","to_balance":"spot"}]}""")]
    public async Task A_history_answer_without_readable_records_tells_nothing(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, answer));
        Assert.Equal(WalletTransferState.Unknown, (await client.GetTransferAsync("main:spot:0.9:-", "bpx8t1", "XLM"))?.State);
    }

    [Fact]
    public async Task A_record_of_another_asset_need_not_be_readable()
    {
        // Only a record that could be the transfer has to show its amount.
        var page = TransferPage(Transfer("n2", currency: "USDT", amount: "some"), Transfer("n1"));
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, page));
        Assert.Equal(WalletTransferState.Done, (await client.GetTransferAsync("main:spot:0.9:-", "bpx8t1", "XLM"))?.State);
    }

    /// <summary>A history of full pages: <paramref name="rows"/> newest first, a page per request.</summary>
    private static FakeHttp PagedTransfers(IReadOnlyList<string> rows) =>
        new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath != TransferHistoryPath)
                return null;
            var body = Body(r);
            return TransferPage(rows.Skip(body.GetProperty("offset").GetInt32()).Take(body.GetProperty("limit").GetInt32()).ToArray());
        });

    [Fact]
    public async Task The_history_is_read_on_until_the_noted_record()
    {
        // 120 other transfers above the one looked for, then the noted record.
        var rows = Enumerable.Range(0, 120).Select(i => Transfer($"x{i}", amount: "7"))
            .Append(Transfer("n1"))
            .Append(Transfer(NewestBefore))
            .Append(Transfer("o1"))
            .ToList();
        var (client, http) = Create(PagedTransfers(rows));
        var result = await client.GetTransferAsync($"main:spot:0.9:{NewestBefore}", "bpx8t1", "XLM");

        Assert.Equal(WalletTransferState.Done, result?.State);
        Assert.Equal([0, 100], http.Requests.Select(r => Json(r.Body).GetProperty("offset").GetInt32()));
    }

    [Fact]
    public async Task A_record_that_comes_back_on_the_next_page_counts_once()
    {
        // A transfer made between the two requests pushes the last row of the first page onto the second.
        var first = Enumerable.Range(0, 99).Select(i => Transfer($"x{i}", amount: "7")).Append(Transfer("n1")).ToArray();
        var second = new[] { Transfer("n1"), Transfer(NewestBefore) };
        var (client, http) = Create(new FakeHttp().On(r =>
            r.RequestUri!.AbsolutePath != TransferHistoryPath ? null
            : Body(r).GetProperty("offset").GetInt32() == 0 ? TransferPage(first) : TransferPage(second)));

        var result = await client.GetTransferAsync($"main:spot:0.9:{NewestBefore}", "bpx8t1", "XLM");
        Assert.Equal(WalletTransferState.Done, result?.State);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task The_search_for_the_noted_record_has_an_end()
    {
        // More newer transfers than the lookup reads: it stops and says it cannot tell.
        var rows = Enumerable.Range(0, WhiteBitClient.MaxTransferPages * WhiteBitClient.PageSize + 50)
            .Select(i => Transfer($"x{i}", amount: "7")).Append(Transfer(NewestBefore)).ToList();
        var (client, http) = Create(PagedTransfers(rows));
        var result = await client.GetTransferAsync($"main:spot:0.9:{NewestBefore}", "bpx8t1", "XLM");

        Assert.Equal(WalletTransferState.Unknown, result?.State);
        Assert.Equal(WhiteBitClient.MaxTransferPages, http.Requests.Count);
    }

    [Fact]
    public async Task A_failed_read_of_the_history_is_an_error_of_the_lookup()
    {
        var (client, _) = Create(new FakeHttp().On(TransferHistoryPath, """{"code":0,"message":"This action is unauthorized."}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetTransferAsync("main:spot:0.9:-", "bpx8t1", "XLM"));
        Assert.True(ex.IsAuthenticationError);
    }

    [Fact]
    public async Task A_transfer_and_its_lookup_fit_together()
    {
        // Before the request the direction has one record; after it, the transfer stands above that record.
        var made = false;
        var (client, http) = Create(new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath == TransferPath)
            {
                made = true;
                return "[]";
            }
            return made
                ? TransferPage(Transfer("n1", currency: "ETH", amount: "0.25"), Transfer(NewestBefore, currency: "USDT", amount: "150.5"))
                : TransferPage(Transfer(NewestBefore, currency: "USDT", amount: "150.5"));
        }));

        var sent = await client.TransferAsync(ToTrading(0.25m, "ETH"));
        var found = await client.GetTransferAsync(sent.TransferId, "bpx8t1", "ETH");

        Assert.Equal(WalletTransferState.Pending, sent.State);
        Assert.Equal(WalletTransferState.Done, found?.State);
        Assert.Equal(1, Count(http, TransferPath));
    }

    private static string Withdrawal(int status, string uniqueId = "bpx1abc", int method = 2, string? hash = "a275a514013e4e0f927fd0d1bed215e7f6f2c4c6ce762836fe135ec22529d886") =>
        $$$"""
        {"address":"TXdest","unique_id":"{{{uniqueId}}}","createdAt":1593437922,"currency":"Tether US","ticker":"USDT","method":{{{method}}},
         "amount":"150.5","description":"","memo":"","fee":"1.5","status":{{{status}}},"network":"TRC20",
         "transactionHash":{{{(hash is null ? "null" : $"\"{hash}\"")}}},"transaction_id":"5e112b38-9652-11ed-a1eb-0242ac120002",
         "confirmations":{"actual":1,"required":20}}
        """;

    private static string Records(params string[] records) =>
        $$"""{"limit":100,"offset":0,"records":[{{string.Join(",", records)}}],"total":{{records.Length}}}""";

    [Fact]
    public async Task A_withdrawal_is_looked_up_by_the_unique_id_of_its_request()
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(3))));
        var status = await client.GetWithdrawalAsync(null, "bpx1abc", "USDT");

        Assert.Equal(new WithdrawalStatus
        {
            WithdrawalId = "bpx1abc", State = WithdrawalState.Completed,
            TxId = "a275a514013e4e0f927fd0d1bed215e7f6f2c4c6ce762836fe135ec22529d886",
            Fee = 1.5m, Amount = 150.5m, RawStatus = "3",
            Asset = "USDT", Address = "TXdest", ClientId = "bpx1abc"
        }, status);
        var body = AssertSigned(Assert.Single(http.Requests), HistoryPath);
        Assert.Equal(["transactionMethod", "unique_id", "limit", "offset"], Parameters(body));
        // 2 asks for withdrawals.
        Assert.Equal(2, body.GetProperty("transactionMethod").GetInt32());
        Assert.Equal("bpx1abc", body.GetProperty("unique_id").GetString());
        Assert.Equal(100, body.GetProperty("limit").GetInt32());
        Assert.Equal(0, body.GetProperty("offset").GetInt32());
    }

    [Fact]
    public async Task The_id_of_a_withdrawal_is_the_unique_id()
    {
        // WithdrawAsync hands the client id back as the withdrawal's id; either one finds it.
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(1, hash: null))));
        var status = await client.GetWithdrawalAsync("bpx1abc", "ignored", "USDT");

        Assert.Equal("bpx1abc", status?.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status?.State);
        Assert.Null(status?.TxId);
        Assert.Equal("bpx1abc", Json(http.Requests[0].Body).GetProperty("unique_id").GetString());
    }

    [Theory]
    // Pending.
    [InlineData(1, WithdrawalState.Pending)]
    [InlineData(2, WithdrawalState.Pending)]
    [InlineData(6, WithdrawalState.Pending)]
    [InlineData(10, WithdrawalState.Pending)]
    [InlineData(11, WithdrawalState.Pending)]
    [InlineData(12, WithdrawalState.Pending)]
    [InlineData(13, WithdrawalState.Pending)]
    [InlineData(14, WithdrawalState.Pending)]
    [InlineData(15, WithdrawalState.Pending)]
    [InlineData(16, WithdrawalState.Pending)]
    [InlineData(17, WithdrawalState.Pending)]
    // Successful.
    [InlineData(3, WithdrawalState.Completed)]
    [InlineData(7, WithdrawalState.Completed)]
    // Canceled: the amount is back on the balance.
    [InlineData(4, WithdrawalState.Failed)]
    // Waiting for the account owner's confirmation, frozen by the AML check, waiting for it: not final.
    [InlineData(5, WithdrawalState.Pending)]
    [InlineData(21, WithdrawalState.Pending)]
    [InlineData(26, WithdrawalState.Pending)]
    // Partially successful: neither sent nor returned as a whole.
    [InlineData(18, WithdrawalState.Unknown)]
    // Codes of deposits, and codes nobody documents.
    [InlineData(9, WithdrawalState.Unknown)]
    [InlineData(29, WithdrawalState.Unknown)]
    [InlineData(0, WithdrawalState.Unknown)]
    [InlineData(99, WithdrawalState.Unknown)]
    public async Task Every_withdrawal_status_has_its_state(int status, WithdrawalState expected)
    {
        Assert.Equal(expected, WhiteBitClient.MapWithdrawalStatus(status));

        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(status))));
        var result = await client.GetWithdrawalAsync(null, "bpx1abc", "USDT");
        Assert.Equal(expected, result?.State);
        Assert.Equal(status.ToString(), result?.RawStatus);
    }

    [Fact]
    public async Task A_withdrawal_without_a_status_is_not_placed()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records("""{"unique_id":"bpx1abc","method":2,"ticker":"USDT","amount":"1"}""")));
        var result = await client.GetWithdrawalAsync(null, "bpx1abc", "USDT");

        Assert.Equal(WithdrawalState.Unknown, result?.State);
        Assert.Null(result?.RawStatus);
        Assert.Null(result?.Fee);
        Assert.Equal(1m, result?.Amount);
    }

    [Fact]
    public async Task A_withdrawal_the_history_does_not_list_was_never_accepted()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records()));
        Assert.Null(await client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
    }

    [Fact]
    public async Task A_withdrawal_that_was_taken_is_never_missing()
    {
        // Asked with the id WithdrawAsync handed out: WhiteBIT took the request and makes the withdrawal
        // after its answer, so an empty history is "not listed yet", not "never accepted".
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records()));
        var status = await client.GetWithdrawalAsync("bpx1abc", "bpx1abc", "USDT");

        Assert.Equal(new WithdrawalStatus { WithdrawalId = "bpx1abc", State = WithdrawalState.Unknown, RawStatus = "not listed" }, status);
    }

    [Fact]
    public async Task Two_withdrawals_under_one_id_are_not_told_apart_silently()
    {
        var second = Withdrawal(1).Replace("5e112b38-9652-11ed-a1eb-0242ac120002", "7a000000-9652-11ed-a1eb-0242ac120002");
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(3), second)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("more than one withdrawal", ex.ExchangeMessage);

        // The same record listed twice is one withdrawal.
        var (again, _) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(3), Withdrawal(3))));
        Assert.Equal(WithdrawalState.Completed, (await again.GetWithdrawalAsync(null, "bpx1abc", "USDT"))?.State);
    }

    [Fact]
    public async Task A_withdrawal_record_that_cannot_be_read_is_open()
    {
        var odd = Withdrawal(3).Replace("\"status\":3", "\"status\":\"done\"");
        var (client, _) = Create(new FakeHttp().On(HistoryPath, Records(odd)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("cannot be read", ex.ExchangeMessage);
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_withdrawal_that_met_a_server_error_may_have_been_made(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("accepted")]
    // Readable, but not the empty list that says the request was taken.
    [InlineData("{}")]
    [InlineData("""{"code":0,"message":"Something went wrong"}""")]
    [InlineData("[1]")]
    [InlineData("null")]
    public async Task A_withdrawal_whose_answer_does_not_say_it_was_taken_is_open(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawPath, answer, HttpStatusCode.Created));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("Look the withdrawal up by its client id", ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Theory]
    // The error examples of WhiteBIT's page: each of them says that nothing was sent.
    [InlineData(HttpStatusCode.BadRequest, """{"code":0,"message":"Validation failed","errors":{"amount":["Your account must be verified"]}}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"code":4,"message":"This API Key is not authorized to perform this action."}""")]
    [InlineData(HttpStatusCode.PreconditionFailed, """{"code":1,"message":"This action is unauthorized. Please, enable Two-Factor authentication."}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":5,"message":"Inner validation failed","errors":{"amount":["Not enough money, Ethereum balance = 1"]}}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"code":20,"message":"Inner validation failed","errors":{"amount":["Insufficient available balance. Recent deposits are awaiting final network confirmation."]}}""")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":0,"message":"Too many requests."}""")]
    public async Task A_withdrawal_that_was_turned_down_is_a_refusal(HttpStatusCode status, string answer)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawPath, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.Equal(status, ex.HttpStatus);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_withdrawal_whose_connection_dropped_is_not_sent_again()
    {
        var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("connection reset")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.WithdrawAsync(Payout()));

        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    private const string UniqueIdTaken = """{"code":0,"message":"Validation failed","errors":{"uniqueId":["The unique id has already been taken."]}}""";

    [Fact]
    public async Task A_unique_id_that_was_taken_is_answered_with_the_withdrawal_that_took_it()
    {
        // The first request went through and its answer was lost; the second is turned down for its id.
        var (client, http) = Create(new FakeHttp()
            .On(WithdrawPath, UniqueIdTaken, HttpStatusCode.BadRequest)
            .On(HistoryPath, Records(Withdrawal(1, hash: null))));
        var result = await client.WithdrawAsync(Payout());

        Assert.Equal("bpx1abc", result.WithdrawalId);
        Assert.Equal([WithdrawPath, HistoryPath], http.Requests.Select(r => r.Uri.AbsolutePath));
        var lookup = AssertSigned(http.Requests[1], HistoryPath);
        Assert.Equal(2, lookup.GetProperty("transactionMethod").GetInt32());
        Assert.Equal("bpx1abc", lookup.GetProperty("unique_id").GetString());
    }

    [Theory]
    // No withdrawal with the id, one of another asset, a history that cannot be read or does not answer.
    [InlineData(HttpStatusCode.OK, """{"limit":100,"offset":0,"records":[],"total":0}""", "lists no withdrawal")]
    [InlineData(HttpStatusCode.OK, """{"limit":100,"offset":0,"records":[{"unique_id":"bpx1abc","method":2,"ticker":"BTC","status":3,"amount":"1"}],"total":1}""", "another asset")]
    [InlineData(HttpStatusCode.OK, "[]", "could not be read")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", "could not be read")]
    [InlineData(HttpStatusCode.Forbidden, """{"code":0,"message":"This action is unauthorized."}""", "could not be read")]
    public async Task A_unique_id_that_was_taken_without_a_withdrawal_to_show_is_open(HttpStatusCode status, string history, string expected)
    {
        var (client, http) = Create(new FakeHttp()
            .On(WithdrawPath, UniqueIdTaken, HttpStatusCode.BadRequest)
            .On(HistoryPath, history, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        // "Taken" is no proof that nothing was sent under this id.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal("0", ex.Code);
        Assert.Contains(expected, ex.ExchangeMessage);
        Assert.Equal(1, Count(http, WithdrawPath));
    }

    [Theory]
    // Other records than the one asked for: the filter did not work, and the withdrawal may exist further down.
    [InlineData("""{"limit":100,"offset":0,"records":[{"unique_id":"another","method":2,"status":3,"amount":"1"}],"total":1}""")]
    // A deposit under the same id is not the withdrawal.
    [InlineData("""{"limit":100,"offset":0,"records":[{"unique_id":"bpx1abc","method":1,"status":3,"amount":"1"}],"total":1}""")]
    // Not the documented answer.
    [InlineData("[]")]
    [InlineData("""{"limit":100,"offset":0,"total":0}""")]
    public async Task An_answer_that_does_not_settle_it_is_not_read_as_no_withdrawal(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        // Neither is it "not listed yet" for a withdrawal that was taken.
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("bpx1abc", "bpx1abc", "USDT"));
    }

    [Fact]
    public async Task A_failed_withdrawal_lookup_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(HistoryPath, """{"code":0,"message":"Validation failed","errors":{"unique_id":["The unique id must be a string."]}}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        Assert.Contains("unique_id:", ex.ExchangeMessage);
    }

    [Theory]
    [InlineData("eu")]
    [InlineData("tr")]
    public async Task Sites_that_are_not_swept_have_no_withdrawal_to_look_up(string region)
    {
        var (client, http) = Create(new FakeHttp().On(HistoryPath, Records(Withdrawal(3))), region);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDC"));
        Assert.Empty(http.Requests);
    }
}
