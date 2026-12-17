using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.CryptoCom;

namespace ExchangePay.Core.Tests;

/// <summary>Selling on the spot market, and the status of a withdrawal.</summary>
public class CryptoComTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string Instruments = "public/get-instruments";
    private const string CreateOrder = "private/create-order";
    private const string OrderDetail = "private/get-order-detail";
    private const string WithdrawalHistory = "private/get-withdrawal-history";
    private const string CreateWithdrawal = "private/create-withdrawal";

    private static SpotSellRequest Sale() => new() { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" };

    private static WithdrawalRequest Payout() => new()
    {
        Asset = "USDT", Chain = "CRONOS", Address = "0xdest", Amount = 150.5m, ClientId = "bpx1abc"
    };

    /// <summary>Answers after which nobody knows what the exchange did: its faults and timeouts, with any body.</summary>
    public static TheoryData<HttpStatusCode, string> ServerFaults()
    {
        var data = new TheoryData<HttpStatusCode, string>();
        foreach (var status in new[]
                 {
                     HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable,
                     HttpStatusCode.GatewayTimeout, HttpStatusCode.RequestTimeout
                 })
        {
            foreach (var body in new[]
                     {
                         "", "<html>bad gateway</html>", "{}", """{"id":1,"code":50001,"message":"ERR_INTERNAL"}""",
                         """{"id":1,"code":40801,"message":"REQUEST_TIMEOUT"}"""
                     })
                data.Add(status, body);
        }
        return data;
    }

    private static (CryptoComClient, FakeHttp) Create(FakeHttp http) =>
        (new CryptoComClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.CryptoCom,
            Credentials = new ExchangeCredentials("key123", Secret)
        }, new FixedTime(Now)), http);

    private static string Ok(string method, string result) =>
        $$"""{"id":1,"method":"{{method}}","code":0,"result":{{result}}}""";

    private static string Error(string method, int code, string message) =>
        $$"""{"id":1,"method":"{{method}}","code":{{code}},"message":"{{message}}"}""";

    private static JsonElement Body(RecordedRequest request)
    {
        using var doc = JsonDocument.Parse(request.Body);
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> Params(RecordedRequest request) =>
        Body(request).GetProperty("params").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

    private static int PageOf(HttpRequestMessage request)
    {
        using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return int.Parse(doc.RootElement.GetProperty("params").GetProperty("page").GetString()!);
    }

    private static SpotMarket Market(string symbol = "BTC_USDT") => new()
    {
        Symbol = symbol,
        Base = symbol.Split('_')[0],
        Quote = symbol.Split('_')[1]
    };

    /// <summary>
    /// Checks the envelope of a private call and its signature, which is computed here from the documented
    /// rule: method, id, key, the parameters sorted by name with nothing in between, nonce.
    /// </summary>
    private static void AssertSigned(RecordedRequest request, string method, string parameterString)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.crypto.com/exchange/v1/" + method, request.Uri.AbsoluteUri);
        var body = Body(request);
        Assert.Equal(method, body.GetProperty("method").GetString());
        Assert.Equal("key123", body.GetProperty("api_key").GetString());
        var id = body.GetProperty("id").GetInt64();
        var nonce = body.GetProperty("nonce").GetInt64();
        Assert.Equal(Now.ToUnixTimeMilliseconds(), nonce);
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret),
            Encoding.UTF8.GetBytes($"{method}{id}key123{parameterString}{nonce}")));
        Assert.Equal(expected, body.GetProperty("sig").GetString());
        // The exchange wants every parameter as text, numbers included.
        Assert.All(body.GetProperty("params").EnumerateObject(), p => Assert.Equal(JsonValueKind.String, p.Value.ValueKind));
    }

    // Crypto.com's pages show no complete answer. The entries carry the documented fields; the first is the
    // perpetual its page uses as the example.
    private const string InstrumentList = """
        {"data":[
          {"symbol":"BTCUSD-PERP","inst_type":"PERPETUAL_SWAP","display_name":"BTCUSD Perpetual","base_ccy":"BTC","quote_ccy":"USD",
           "quote_decimals":2,"quantity_decimals":4,"price_tick_size":"0.5","qty_tick_size":"0.0001","max_leverage":"50",
           "tradable":true,"expiry_timestamp_ms":0,"underlying_symbol":"BTCUSD-INDEX"},
          {"symbol":"BTCUSD-270326","inst_type":"FUTURE","display_name":"BTCUSD Futures","base_ccy":"BTC","quote_ccy":"USD",
           "quote_decimals":2,"quantity_decimals":4,"price_tick_size":"0.5","qty_tick_size":"0.0001","tradable":true},
          {"symbol":"BTC_USDT","inst_type":"CCY_PAIR","display_name":"BTC/USDT","base_ccy":"BTC","quote_ccy":"USDT",
           "quote_decimals":2,"quantity_decimals":5,"price_tick_size":"0.01","qty_tick_size":"0.00001","tradable":true},
          {"symbol":"ETH_USDT","inst_type":"CCY_PAIR","display_name":"ETH/USDT","base_ccy":"ETH","quote_ccy":"USDT",
           "quote_decimals":2,"quantity_decimals":4,"price_tick_size":"0.01","qty_tick_size":"0.0001","tradable":true},
          {"symbol":"DOGE_USDT","inst_type":"CCY_PAIR","display_name":"DOGE/USDT","base_ccy":"DOGE","quote_ccy":"USDT",
           "quote_decimals":5,"quantity_decimals":0,"price_tick_size":"0.00001","qty_tick_size":"1","tradable":false},
          {"symbol":"SOL_USDT","inst_type":"CCY_PAIR","display_name":"SOL/USDT","base_ccy":"SOL","quote_ccy":"USDT",
           "quote_decimals":2,"quantity_decimals":3,"price_tick_size":"0.01","qty_tick_size":"0.001"},
          {"symbol":"XRPUSDT","inst_type":"CCY_PAIR","display_name":"XRP/USDT","base_ccy":"XRP","quote_ccy":"USDT",
           "quote_decimals":4,"quantity_decimals":1,"price_tick_size":"0.0001","qty_tick_size":"0.1","tradable":true},
          {"symbol":"ADA_USDT","display_name":"ADA/USDT","base_ccy":"ADA","quote_ccy":"USDT",
           "quote_decimals":4,"quantity_decimals":1,"price_tick_size":"0.0001","qty_tick_size":"0.1","tradable":true}
        ]}
        """;

    [Fact]
    public async Task Trades_from_the_one_wallet_it_has()
    {
        var (client, http) = Create(new FakeHttp().On("private/user-balance", Ok("private/user-balance",
            """{"data":[{"position_balances":[{"instrument_name":"BTC","quantity":"0.5","max_withdrawal_balance":"0.4"}]}]}""")));

        Assert.True(client.SupportsTrading);
        Assert.False(client.HasSeparateTradingWallet);
        // What can be sold is what can be withdrawn: the same call, the same wallet.
        Assert.Equal(new AssetBalance("BTC", 0.4m), Assert.Single(await client.GetTradingBalancesAsync(null)));
        Assert.Equal("https://api.crypto.com/exchange/v1/private/user-balance", Assert.Single(http.Requests).Uri.AbsoluteUri);

        // Nothing to transfer, and nothing is sent for it.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "x1"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "x1", "BTC"));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Finds_the_spot_pair_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp().On(Instruments, Ok(Instruments, InstrumentList)));
        var market = await client.GetSpotMarketAsync("btc", "usdt");

        Assert.Equal(new SpotMarket
        {
            Symbol = "BTC_USDT", Base = "BTC", Quote = "USDT", Enabled = true,
            // One documented value serves as smallest quantity and as step. No smallest value is published.
            MinAmount = 0.00001m, AmountStep = 0.00001m, AmountDecimals = 5, MinValue = null
        }, market);
        // Public: a plain GET without key or signature.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://api.crypto.com/exchange/v1/public/get-instruments", req.Uri.AbsoluteUri);
        Assert.Equal("", req.Body);
    }

    [Theory]
    // Not listed.
    [InlineData("LTC", "USDT")]
    // Listed the other way round only.
    [InlineData("USDT", "BTC")]
    // Only a perpetual and a future trade these two assets; neither is a spot pair.
    [InlineData("BTC", "USD")]
    // Listed and switched off, and listed without saying that it trades.
    [InlineData("DOGE", "USDT")]
    [InlineData("SOL", "USDT")]
    // Not named after its two assets, and not saying what kind of instrument it is.
    [InlineData("XRP", "USDT")]
    [InlineData("ADA", "USDT")]
    public async Task A_missing_or_closed_pair_is_none(string baseAsset, string quoteAsset)
    {
        var (client, _) = Create(new FakeHttp().On(Instruments, Ok(Instruments, InstrumentList)));
        Assert.Null(await client.GetSpotMarketAsync(baseAsset, quoteAsset));
    }

    [Fact]
    public async Task A_list_that_goes_on_is_read_on()
    {
        var (client, http) = Create(new FakeHttp()
            .On("public/get-instruments?cursor=", Ok(Instruments, InstrumentList))
            .On(Instruments, Ok(Instruments, """{"data":[{"symbol":"LTC_USDT","inst_type":"CCY_PAIR","base_ccy":"LTC","quote_ccy":"USDT","quantity_decimals":3,"qty_tick_size":"0.001","tradable":true}],"next_cursor":"p2/a b"}""")));

        Assert.Equal("ETH_USDT", (await client.GetSpotMarketAsync("ETH", "USDT"))?.Symbol);
        Assert.Equal(
            ["https://api.crypto.com/exchange/v1/public/get-instruments", "https://api.crypto.com/exchange/v1/public/get-instruments?cursor=p2%2Fa%20b"],
            http.Requests.Select(r => r.Uri.AbsoluteUri));

        // A pair on the first part of the list needs no second request.
        http.Requests.Clear();
        Assert.Equal("LTC_USDT", (await client.GetSpotMarketAsync("LTC", "USDT"))?.Symbol);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_cursor_that_does_not_move_on_ends_the_reading()
    {
        // Every answer names the same cursor: the second one is the last.
        var (client, http) = Create(new FakeHttp().On(Instruments, Ok(Instruments, """{"data":[],"next_cursor":"same"}""")));
        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_refused_instrument_list_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(Instruments, Error(Instruments, 50001, "ERR_INTERNAL"), HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Equal("50001", ex.Code);
    }

    [Fact]
    public async Task Sells_at_market_under_the_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, Ok(CreateOrder, """{"order_id":"6498090546073120100","client_oid":"bpx7c1"}""")));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" });

        // The answer only says that the request arrived.
        Assert.Equal(new SpotOrderResult { OrderId = "6498090546073120100", State = SpotOrderState.Pending }, result);
        var req = Assert.Single(http.Requests);
        AssertSigned(req, CreateOrder, "client_oidbpx7c1instrument_nameBTC_USDTquantity0.05sideSELLspot_marginSPOTtypeMARKET");
        var parameters = Params(req);
        Assert.Equal(["client_oid", "instrument_name", "quantity", "side", "spot_margin", "type"], parameters.Keys.Order());
        Assert.Equal("BTC_USDT", parameters["instrument_name"].GetString());
        Assert.Equal("SELL", parameters["side"].GetString());
        Assert.Equal("MARKET", parameters["type"].GetString());
        // In the asset that is sold.
        Assert.Equal("0.05", parameters["quantity"].GetString());
        Assert.Equal("bpx7c1", parameters["client_oid"].GetString());
        // Never a margin order.
        Assert.Equal("SPOT", parameters["spot_margin"].GetString());
    }

    [Fact]
    public async Task An_order_id_sent_as_a_number_is_read_too()
    {
        var (client, _) = Create(new FakeHttp().On(CreateOrder, Ok(CreateOrder, """{"order_id":6498090546073120100,"client_oid":"bpx7c1"}""")));
        var result = await client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" });
        Assert.Equal("6498090546073120100", result.OrderId);
    }

    [Theory]
    [InlineData("0.123456789012", "0.123456789012")]
    [InlineData("1250", "1250")]
    // Zeros at the end that change nothing are not part of the amount.
    [InlineData("0.10", "0.1")]
    [InlineData("1250.000000", "1250")]
    public async Task The_amount_of_a_sale_is_sent_as_given(string amount, string sent)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, Ok(CreateOrder, """{"order_id":"1","client_oid":"bpx7c2"}""")));
        await client.SellMarketAsync(new SpotSellRequest
        {
            Market = Market(), Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), ClientId = "bpx7c2"
        });
        Assert.Equal(sent, Params(http.Requests[0])["quantity"].GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task An_amount_that_is_not_positive_is_not_sold(int amount)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, Ok(CreateOrder, """{"order_id":"1"}""")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = amount, ClientId = "bpx7c3" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    // Codes of Crypto.com's list, with the HTTP status it gives for each.
    [InlineData(HttpStatusCode.BadRequest, 208, "INSTRUMENT_NOT_TRADABLE")]
    [InlineData(HttpStatusCode.BadRequest, 209, "INVALID_INSTRUMENT")]
    [InlineData(HttpStatusCode.BadRequest, 213, "INVALID_ORDERQTY")]
    [InlineData(HttpStatusCode.BadRequest, 224, "REJ_BY_MATCHING_ENGINE")]
    [InlineData(HttpStatusCode.BadRequest, 40102, "INVALID_NONCE")]
    // Refusals the list gives with a server error status: the code decides, not the status.
    [InlineData(HttpStatusCode.InternalServerError, 306, "INSUFFICIENT_AVAILABLE_BALANCE")]
    [InlineData(HttpStatusCode.InternalServerError, 415, "BELOW_MIN_ORDER_SIZE")]
    [InlineData(HttpStatusCode.InternalServerError, 314, "EXCEEDS_MAX_ORDER_SIZE")]
    [InlineData(HttpStatusCode.BadRequest, 314, "EXCEEDS_MAX_ORDER_SIZE")]
    // The same, should the exchange send the code with a plain 200.
    [InlineData(HttpStatusCode.OK, 306, "INSUFFICIENT_AVAILABLE_BALANCE")]
    [InlineData(HttpStatusCode.OK, 415, "BELOW_MIN_ORDER_SIZE")]
    public async Task A_refused_sale_is_a_refusal(HttpStatusCode status, int code, string message)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, Error(CreateOrder, code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.DoesNotContain(Secret, ex.Message);
        // Asked once; nothing is tried again.
        Assert.Single(http.Requests);
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_server_fault_on_a_sale_leaves_the_outcome_open(HttpStatusCode status, string body)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, body, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    // "Internal error" is listed with HTTP 400. It does not say that the order was not taken.
    [InlineData(HttpStatusCode.BadRequest, 50001, "ERR_INTERNAL")]
    [InlineData(HttpStatusCode.OK, 50001, "ERR_INTERNAL")]
    [InlineData(HttpStatusCode.OK, 40801, "REQUEST_TIMEOUT")]
    // Server error statuses with codes that are not plain refusals stay open.
    [InlineData(HttpStatusCode.InternalServerError, 43003, "FILL_OR_KILL")]
    [InlineData(HttpStatusCode.InternalServerError, 211, "INVALID_CURRENCY")]
    [InlineData(HttpStatusCode.InternalServerError, 99999, "SOMETHING_NEW")]
    public async Task An_answer_that_does_not_say_what_happened_to_a_sale_leaves_the_outcome_open(HttpStatusCode status, int code, string message)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, Error(CreateOrder, code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_dropped_connection_on_a_sale_is_no_refusal_and_nothing_is_sent_again()
    {
        var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("connection reset")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.SellMarketAsync(Sale()));

        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    // Duplicate client order id, duplicate order id, duplicate request.
    [InlineData(HttpStatusCode.BadRequest, 204, "DUPLICATE_CLORDID")]
    [InlineData(HttpStatusCode.InternalServerError, 205, "DUPLICATE_ORDERID")]
    [InlineData(HttpStatusCode.BadRequest, 40006, "DUPLICATE_REQUEST")]
    public async Task A_sale_refused_as_made_before_is_answered_with_the_first_order(HttpStatusCode status, int code, string message)
    {
        var (client, http) = Create(new FakeHttp()
            .On(CreateOrder, Error(CreateOrder, code, message), status)
            .On(OrderDetail, Ok(OrderDetail, Order("FILLED", "0.05"))));
        var result = await client.SellMarketAsync(Sale());

        Assert.Equal("6498090546073120100", result.OrderId);
        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal(0.05m, result.Sold);
        // One order request, then one lookup by the client id. No second order.
        Assert.Equal(2, http.Requests.Count);
        Assert.Single(http.Requests, r => r.Uri.AbsoluteUri.EndsWith(CreateOrder, StringComparison.Ordinal));
        Assert.Equal(["client_oid"], Params(http.Requests[1]).Keys);
        Assert.Equal("bpx7c1", Params(http.Requests[1])["client_oid"].GetString());
    }

    public static TheoryData<string, HttpStatusCode> LookupsThatFindNoFirstOrder() => new()
    {
        // Not known, a fault, a key that may not read, another order, an order on another market, a purchase.
        { Error(OrderDetail, 40401, "NOT_FOUND"), HttpStatusCode.OK },
        { Error(OrderDetail, 50001, "ERR_INTERNAL"), HttpStatusCode.InternalServerError },
        { Error(OrderDetail, 40101, "UNAUTHORIZED"), HttpStatusCode.Unauthorized },
        { Ok(OrderDetail, Order("FILLED", "0.05", clientOid: "another")), HttpStatusCode.OK },
        { Ok(OrderDetail, Order("FILLED", "0.05").Replace("BTC_USDT", "ETH_USDT")), HttpStatusCode.OK },
        { Ok(OrderDetail, Order("FILLED", "0.05").Replace("\"SELL\"", "\"BUY\"")), HttpStatusCode.OK },
        { "", HttpStatusCode.OK }
    };

    [Theory]
    [MemberData(nameof(LookupsThatFindNoFirstOrder))]
    public async Task A_sale_refused_as_made_before_stays_open_when_the_first_order_cannot_be_read(string lookupAnswer, HttpStatusCode lookupStatus)
    {
        var (client, http) = Create(new FakeHttp()
            .On(CreateOrder, Error(CreateOrder, 204, "DUPLICATE_CLORDID"), HttpStatusCode.BadRequest)
            .On(OrderDetail, lookupAnswer, lookupStatus));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal("204", ex.Code);
        Assert.Contains("Do not send it again", ex.ExchangeMessage);
        Assert.Single(http.Requests, r => r.Uri.AbsoluteUri.EndsWith(CreateOrder, StringComparison.Ordinal));
    }

    [Theory]
    // A key without "Enable Trading", and a request from an address that is not on the key's list.
    [InlineData(40101, "UNAUTHORIZED")]
    [InlineData(40103, "IP_ILLEGAL")]
    public async Task A_key_that_may_not_trade_is_an_authentication_error(int code, string message)
    {
        var (client, _) = Create(new FakeHttp().On(CreateOrder, Error(CreateOrder, code, message), HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" }));
        Assert.True(ex.IsAuthenticationError);
        Assert.Equal(code.ToString(), ex.Code);
    }

    [Fact]
    public async Task Too_many_requests_is_a_rate_limit()
    {
        var (client, _) = Create(new FakeHttp().On(CreateOrder, Error(CreateOrder, 42901, "TOO_MANY_REQUESTS"), HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.SellMarketAsync(new SpotSellRequest { Market = Market(), Amount = 0.05m, ClientId = "bpx7c1" }));
        Assert.True(ex.IsRateLimited);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>ok</html>")]
    [InlineData("   ")]
    // Readable, but without the order's id.
    [InlineData("""{"id":1,"method":"private/create-order","code":0,"result":{"client_oid":"bpx7c1"}}""")]
    [InlineData("""{"id":1,"method":"private/create-order","code":0,"result":{"order_id":"","client_oid":"bpx7c1"}}""")]
    [InlineData("""{"id":1,"method":"private/create-order","code":0,"result":null}""")]
    [InlineData("""{"id":1,"method":"private/create-order","code":0}""")]
    [InlineData("""{"id":1,"method":"private/create-order"}""")]
    [InlineData("[]")]
    // The answer to another request.
    [InlineData("""{"id":1,"method":"private/create-order","code":0,"result":{"order_id":"77","client_oid":"another"}}""")]
    public async Task A_sale_whose_answer_cannot_be_read_is_not_sent_again(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(CreateOrder, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale()));

        // The order may exist: the error is no refusal and tells the caller to look it up.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Look the order up by its client id", ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    // The documented fields of an order. Crypto.com's pages show no complete answer.
    private static string Order(string status, string? filled, string value = "3050.25", string fee = "3.05025",
        string orderId = "6498090546073120100", string clientOid = "bpx7c1") =>
        $$"""
        {"account_id":"52e7c00f-1324-5a6z-bfgt-de445bde21a5","order_id":"{{orderId}}","client_oid":"{{clientOid}}","order_type":"MARKET",
         "time_in_force":"GOOD_TILL_CANCEL","side":"SELL","exec_inst":[],"quantity":"0.05","order_value":"3050.25","maker_fee_rate":"0.0025",
         "taker_fee_rate":"0.005","avg_price":"61005","cumulative_value":"{{value}}","cumulative_fee":"{{fee}}","status":"{{status}}",
         {{(filled is null ? "" : $"\"cumulative_quantity\":\"{filled}\",")}}
         "update_user_id":"fd797356-55db-48c2-a44d-157aabf702e8","order_date":"2026-12-12","instrument_name":"BTC_USDT",
         "fee_instrument_name":"USDT","reason":"","create_time":1797076800000,"create_time_ns":"1797076800000000000","update_time":1797076800123}
        """;

    [Fact]
    public async Task An_order_is_read_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, Order("FILLED", "0.05"))));
        var result = await client.GetOrderAsync(Market(), " 6498090546073120100 ", "bpx7c1");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "6498090546073120100", State = SpotOrderState.Done, Sold = 0.05m, Received = 3050.25m,
            Fee = 3.05025m, FeeAsset = "USDT", RawStatus = "FILLED"
        }, result);
        var req = Assert.Single(http.Requests);
        // The id is given, so the client id is not part of the lookup.
        AssertSigned(req, OrderDetail, "order_id6498090546073120100");
        Assert.Equal(["order_id"], Params(req).Keys);
    }

    [Fact]
    public async Task An_order_is_read_by_its_client_id()
    {
        var (client, http) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, Order("ACTIVE", "0.01", value: "610.05", fee: "-0.61005"))));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "6498090546073120100", State = SpotOrderState.Pending, Sold = 0.01m, Received = 610.05m,
            // A fee reported as a deduction is the same fee.
            Fee = 0.61005m, FeeAsset = "USDT", RawStatus = "ACTIVE"
        }, result);
        var req = Assert.Single(http.Requests);
        AssertSigned(req, OrderDetail, "client_oidbpx7c1");
        Assert.Equal(["client_oid"], Params(req).Keys);
    }

    [Theory]
    // Waiting for the matching engine, accepted, on the book.
    [InlineData("PENDING", "0", SpotOrderState.Pending)]
    [InlineData("NEW", "0", SpotOrderState.Pending)]
    [InlineData("ACTIVE", "0.02", SpotOrderState.Pending)]
    // Sold in full.
    [InlineData("FILLED", "0.05", SpotOrderState.Done)]
    // Partly filled, then ended: done, with less sold than asked.
    [InlineData("CANCELED", "0.02", SpotOrderState.Done)]
    [InlineData("EXPIRED", "0.02", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("CANCELED", "0", SpotOrderState.Failed)]
    [InlineData("EXPIRED", "0", SpotOrderState.Failed)]
    // Refused by the matching engine after the request was accepted.
    [InlineData("REJECTED", "0", SpotOrderState.Failed)]
    [InlineData("REJECTED", null, SpotOrderState.Failed)]
    // Ended, but the answer does not say that nothing was sold.
    [InlineData("CANCELED", null, SpotOrderState.Pending)]
    // A status nobody documents, a contradiction, and another spelling.
    [InlineData("SOMETHING_NEW", "0.05", SpotOrderState.Pending)]
    [InlineData("FILLED", "0", SpotOrderState.Pending)]
    [InlineData("canceled", "0", SpotOrderState.Failed)]
    [InlineData("CANCELLED", "0.02", SpotOrderState.Done)]
    public async Task Every_order_status_has_its_state(string status, string? filled, SpotOrderState expected)
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, Order(status, filled))));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(expected, result?.State);
        Assert.Equal(filled is null ? 0m : decimal.Parse(filled, System.Globalization.CultureInfo.InvariantCulture), result?.Sold);
        Assert.Equal(status, result?.RawStatus);
    }

    [Fact]
    public async Task An_order_wrapped_the_older_way_is_read_too()
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, $$"""{"trade_list":[],"order_info":{{Order("FILLED", "0.05")}}}""")));
        var result = await client.GetOrderAsync(Market(), "6498090546073120100", "bpx7c1");
        Assert.Equal(SpotOrderState.Done, result?.State);
        Assert.Equal(0.05m, result?.Sold);
    }

    public static TheoryData<HttpStatusCode, string> AnswersThatMayMeanNoSuchOrder() => new()
    {
        // The two codes of Crypto.com's list that fit an order it does not know, with a plain 200 and with an error status.
        { HttpStatusCode.OK, """{"id":1,"method":"private/get-order-detail","code":40401,"message":"NOT_FOUND"}""" },
        { HttpStatusCode.NotFound, """{"id":1,"method":"private/get-order-detail","code":40401,"message":"NOT_FOUND"}""" },
        { HttpStatusCode.InternalServerError, """{"id":1,"method":"private/get-order-detail","code":212,"message":"INVALID_ORDERID"}""" },
        // An answer without an order in it.
        { HttpStatusCode.OK, """{"id":1,"method":"private/get-order-detail","code":0,"result":{}}""" },
        { HttpStatusCode.OK, """{"id":1,"method":"private/get-order-detail","code":0,"result":null}""" },
        { HttpStatusCode.OK, """{"id":1,"method":"private/get-order-detail","code":0,"result":[]}""" },
        { HttpStatusCode.OK, """{"id":1,"method":"private/get-order-detail","code":0}""" }
    };

    [Theory]
    [MemberData(nameof(AnswersThatMayMeanNoSuchOrder))]
    public async Task By_client_id_no_answer_proves_that_there_is_no_order(HttpStatusCode status, string answer)
    {
        // Crypto.com does not say how it answers for an order it does not know. A null would let the
        // caller sell again, so none of these answers is one.
        var (client, http) = Create(new FakeHttp().On(OrderDetail, answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("no proof", ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Theory]
    [MemberData(nameof(AnswersThatMayMeanNoSuchOrder))]
    public async Task An_order_asked_for_by_its_own_id_is_never_missing(HttpStatusCode status, string answer)
    {
        // The id came from Crypto.com, and its answer to a sale only says that the request arrived.
        var (client, _) = Create(new FakeHttp().On(OrderDetail, answer, status));
        var result = await client.GetOrderAsync(Market(), "6498090546073120100", "bpx7c1");

        Assert.Equal(new SpotOrderResult
        {
            OrderId = "6498090546073120100", State = SpotOrderState.Pending, RawStatus = "not listed"
        }, result);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 50001, "ERR_INTERNAL")]
    [InlineData(HttpStatusCode.Unauthorized, 40101, "UNAUTHORIZED")]
    [InlineData(HttpStatusCode.TooManyRequests, 42901, "TOO_MANY_REQUESTS")]
    [InlineData(HttpStatusCode.BadRequest, 40004, "MISSING_OR_INVALID_ARGUMENT")]
    public async Task A_failed_lookup_is_not_an_unknown_order(HttpStatusCode status, int code, string message)
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Error(OrderDetail, code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), null, "bpx7c1"));
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Equal(status, ex.HttpStatus);
        // By its own id the order is not called missing either.
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), "6498090546073120100", "bpx7c1"));
        Assert.Equal(code.ToString(), ex.Code);
    }

    [Theory]
    // Another order than the one asked for, by either id, and an order without an id.
    [InlineData("6498090546073120100", """{"order_id":"77","client_oid":"bpx7c1","status":"FILLED","cumulative_quantity":"1"}""")]
    [InlineData(null, """{"order_id":"6498090546073120100","client_oid":"another","status":"FILLED","cumulative_quantity":"1"}""")]
    [InlineData(null, """{"client_oid":"bpx7c1","status":"FILLED","cumulative_quantity":"1"}""")]
    // Asked for by client id, and the answer does not show one.
    [InlineData(null, """{"order_id":"6498090546073120100","status":"FILLED","cumulative_quantity":"1"}""")]
    // The id is right, but the order carries the client id of another request.
    [InlineData("6498090546073120100", """{"order_id":"6498090546073120100","client_oid":"another","status":"FILLED","cumulative_quantity":"1"}""")]
    // The same client id on another market, and on a purchase.
    [InlineData(null, """{"order_id":"6498090546073120100","client_oid":"bpx7c1","instrument_name":"ETH_USDT","side":"SELL","status":"FILLED","cumulative_quantity":"1"}""")]
    [InlineData(null, """{"order_id":"6498090546073120100","client_oid":"bpx7c1","instrument_name":"BTC_USDT","side":"BUY","status":"FILLED","cumulative_quantity":"1"}""")]
    // Figures that are no numbers.
    [InlineData(null, """{"order_id":"6498090546073120100","client_oid":"bpx7c1","status":"FILLED","cumulative_quantity":"a lot"}""")]
    [InlineData(null, """{"order_id":"6498090546073120100","client_oid":"bpx7c1","status":"FILLED","cumulative_quantity":"1","cumulative_value":"1e999"}""")]
    public async Task An_answer_about_another_order_leaves_the_outcome_open(string? orderId, string order)
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, order)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market(), orderId, "bpx7c1"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task By_its_own_id_an_order_without_a_client_id_in_the_answer_is_read()
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail,
            """{"order_id":"6498090546073120100","status":"FILLED","cumulative_quantity":"1","cumulative_value":"61005"}""")));
        var result = await client.GetOrderAsync(Market(), "6498090546073120100", "bpx7c1");
        Assert.Equal(SpotOrderState.Done, result?.State);
    }

    [Theory]
    // Sold, but the answer does not say for how much: the sale is not handed on as finished.
    [InlineData("FILLED", "0")]
    [InlineData("FILLED", "")]
    [InlineData("CANCELED", "0")]
    [InlineData("EXPIRED", "")]
    [InlineData("REJECTED", "0")]
    public async Task An_ended_sale_without_proceeds_is_not_done(string status, string value)
    {
        var (client, _) = Create(new FakeHttp().On(OrderDetail, Ok(OrderDetail, Order(status, "0.05", value: value))));
        var result = await client.GetOrderAsync(Market(), null, "bpx7c1");

        Assert.Equal(SpotOrderState.Pending, result?.State);
        Assert.Equal(0.05m, result?.Sold);
        Assert.Equal(0m, result?.Received);
        Assert.Equal(status, result?.RawStatus);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"instruments":[]}""")]
    [InlineData("null")]
    public async Task An_answer_without_the_instrument_list_is_not_read_as_no_such_pair(string result)
    {
        var (client, _) = Create(new FakeHttp().On(Instruments, Ok(Instruments, result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Contains("no list of instruments", ex.ExchangeMessage);
    }

    [Fact]
    public async Task No_largest_order_is_published()
    {
        var (client, _) = Create(new FakeHttp().On(Instruments, Ok(Instruments, InstrumentList)));
        var market = await client.GetSpotMarketAsync("ETH", "USDT");
        Assert.Null(market?.MaxAmount);
        Assert.Null(market?.MaxValue);
    }

    // The documented fields of a withdrawal.
    private static string Withdrawal(string id, string status, string clientWid = "", string? txid = "0x9f2d5a7c") =>
        $$"""
        {"currency":"USDT","client_wid":"{{clientWid}}","fee":"1.0","create_time":1607063412000,"id":"{{id}}","update_time":1607063460000,
         "amount":"150.5","address":"0xdest","status":"{{status}}","txid":{{(txid is null ? "\"\"" : $"\"{txid}\"")}},"network_id":"CRONOS"}
        """;

    private static string WithdrawalList(params string[] withdrawals) =>
        $$"""{"withdrawal_list":[{{string.Join(",", withdrawals)}}]}""";

    [Fact]
    public async Task A_withdrawal_is_looked_up_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(
            Withdrawal("2221", "1", "bpx1other", txid: null),
            Withdrawal("2220", "5", "bpx1abc")))));
        var status = await client.GetWithdrawalAsync("2220", "bpx1abc", "usdt");

        Assert.Equal(new WithdrawalStatus
        {
            WithdrawalId = "2220", State = WithdrawalState.Completed, TxId = "0x9f2d5a7c", Fee = 1.0m, Amount = 150.5m, RawStatus = "5",
            Asset = "USDT", Address = "0xdest", ClientId = "bpx1abc"
        }, status);
        var req = Assert.Single(http.Requests);
        AssertSigned(req, WithdrawalHistory, "currencyUSDTpage0page_size200");
        // No time range: the exchange's own applies, and a withdrawal made a moment ago cannot fall outside it.
        Assert.Equal(["currency", "page", "page_size"], Params(req).Keys.Order());
    }

    [Fact]
    public async Task Without_an_id_a_withdrawal_is_looked_up_by_the_client_id_of_its_request()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(
            Withdrawal("2221", "5", "bpx1other"),
            Withdrawal("2220", "0", "bpx1abc", txid: null)))));
        var status = await client.GetWithdrawalAsync(null, "bpx1abc", "USDT");

        Assert.Equal("2220", status?.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status?.State);
        Assert.Null(status?.TxId);
    }

    [Fact]
    public async Task The_id_decides_when_both_are_given()
    {
        // The client id of another withdrawal does not make it the one asked for.
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2221", "5", "bpx1abc")))));
        var status = await client.GetWithdrawalAsync("2220", "bpx1abc", "USDT");
        Assert.Equal("2220", status?.WithdrawalId);
        Assert.Equal("not listed", status?.RawStatus);
    }

    [Theory]
    [InlineData("0", WithdrawalState.Pending)]   // pending
    [InlineData("1", WithdrawalState.Pending)]   // processing
    [InlineData("2", WithdrawalState.Failed)]    // rejected
    [InlineData("3", WithdrawalState.Pending)]   // payment in progress
    [InlineData("4", WithdrawalState.Failed)]    // payment failed
    [InlineData("5", WithdrawalState.Completed)] // completed
    [InlineData("6", WithdrawalState.Failed)]    // cancelled
    // Codes nobody documents.
    [InlineData("7", WithdrawalState.Unknown)]
    [InlineData("COMPLETED", WithdrawalState.Unknown)]
    public async Task Every_withdrawal_status_has_its_state(string status, WithdrawalState expected)
    {
        Assert.Equal(expected, CryptoComClient.MapWithdrawalStatus(status));

        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2220", status)))));
        var result = await client.GetWithdrawalAsync("2220", "bpx1abc", "USDT");
        Assert.Equal(expected, result?.State);
        Assert.Equal(status, result?.RawStatus);
    }

    [Fact]
    public async Task A_status_sent_as_a_number_and_a_bitcoin_transaction_id_are_read()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, """
            {"withdrawal_list":[{"currency":"BTC","client_wid":"bpx1abc","fee":0.0005,"id":2230,"amount":0.5,"address":"bc1qdest","status":5,
             "txid":"f0ae4202b76eb999c301eccdde44dc639bee42d1fdd5974105286ca3393f6065/2"}]}
            """)));
        var status = await client.GetWithdrawalAsync(null, "bpx1abc", "BTC");

        Assert.Equal(new WithdrawalStatus
        {
            WithdrawalId = "2230", State = WithdrawalState.Completed,
            // Without the output number Crypto.com appends.
            TxId = "f0ae4202b76eb999c301eccdde44dc639bee42d1fdd5974105286ca3393f6065",
            Fee = 0.0005m, Amount = 0.5m, RawStatus = "5",
            Asset = "BTC", Address = "bc1qdest", ClientId = "bpx1abc"
        }, status);
    }

    [Theory]
    // Another withdrawal, one made without a client id (empty, null or not named at all), and none.
    [InlineData("""{"id":"2221","currency":"USDT","client_wid":"bpx1other","status":"5","amount":"1"}""")]
    [InlineData("""{"id":"2221","currency":"USDT","client_wid":"","status":"5","amount":"1"}""")]
    [InlineData("""{"id":"2221","currency":"USDT","client_wid":null,"status":"5","amount":"1"}""")]
    [InlineData("""{"id":"2221","currency":"USDT","status":"5","amount":"1"}""")]
    [InlineData("")]
    public async Task By_client_id_a_withdrawal_the_history_does_not_list_was_never_accepted(string entry)
    {
        var (client, http) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(entry))));

        Assert.Null(await client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        // The list was shorter than a page: it was read to its end.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_withdrawal_asked_for_by_its_own_id_is_never_missing()
    {
        // Crypto.com gave the id itself, so a history without it is a history that lags.
        var (client, http) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2221", "5", "bpx1other")))));
        var status = await client.GetWithdrawalAsync("2220", "bpx1abc", "USDT");

        Assert.Equal(new WithdrawalStatus { WithdrawalId = "2220", State = WithdrawalState.Unknown, RawStatus = "not listed" }, status);
        Assert.Single(http.Requests);
    }

    [Fact]
    public void A_signed_request_can_be_taken_for_a_minute()
    {
        // Only after this time does a history without the withdrawal prove that there is none.
        Assert.Equal(TimeSpan.FromSeconds(60), CryptoComClient.RequestLifetime);
    }

    [Fact]
    public async Task Two_withdrawals_under_one_client_id_leave_the_outcome_open()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(
            Withdrawal("2221", "0", "bpx1abc"),
            Withdrawal("2219", "5", "bpx1other"),
            Withdrawal("2220", "5", "bpx1abc")))));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("more than one withdrawal", ex.ExchangeMessage);
    }

    [Fact]
    public async Task The_same_withdrawal_listed_twice_is_one_withdrawal()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(
            Withdrawal("2220", "5", "bpx1abc"), Withdrawal("2220", "5", "bpx1abc")))));
        Assert.Equal("2220", (await client.GetWithdrawalAsync(null, "bpx1abc", "USDT"))?.WithdrawalId);
    }

    [Theory]
    // Entries that cannot be read may be the withdrawal asked for.
    [InlineData("\"2220\"")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"client_wid":"bpx1abc","currency":"USDT","status":"5"}""")]
    [InlineData("""{"id":"","client_wid":"bpx1abc","currency":"USDT","status":"5"}""")]
    public async Task A_history_entry_that_cannot_be_read_is_no_proof_that_the_withdrawal_is_missing(string entry)
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2222", "5", "bpx1other"), entry))));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        // By its own id the withdrawal is "not listed", which is no "no" either.
        var status = await client.GetWithdrawalAsync("2220", "bpx1abc", "USDT");
        Assert.Equal(WithdrawalState.Unknown, status?.State);
        Assert.Equal("not listed", status?.RawStatus);
    }

    [Fact]
    public async Task By_its_id_a_withdrawal_is_found_behind_an_entry_that_cannot_be_read()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList("null", Withdrawal("2220", "5", "bpx1abc")))));
        Assert.Equal(WithdrawalState.Completed, (await client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"))?.State);
    }

    [Theory]
    // The withdrawal asked for, in another asset or with figures that are no numbers.
    [InlineData("""{"id":"2220","client_wid":"bpx1abc","currency":"BTC","status":"5","amount":"1"}""")]
    [InlineData("""{"id":"2220","client_wid":"bpx1abc","currency":"USDT","status":"5","amount":"much"}""")]
    [InlineData("""{"id":"2220","client_wid":"bpx1abc","currency":"USDT","status":"5","fee":"1e999"}""")]
    public async Task A_withdrawal_that_cannot_be_read_leaves_the_outcome_open(string entry)
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2222", "5", "bpx1other"), entry))));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task By_its_id_a_withdrawal_with_another_client_id_is_not_the_one_asked_for()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2220", "5", "bpx1other")))));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);

        // Without a client id to compare, the id alone decides.
        Assert.Equal("2220", (await client.GetWithdrawalAsync("2220", "", "USDT"))?.WithdrawalId);
    }

    [Fact]
    public async Task The_history_is_read_on_until_the_withdrawal_turns_up()
    {
        var first = Enumerable.Range(0, CryptoComClient.PageSize).Select(i => Withdrawal((5000 - i).ToString(), "5")).ToArray();
        var (client, http) = Create(new FakeHttp().On(r =>
            !r.RequestUri!.AbsoluteUri.EndsWith(WithdrawalHistory, StringComparison.Ordinal) ? null
            : Ok(WithdrawalHistory, PageOf(r) == 0 ? WithdrawalList(first) : WithdrawalList(Withdrawal("2220", "3", "bpx1abc")))));

        var status = await client.GetWithdrawalAsync(null, "bpx1abc", "USDT");
        Assert.Equal("2220", status?.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status?.State);
        Assert.Equal(["0", "1"], http.Requests.Select(r => Params(r)["page"].GetString()));
    }

    [Fact]
    public async Task A_history_too_long_to_read_through_does_not_say_that_the_withdrawal_is_missing()
    {
        var full = Ok(WithdrawalHistory, WithdrawalList(Enumerable.Range(0, CryptoComClient.PageSize).Select(i => Withdrawal((5000 - i).ToString(), "5")).ToArray()));
        var (client, http) = Create(new FakeHttp().On(WithdrawalHistory, full));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"));
        Assert.Contains("cannot be told", ex.ExchangeMessage);
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(CryptoComClient.MaxWithdrawalPages, http.Requests.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"withdrawal_list":null}""")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"withdrawal_list":{}}""")]
    [InlineData("null")]
    public async Task An_answer_without_the_list_is_not_read_as_no_withdrawal(string result)
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Ok(WithdrawalHistory, result)));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "bpx1abc", "USDT"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task A_failed_withdrawal_lookup_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On(WithdrawalHistory, Error(WithdrawalHistory, 40101, "UNAUTHORIZED"), HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("2220", "bpx1abc", "USDT"));
        Assert.True(ex.IsAuthenticationError);
    }

    [Fact]
    public async Task A_withdrawal_is_sent_once_and_answered_with_its_id()
    {
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, Ok(CreateWithdrawal,
            """{"id":2220,"amount":150.5,"fee":1,"currency":"USDT","address":"0xdest","client_wid":"bpx1abc","create_time":1607063412000}""")));
        var result = await client.WithdrawAsync(Payout());

        Assert.Equal(new WithdrawalResult("2220"), result);
        AssertSigned(Assert.Single(http.Requests), CreateWithdrawal, "address0xdestamount150.5client_widbpx1abccurrencyUSDTnetwork_idCRONOS");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_withdrawal_without_a_client_id_is_not_sent(string clientId)
    {
        // Without one, a withdrawal whose answer is lost could never be found again.
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, Ok(CreateWithdrawal, """{"id":2220}""")));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.WithdrawAsync(Payout() with { ClientId = clientId }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_server_fault_on_a_withdrawal_leaves_the_outcome_open(HttpStatusCode status, string body)
    {
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, body, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html>ok</html>")]
    // Readable, but without the withdrawal's id.
    [InlineData("""{"id":1,"method":"private/create-withdrawal","code":0,"result":{"client_wid":"bpx1abc","currency":"USDT"}}""")]
    [InlineData("""{"id":1,"method":"private/create-withdrawal","code":0,"result":{"id":"","client_wid":"bpx1abc"}}""")]
    [InlineData("""{"id":1,"method":"private/create-withdrawal","code":0,"result":null}""")]
    [InlineData("""{"id":1,"method":"private/create-withdrawal","code":0}""")]
    [InlineData("""{"id":1,"method":"private/create-withdrawal"}""")]
    [InlineData("[]")]
    // The answer to another request.
    [InlineData("""{"id":1,"method":"private/create-withdrawal","code":0,"result":{"id":2219,"client_wid":"another"}}""")]
    public async Task A_withdrawal_whose_answer_does_not_say_what_happened_is_not_sent_again(string answer)
    {
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, answer));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("do not send it again", ex.ExchangeMessage);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 40004, "MISSING_OR_INVALID_ARGUMENT")]
    [InlineData(HttpStatusCode.BadRequest, 40102, "INVALID_NONCE")]
    [InlineData(HttpStatusCode.Unauthorized, 40101, "UNAUTHORIZED")]
    [InlineData(HttpStatusCode.Unauthorized, 40103, "IP_ILLEGAL")]
    [InlineData(HttpStatusCode.TooManyRequests, 42901, "TOO_MANY_REQUESTS")]
    // Not enough balance comes with a server error status in Crypto.com's list; the code decides.
    [InlineData(HttpStatusCode.InternalServerError, 306, "INSUFFICIENT_AVAILABLE_BALANCE")]
    [InlineData(HttpStatusCode.OK, 306, "INSUFFICIENT_AVAILABLE_BALANCE")]
    public async Task A_refused_withdrawal_is_a_refusal(HttpStatusCode status, int code, string message)
    {
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, Error(CreateWithdrawal, code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(code.ToString(), ex.Code);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 50001, "ERR_INTERNAL")]
    [InlineData(HttpStatusCode.OK, 50001, "ERR_INTERNAL")]
    [InlineData(HttpStatusCode.OK, 40801, "REQUEST_TIMEOUT")]
    [InlineData(HttpStatusCode.InternalServerError, 211, "INVALID_CURRENCY")]
    public async Task An_answer_that_does_not_say_what_happened_to_a_withdrawal_leaves_the_outcome_open(HttpStatusCode status, int code, string message)
    {
        var (client, http) = Create(new FakeHttp().On(CreateWithdrawal, Error(CreateWithdrawal, code, message), status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(code.ToString(), ex.Code);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_dropped_connection_on_a_withdrawal_is_no_refusal_and_nothing_is_sent_again()
    {
        var (client, http) = Create(new FakeHttp().On(_ => throw new HttpRequestException("connection reset")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.WithdrawAsync(Payout()));

        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_withdrawal_refused_as_made_before_is_answered_with_the_first_one()
    {
        var (client, http) = Create(new FakeHttp()
            .On(CreateWithdrawal, Error(CreateWithdrawal, 40006, "DUPLICATE_REQUEST"), HttpStatusCode.BadRequest)
            .On(WithdrawalHistory, Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2221", "5", "bpx1other"), Withdrawal("2220", "0", "bpx1abc")))));
        var result = await client.WithdrawAsync(Payout());

        Assert.Equal("2220", result.WithdrawalId);
        // One withdrawal request, then the history. No second withdrawal.
        Assert.Equal(2, http.Requests.Count);
        Assert.Single(http.Requests, r => r.Uri.AbsoluteUri.EndsWith(CreateWithdrawal, StringComparison.Ordinal));
    }

    public static TheoryData<string, HttpStatusCode> HistoriesThatFindNoFirstWithdrawal() => new()
    {
        // Not listed, listed twice, no list, a fault, a key that may not read.
        { Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2221", "5", "bpx1other"))), HttpStatusCode.OK },
        { Ok(WithdrawalHistory, WithdrawalList(Withdrawal("2221", "5", "bpx1abc"), Withdrawal("2220", "0", "bpx1abc"))), HttpStatusCode.OK },
        { Ok(WithdrawalHistory, "{}"), HttpStatusCode.OK },
        { Error(WithdrawalHistory, 50001, "ERR_INTERNAL"), HttpStatusCode.InternalServerError },
        { Error(WithdrawalHistory, 40101, "UNAUTHORIZED"), HttpStatusCode.Unauthorized }
    };

    [Theory]
    [MemberData(nameof(HistoriesThatFindNoFirstWithdrawal))]
    public async Task A_withdrawal_refused_as_made_before_stays_open_when_the_first_one_is_not_found(string history, HttpStatusCode historyStatus)
    {
        var (client, http) = Create(new FakeHttp()
            .On(CreateWithdrawal, Error(CreateWithdrawal, 40006, "DUPLICATE_REQUEST"), HttpStatusCode.BadRequest)
            .On(WithdrawalHistory, history, historyStatus));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout()));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal("40006", ex.Code);
        Assert.Contains("Do not send it again", ex.ExchangeMessage);
        Assert.Single(http.Requests, r => r.Uri.AbsoluteUri.EndsWith(CreateWithdrawal, StringComparison.Ordinal));
    }
}
