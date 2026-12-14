using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Bitget;

namespace ExchangePay.Core.Tests;

public class BitgetTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Passphrase = "phrase789";
    private const string SymbolsPath = "/api/v2/spot/public/symbols";
    private const string PlaceOrderPath = "/api/v2/spot/trade/place-order";
    private const string OrderInfoPath = "/api/v2/spot/trade/orderInfo";
    private const string WithdrawPath = "/api/v2/spot/wallet/withdrawal";
    private const string WithdrawalsPath = "/api/v2/spot/wallet/withdrawal-records";

    private static readonly SpotMarket EthUsdt = new() { Symbol = "ETHUSDT", Base = "ETH", Quote = "USDT", MinValue = 1m, AmountDecimals = 4 };

    private static (BitgetClient, FakeHttp) Create(FakeHttp http) =>
        (new BitgetClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Bitget,
            Credentials = new ExchangeCredentials("key123", Secret, Passphrase)
        }, new FixedTime(Now)), http);

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static string Ok(string data) =>
        $$"""{"code":"00000","msg":"success","requestTime":{{Ms(Now)}},"data":{{data}}}""";

    private static string Error(string code, string message) =>
        $$"""{"code":"{{code}}","msg":"{{message}}","requestTime":{{Ms(Now)}},"data":null}""";

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static decimal D(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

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

    [Fact]
    public async Task Trades_from_the_account_deposits_arrive_in()
    {
        var (client, http) = Create(new FakeHttp());
        Assert.True(client.SupportsTrading);
        // Deposits, orders and withdrawals all use the spot account.
        Assert.False(client.HasSeparateTradingWallet);
        Assert.True(client.SupportsWithdrawal);

        // So there is nothing to transfer.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "cv1abc"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "cv1abc", "ETH"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task What_can_be_sold_is_what_the_spot_account_has_available()
    {
        var http = new FakeHttp().On("/api/v2/spot/account/assets", """
            {"code":"00000","message":"success","requestTime":1695808949356,"data":[
              {"coin":"usdt","available":"12.5","frozen":"3","locked":"0","limitAvailable":"0","uTime":"1622697148"},
              {"coin":"eth","available":"0.3","frozen":"0","locked":"0","limitAvailable":"0","uTime":"1622697148"}
            ]}
            """);
        var (client, _) = Create(http);
        Assert.Equal(await client.GetBalancesAsync(null), await client.GetTradingBalancesAsync(null));
        Assert.Equal([new AssetBalance("ETH", 0.3m)], await client.GetTradingBalancesAsync(["ETH"]));
        Assert.All(http.Requests, r => Assert.Equal("/api/v2/spot/account/assets", r.Uri.AbsolutePath));
    }

    // ---- Symbol information ----

    // The first entry of the example of Bitget's symbol info page.
    private const string OfficialSymbol = """
        {"symbol":"BTCUSDT","baseCoin":"BTC","quoteCoin":"USDT","minTradeAmount":"0","maxTradeAmount":"900000000000000000000",
         "takerFeeRate":"0.002","makerFeeRate":"0.002","pricePrecision":"2","quantityPrecision":"6","quotePrecision":"8","status":"online",
         "minTradeUSDT":"1","buyLimitPriceRatio":"0.05","sellLimitPriceRatio":"0.05","areaSymbol":"no","maxLimitOrderValue":"500000",
         "maxMarketOrderValue":"50000","orderQuantity":"200","openTime":"1532454360000","offTime":""}
        """;

    [Fact]
    public async Task Reads_a_market_with_its_limits_without_a_key()
    {
        var (client, http) = Create(new FakeHttp().On(SymbolsPath, Ok($"[{OfficialSymbol}]")));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        Assert.NotNull(market);
        Assert.Equal("BTCUSDT", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        // An order has to be worth 1 USDT and its size may have six decimals.
        Assert.Equal(1m, market.MinValue);
        Assert.Equal(6, market.AmountDecimals);
        Assert.Null(market.AmountStep);
        // Bitget still lists a minimum quantity but has retired it.
        Assert.Null(market.MinAmount);
        // One market order may be worth 50000 USDT. The largest quantity is retired as well.
        Assert.Equal(50000m, market.MaxValue);
        Assert.Null(market.MaxAmount);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.bitget.com", req.Uri.Host);
        Assert.Equal($"{SymbolsPath}?symbol=BTCUSDT", req.Uri.PathAndQuery);
        // Market data is public: neither the key, the passphrase nor a signature goes out.
        Assert.DoesNotContain(req.Headers.Keys, h => h.StartsWith("ACCESS-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Reads_the_limits_when_they_come_as_numbers()
    {
        // The documentation does not show whether these are texts or numbers.
        var market = BitgetClient.ParseSpotMarket(Json(
            """{"data":[{"symbol":"ETHUSDT","baseCoin":"ETH","quoteCoin":"USDT","quantityPrecision":4,"minTradeUSDT":1.5,"maxMarketOrderValue":50000.5,"status":"online"}]}"""),
            "ETH", "USDT");
        Assert.NotNull(market);
        Assert.Equal(1.5m, market.MinValue);
        Assert.Equal(50000.5m, market.MaxValue);
        Assert.Equal(4, market.AmountDecimals);
    }

    [Theory]
    // No such symbol: an empty list, no list ...
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":[]}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":null}""")]
    // ... or one of the errors that say the symbol does not exist.
    [InlineData("""{"code":"40034","msg":"Parameter ETHXYZ does not exist","requestTime":1,"data":null}""")]
    [InlineData("""{"code":"40102","msg":"Symbol does not exist","requestTime":1,"data":null}""")]
    [InlineData("""{"code":"42016","msg":"symbol ETHXYZ is Invalid or not supported spot trade","requestTime":1,"data":null}""")]
    public async Task A_market_that_does_not_exist_is_null(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(SymbolsPath, answer));
        Assert.Null(await client.GetSpotMarketAsync("ETH", "XYZ"));
    }

    [Fact]
    public async Task The_error_for_a_missing_market_is_read_from_an_http_error_too()
    {
        var (client, _) = Create(new FakeHttp().On(SymbolsPath, Error("40034", "Parameter ETHXYZ does not exist"), System.Net.HttpStatusCode.BadRequest));
        Assert.Null(await client.GetSpotMarketAsync("ETH", "XYZ"));
    }

    [Theory]
    [InlineData("halt")]
    [InlineData("offline")]
    // Only open to a part of the accounts.
    [InlineData("gray")]
    [InlineData("")]
    public void A_market_that_is_not_online_is_null(string status)
    {
        var item = OfficialSymbol.Replace("\"status\":\"online\"", $"\"status\":\"{status}\"");
        Assert.Null(BitgetClient.ParseSpotMarket(Json($$"""{"data":[{{item}}]}"""), "BTC", "USDT"));
    }

    [Fact]
    public void Only_the_market_of_the_two_coins_is_accepted()
    {
        var list = Json($$"""{"data":[{{OfficialSymbol}}]}""");
        // An answer about another pair is not taken for the one that was asked for.
        Assert.Null(BitgetClient.ParseSpotMarket(list, "BTC", "USDC"));
        Assert.Null(BitgetClient.ParseSpotMarket(list, "WBTC", "USDT"));
        Assert.NotNull(BitgetClient.ParseSpotMarket(list, "BTC", "USDT"));
    }

    [Fact]
    public void The_value_limits_are_only_known_for_a_market_quoted_in_usdt()
    {
        // Bitget publishes the smallest and the largest order value in USDT, whatever the market is quoted in.
        var market = BitgetClient.ParseSpotMarket(Json(
            """{"data":[{"symbol":"ETHUSDC","baseCoin":"ETH","quoteCoin":"USDC","quantityPrecision":"4","minTradeUSDT":"1","maxMarketOrderValue":"50000","status":"online"}]}"""),
            "ETH", "USDC");
        Assert.NotNull(market);
        Assert.Null(market.MinValue);
        Assert.Null(market.MaxValue);
        Assert.Null(market.MaxAmount);
        Assert.Equal(4, market.AmountDecimals);
    }

    [Theory]
    [InlineData("""{"quantityPrecision":"","minTradeUSDT":"0","maxMarketOrderValue":"0","maxTradeAmount":"900000000000000000000"}""")]
    [InlineData("""{"quantityPrecision":"","minTradeUSDT":"","maxMarketOrderValue":""}""")]
    [InlineData("""{"minTradeUSDT":"-1","maxMarketOrderValue":"-1"}""")]
    [InlineData("{}")]
    public void Limits_bitget_does_not_publish_stay_empty(string limits)
    {
        var item = "{" + MarketKeys + (limits == "{}" ? "" : ",") + limits[1..];
        var market = BitgetClient.ParseSpotMarket(Json($$"""{"data":[{{item}}]}"""), "ETH", "USDT");
        Assert.NotNull(market);
        Assert.Null(market.MinValue);
        // No limit is not the same as a limit of nothing.
        Assert.Null(market.MaxValue);
        Assert.Null(market.MaxAmount);
        Assert.Null(market.AmountDecimals);
        Assert.Null(market.AmountStep);
        Assert.Null(market.MinAmount);
    }

    private const string MarketKeys = "\"symbol\":\"ETHUSDT\",\"baseCoin\":\"ETH\",\"quoteCoin\":\"USDT\",\"status\":\"online\"";

    [Fact]
    public async Task Another_market_data_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(SymbolsPath, Error("40725", "service return an error")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Equal("40725", ex.Code);
    }

    // ---- Selling ----

    [Fact]
    public async Task Sell_posts_a_signed_market_order_for_the_exact_base_amount()
    {
        // The example answer of Bitget's place order page.
        var (client, http) = Create(new FakeHttp().On(PlaceOrderPath, """
            {"code":"00000","msg":"success","requestTime":1695808949356,"data":{"orderId":"1001","clientOid":"121211212122"}}
            """));
        var order = await client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "121211212122" });

        // Bitget only says that it took the order.
        Assert.Equal("1001", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(PlaceOrderPath, req.Uri.PathAndQuery);
        Assert.Equal(
            """{"symbol":"ETHUSDT","side":"sell","orderType":"market","force":"gtc","size":"0.05","clientOid":"121211212122"}""",
            req.Body);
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
        var body = Json(BitgetClient.SellBody(new SpotSellRequest { Market = EthUsdt, Amount = D(amount), ClientId = "cv2" }));
        Assert.Equal(expected, body.GetProperty("size").GetString());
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
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 1m, ClientId = "" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("43012", "Insufficient balance")]
    [InlineData("43027", "The minimum order value 1 is not met")]
    // The two "duplicate" errors of Bitget's list. Which request they answer is not documented; should a
    // repeated client id be answered with one of them, that is a refusal like any other.
    [InlineData("43118", "clientOrderId duplicate")]
    [InlineData("45034", "clientOid duplicate")]
    public async Task A_refused_order_is_an_exception(string code, string message)
    {
        var (client, http) = Create(new FakeHttp().On(PlaceOrderPath, Error(code, message), System.Net.HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv4" }));
        Assert.Equal(ExchangeKind.Bitget, ex.Exchange);
        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.False(ex.OutcomeUnknown);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_key_that_may_not_trade_is_an_authentication_error()
    {
        var (client, _) = Create(new FakeHttp().On(PlaceOrderPath, Error("40014", "Incorrect permissions, need spot trade permissions")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv5" }));
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Passphrase, ex.Message);
    }

    // ---- Orders ----

    // The example of Bitget's order info page: a market buy that was filled.
    private const string OfficialOrder = """
        {"userId":"**********","symbol":"BTCUSDT","orderId":"121211212122","clientOid":"121211212122","price":"0","size":"10.0000000000000000",
         "orderType":"market","side":"buy","status":"filled","priceAvg":"13000.0000000000000000","baseVolume":"0.0007000000000000",
         "quoteVolume":"9.1000000000000000","enterPointSource":"API",
         "feeDetail":"{\"BGB\":{\"deduction\":true,\"feeCoinCode\":\"BGB\",\"totalDeductionFee\":-0.0041,\"totalFee\":-0.0041},\"newFees\":{\"c\":0,\"d\":0,\"deduction\":false,\"r\":-0.112079256,\"t\":-0.112079256,\"totalDeductionFee\":0}}",
         "orderSource":"market","tpslType":"normal","triggerPrice":null,"quoteCoin":"USDT","baseCoin":"BTC","cancelReason":"",
         "executionType":"exchange","cTime":"1695865232127","uTime":"1695865233051"}
        """;

    /// <summary>A market sell of 0.05 ETH as the order info returns it. <paramref name="feeDetail"/> is the JSON value of the field.</summary>
    private static string SellOrder(string status, string sold = "0", string value = "0", string? feeDetail = null,
        string orderId = "1001", string clientId = "cv1abc", string cancelReason = "") => $$"""
        {"userId":"7264631750","symbol":"ETHUSDT","orderId":"{{orderId}}","clientOid":"{{clientId}}","price":"0","size":"0.0500000000000000",
         "orderType":"market","side":"sell","status":"{{status}}","priceAvg":"3048.3100000000000000","baseVolume":"{{sold}}","quoteVolume":"{{value}}",
         "enterPointSource":"API","feeDetail":{{feeDetail ?? "\"\""}},"orderSource":"market","tpslType":"normal","triggerPrice":null,
         "quoteCoin":"USDT","baseCoin":"ETH","cancelReason":"{{cancelReason}}","executionType":"exchange","cTime":"1796126400000","uTime":"1796126400100"}
        """;

    /// <summary>The fee details the way Bitget sends them: a text that holds JSON.</summary>
    private static string FeeText(string newFees) =>
        JsonSerializer.Serialize($$"""{"newFees":{{newFees}}}""");

    [Fact]
    public async Task Reads_the_documented_order_example()
    {
        var (client, http) = Create(new FakeHttp().On(OrderInfoPath, $$"""
            {"code":"00000","msg":"success","requestTime":1695865476577,"data":[{{OfficialOrder}}]}
            """));
        var market = new SpotMarket { Symbol = "BTCUSDT", Base = "BTC", Quote = "USDT" };
        var order = await client.GetOrderAsync(market, "121211212122", "121211212122");

        Assert.NotNull(order);
        Assert.Equal("121211212122", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal("filled", order.RawStatus);
        Assert.Equal(0.0007m, order.Sold);
        Assert.Equal(9.1m, order.Received);
        // The part of the fee that was taken from what the trade brought in, as a positive amount.
        Assert.Equal(0.112079256m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal($"{OrderInfoPath}?orderId=121211212122", req.Uri.PathAndQuery);
        // The query is part of what is signed.
        AssertSigned(req);
    }

    [Theory]
    // Still working. A partly filled order is documented as open.
    [InlineData("live", "0", SpotOrderState.Pending)]
    [InlineData("partially_filled", "0.02", SpotOrderState.Pending)]
    // Ended with something sold, all of it or a part.
    [InlineData("filled", "0.05", SpotOrderState.Done)]
    [InlineData("cancelled", "0.02", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("cancelled", "0", SpotOrderState.Failed)]
    // A filled order that names no quantity is not believed yet.
    [InlineData("filled", "0", SpotOrderState.Pending)]
    // Nothing is concluded from a word Bitget does not document.
    [InlineData("init", "0", SpotOrderState.Pending)]
    [InlineData("rejected", "0", SpotOrderState.Pending)]
    [InlineData("", "0", SpotOrderState.Pending)]
    // The spelling does not matter.
    [InlineData("FILLED", "0.05", SpotOrderState.Done)]
    [InlineData("canceled", "0", SpotOrderState.Failed)]
    public void Maps_every_order_status(string status, string sold, SpotOrderState expected)
    {
        Assert.Equal(expected, BitgetClient.MapOrderStatus(status, D(sold)));
        var order = BitgetClient.ParseOrder(Json(SellOrder(status, sold, "100")), EthUsdt);
        Assert.Equal(expected, order.State);
        Assert.Equal(status, order.RawStatus);
        Assert.Equal(D(sold), order.Sold);
    }

    [Fact]
    public async Task Reads_a_filled_sale_by_its_client_id_when_there_is_no_order_id()
    {
        var fee = FeeText("""{"c":0,"d":0,"deduction":false,"r":-0.1524155,"t":-0.1524155,"totalDeductionFee":0}""");
        var (client, http) = Create(new FakeHttp().On(OrderInfoPath,
            Ok($"[{SellOrder("filled", "0.0500000000000000", "152.4155000000000000", fee)}]")));
        var order = await client.GetOrderAsync(EthUsdt, null, "cv1abc");

        Assert.NotNull(order);
        Assert.Equal("1001", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.05m, order.Sold);
        // What the sale brought in, before the fee.
        Assert.Equal(152.4155m, order.Received);
        Assert.Equal(0.1524155m, order.Fee);
        Assert.Equal("USDT", order.FeeAsset);

        var req = Assert.Single(http.Requests);
        Assert.Equal($"{OrderInfoPath}?clientOid=cv1abc", req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task A_partly_filled_order_that_ended_is_done_with_what_was_sold()
    {
        var fee = FeeText("""{"c":0,"d":0,"deduction":false,"r":-0.0609662,"t":-0.0609662,"totalDeductionFee":0}""");
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath,
            Ok($"[{SellOrder("cancelled", "0.02", "60.9662", fee, cancelReason: "normal_cancel")}]")));
        var order = await client.GetOrderAsync(EthUsdt, "1001", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.02m, order.Sold);
        Assert.Equal(60.9662m, order.Received);
        Assert.Equal(0.0609662m, order.Fee);
        Assert.Equal("cancelled (cancelReason normal_cancel)", order.RawStatus);
    }

    [Fact]
    public async Task An_order_that_ended_with_nothing_sold_is_failed()
    {
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{SellOrder("cancelled", cancelReason: "stp_cancel")}]")));
        var order = await client.GetOrderAsync(EthUsdt, "1001", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);
        Assert.Equal("cancelled (cancelReason stp_cancel)", order.RawStatus);
    }

    // The two answers that say, to a question about exactly this client id, that there is no such order.
    // Bitget does not document which of them it gives.
    private const string NoOrders = """{"code":"00000","msg":"success","requestTime":1,"data":[]}""";
    private const string NoSuchOrder = """{"code":"43001","msg":"The order does not exist","requestTime":1,"data":null}""";

    [Theory]
    [InlineData(NoOrders, HttpStatusCode.OK)]
    [InlineData(NoSuchOrder, HttpStatusCode.OK)]
    [InlineData(NoSuchOrder, HttpStatusCode.BadRequest)]
    public async Task A_client_id_bitget_has_never_seen_is_no_order(string answer, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On(OrderInfoPath, answer, status));
        Assert.Null(await client.GetOrderAsync(EthUsdt, null, "cv9never"));
        Assert.Null(await client.GetOrderAsync(EthUsdt, "", "cv9never"));
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal($"{OrderInfoPath}?clientOid=cv9never", r.Uri.PathAndQuery));
    }

    [Theory]
    [InlineData(NoOrders, HttpStatusCode.OK)]
    [InlineData(NoSuchOrder, HttpStatusCode.OK)]
    [InlineData(NoSuchOrder, HttpStatusCode.BadRequest)]
    public async Task An_order_id_bitget_gave_out_is_pending_until_it_is_listed(string answer, HttpStatusCode status)
    {
        // An order Bitget confirmed is never reported as missing, whatever the lookup says right after.
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, answer, status));
        var order = await client.GetOrderAsync(EthUsdt, "1001", "cv1abc");

        Assert.NotNull(order);
        Assert.Equal("1001", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal("not listed", order.RawStatus);
    }

    [Theory]
    // No list at all says nothing, least of all "no such order".
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":null}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":"1001"}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":0}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task An_order_answer_without_a_list_cannot_tell(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(OrderInfoPath, answer));
        foreach (var orderId in new string?[] { null, "1001" })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, orderId, "cv1abc"));
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
        }
        // A lookup is asked once; the caller decides when to ask again.
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    // "Order does not exist" of copy trading: not an answer of the spot order lookup.
    [InlineData("31007", "Order does not exist")]
    [InlineData("43025", "Plan order does not exist")]
    [InlineData("40037", "Apikey does not exist")]
    public async Task Another_error_is_not_read_as_no_such_order(string code, string message)
    {
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest })
        {
            var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Error(code, message), status));
            foreach (var orderId in new string?[] { null, "1001" })
            {
                var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, orderId, "cv1abc"));
                Assert.Equal(code, ex.Code);
            }
        }
    }

    [Fact]
    public async Task No_such_order_from_a_failing_server_is_not_believed()
    {
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, NoSuchOrder, HttpStatusCode.BadGateway));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv1abc"));
        Assert.Equal("43001", ex.Code);
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task Rows_of_other_orders_do_not_say_that_the_order_is_missing()
    {
        var other = SellOrder("filled", "0.05", "152", orderId: "999", clientId: "someoneelse");
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{other}]")));
        // The question was not answered. "No order" would let the caller sell a second time.
        foreach (var orderId in new string?[] { null, "1001" })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, orderId, "cv1abc"));
            Assert.True(ex.OutcomeUnknown);
        }
    }

    [Fact]
    public async Task The_order_asked_for_is_picked_from_among_other_rows()
    {
        var other = SellOrder("cancelled", orderId: "999", clientId: "someoneelse");
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{other},{SellOrder("filled", "0.05", "152.4155")}]")));
        foreach (var orderId in new string?[] { null, "1001" })
        {
            var order = await client.GetOrderAsync(EthUsdt, orderId, "cv1abc");
            Assert.NotNull(order);
            Assert.Equal("1001", order.OrderId);
            Assert.Equal(SpotOrderState.Done, order.State);
        }
    }

    [Fact]
    public async Task Two_orders_under_one_client_id_cannot_be_told_apart()
    {
        var two = $"[{SellOrder("filled", "0.05", "152", orderId: "1001")},{SellOrder("cancelled", orderId: "1002")}]";
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok(two)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv1abc"));
        Assert.True(ex.OutcomeUnknown);

        // The same order listed twice is one order.
        var twice = $"[{SellOrder("filled", "0.05", "152")},{SellOrder("filled", "0.05", "152")}]";
        (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok(twice)));
        Assert.Equal(SpotOrderState.Done, (await client.GetOrderAsync(EthUsdt, null, "cv1abc"))!.State);
    }

    [Fact]
    public async Task An_order_that_carries_another_client_id_is_not_the_one_asked_about()
    {
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{SellOrder("filled", "0.05", "152", clientId: "someoneelse")}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, "1001", "cv1abc"));
        Assert.True(ex.OutcomeUnknown);
        // Asked without a client id there is nothing to compare ...
        Assert.Equal(SpotOrderState.Done, (await client.GetOrderAsync(EthUsdt, "1001", ""))!.State);

        // ... and neither is there when the row names none.
        (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{SellOrder("filled", "0.05", "152", clientId: "")}]")));
        Assert.Equal(SpotOrderState.Done, (await client.GetOrderAsync(EthUsdt, "1001", "cv1abc"))!.State);
    }

    [Theory]
    // What was sold is no number, what it brought is too large to be one, the order has no id.
    [InlineData("a lot", "152", "1001")]
    [InlineData("0.05", "1e400", "1001")]
    [InlineData("0.05", "152", "")]
    public async Task An_order_that_is_listed_but_cannot_be_read_is_neither_missing_nor_failed(string sold, string value, string orderId)
    {
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok($"[{SellOrder("filled", sold, value, orderId: orderId)}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv1abc"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Theory]
    [InlineData("filled", "0.05", "0")]
    [InlineData("filled", "0.05", "")]
    [InlineData("cancelled", "0.02", "0")]
    public void A_sale_that_names_no_proceeds_is_not_done_yet(string status, string sold, string value)
    {
        // Passed on as done it would be booked as a sale that brought nothing.
        var order = BitgetClient.ParseOrder(Json(SellOrder(status, sold, value)), EthUsdt);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(D(sold), order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal(status, order.RawStatus);
    }

    [Fact]
    public async Task An_order_that_comes_as_a_single_object_is_read_as_well()
    {
        // Documented as a list of one.
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Ok(SellOrder("filled", "0.05", "152.4155"))));
        var order = await client.GetOrderAsync(EthUsdt, "1001", "cv1abc");
        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(152.4155m, order.Received);
    }

    [Theory]
    // Taken from the proceeds.
    [InlineData("""{"c":0,"d":0,"deduction":false,"r":-0.1524155,"t":-0.1524155,"totalDeductionFee":0}""", "0.1524155", "USDT")]
    // Settled in BGB: the proceeds stay whole.
    [InlineData("""{"c":0,"d":-0.0312,"deduction":true,"r":0,"t":-0.1524155,"totalDeductionFee":-0.0312}""", "0.0312", "BGB")]
    // Partly in BGB, the rest from the proceeds: the part that lowers the proceeds is passed on.
    [InlineData("""{"c":0,"d":-0.01,"deduction":true,"r":-0.05,"t":-0.1524155,"totalDeductionFee":-0.01}""", "0.05", "USDT")]
    // Texts instead of numbers.
    [InlineData("""{"c":"0","d":"0","r":"-0.1524155","t":"-0.1524155"}""", "0.1524155", "USDT")]
    // No fee at all, for example paid by a coupon.
    [InlineData("""{"c":-0.1524155,"d":0,"deduction":false,"r":0,"t":-0.1524155,"totalDeductionFee":0}""", "0", "USDT")]
    // Nothing that can be read as an amount.
    [InlineData("""{"deduction":false}""", null, null)]
    public void Reads_the_fee_from_the_fee_details(string newFees, string? fee, string? asset)
    {
        var order = BitgetClient.ParseOrder(Json(SellOrder("filled", "0.05", "152.4155", FeeText(newFees))), EthUsdt);
        Assert.Equal(fee is null ? null : D(fee), order.Fee);
        Assert.Equal(asset, order.FeeAsset);
        Assert.Equal(SpotOrderState.Done, order.State);

        // The same details as an object instead of a text.
        var asObject = BitgetClient.ParseOrder(Json(SellOrder("filled", "0.05", "152.4155", $$"""{"newFees":{{newFees}}}""")), EthUsdt);
        Assert.Equal(order.Fee, asObject.Fee);
        Assert.Equal(order.FeeAsset, asObject.FeeAsset);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("\"not json\"")]
    [InlineData("\"[]\"")]
    // An old order: one entry per coin and no "newFees". Bitget says to ignore such an entry.
    [InlineData("\"{\\\"USDT\\\":{\\\"deduction\\\":false,\\\"feeCoinCode\\\":\\\"USDT\\\",\\\"totalDeductionFee\\\":0,\\\"totalFee\\\":-0.15}}\"")]
    [InlineData("""{"newFees":"-0.15"}""")]
    public void Fee_details_that_cannot_be_read_leave_the_fee_empty(string feeDetail)
    {
        var order = BitgetClient.ParseOrder(Json(SellOrder("filled", "0.05", "152.4155", feeDetail)), EthUsdt);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);
        // The sale itself is read all the same.
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(152.4155m, order.Received);
    }

    [Fact]
    public async Task An_order_lookup_error_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, Error("429", "Too Many Requests"), System.Net.HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, "1001", "cv1abc"));
        Assert.True(ex.IsRateLimited);
    }

    // ---- Withdrawal status ----

    // The example of Bitget's withdrawal records page.
    private const string OfficialWithdrawal = """
        {"orderId":"1","tradeId":"1","coin":"USDT","dest":"dest","clientOid":"123","type":"withdraw","tag":"","size":"10.00000000",
         "fee":"-1.00000000","status":"success","toAddress":"1","fromAddress":"2","confirm":"100","chain":"erc20",
         "cTime":"1653290769222","uTime":"1653290769222"}
        """;

    private static string Withdrawal(string status, string orderId = "1087349526112796672", string clientId = "xp1abc",
        string tradeId = "0xabc", string dest = "on_chain") => $$"""
        {"orderId":"{{orderId}}","tradeId":"{{tradeId}}","coin":"USDT","dest":"{{dest}}","clientOid":"{{clientId}}","type":"withdraw","tag":"",
         "size":"20.00000000","fee":"-1.50000000","status":"{{status}}","toAddress":"TXyz","fromAddress":"","confirm":"0","chain":"trc20",
         "cTime":"1796126400000","uTime":"1796126400100"}
        """;

    [Fact]
    public async Task Reads_a_withdrawal_by_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{OfficialWithdrawal}]")));
        var status = await client.GetWithdrawalAsync(null, "123", "USDT");

        Assert.NotNull(status);
        Assert.Equal("1", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("1", status.TxId);
        // Listed as a negative amount.
        Assert.Equal(1m, status.Fee);
        Assert.Equal(10m, status.Amount);
        Assert.Equal("success", status.RawStatus);

        // Found in the latest 30 days: nothing older is asked for.
        var req = Assert.Single(http.Requests);
        var end = Now.AddMinutes(1);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(
            $"{WithdrawalsPath}?clientOid=123&startTime={Ms(end.AddDays(-30))}&endTime={Ms(end)}&limit=100",
            req.Uri.PathAndQuery);
        AssertSigned(req);
    }

    [Fact]
    public async Task Reads_a_withdrawal_by_bitgets_id_when_it_is_known()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath,
            Ok($"[{Withdrawal("pending", orderId: "55", clientId: "other")},{Withdrawal("success")}]")));
        var status = await client.GetWithdrawalAsync("1087349526112796672", "xp1abc", "USDT");

        Assert.NotNull(status);
        // The row with the id that was asked for, not the first one.
        Assert.Equal("1087349526112796672", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("0xabc", status.TxId);
        Assert.Equal(1.5m, status.Fee);
        Assert.Equal(20m, status.Amount);

        var req = Assert.Single(http.Requests);
        Assert.Equal("1087349526112796672", req.Query("orderId"));
        Assert.Throws<KeyNotFoundException>(() => req.Query("clientOid"));
        Assert.Throws<KeyNotFoundException>(() => req.Query("coin"));
        AssertSigned(req);
    }

    [Fact]
    public async Task Looks_back_ninety_days_in_three_windows_the_latest_first()
    {
        var end = Now.AddMinutes(1);
        // Only the oldest window holds the withdrawal.
        var http = new FakeHttp().On(r =>
            r.RequestUri!.Query.Contains($"startTime={Ms(end.AddDays(-90))}&") ? Ok($"[{Withdrawal("success")}]") : Ok("[]"));
        var (client, _) = Create(http);
        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal(
            [(Ms(end.AddDays(-30)), Ms(end)), (Ms(end.AddDays(-60)), Ms(end.AddDays(-30))), (Ms(end.AddDays(-90)), Ms(end.AddDays(-60)))],
            http.Requests.Select(r => (long.Parse(r.Query("startTime")), long.Parse(r.Query("endTime")))));
        Assert.All(http.Requests, r => Assert.Equal("xp1abc", r.Query("clientOid")));
        Assert.All(http.Requests, r => Assert.Equal("100", r.Query("limit")));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task A_client_id_bitget_does_not_list_is_no_withdrawal()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok("[]")));
        Assert.Null(await client.GetWithdrawalAsync(null, "xp9never", "USDT"));
        // Every window was asked before the withdrawal is called unknown to Bitget.
        Assert.Equal(3, http.Requests.Count);
        Assert.Null(await client.GetWithdrawalAsync(" ", "xp9never", "USDT"));
    }

    [Fact]
    public async Task A_withdrawal_bitget_confirmed_but_does_not_list_is_unknown_and_never_missing()
    {
        // An id Bitget gave out is not read as "never accepted": the withdrawal may be older than the list goes back.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok("[]")));
        var status = await client.GetWithdrawalAsync("1087349526112796672", "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("1087349526112796672", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Null(status.TxId);
        Assert.Equal("not listed", status.RawStatus);
        Assert.Equal(3, http.Requests.Count);
    }

    /// <summary>Withdrawals of other requests, newest first, the way Bitget lists a window.</summary>
    private static string OtherWithdrawals(long newestId, int count) =>
        string.Join(",", Enumerable.Range(0, count).Select(i => Withdrawal("success", orderId: (newestId - i).ToString(), clientId: $"other{i}")));

    [Fact]
    public async Task A_withdrawal_beyond_the_first_page_is_found()
    {
        // Bitget lists the window instead of the one withdrawal: a full page of others, 1100 down to 1001.
        var page1 = Ok($"[{OtherWithdrawals(1100, BitgetClient.PageSize)}]");
        var page2 = Ok($"[{Withdrawal("success", orderId: "1000", clientId: "other")},{Withdrawal("pending", orderId: "999")}]");
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("idLessThan=") ? page2 : page1);
        var (client, _) = Create(http);

        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("999", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Equal(2, http.Requests.Count);
        Assert.Throws<KeyNotFoundException>(() => http.Requests[0].Query("idLessThan"));
        // The second page starts below the oldest id of the first.
        Assert.Equal("1001", http.Requests[1].Query("idLessThan"));
        // Both pages ask for the same window and the same client id.
        Assert.Equal(http.Requests[0].Query("startTime"), http.Requests[1].Query("startTime"));
        Assert.Equal(http.Requests[0].Query("endTime"), http.Requests[1].Query("endTime"));
        Assert.All(http.Requests, r => Assert.Equal("xp1abc", r.Query("clientOid")));
        Assert.All(http.Requests, r => Assert.Equal("100", r.Query("limit")));
        Assert.All(http.Requests, AssertSigned);
    }

    [Fact]
    public async Task A_short_page_of_other_withdrawals_is_not_taken_for_the_end_of_the_list()
    {
        // Bitget may cut a page shorter than it was asked to. Only an empty page ends a window.
        var others = $"[{Withdrawal("success", orderId: "58", clientId: "other1")},{Withdrawal("fail", orderId: "57", clientId: "other2")}]";
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("idLessThan=57&")
            ? Ok($"[{Withdrawal("success", orderId: "56")}]")
            : Ok(others));
        var (client, _) = Create(http);

        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("56", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Other_withdrawals_on_a_page_do_not_end_the_search()
    {
        // Every window lists one withdrawal of another request and nothing older.
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("idLessThan=")
            ? Ok("[]")
            : Ok($"[{Withdrawal("success", orderId: "55", clientId: "other")}]"));
        var (client, _) = Create(http);

        // "No such withdrawal" is said only after each of the three windows was read to its empty page.
        Assert.Null(await client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Equal(6, http.Requests.Count);
        Assert.Equal(
            new string?[] { null, "55", null, "55", null, "55" },
            http.Requests.Select(r => r.Uri.Query.Contains("idLessThan=") ? r.Query("idLessThan") : null));
        Assert.Equal(3, http.Requests.Select(r => r.Query("startTime")).Distinct().Count());
        Assert.All(http.Requests, AssertSigned);

        // By Bitget's own id the same reading ends in "not listed", never in "missing".
        var status = await client.GetWithdrawalAsync("1087349526112796672", "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal("not listed", status.RawStatus);
        Assert.Equal(12, http.Requests.Count);
    }

    [Fact]
    public async Task A_list_that_does_not_move_on_cannot_prove_that_a_withdrawal_is_missing()
    {
        // The cursor is not honoured: the same page comes back.
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("success", orderId: "55", clientId: "other")}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(2, http.Requests.Count);

        // By Bitget's own id it is the same "cannot tell".
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("1087349526112796672", "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task A_list_too_long_to_read_cannot_prove_that_a_withdrawal_is_missing()
    {
        // Page after page of older withdrawals of other requests, without end.
        var next = 1_000_000L;
        var http = new FakeHttp().On(_ => Ok($"[{Withdrawal("success", orderId: (next--).ToString(), clientId: "other")}]"));
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));

        Assert.True(ex.OutcomeUnknown);
        // The reading stops inside the first window and never calls the withdrawal missing.
        Assert.Equal(BitgetClient.MaxLookupPages, http.Requests.Count);
        Assert.Single(http.Requests.Select(r => r.Query("startTime")).Distinct());
    }

    [Theory]
    // Rows that do not show a client id: the withdrawal that is asked about may be one of them.
    [InlineData("""[{"orderId":"55","coin":"USDT","size":"20","status":"success"}]""")]
    [InlineData("""[{"orderId":"56","clientOid":"other","status":"success"},{"orderId":"55","status":"success"}]""")]
    [InlineData("""["55"]""")]
    // Rows without an id of their own: there is nothing to read on from.
    [InlineData("""[{"clientOid":"other","coin":"USDT","status":"success"}]""")]
    [InlineData("""[{"orderId":"","clientOid":"other","status":"success"}]""")]
    public async Task Rows_that_cannot_be_checked_or_read_past_cannot_prove_that_a_withdrawal_is_missing(string rows)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok(rows)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":null}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":"none"}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task A_withdrawal_answer_without_a_list_cannot_tell(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, answer));
        foreach (var withdrawalId in new string?[] { null, "1087349526112796672" })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(withdrawalId, "xp1abc", "USDT"));
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
        }
        // No window after the one that could not be read is taken for an answer.
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Two_withdrawals_under_one_client_id_cannot_be_told_apart()
    {
        var two = $"[{Withdrawal("success", orderId: "77")},{Withdrawal("pending", orderId: "78")}]";
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok(two)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(http.Requests);

        // One withdrawal listed twice is one withdrawal.
        (client, _) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{Withdrawal("success")},{Withdrawal("success")}]")));
        Assert.Equal(WithdrawalState.Completed, (await client.GetWithdrawalAsync(null, "xp1abc", "USDT"))!.State);
    }

    [Theory]
    // The fee is no number, the amount is too large to be one, the row has no id.
    [InlineData("""{"orderId":"78","clientOid":"xp1abc","status":"success","size":"20","fee":"a little"}""")]
    [InlineData("""{"orderId":"78","clientOid":"xp1abc","status":"success","size":"1e400","fee":"-1"}""")]
    [InlineData("""{"orderId":"","clientOid":"xp1abc","status":"success","size":"20","fee":"-1"}""")]
    [InlineData("""{"clientOid":"xp1abc","status":"success","size":"20","fee":"-1"}""")]
    public async Task A_withdrawal_that_is_listed_but_cannot_be_read_is_never_missing(string row)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Ok($"[{row}]")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task An_error_while_reading_on_is_not_taken_for_the_end_of_the_list()
    {
        var http = new FakeHttp()
            .On("idLessThan=", Error("429", "Too Many Requests"), HttpStatusCode.TooManyRequests)
            .On(WithdrawalsPath, Ok($"[{Withdrawal("success", orderId: "55", clientId: "other")}]"));
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.True(ex.IsRateLimited);
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    // The three documented values.
    [InlineData("success", WithdrawalState.Completed)]
    [InlineData("fail", WithdrawalState.Failed)]
    [InlineData("pending", WithdrawalState.Pending)]
    // The spelling does not matter.
    [InlineData("SUCCESS", WithdrawalState.Completed)]
    [InlineData("failed", WithdrawalState.Failed)]
    // Nothing is concluded from a word Bitget does not document.
    [InlineData("processing", WithdrawalState.Unknown)]
    [InlineData("cancel", WithdrawalState.Unknown)]
    [InlineData("", WithdrawalState.Unknown)]
    public void Maps_every_withdrawal_status(string status, WithdrawalState expected)
    {
        Assert.Equal(expected, BitgetClient.MapWithdrawalStatus(status));
        var result = BitgetClient.ParseWithdrawal(Json(Withdrawal(status)));
        Assert.Equal(expected, result.State);
        Assert.Equal(status, result.RawStatus);
        Assert.Equal("1087349526112796672", result.WithdrawalId);
        Assert.Equal(20m, result.Amount);
        Assert.Equal(1.5m, result.Fee);
    }

    [Fact]
    public void A_transfer_inside_bitget_has_no_transaction_id()
    {
        // For such a row the field holds an id of Bitget's own, not a transaction hash.
        var inside = BitgetClient.ParseWithdrawal(Json(Withdrawal("success", tradeId: "998877", dest: "internal_transfer")));
        Assert.Equal(WithdrawalState.Completed, inside.State);
        Assert.Null(inside.TxId);

        var onChain = BitgetClient.ParseWithdrawal(Json(Withdrawal("pending", tradeId: "")));
        Assert.Equal(WithdrawalState.Pending, onChain.State);
        Assert.Null(onChain.TxId);
    }

    [Fact]
    public void A_withdrawal_row_without_a_fee_or_an_amount_leaves_them_empty()
    {
        var result = BitgetClient.ParseWithdrawal(Json("""{"orderId":"78","status":"pending","tradeId":"","size":"","fee":""}"""));
        Assert.Equal(WithdrawalState.Pending, result.State);
        Assert.Null(result.TxId);
        Assert.Null(result.Fee);
        Assert.Null(result.Amount);

        // A fee that comes as a positive amount stays one.
        Assert.Equal(0.8m, BitgetClient.ParseWithdrawal(Json("""{"orderId":"79","status":"success","fee":"0.8"}""")).Fee);
    }

    [Fact]
    public async Task A_withdrawal_lookup_error_is_an_exception()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalsPath, Error("40014", "Incorrect permissions"), System.Net.HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Equal("40014", ex.Code);
        Assert.True(ex.IsAuthenticationError);
        // An error is not taken for "not in this window".
        Assert.Single(http.Requests);
    }

    // ---- Requests that move money: sent once, and never a refusal unless Bitget said no ----

    private static (string Path, Func<BitgetClient, Task> Send) MoneyRequest(string name) => name switch
    {
        "sell" => (PlaceOrderPath, c => c.SellMarketAsync(new SpotSellRequest { Market = EthUsdt, Amount = 0.05m, ClientId = "cv7sell1" })),
        "withdraw" => (WithdrawPath, c => c.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 150.5m, ClientId = "xp7wd1"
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

    [Fact]
    public async Task Bitget_has_one_wallet_so_there_is_no_transfer_to_send()
    {
        // Sell and withdraw are the two requests that move money on Bitget.
        var (client, http) = Create(new FakeHttp());
        Assert.False(client.HasSeparateTradingWallet);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "USDT", Amount = 5m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp7move1"
        }));
        Assert.Empty(http.Requests);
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
        foreach (var body in new[]
                 {
                     "<html><body>502 Bad Gateway</body></html>",
                     Error("40015", "System is abnormal, please try again later"),
                     // Even an answer that reads like a refusal: a failing server is not believed.
                     Error("43012", "Insufficient balance"),
                     $$"""{"code":"40725","msg":"service return an error for key123 {{Secret}} {{Passphrase}}","requestTime":1,"data":null}""",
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
    [InlineData("sell", "{\"code\":\"00000\",\"msg\":\"success\",\"data\":{\"orderId\":\"10")]
    [InlineData("withdraw", "")]
    [InlineData("withdraw", "   ")]
    [InlineData("withdraw", "<html>")]
    [InlineData("withdraw", "{\"code\":\"00000\",\"msg\":\"success\",\"data\":{\"orderId\":\"88")]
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
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":null}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":{}}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":{"orderId":"","clientOid":"cv7sell1"}}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":{"orderId":null}}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":[]}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1,"data":"ok"}""")]
    [InlineData("""{"code":"00000","msg":"success","requestTime":1}""")]
    // No code at all: nothing in it says that Bitget turned the request down.
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task An_accepted_request_whose_answer_names_nothing_leaves_the_outcome_open(string body)
    {
        foreach (var request in new[] { "sell", "withdraw" })
        {
            var (path, send) = MoneyRequest(request);
            var (client, http) = Create(new FakeHttp().On(path, body));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

            // Bitget answered with success, so this is no refusal. Nothing names what it took: look it up.
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("40010", "Request timed out")]
    [InlineData("40015", "System is abnormal, please try again later")]
    [InlineData("40200", "Server upgrade, please try again later")]
    [InlineData("40725", "service return an error")]
    [InlineData("40910", "Operation timed out")]
    [InlineData("43059", "Request failed, please try again")]
    [InlineData("45001", "Unknown error")]
    public async Task Codes_of_bitget_that_do_not_say_what_happened_leave_the_outcome_open(string code, string message)
    {
        foreach (var request in new[] { "sell", "withdraw" })
        {
            foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest })
            {
                var (path, send) = MoneyRequest(request);
                var (client, http) = Create(new FakeHttp().On(path, Error(code, message), status));
                var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

                Assert.Equal(code, ex.Code);
                Assert.Equal(message, ex.ExchangeMessage);
                Assert.True(ex.OutcomeUnknown);
                Assert.False(ExchangeApiException.IsRefusal(ex));
                AssertSentOnce(http, path);
            }
        }
    }

    [Theory]
    [InlineData("sell", "43012", "Insufficient balance", HttpStatusCode.BadRequest)]
    [InlineData("sell", "43012", "Insufficient balance", HttpStatusCode.OK)]
    [InlineData("sell", "40102", "Symbol does not exist", HttpStatusCode.BadRequest)]
    [InlineData("sell", "45034", "clientOid duplicate", HttpStatusCode.BadRequest)]
    // The request came too late to be taken at all.
    [InlineData("sell", "40008", "Request timestamp expired", HttpStatusCode.BadRequest)]
    [InlineData("sell", "40009", "sign signature error", HttpStatusCode.OK)]
    [InlineData("sell", "40014", "Incorrect permissions, need spot trade permissions", HttpStatusCode.Forbidden)]
    [InlineData("sell", "429", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    [InlineData("withdraw", "47003", "withdraw address is not in addressBook", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "47003", "withdraw address is not in addressBook", HttpStatusCode.OK)]
    [InlineData("withdraw", "43012", "Insufficient balance", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "13001", "Withdraw is too frequent", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "40008", "Request timestamp expired", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "40038", "The current ip is not in the apikey ip whitelist", HttpStatusCode.OK)]
    [InlineData("withdraw", "429", "Too Many Requests", HttpStatusCode.TooManyRequests)]
    public async Task A_refusal_is_not_an_open_outcome(string request, string code, string message, HttpStatusCode status)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, Error(code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        // Bitget said no: nothing was sold or sent.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("sell")]
    [InlineData("withdraw")]
    public async Task A_dropped_connection_on_a_request_that_moves_money_is_not_a_refusal(string request)
    {
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("The connection was reset.")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => send(client));

        // The request may have arrived. The adapter neither sends it again nor calls it refused.
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Withdraw_needs_a_client_id(string clientId)
    {
        // Without it a withdrawal whose answer was lost could not be found again.
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = 20m, ClientId = clientId
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Selling_sends_no_validity_window_of_its_own()
    {
        // The order form has "requestTime" and "receiveWindow". Their unit is not documented clearly, so
        // they stay out: the 30 seconds Bitget gives every signed request are what a caller waits for.
        var (client, http) = Create(new FakeHttp().On(PlaceOrderPath, Ok("""{"orderId":"1001","clientOid":"cv7sell1"}""")));
        await MoneyRequest("sell").Send(client);
        var body = Json(AssertSentOnce(http, PlaceOrderPath).Body);
        Assert.False(body.TryGetProperty("requestTime", out _));
        Assert.False(body.TryGetProperty("receiveWindow", out _));
    }

    [Fact]
    public async Task An_error_text_never_carries_the_key_the_secret_or_the_passphrase()
    {
        var (client, _) = Create(new FakeHttp().On(PlaceOrderPath,
            $$"""{"code":"40012","msg":"apikey/passphrase is incorrect: key123 {{Passphrase}} {{Secret}}","requestTime":1,"data":null}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => MoneyRequest("sell").Send(client));

        Assert.Equal("40012", ex.Code);
        Assert.StartsWith("apikey/passphrase is incorrect", ex.ExchangeMessage);
        foreach (var text in new[] { ex.Message, ex.ExchangeMessage, ex.ToString() })
        {
            Assert.DoesNotContain("key123", text);
            Assert.DoesNotContain(Passphrase, text);
            Assert.DoesNotContain(Secret, text);
        }
    }

    [Fact]
    public void The_key_hints_name_what_converting_needs()
    {
        Assert.Contains(BitgetExchange.Descriptor.SettlementKeyHints, h => h.Contains("spot Trade permission"));
    }

    [Theory]
    // Readable answers that carry no result code: with what looks like a result, with none, and no object at all.
    [InlineData("sell", """{"msg":"success","data":{"orderId":"1001","clientOid":"cv7sell1"}}""")]
    [InlineData("sell", """{"code":"","msg":"success","data":{"orderId":"1001","clientOid":"cv7sell1"}}""")]
    [InlineData("sell", """{"code":null,"data":{"orderId":"1001","clientOid":"cv7sell1"}}""")]
    [InlineData("sell", "{}")]
    [InlineData("sell", "[]")]
    [InlineData("withdraw", """{"msg":"success","data":{"orderId":"888291686266343424","clientOid":"xp7wd1"}}""")]
    [InlineData("withdraw", """{"code":"","msg":"success","data":{"orderId":"888291686266343424","clientOid":"xp7wd1"}}""")]
    [InlineData("withdraw", "{}")]
    [InlineData("withdraw", "[]")]
    public async Task An_answer_without_a_result_code_leaves_the_outcome_open_and_the_request_is_sent_once(string request, string answer)
    {
        // Every answer Bitget documents carries a code. One without it does not say that the request was
        // carried out, and it does not say that it was turned down.
        var (path, send) = MoneyRequest(request);
        var (client, http) = Create(new FakeHttp().On(path, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(client));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Null(ex.Code);
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("""{"msg":"success","data":[]}""")]
    [InlineData("""{"code":"","msg":"success","data":[]}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task A_lookup_answered_without_a_result_code_does_not_say_that_there_is_nothing(string answer)
    {
        // An empty list under the success code is Bitget's "no such order" and "no such withdrawal". The
        // same list without a code is not.
        var (client, _) = Create(new FakeHttp().On(OrderInfoPath, answer).On(WithdrawalsPath, answer));

        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, null, "cv7sell1"));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(EthUsdt, "1001", "cv7sell1"));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp7wd1", "USDT"));
    }
}
