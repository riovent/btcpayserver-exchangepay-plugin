using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Gate;

namespace ExchangePay.Core.Tests;

public class GateTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (GateClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new GateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Gate,
            Credentials = new ExchangeCredentials("key123", "secret456"),
            Region = region
        }, new FixedTime(Now)), http);

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket Market = new() { Symbol = "ETH_USDT", Base = "ETH", Quote = "USDT", AmountDecimals = 4 };

    private static readonly SpotSellRequest Sale = new() { Market = Market, Amount = 0.1234m, ClientId = "xp1abc" };

    // Built from the documented fields of GET /spot/currency_pairs/{currency_pair}. Gate's reference has no
    // sample of it that could be read.
    private const string EthUsdt = """
        {"id":"ETH_USDT","base":"ETH","quote":"USDT","fee":"0.2","min_base_amount":"0.001","min_quote_amount":"3","max_base_amount":"10000",
         "max_quote_amount":"10000000","amount_precision":4,"precision":2,"trade_status":"tradable","sell_start":1516378650,"buy_start":1516378650,
         "delisting_time":0,"type":"normal","st_tag":false}
        """;

    // Built from the documented fields of the order object: a market sale that the book took in full.
    private const string SoldOrder = """
        {"id":"1852454420","text":"t-xp1abc","amend_text":"-","create_time":"1797076800","update_time":"1797076800","create_time_ms":1797076800123,
         "update_time_ms":1797076800125,"status":"closed","currency_pair":"ETH_USDT","type":"market","account":"spot","side":"sell","amount":"0.1234",
         "price":"0","time_in_force":"ioc","iceberg":"0","left":"0","filled_amount":"0.1234","fill_price":"370.2","filled_total":"370.2",
         "avg_deal_price":"3000","fee":"0.3702","fee_currency":"USDT","point_fee":"0","gt_fee":"0","gt_maker_fee":"0","gt_taker_fee":"0",
         "gt_discount":false,"rebated_fee":"0","rebated_fee_currency":"ETH","finish_as":"filled"}
        """;

    // Built from the documented fields of the withdrawal record.
    private const string Withdrawal = """
        {"id":"w64413318","currency":"USDT","address":"TXdest","amount":"150.5","fee":"1","txid":"ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0",
         "chain":"TRX","timestamp":"1797069600","status":"DONE","withdraw_order_id":"xp1abc","block_number":"41575382","fail_reason":"","type":"appbankgp",
         "timestamp2":"1797069660","memo":""}
        """;

    // Built from the documented fields of GET /account/detail.
    private const string ClassicAccount = """{"user_id":1234,"ip_whitelist":["203.0.113.7"],"currency_pairs":[],"tier":2,"key":{"mode":1}}""";

    private const string NoSuchOrder = """{"label":"ORDER_NOT_FOUND","message":"Order not found"}""";

    /// <summary>
    /// What Gate answers in a lookup by label: to the label itself ("order not found" unless an order is
    /// given), then the open orders, the ended orders and the trades.
    /// </summary>
    private static FakeHttp Lookup(string? byLabel = null, string open = "[]", string finished = "[]", string trades = "[]") =>
        new FakeHttp()
            .On("/spot/orders/t-", byLabel ?? NoSuchOrder, byLabel is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            .On("status=open", open)
            .On("status=finished", finished)
            .On("/spot/my_trades", trades);

    private static string[] Reads(FakeHttp http) => http.Requests.Select(r =>
        r.Uri.AbsolutePath.EndsWith("/spot/my_trades", StringComparison.Ordinal) ? $"trades:{r.Query("page")}"
        : r.Uri.AbsolutePath.EndsWith("/spot/orders", StringComparison.Ordinal) ? $"{r.Query("status")}:{r.Query("page")}"
        : r.Uri.AbsolutePath[(r.Uri.AbsolutePath.LastIndexOf('/') + 1)..]).ToArray();

    private static void AssertOpen(ExchangeApiException ex)
    {
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.DoesNotContain("secret456", ex.Message);
        Assert.DoesNotContain("key123", ex.Message);
    }

    private static string OrderRows(int count, int firstId) => "[" + string.Join(",", Enumerable.Range(firstId, count).Select(i =>
        $$"""{"id":"{{i}}","text":"t-other{{i}}","status":"closed","side":"sell","amount":"1","left":"0","filled_amount":"1","filled_total":"3000","fee":"3","fee_currency":"USDT","finish_as":"filled"}""")) + "]";

    [Fact]
    public void Trading_is_offered_from_the_one_wallet_except_on_Gate_TR()
    {
        var (global, _) = Create(new FakeHttp());
        Assert.True(global.SupportsTrading);
        // Deposits, sales and withdrawals all use the spot account.
        Assert.False(global.HasSeparateTradingWallet);
        var (europe, _) = Create(new FakeHttp(), "eu");
        Assert.True(europe.SupportsTrading);
        Assert.False(europe.HasSeparateTradingWallet);
        var (turkey, _) = Create(new FakeHttp(), "tr");
        Assert.False(turkey.SupportsTrading);
        Assert.False(turkey.HasSeparateTradingWallet);
    }

    [Fact]
    public async Task Gate_TR_refuses_every_trading_call_without_a_request()
    {
        var (client, http) = Create(new FakeHttp(), "TR");
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SellMarketAsync(Sale));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetOrderAsync(Market, "1", "xp1abc"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task There_is_no_second_wallet_to_transfer_to()
    {
        var (client, http) = Create(new FakeHttp().On("/spot/accounts", """[{"currency":"ETH","available":"0.5","locked":"0"},{"currency":"USDT","available":"120.5","locked":"0"}]"""));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync("1", "xp1abc", "ETH"));
        Assert.Empty(http.Requests);

        // What can be sold is what the spot account holds.
        var trading = await client.GetTradingBalancesAsync(["ETH"]);
        Assert.Equal(new AssetBalance("ETH", 0.5m), Assert.Single(trading));
        Assert.Equal("/api/v4/spot/accounts", Assert.Single(http.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task Reads_a_market_with_its_limits()
    {
        var (client, http) = Create(new FakeHttp().On("/spot/currency_pairs/ETH_USDT", EthUsdt).On("/account/detail", ClassicAccount));
        var market = await client.GetSpotMarketAsync("eth", " usdt ");

        Assert.NotNull(market);
        Assert.Equal("ETH_USDT", market.Symbol);
        Assert.Equal("ETH", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.001m, market.MinAmount);
        Assert.Equal(3m, market.MinValue);
        Assert.Equal(4, market.AmountDecimals);
        Assert.Null(market.AmountStep);
        Assert.Equal(10000m, market.MaxAmount);
        Assert.Equal(10000000m, market.MaxValue);

        Assert.Equal(2, http.Requests.Count);
        var req = http.Requests[0];
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v4/spot/currency_pairs/ETH_USDT", req.Uri.PathAndQuery);
        Assert.Equal("api.gateio.ws", req.Uri.Host);
        // Public: asked without the key.
        Assert.False(req.Headers.ContainsKey("KEY"));
        Assert.False(req.Headers.ContainsKey("SIGN"));
        // The mode of the key is asked for with the key.
        var mode = http.Requests[1];
        Assert.Equal(HttpMethod.Get, mode.Method);
        Assert.Equal("/api/v4/account/detail", mode.Uri.PathAndQuery);
        Assert.Equal("key123", mode.Headers["KEY"]);
    }

    [Theory]
    // The limit for market orders is the smaller one, or the only one.
    [InlineData(""" "max_base_amount":"10000","market_order_max_stock":"250","max_quote_amount":"10000000","market_order_max_money":"500000" """, "250", "500000")]
    [InlineData(""" "max_base_amount":"100","market_order_max_stock":"250","max_quote_amount":"1000","market_order_max_money":"500000" """, "100", "1000")]
    [InlineData(""" "market_order_max_stock":"250","market_order_max_money":"500000" """, "250", "500000")]
    // "null or 0 means no limit".
    [InlineData(""" "max_base_amount":null,"market_order_max_stock":"0","max_quote_amount":"0","market_order_max_money":null """, null, null)]
    [InlineData(""" "max_base_amount":"10000","market_order_max_stock":"0","max_quote_amount":null,"market_order_max_money":"500000" """, "10000", "500000")]
    [InlineData(""" "fee":"0.2" """, null, null)]
    public void Reads_the_largest_market_order_a_pair_takes(string limits, string? maxAmount, string? maxValue)
    {
        var market = GateClient.ParseSpotMarket(
            Parse($$"""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"tradable",{{limits}}}"""), "ETH", "USDT", Now);
        Assert.NotNull(market);
        Assert.Equal(maxAmount is null ? (decimal?)null : decimal.Parse(maxAmount, System.Globalization.CultureInfo.InvariantCulture), market.MaxAmount);
        Assert.Equal(maxValue is null ? (decimal?)null : decimal.Parse(maxValue, System.Globalization.CultureInfo.InvariantCulture), market.MaxValue);
    }

    [Theory]
    // "Mode: 1 - Classic mode, 2 - Legacy unified mode". Any mode but classic is not sold from.
    [InlineData("""{"user_id":1234,"key":{"mode":2}}""")]
    [InlineData("""{"user_id":1234,"key":{"mode":"2"}}""")]
    [InlineData("""{"user_id":1234,"key":{"mode":3}}""")]
    public async Task A_key_that_is_not_in_classic_mode_is_offered_no_market(string detail)
    {
        var (client, http) = Create(new FakeHttp().On("/spot/currency_pairs/ETH_USDT", EthUsdt).On("/account/detail", detail));
        Assert.Null(await client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData("""{"user_id":1234,"key":{"mode":1}}""", HttpStatusCode.OK)]
    [InlineData("""{"user_id":1234,"key":{"mode":"1"}}""", HttpStatusCode.OK)]
    // The answer does not show the mode, or the key may not read its own details: taken for classic.
    [InlineData("""{"user_id":1234}""", HttpStatusCode.OK)]
    [InlineData("""{"user_id":1234,"key":{}}""", HttpStatusCode.OK)]
    [InlineData("""{"label":"FORBIDDEN","message":"Request forbidden"}""", HttpStatusCode.Forbidden)]
    public async Task A_key_in_classic_mode_or_one_that_does_not_show_its_mode_is_offered_the_market(string detail, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On("/spot/currency_pairs/ETH_USDT", EthUsdt).On("/account/detail", detail, status));
        Assert.NotNull(await client.GetSpotMarketAsync("ETH", "USDT"));
    }

    [Theory]
    // Whether the key is in classic mode could not be asked: that is no answer either way.
    [InlineData("""{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized)]
    [InlineData("""{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests)]
    [InlineData("""{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)]
    [InlineData("", HttpStatusCode.OK)]
    public async Task A_mode_that_could_not_be_read_is_an_error_and_no_market(string detail, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On("/spot/currency_pairs/ETH_USDT", EthUsdt).On("/account/detail", detail, status));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
    }

    [Fact]
    public void The_key_report_and_the_hints_say_that_unified_mode_is_not_sold_from()
    {
        var unified = GateClient.ParsePermissions(Parse("""{"user_id":1234,"ip_whitelist":["203.0.113.7"],"key":{"mode":2}}"""));
        Assert.Contains(unified.Notes, n => n.Contains("unified account mode", StringComparison.Ordinal));
        var classic = GateClient.ParsePermissions(Parse(ClassicAccount));
        Assert.Empty(classic.Notes);
        Assert.Null(GateClient.AccountMode(Parse("""{"user_id":1234}""")));
        Assert.Equal("1", GateClient.AccountMode(Parse(ClassicAccount)));
        Assert.Contains(GateExchange.Descriptor.SettlementKeyHints, h => h.Contains("classic mode", StringComparison.Ordinal) && h.Contains("Converting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gate_EU_reads_its_own_markets()
    {
        var (client, http) = Create(new FakeHttp().On("/spot/currency_pairs/ETH_USDT", EthUsdt).On("/account/detail", ClassicAccount), "eu");
        Assert.NotNull(await client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal("api.gateeu.com", r.Uri.Host));
    }

    [Theory]
    // Which of these Gate answers with for a pair it does not have is not documented for this call.
    [InlineData("""{"label":"INVALID_CURRENCY_PAIR","message":"Invalid currency pair NOPE_USDT"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"label":"INVALID_CURRENCY","message":"Invalid currency NOPE"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"label":"NOT_FOUND","message":"Not found"}""", HttpStatusCode.NotFound)]
    public async Task A_pair_Gate_does_not_have_is_no_market(string answer, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On("/spot/currency_pairs/", answer, status));
        Assert.Null(await client.GetSpotMarketAsync("NOPE", "USDT"));
        Assert.Equal("/api/v4/spot/currency_pairs/NOPE_USDT", Assert.Single(http.Requests).Uri.PathAndQuery);
    }

    [Theory]
    [InlineData("""{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)]
    [InlineData("""{"label":"TOO_FAST","message":"Request too frequent"}""", HttpStatusCode.TooManyRequests)]
    public async Task Another_error_is_not_mistaken_for_a_missing_market(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On("/spot/currency_pairs/", answer, status));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetSpotMarketAsync("ETH", "USDT"));
    }

    [Theory]
    // Trading is switched off, or only buying is open.
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"untradable"}""")]
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"buyable"}""")]
    // The answer does not say whether the pair trades.
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4}""")]
    // Listed ahead of time: selling starts a day from now.
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"tradable","sell_start":1797163200}""")]
    // Another pair than the one asked for.
    [InlineData("""{"id":"ETH_USDC","base":"ETH","quote":"USDC","amount_precision":4,"trade_status":"tradable"}""")]
    [InlineData("""{"id":"WETH_USDT","base":"WETH","quote":"USDT","amount_precision":4,"trade_status":"tradable"}""")]
    [InlineData("""{"base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"tradable"}""")]
    public void A_pair_that_cannot_be_sold_on_or_is_not_the_one_asked_for_is_no_market(string pair) =>
        Assert.Null(GateClient.ParseSpotMarket(Parse(pair), "ETH", "USDT", Now));

    [Theory]
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"sellable"}""")]
    [InlineData("""{"id":"ETH_USDT","base":"eth","quote":"usdt","amount_precision":"4","trade_status":"TRADABLE","sell_start":0}""")]
    // Selling started a second ago.
    [InlineData("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","amount_precision":4,"trade_status":"tradable","sell_start":1797076799}""")]
    public void A_pair_that_can_be_sold_on_is_a_market(string pair)
    {
        var market = GateClient.ParseSpotMarket(Parse(pair), "ETH", "USDT", Now);
        Assert.NotNull(market);
        Assert.Equal("ETH_USDT", market.Symbol);
        Assert.Equal("ETH", market.Base);
        Assert.Equal("USDT", market.Quote);
        Assert.Equal(4, market.AmountDecimals);
    }

    [Fact]
    public void Limits_the_pair_does_not_state_stay_unknown()
    {
        // "null means no limit".
        var market = GateClient.ParseSpotMarket(Parse("""{"id":"ETH_USDT","base":"ETH","quote":"USDT","min_base_amount":null,"min_quote_amount":"1","trade_status":"tradable"}"""), "ETH", "USDT", Now);
        Assert.NotNull(market);
        Assert.Null(market.MinAmount);
        Assert.Equal(1m, market.MinValue);
        Assert.Null(market.AmountDecimals);
        Assert.Null(market.AmountStep);
    }

    [Fact]
    public async Task Sells_an_exact_base_amount_at_market()
    {
        // Gate answers a new order with HTTP 201 and the order itself.
        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders", SoldOrder, HttpStatusCode.Created));
        var result = await client.SellMarketAsync(Sale);

        Assert.Equal("1852454420", result.OrderId);
        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal(0.1234m, result.Sold);
        Assert.Equal(370.2m, result.Received);
        Assert.Equal(0.3702m, result.Fee);
        Assert.Equal("USDT", result.FeeAsset);
        Assert.Equal("closed/filled", result.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/v4/spot/orders", req.Uri.PathAndQuery);
        Assert.Equal("""{"text":"t-xp1abc","currency_pair":"ETH_USDT","type":"market","account":"spot","side":"sell","amount":"0.1234","time_in_force":"ioc"}""", req.Body);
        Assert.Equal("key123", req.Headers["KEY"]);
        Assert.Equal(Now.ToUnixTimeSeconds().ToString(), req.Headers["Timestamp"]);
        // The body is part of the signature, exactly as sent.
        Assert.Equal(RequestSigner.Gate("secret456", "POST", "/api/v4/spot/orders", "", req.Body, Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
        // The order names the moment after which Gate is to turn it down, in Unix milliseconds.
        Assert.Equal(TimeSpan.FromSeconds(5), GateClient.OrderDeadline);
        Assert.Equal((Now + GateClient.OrderDeadline).ToUnixTimeMilliseconds().ToString(), req.Headers["x-gate-exptime"]);
    }

    [Fact]
    public async Task Only_the_order_carries_a_deadline()
    {
        var http = Lookup(finished: $"[{SoldOrder}]")
            .On("/wallet/currency_chains", "[]")
            .On("/api/v4/withdrawals", """{"id":"w1","status":"REQUEST"}""")
            .On("/wallet/withdrawals", $"[{Withdrawal}]");
        var (client, _) = Create(http);
        await client.GetOrderAsync(Market, null, "xp1abc");
        await client.WithdrawAsync(new WithdrawalRequest { Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 1m, ClientId = "xp1abc" });
        await client.GetWithdrawalAsync(null, "xp1abc", "USDT");
        Assert.NotEmpty(http.Requests);
        Assert.All(http.Requests, r => Assert.False(r.Headers.ContainsKey("x-gate-exptime")));
    }

    [Fact]
    public async Task A_sale_the_book_has_not_taken_yet_is_pending()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/spot/orders",
            """{"id":"1852454421","text":"t-xp1abc","status":"open","currency_pair":"ETH_USDT","type":"market","side":"sell","amount":"0.1234","left":"0.1234","filled_amount":"0","filled_total":"0","fee":"0","fee_currency":"USDT","finish_as":"open"}""",
            HttpStatusCode.Created));
        var result = await client.SellMarketAsync(Sale);
        Assert.Equal("1852454421", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Equal("open", result.RawStatus);
    }

    [Fact]
    public async Task The_amount_to_sell_is_not_rounded()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders", SoldOrder, HttpStatusCode.Created));
        await client.SellMarketAsync(Sale with { Amount = 0.123456789012345678m });
        using var body = JsonDocument.Parse(http.Requests[0].Body);
        Assert.Equal("0.123456789012345678", body.RootElement.GetProperty("amount").GetString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.5")]
    public async Task An_amount_that_is_not_positive_is_refused_before_any_request(string amount)
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SellMarketAsync(Sale with { Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_sale_without_a_client_id_is_refused_before_any_request()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(Sale with { ClientId = "" }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void A_client_id_that_fits_is_the_label_of_the_order()
    {
        Assert.Equal("t-xp1abc", GateClient.OrderLabel("xp1abc"));
        var longest = new string('a', GateClient.MaxLabelLength);
        Assert.Equal("t-" + longest, GateClient.OrderLabel(longest));
    }

    [Fact]
    public async Task A_client_id_that_is_too_long_for_a_label_is_sent_as_its_digest()
    {
        // 32 characters, the longest client id a request may carry; Gate takes 28 after the prefix.
        const string clientId = "0123456789abcdef0123456789abcdef";
        var label = GateClient.OrderLabel(clientId);
        Assert.Equal("t-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)))[..28], label);
        Assert.Equal(30, label.Length);
        // The same on every call, so the order can be found again, and different for another id.
        Assert.Equal(label, GateClient.OrderLabel(clientId));
        Assert.NotEqual(label, GateClient.OrderLabel("0123456789abcdef0123456789abcdeg"));

        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders", SoldOrder.Replace("t-xp1abc", label), HttpStatusCode.Created));
        var result = await client.SellMarketAsync(Sale with { ClientId = clientId });
        Assert.Equal(SpotOrderState.Done, result.State);
        using var body = JsonDocument.Parse(http.Requests[0].Body);
        Assert.Equal(label, body.RootElement.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("BALANCE_NOT_ENOUGH", "Not enough balance", HttpStatusCode.BadRequest)]
    [InlineData("AMOUNT_TOO_LITTLE", "Trade amount too little", HttpStatusCode.BadRequest)]
    [InlineData("INVALID_PRECISION", "Invalid precision", HttpStatusCode.BadRequest)]
    [InlineData("READ_ONLY", "API key is read-only", HttpStatusCode.Forbidden)]
    [InlineData("INVALID_KEY", "Invalid key provided", HttpStatusCode.Unauthorized)]
    [InlineData("REQUEST_EXPIRED", "Request Timestamp is far from the server time", HttpStatusCode.Forbidden)]
    [InlineData("TOO_MANY_REQUESTS", "Request Rate limit Exceeded", HttpStatusCode.TooManyRequests)]
    public async Task A_refused_sale_is_an_exception(string label, string message, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders", $$"""{"label":"{{label}}","message":"{{message}}"}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale));
        Assert.Equal(ExchangeKind.Gate, ex.Exchange);
        Assert.Equal(label, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.Equal(status, ex.HttpStatus);
        Assert.DoesNotContain("secret456", ex.Message);
        // Gate said no: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Single(http.Requests);
    }

    [Theory]
    // Resting, nothing sold yet.
    [InlineData("""{"id":"o1","status":"open","side":"sell","amount":"1","left":"1","filled_amount":"0","filled_total":"0","finish_as":"open"}""", SpotOrderState.Pending, "0", "0", "open")]
    // Partly filled and still working.
    [InlineData("""{"id":"o1","status":"open","side":"sell","amount":"1","left":"0.6","filled_amount":"0.4","filled_total":"1200","finish_as":"open"}""", SpotOrderState.Pending, "0.4", "1200", "open")]
    // Filled in full.
    [InlineData("""{"id":"o1","status":"closed","side":"sell","amount":"1","left":"0","filled_amount":"1","filled_total":"3000","finish_as":"filled"}""", SpotOrderState.Done, "1", "3000", "closed/filled")]
    // Partly filled, then the rest was cancelled: the book did not take all of it at once.
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"0.6","filled_amount":"0.4","filled_total":"1200","finish_as":"ioc"}""", SpotOrderState.Done, "0.4", "1200", "cancelled/ioc")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"0.6","filled_amount":"0.4","filled_total":"1200","finish_as":"depth_not_enough"}""", SpotOrderState.Done, "0.4", "1200", "cancelled/depth_not_enough")]
    // Ended with nothing sold.
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"1","filled_amount":"0","filled_total":"0","finish_as":"depth_not_enough"}""", SpotOrderState.Failed, "0", "0", "cancelled/depth_not_enough")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"0.00001","left":"0.00001","filled_amount":"0","filled_total":"0","finish_as":"small"}""", SpotOrderState.Failed, "0", "0", "cancelled/small")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"1","filled_amount":"0","filled_total":"0","finish_as":"price_protect_cancelled"}""", SpotOrderState.Failed, "0", "0", "cancelled/price_protect_cancelled")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"1","filled_amount":"0","filled_total":"0","finish_as":"cancelled"}""", SpotOrderState.Failed, "0", "0", "cancelled")]
    // An answer without the filled amount: what is left of the sale tells what was sold.
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"0.25","fill_price":"2250","finish_as":"ioc"}""", SpotOrderState.Done, "0.75", "2250", "cancelled/ioc")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"1","finish_as":"ioc"}""", SpotOrderState.Failed, "0", "0", "cancelled/ioc")]
    // Sold, but the answer does not say for how much: not done with nothing received.
    [InlineData("""{"id":"o1","status":"closed","side":"sell","amount":"1","left":"0","filled_amount":"1","finish_as":"filled"}""", SpotOrderState.Pending, "1", "0", "closed/filled")]
    [InlineData("""{"id":"o1","status":"closed","side":"sell","amount":"1","left":"0","filled_amount":"1","filled_total":"0","finish_as":"filled"}""", SpotOrderState.Pending, "1", "0", "closed/filled")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"0.6","filled_amount":"0.4","filled_total":"-1","finish_as":"ioc"}""", SpotOrderState.Pending, "0.4", "0", "cancelled/ioc")]
    // "closed" is filled in full, which nothing sold contradicts.
    [InlineData("""{"id":"o1","status":"closed","side":"sell","amount":"1","left":"1","filled_amount":"0","filled_total":"0","finish_as":"filled"}""", SpotOrderState.Pending, "0", "0", "closed/filled")]
    // Gate's own word for an end it cannot name.
    [InlineData("""{"id":"o1","status":"cancelled","side":"sell","amount":"1","left":"0.6","filled_amount":"0.4","filled_total":"1200","finish_as":"unknown"}""", SpotOrderState.Done, "0.4", "1200", "cancelled/unknown")]
    // An ended order that does not say what it sold, and a status that is not documented, are not called either way.
    [InlineData("""{"id":"o1","status":"closed","finish_as":"filled"}""", SpotOrderState.Pending, "0", "0", "closed/filled")]
    [InlineData("""{"id":"o1","status":"cancelled","side":"buy","amount":"100","left":"40"}""", SpotOrderState.Pending, "0", "0", "cancelled")]
    [InlineData("""{"id":"o1","status":"paused","side":"sell","amount":"1","left":"1","filled_amount":"0"}""", SpotOrderState.Pending, "0", "0", "paused")]
    [InlineData("""{"id":"o1","side":"sell","amount":"1","left":"0","filled_amount":"1","filled_total":"3000"}""", SpotOrderState.Pending, "1", "3000", null)]
    public void Maps_every_order_state(string order, SpotOrderState state, string sold, string received, string? rawStatus)
    {
        var result = GateClient.ParseOrder(Parse(order));
        Assert.Equal("o1", result.OrderId);
        Assert.Equal(state, result.State);
        Assert.Equal(decimal.Parse(sold, System.Globalization.CultureInfo.InvariantCulture), result.Sold);
        Assert.Equal(decimal.Parse(received, System.Globalization.CultureInfo.InvariantCulture), result.Received);
        Assert.Equal(rawStatus, result.RawStatus);
    }

    [Theory]
    [InlineData("""{"id":"o1","status":"closed","filled_amount":"1","filled_total":"3000","fee":"3","fee_currency":"usdt","gt_fee":"0"}""", "3", "USDT")]
    // With the GT discount the fee is paid in GT.
    [InlineData("""{"id":"o1","status":"closed","filled_amount":"1","filled_total":"3000","fee":"0","fee_currency":"USDT","gt_fee":"0.05","gt_discount":true}""", "0.05", "GT")]
    [InlineData("""{"id":"o1","status":"closed","filled_amount":"1","filled_total":"3000","gt_fee":"0.05"}""", "0.05", "GT")]
    [InlineData("""{"id":"o1","status":"closed","filled_amount":"1","filled_total":"3000","fee":"0","fee_currency":"USDT","gt_fee":"0"}""", "0", "USDT")]
    [InlineData("""{"id":"o1","status":"closed","filled_amount":"1","filled_total":"3000"}""", null, null)]
    public void Reads_the_fee_of_an_order(string order, string? fee, string? feeAsset)
    {
        var result = GateClient.ParseOrder(Parse(order));
        Assert.Equal(fee is null ? (decimal?)null : decimal.Parse(fee, System.Globalization.CultureInfo.InvariantCulture), result.Fee);
        Assert.Equal(feeAsset, result.FeeAsset);
    }

    [Fact]
    public async Task Reads_an_order_by_its_order_id_when_there_is_one()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders/1852454420", SoldOrder));
        var order = await client.GetOrderAsync(Market, "1852454420", "xp1abc");

        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.1234m, order.Sold);
        Assert.Equal(370.2m, order.Received);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v4/spot/orders/1852454420?currency_pair=ETH_USDT", req.Uri.PathAndQuery);
        // The query is signed exactly as sent.
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/spot/orders/1852454420", "currency_pair=ETH_USDT", "", Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
    }

    [Fact]
    public async Task An_order_Gate_gave_an_id_to_is_never_missing()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v4/spot/orders/", NoSuchOrder, HttpStatusCode.NotFound));
        var order = await client.GetOrderAsync(Market, "1852454420", "xp1abc");
        // Gate gave the id out, so "not found" is no proof that nothing was sold.
        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(GateClient.NotListed, order.RawStatus);
        Assert.Equal(0m, order.Sold);
        // The lists are not searched for the label as well.
        Assert.Single(http.Requests);
    }

    [Theory]
    // Another order than the one asked for, an order under another label, an answer that names no order.
    [InlineData("""{"id":"999","text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"}""")]
    [InlineData("""{"id":"1852454420","text":"t-xp1zzz","status":"closed","filled_amount":"1","filled_total":"3000"}""")]
    [InlineData("""{"text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    // A figure that cannot be read.
    [InlineData("""{"id":"1852454420","text":"t-xp1abc","status":"closed","filled_amount":"a lot","filled_total":"3000"}""")]
    public async Task An_answer_by_order_id_that_is_not_that_order_proves_nothing(string answer)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/spot/orders/1852454420", answer));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, "1852454420", "xp1abc")));
    }

    [Fact]
    public async Task An_order_read_by_its_id_needs_no_client_id_and_takes_one_without_a_label()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/spot/orders/1852454420", SoldOrder));
        Assert.Equal(SpotOrderState.Done, (await client.GetOrderAsync(Market, "1852454420", ""))!.State);
        // A label of another order is only a mismatch when a client id was asked about.
        Assert.Equal(SpotOrderState.Done, (await client.GetOrderAsync(Market, "1852454420", " "))!.State);
        var (bare, _) = Create(new FakeHttp().On("/api/v4/spot/orders/7", """{"id":"7","status":"closed","filled_amount":"1","filled_total":"3000"}"""));
        Assert.Equal(SpotOrderState.Done, (await bare.GetOrderAsync(Market, "7", "xp1abc"))!.State);
    }

    [Fact]
    public async Task Order_not_found_from_a_failing_server_is_not_an_answer()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/spot/orders", NoSuchOrder, HttpStatusCode.BadGateway));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, "1852454420", "xp1abc")));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc")));
    }

    [Theory]
    [InlineData("""{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized)]
    [InlineData("""{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)]
    [InlineData("""{"label":"TOO_FAST","message":"Request too frequent"}""", HttpStatusCode.TooManyRequests)]
    public async Task Another_error_is_not_mistaken_for_a_missing_order(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v4/spot/orders", answer, status));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, "1852454420", "xp1abc"));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
    }

    [Fact]
    public async Task Finds_an_ended_order_by_its_label()
    {
        var (client, http) = Create(Lookup(finished: $"[{OrderRows(2, 100)[1..^1]},{SoldOrder}]"));
        var order = await client.GetOrderAsync(Market, null, "xp1abc");

        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.1234m, order.Sold);
        Assert.Equal(370.2m, order.Received);

        // Gate is asked for the label, then the open orders, the ended ones and the trades are read, in
        // that order: an order that ends between two requests is then in the later list.
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "trades:1"], Reads(http));
        var byLabel = http.Requests[0];
        Assert.Equal(HttpMethod.Get, byLabel.Method);
        Assert.Equal("/api/v4/spot/orders/t-xp1abc?currency_pair=ETH_USDT", byLabel.Uri.PathAndQuery);
        var open = http.Requests[1];
        Assert.Equal(HttpMethod.Get, open.Method);
        Assert.Equal("/api/v4/spot/orders?currency_pair=ETH_USDT&status=open&page=1&limit=100", open.Uri.PathAndQuery);
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/spot/orders", "currency_pair=ETH_USDT&status=open&page=1&limit=100", "", Now.ToUnixTimeSeconds()), open.Headers["SIGN"]);
        // The lookup window of every adapter, with a margin for clocks that differ.
        Assert.Equal(ExchangeLookup.ClientIdWindow + TimeSpan.FromMinutes(5), GateClient.OrderLookupWindow);
        var since = (Now - GateClient.OrderLookupWindow).ToUnixTimeSeconds().ToString();
        var finished = http.Requests[2];
        Assert.Equal("ETH_USDT", finished.Query("currency_pair"));
        Assert.Equal("finished", finished.Query("status"));
        Assert.Equal(since, finished.Query("from"));
        Assert.Equal("1", finished.Query("page"));
        Assert.Equal("100", finished.Query("limit"));
        var trades = http.Requests[3];
        Assert.Equal("/api/v4/spot/my_trades", trades.Uri.AbsolutePath);
        Assert.Equal("ETH_USDT", trades.Query("currency_pair"));
        Assert.Equal(since, trades.Query("from"));
        Assert.Equal("1", trades.Query("page"));
        Assert.Equal("1000", trades.Query("limit"));
    }

    [Fact]
    public async Task An_order_that_is_still_open_is_found_by_its_label()
    {
        const string resting = """{"id":"1852454421","text":"t-xp1abc","status":"open","side":"sell","amount":"0.1234","left":"0.1234","filled_amount":"0","filled_total":"0","finish_as":"open"}""";
        var (client, http) = Create(Lookup(byLabel: resting, open: $"[{resting}]"));
        var order = await client.GetOrderAsync(Market, " ", "xp1abc");
        Assert.NotNull(order);
        Assert.Equal("1852454421", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        // The lists are still read: a second order under the label would be in one of them.
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "trades:1"], Reads(http));
    }

    [Fact]
    public async Task An_order_that_ends_while_the_lists_are_read_is_reported_as_it_ended()
    {
        const string resting = """{"id":"1852454420","text":"t-xp1abc","status":"open","side":"sell","amount":"0.1234","left":"0.1234","filled_amount":"0","filled_total":"0","finish_as":"open"}""";
        var sale = """{"id":"900","order_id":"1852454420","text":"t-xp1abc","side":"sell","amount":"0.1234","price":"3000","deal":"370.2","fee":"0.3702","fee_currency":"USDT"}""";
        var (client, _) = Create(Lookup(byLabel: resting, open: $"[{resting}]", finished: $"[{SoldOrder}]", trades: $"[{sale}]"));
        var order = await client.GetOrderAsync(Market, null, "xp1abc");
        // One order, seen three times: the later list shows it as it is now.
        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(370.2m, order.Received);
    }

    [Fact]
    public async Task A_label_Gate_says_it_does_not_know_and_no_list_holds_is_no_order()
    {
        // A label that only starts the same, Gate's own labels and the labels of other orders belong to other orders.
        var (client, http) = Create(Lookup(
            open: """[{"id":"6","text":"t-xp1ab","status":"open","side":"sell","amount":"1","left":"1"}]""",
            finished: """[{"id":"7","text":"t-xp1abcd","status":"closed","filled_amount":"1","filled_total":"3000"},{"id":"8","text":"apiv4","status":"closed","filled_amount":"1","filled_total":"3000"},{"id":"9","text":"","status":"closed","filled_amount":"1","filled_total":"3000"},{"id":"10","text":null,"status":"closed","filled_amount":"1","filled_total":"3000"}]""",
            trades: """[{"id":"900","order_id":"7","text":"t-xp1abcd","side":"sell","amount":"1","deal":"3000"},{"id":"901","order_id":"8","text":"apiv4","side":"sell","amount":"1","deal":"3000"}]"""));
        Assert.Null(await client.GetOrderAsync(Market, null, "xp1abc"));
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "trades:1"], Reads(http));
    }

    [Theory]
    // Gate does not look orders up by their label here, or answers with something else: found nowhere is
    // then no proof that there is no order.
    [InlineData("""{"label":"INVALID_PARAM_VALUE","message":"Invalid order id"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"label":"NOT_FOUND","message":"Not found"}""", HttpStatusCode.NotFound)]
    [InlineData("""{"label":"ORDER_CLOSED","message":"Order already closed"}""", HttpStatusCode.BadRequest)]
    public async Task Found_nowhere_without_Gates_order_not_found_for_the_label_proves_nothing(string answer, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp()
            .On("/spot/orders/t-", answer, status)
            .On("status=open", "[]")
            .On("status=finished", "[]")
            .On("/spot/my_trades", "[]"));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc")));
        Assert.Equal(4, http.Requests.Count);

        // An order the lists do hold is still found.
        var (finds, _) = Create(new FakeHttp()
            .On("/spot/orders/t-", answer, status)
            .On("status=open", "[]")
            .On("status=finished", $"[{SoldOrder}]")
            .On("/spot/my_trades", "[]"));
        Assert.Equal("1852454420", (await finds.GetOrderAsync(Market, null, "xp1abc"))!.OrderId);
    }

    [Theory]
    [InlineData("""{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized)]
    [InlineData("""{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests)]
    [InlineData("""{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)]
    public async Task An_error_to_the_lookup_of_the_label_stays_that_error(string answer, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On("/spot/orders/t-", answer, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
        Assert.Equal(status, ex.HttpStatus);
        Assert.Single(http.Requests);
    }

    [Theory]
    // The answer to the label is another order, or one that shows no label.
    [InlineData("""{"id":"5","text":"t-xp1zzz","status":"open","side":"sell","amount":"1","left":"1"}""")]
    [InlineData("""{"id":"5","status":"open","side":"sell","amount":"1","left":"1"}""")]
    [InlineData("{}")]
    // The order under the label names no id.
    [InlineData("""{"text":"t-xp1abc","status":"open","side":"sell","amount":"1","left":"1"}""")]
    public async Task An_answer_to_the_label_that_is_not_that_order_proves_nothing(string answer)
    {
        var (client, _) = Create(Lookup(byLabel: answer));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc")));
    }

    [Fact]
    public async Task An_order_only_its_trades_show_is_read_by_the_id_they_name()
    {
        // The ended order is not in the list yet, but what it sold has left a trade behind.
        const string trades = """
            [{"id":"900","order_id":"1852454420","text":"t-xp1abc","side":"sell","amount":"0.1","price":"3000","deal":"300","fee":"0.3","fee_currency":"USDT"},
             {"id":"901","order_id":"1852454420","text":"t-xp1abc","side":"sell","amount":"0.0234","price":"3000","deal":"70.2","fee":"0.0702","fee_currency":"USDT"},
             {"id":"902","order_id":"55","text":"apiv4","side":"sell","amount":"1","price":"3000","deal":"3000"}]
            """;
        var (client, http) = Create(Lookup(trades: trades).On("/spot/orders/1852454420", SoldOrder));
        var order = await client.GetOrderAsync(Market, null, "xp1abc");
        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(370.2m, order.Received);
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "trades:1", "1852454420"], Reads(http));
        Assert.Equal("/api/v4/spot/orders/1852454420?currency_pair=ETH_USDT", http.Requests[4].Uri.PathAndQuery);
    }

    [Fact]
    public async Task An_order_only_its_trades_show_is_pending_when_Gate_does_not_show_it_by_its_id_either()
    {
        const string trades = """[{"id":"900","order_id":"1852454420","text":"t-xp1abc","side":"sell","amount":"0.1","deal":"300"}]""";
        var (client, _) = Create(Lookup(trades: trades).On("/spot/orders/1852454420", NoSuchOrder, HttpStatusCode.NotFound));
        var order = await client.GetOrderAsync(Market, null, "xp1abc");
        // The order exists, and its id is known now: never "no such order".
        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(GateClient.NotListed, order.RawStatus);
    }

    [Theory]
    // Two open orders, an open and an ended one, two ended ones, an order and the trade of another.
    [InlineData("""[{"id":"1","text":"t-xp1abc","status":"open"},{"id":"2","text":"t-xp1abc","status":"open"}]""", "[]", "[]")]
    [InlineData("""[{"id":"1","text":"t-xp1abc","status":"open"}]""", """[{"id":"2","text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"}]""", "[]")]
    [InlineData("[]", """[{"id":"1","text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"},{"id":"2","text":"t-xp1abc","status":"cancelled","filled_amount":"0","filled_total":"0"}]""", "[]")]
    [InlineData("[]", """[{"id":"1","text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"}]""", """[{"id":"900","order_id":"2","text":"t-xp1abc","side":"sell","amount":"1","deal":"3000"}]""")]
    [InlineData("[]", "[]", """[{"id":"900","order_id":"1","text":"t-xp1abc","side":"sell","amount":"1","deal":"3000"},{"id":"901","order_id":"2","text":"t-xp1abc","side":"sell","amount":"1","deal":"3000"}]""")]
    public async Task More_than_one_order_under_a_label_is_not_guessed_at(string open, string finished, string trades)
    {
        var (client, _) = Create(Lookup(open: open, finished: finished, trades: trades));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
        AssertOpen(ex);
        Assert.Contains("More than one", ex.Message);
    }

    [Theory]
    // A record that does not show its label may be the order asked about.
    [InlineData("""[{"id":"9","status":"open","side":"sell","amount":"1","left":"1"}]""", "[]", "[]")]
    [InlineData("[]", """[{"id":"9","status":"closed","filled_amount":"1","filled_total":"3000"}]""", "[]")]
    [InlineData("[]", "[]", """[{"id":"900","order_id":"9","side":"sell","amount":"1","deal":"3000"}]""")]
    // An order or a trade under the label that names no order.
    [InlineData("[]", """[{"text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"3000"}]""", "[]")]
    [InlineData("[]", "[]", """[{"id":"900","text":"t-xp1abc","side":"sell","amount":"1","deal":"3000"}]""")]
    // An order under the label with a figure that cannot be read.
    [InlineData("[]", """[{"id":"1","text":"t-xp1abc","status":"closed","filled_amount":"1","filled_total":"plenty"}]""", "[]")]
    // An answer that is no list, and a list of something else.
    [InlineData("{}", "[]", "[]")]
    [InlineData("[]", """{"orders":[]}""", "[]")]
    [InlineData("[]", "[]", """{"label":"SOMETHING","message":"went wrong"}""")]
    [InlineData("[]", "[]", "null")]
    [InlineData("[]", """["1852454420"]""", "[]")]
    public async Task A_list_that_cannot_be_read_is_no_proof_that_there_is_no_order(string open, string finished, string trades)
    {
        var (client, _) = Create(Lookup(open: open, finished: finished, trades: trades));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc")));
    }

    [Fact]
    public async Task A_record_without_a_label_does_not_hide_the_order_that_is_found()
    {
        var (client, _) = Create(Lookup(finished: $$"""[{"id":"9","status":"closed","filled_amount":"1","filled_total":"3000"},{{SoldOrder}}]"""));
        Assert.Equal("1852454420", (await client.GetOrderAsync(Market, null, "xp1abc"))!.OrderId);
    }

    [Fact]
    public async Task The_order_lists_are_read_page_by_page_until_a_short_page()
    {
        var http = new FakeHttp().On("/spot/orders/t-", NoSuchOrder, HttpStatusCode.NotFound).On(r =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
            if (r.RequestUri.AbsolutePath.EndsWith("/spot/my_trades", StringComparison.Ordinal) || query["status"] == "open")
                return "[]";
            return query["page"] == "1" ? OrderRows(GateClient.OrderPageSize, 0) : $"[{OrderRows(3, 1000)[1..^1]},{SoldOrder}]";
        });
        var (client, _) = Create(http);
        var order = await client.GetOrderAsync(Market, null, "xp1abc");
        Assert.NotNull(order);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "finished:2", "trades:1"], Reads(http));
    }

    [Fact]
    public async Task The_trades_are_read_page_by_page_until_a_short_page()
    {
        static string TradeRows(int count, int firstId) => string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":"{{i}}","order_id":"o{{i}}","text":"t-other{{i}}","side":"sell","amount":"1","deal":"3000"}"""));

        var http = new FakeHttp().On("/spot/orders/t-", NoSuchOrder, HttpStatusCode.NotFound).On(r =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
            if (!r.RequestUri.AbsolutePath.EndsWith("/spot/my_trades", StringComparison.Ordinal))
                return "[]";
            return query["page"] == "1" ? $"[{TradeRows(GateClient.TradePageSize, 0)}]" : $"[{TradeRows(2, 5000)}]";
        });
        var (client, _) = Create(http);
        Assert.Null(await client.GetOrderAsync(Market, null, "xp1abc"));
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "trades:1", "trades:2"], Reads(http));
    }

    [Fact]
    public async Task A_list_that_does_not_move_on_or_does_not_end_is_not_read_for_ever()
    {
        // The same full page whatever page is asked for.
        var stuck = new FakeHttp().On("/spot/orders/t-", NoSuchOrder, HttpStatusCode.NotFound)
            .On("status=open", "[]")
            .On("status=finished", OrderRows(GateClient.OrderPageSize, 0));
        var (client, _) = Create(stuck);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(Market, null, "xp1abc"));
        AssertOpen(ex);
        Assert.Contains("did not move on", ex.Message);
        Assert.Equal(["t-xp1abc", "open:1", "finished:1", "finished:2"], Reads(stuck));

        // Full pages without end.
        var endless = new FakeHttp().On("/spot/orders/t-", NoSuchOrder, HttpStatusCode.NotFound).On(r =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
            return query["status"] == "open" ? "[]" : OrderRows(GateClient.OrderPageSize, int.Parse(query["page"]!) * 1000);
        });
        var (reader, _) = Create(endless);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => reader.GetOrderAsync(Market, null, "xp1abc"));
        AssertOpen(ex);
        Assert.Contains("did not end", ex.Message);
        Assert.Equal(GateClient.MaxLookupPages, endless.Requests.Count(r => r.Uri.Query.Contains("status=finished", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_lookup_by_label_uses_the_label_the_sale_was_sent_with()
    {
        const string clientId = "0123456789abcdef0123456789abcdef";
        var label = GateClient.OrderLabel(clientId);
        var (client, http) = Create(Lookup(
            finished: $$"""[{"id":"77","text":"{{label}}","status":"closed","side":"sell","amount":"1","left":"0","filled_amount":"1","filled_total":"3000","finish_as":"filled"}]"""));
        var order = await client.GetOrderAsync(Market, null, clientId);
        Assert.NotNull(order);
        Assert.Equal("77", order.OrderId);
        Assert.Equal($"/api/v4/spot/orders/{label}?currency_pair=ETH_USDT", http.Requests[0].Uri.PathAndQuery);
    }

    [Fact]
    public async Task Reads_a_withdrawal_by_its_id()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/withdrawals", $"[{Withdrawal}]"));
        var status = await client.GetWithdrawalAsync("w64413318", "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("w64413318", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0", status.TxId);
        Assert.Equal(1m, status.Fee);
        Assert.Equal(150.5m, status.Amount);
        Assert.Equal("DONE", status.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v4/wallet/withdrawals", req.Uri.AbsolutePath);
        Assert.Equal("w64413318", req.Query("withdraw_id"));
        Assert.DoesNotContain("withdraw_order_id=", req.Uri.Query);
        Assert.Equal((Now - GateClient.MaxWindow).ToUnixTimeSeconds().ToString(), req.Query("from"));
        Assert.Equal("100", req.Query("limit"));
        Assert.Equal("0", req.Query("offset"));
        Assert.Equal(RequestSigner.Gate("secret456", "GET", "/api/v4/wallet/withdrawals", req.Uri.Query.TrimStart('?'), "", Now.ToUnixTimeSeconds()), req.Headers["SIGN"]);
    }

    [Fact]
    public async Task Finds_a_withdrawal_by_the_client_id_it_was_sent_with()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/withdrawals",
            """[{"id":"w64413319","currency":"USDT","address":"TXdest","amount":"150.5","fee":"1","txid":"","chain":"TRX","timestamp":"1797069600","status":"REQUEST","withdraw_order_id":"xp1abc","memo":""}]"""));
        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");

        Assert.NotNull(status);
        Assert.Equal("w64413319", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, status.State);
        Assert.Null(status.TxId);
        Assert.Equal("REQUEST", status.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal("xp1abc", req.Query("withdraw_order_id"));
        Assert.DoesNotContain("withdraw_id=", req.Uri.Query);
    }

    [Theory]
    [InlineData("DONE", WithdrawalState.Completed)]
    [InlineData("CANCEL", WithdrawalState.Failed)]
    [InlineData("REJECT", WithdrawalState.Failed)]
    [InlineData("REQUEST", WithdrawalState.Pending)]
    [InlineData("REVIEW", WithdrawalState.Pending)]
    [InlineData("MANUAL", WithdrawalState.Pending)]
    [InlineData("FVERIFY", WithdrawalState.Pending)]
    [InlineData("LOCKED", WithdrawalState.Pending)]
    [InlineData("EXTPEND", WithdrawalState.Pending)]
    [InlineData("CANCELPEND", WithdrawalState.Pending)]
    // The older list of statuses, which the answer to a new withdrawal documents: "Invalid order" is an end,
    // "Verifying", "Processing" and "Pending manual review" are not.
    [InlineData("INVALID", WithdrawalState.Failed)]
    [InlineData("VERIFY", WithdrawalState.Pending)]
    [InlineData("PROCES", WithdrawalState.Pending)]
    [InlineData("PEND", WithdrawalState.Pending)]
    [InlineData("DMOVE", WithdrawalState.Pending)]
    // "On-Chain Failure Pending Confirmation": not final yet, and the amount is not back.
    [InlineData("FAIL", WithdrawalState.Pending)]
    // A redeemable code is not a withdrawal to an address.
    [InlineData("BCODE", WithdrawalState.Unknown)]
    [InlineData("done", WithdrawalState.Completed)]
    [InlineData("SOMETHING_NEW", WithdrawalState.Unknown)]
    [InlineData("", WithdrawalState.Unknown)]
    public void Maps_every_withdrawal_status(string status, WithdrawalState expected) =>
        Assert.Equal(expected, GateClient.MapWithdrawalStatus(status));

    [Fact]
    public void Reads_the_fee_under_either_name()
    {
        // The answer to a new withdrawal names the fee "fee_amount" (a secondary sample of that answer).
        var status = GateClient.ParseWithdrawal(Parse("""{"id":"w64413318","currency":"usdt","amount":"10150","address":"0x0ab891497116f7f5532a4c2f4f7b1784488628e1","memo":null,"status":"REQUEST","chain":"eth","withdraw_order_id":"","fee_amount":"4.15000000"}"""));
        Assert.Equal(4.15m, status.Fee);
        Assert.Equal(10150m, status.Amount);
        Assert.Null(status.TxId);
        Assert.Equal(WithdrawalState.Pending, status.State);

        var bare = GateClient.ParseWithdrawal(Parse("""{"id":"w1","status":"CANCEL","fail_reason":"risk"}"""));
        Assert.Equal(WithdrawalState.Failed, bare.State);
        Assert.Null(bare.Fee);
        Assert.Null(bare.Amount);
        Assert.Equal("CANCEL", bare.RawStatus);
    }

    [Fact]
    public async Task A_client_id_the_withdrawal_list_does_not_hold_is_no_withdrawal()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/withdrawals", "[]"));
        // Gate was asked for exactly this client id and its list, read to the end, is empty.
        Assert.Null(await client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        Assert.Null(await client.GetWithdrawalAsync(" ", "xp1abc", "USDT"));
        Assert.Equal(2, http.Requests.Count);
        // A signed request is good for a minute: a null is only proof after that.
        Assert.Equal(TimeSpan.FromSeconds(60), GateClient.RequestLifetime);
    }

    [Fact]
    public async Task A_withdrawal_Gate_gave_an_id_to_is_never_missing()
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", "[]"));
        var status = await client.GetWithdrawalAsync("w64413318", "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal("w64413318", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal(GateClient.NotListed, status.RawStatus);
        Assert.Null(status.TxId);
    }

    [Fact]
    public async Task A_list_that_ignores_the_filter_does_not_pass_another_withdrawal_off_as_this_one()
    {
        const string others = """
            [{"id":"w1","currency":"USDT","amount":"1","fee":"1","txid":"aaa","status":"DONE","withdraw_order_id":"xp1zzz"},
             {"id":"w2","currency":"USDT","amount":"2","fee":"1","txid":"bbb","status":"DONE","withdraw_order_id":""},
             {"id":"w3","currency":"USDT","amount":"3","fee":"1","txid":"ccc","status":"DONE","withdraw_order_id":null}]
            """;
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", others));
        Assert.Equal(GateClient.NotListed, (await client.GetWithdrawalAsync("w64413318", "xp1zzz", "USDT"))!.RawStatus);
        // Every record shows its client id and the list was read to its end: none is this one.
        Assert.Null(await client.GetWithdrawalAsync(null, "xp1abc", "USDT"));

        // The one that was asked for is still picked out of such a list.
        var byId = await client.GetWithdrawalAsync("w2", "xp1abc", "USDT");
        Assert.NotNull(byId);
        Assert.Equal(2m, byId.Amount);
        var byClientId = await client.GetWithdrawalAsync(null, "xp1zzz", "USDT");
        Assert.NotNull(byClientId);
        Assert.Equal("w1", byClientId.WithdrawalId);
    }

    [Theory]
    // A record that does not show a client id may be the one asked about.
    [InlineData("""[{"id":"w3","currency":"USDT","amount":"3","fee":"1","txid":"ccc","status":"DONE"}]""")]
    // Two withdrawals under one client id.
    [InlineData("""[{"id":"w1","amount":"1","status":"DONE","withdraw_order_id":"xp1abc"},{"id":"w2","amount":"1","status":"REQUEST","withdraw_order_id":"xp1abc"}]""")]
    // The withdrawal is listed, but its record cannot be read.
    [InlineData("""[{"amount":"1","status":"DONE","withdraw_order_id":"xp1abc"}]""")]
    [InlineData("""[{"id":"w1","amount":"much","status":"DONE","withdraw_order_id":"xp1abc"}]""")]
    // An answer that is no list, and a list of something else.
    [InlineData("{}")]
    [InlineData("""{"label":"SOMETHING","message":"went wrong"}""")]
    [InlineData("null")]
    [InlineData("""["w64413318"]""")]
    public async Task A_withdrawal_list_that_cannot_tell_is_no_proof_that_nothing_was_sent(string list)
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", list));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT")));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""["w64413318"]""")]
    // The withdrawal under the id carries another client id than the one asked about.
    [InlineData("""[{"id":"w64413318","amount":"1","status":"DONE","withdraw_order_id":"xp1zzz"}]""")]
    [InlineData("""[{"id":"w64413318","amount":"much","status":"DONE","withdraw_order_id":"xp1abc"}]""")]
    public async Task A_withdrawal_list_that_cannot_tell_is_no_answer_by_id_either(string list)
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", list));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync("w64413318", "xp1abc", "USDT")));
    }

    [Fact]
    public async Task One_withdrawal_listed_twice_is_one_withdrawal()
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", $"[{Withdrawal},{Withdrawal}]"));
        Assert.Equal("w64413318", (await client.GetWithdrawalAsync(null, "xp1abc", "USDT"))!.WithdrawalId);
        // Read by its id, the client id is not needed.
        Assert.Equal(WithdrawalState.Completed, (await client.GetWithdrawalAsync("w64413318", "", "USDT"))!.State);
    }

    [Fact]
    public async Task A_withdrawal_list_that_does_not_move_on_or_does_not_end_is_not_read_for_ever()
    {
        static string Rows(int count, int firstId) => string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":"w{{i}}","currency":"USDT","amount":"1","fee":"1","status":"DONE","withdraw_order_id":"other{{i}}"}"""));

        var stuck = new FakeHttp().On("/wallet/withdrawals", $"[{Rows(GateClient.WithdrawalPageSize, 0)}]");
        var (client, _) = Create(stuck);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        AssertOpen(ex);
        Assert.Contains("did not move on", ex.Message);
        Assert.Equal(["0", "100"], stuck.Requests.Select(r => r.Query("offset")));

        var endless = new FakeHttp().On(r => $"[{Rows(GateClient.WithdrawalPageSize, int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["offset"]!) * 10)}]");
        var (reader, _) = Create(endless);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => reader.GetWithdrawalAsync(null, "xp1abc", "USDT"));
        AssertOpen(ex);
        Assert.Contains("did not end", ex.Message);
        Assert.Equal(GateClient.MaxLookupPages, endless.Requests.Count);
    }

    [Fact]
    public async Task The_withdrawal_list_is_read_to_its_end()
    {
        static string Rows(int count, int firstId) => string.Join(",", Enumerable.Range(firstId, count).Select(i =>
            $$"""{"id":"w{{i}}","currency":"USDT","amount":"1","fee":"1","status":"DONE","withdraw_order_id":"other{{i}}"}"""));

        var http = new FakeHttp().On(r => r.RequestUri!.Query.EndsWith("offset=0", StringComparison.Ordinal)
            ? $"[{Rows(GateClient.WithdrawalPageSize, 0)}]"
            : $"[{Rows(2, 1000)},{Withdrawal}]");
        var (client, _) = Create(http);
        var status = await client.GetWithdrawalAsync(null, "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal("w64413318", status.WithdrawalId);
        Assert.Equal(["0", "100"], http.Requests.Select(r => r.Query("offset")));
    }

    [Fact]
    public async Task An_error_from_the_withdrawal_list_is_no_proof_that_nothing_was_sent()
    {
        var (client, _) = Create(new FakeHttp().On("/wallet/withdrawals", """{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetWithdrawalAsync(null, "xp1abc", "USDT"));
    }

    [Fact]
    public async Task A_lookup_without_any_id_is_refused_before_any_request()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetWithdrawalAsync(null, " ", "USDT"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetOrderAsync(Market, null, ""));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Gate_TR_looks_withdrawals_up_on_its_own_host()
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/withdrawals", $"[{Withdrawal}]"), "tr");
        var status = await client.GetWithdrawalAsync("w64413318", "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal(WithdrawalState.Completed, status.State);
        Assert.Equal("api.gate.tr", Assert.Single(http.Requests).Uri.Host);
    }

    private static readonly WithdrawalRequest Payout = new()
    {
        Asset = "USDT", Chain = "TRX", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc"
    };

    private const string OrderPath = "/api/v4/spot/orders";
    private const string WithdrawPath = "/api/v4/withdrawals";

    /// <summary>A fake that answers the public read before a withdrawal and then the withdrawal itself.</summary>
    private static FakeHttp Withdrawing(string answer, HttpStatusCode status = HttpStatusCode.OK) =>
        new FakeHttp().On("/wallet/currency_chains", "[]").On(WithdrawPath, answer, status);

    private static int Posts(FakeHttp http) => http.Requests.Count(r => r.Method == HttpMethod.Post);

    public static TheoryData<HttpStatusCode, string> ServerFaults()
    {
        var data = new TheoryData<HttpStatusCode, string>();
        foreach (var status in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout, HttpStatusCode.RequestTimeout })
        {
            foreach (var body in new[]
                     {
                         "<html><body>Bad gateway</body></html>",
                         """{"label":"SERVER_ERROR","message":"Internal server error"}""",
                         // Words of a refusal from a server that is failing are no refusal.
                         """{"label":"BALANCE_NOT_ENOUGH","message":"Not enough balance"}""",
                         "{}",
                         ""
                     })
                data.Add(status, body);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_server_fault_on_a_sale_leaves_open_what_was_sold(HttpStatusCode status, string body)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, body, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale));
        AssertOpen(ex);
        Assert.Equal(status, ex.HttpStatus);
        // Sent once, never again.
        Assert.Single(http.Requests);
    }

    [Theory]
    [MemberData(nameof(ServerFaults))]
    public async Task A_server_fault_on_a_withdrawal_leaves_open_what_was_sent(HttpStatusCode status, string body)
    {
        var (client, http) = Create(Withdrawing(body, status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout));
        AssertOpen(ex);
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(1, Posts(http));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html><body>OK</body></html>")]
    [InlineData("""{"id":"1852454420","text":"t-xp1abc","status":"clo""")]
    public async Task A_success_answer_that_cannot_be_read_leaves_the_outcome_open(string body)
    {
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.Created })
        {
            var (seller, selling) = Create(new FakeHttp().On(OrderPath, body, status));
            AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => seller.SellMarketAsync(Sale)));
            Assert.Single(selling.Requests);

            var (sender, sending) = Create(Withdrawing(body, status));
            AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => sender.WithdrawAsync(Payout)));
            Assert.Equal(1, Posts(sending));
        }
    }

    [Theory]
    // Gate took the request and its answer names no order or withdrawal.
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"status":"open"}""")]
    [InlineData("""{"id":"","status":"open"}""")]
    [InlineData("""{"id":null,"status":"open"}""")]
    // An error text under a success status says neither yes nor no.
    [InlineData("""{"label":"BALANCE_NOT_ENOUGH","message":"Not enough balance"}""")]
    public async Task An_accepted_request_whose_answer_names_no_id_leaves_the_outcome_open(string body)
    {
        var (seller, selling) = Create(new FakeHttp().On(OrderPath, body, HttpStatusCode.Created));
        var sale = await Assert.ThrowsAsync<ExchangeApiException>(() => seller.SellMarketAsync(Sale));
        AssertOpen(sale);
        Assert.Contains("without an order id", sale.Message);
        Assert.Single(selling.Requests);

        var (sender, sending) = Create(Withdrawing(body));
        var withdrawal = await Assert.ThrowsAsync<ExchangeApiException>(() => sender.WithdrawAsync(Payout));
        AssertOpen(withdrawal);
        Assert.Contains("without a withdrawal id", withdrawal.Message);
        Assert.Equal(1, Posts(sending));
    }

    [Theory]
    // Another label, a purchase, another market: not the order that was sent.
    [InlineData("""{"id":"1","text":"t-xp1zzz","status":"closed","currency_pair":"ETH_USDT","side":"sell","filled_amount":"0.1234","filled_total":"370.2"}""")]
    [InlineData("""{"id":"1","text":"t-xp1abc","status":"closed","currency_pair":"ETH_USDT","side":"buy","filled_amount":"0.1234","filled_total":"370.2"}""")]
    [InlineData("""{"id":"1","text":"t-xp1abc","status":"closed","currency_pair":"BTC_USDT","side":"sell","filled_amount":"0.1234","filled_total":"370.2"}""")]
    // A figure that cannot be read.
    [InlineData("""{"id":"1","text":"t-xp1abc","status":"closed","currency_pair":"ETH_USDT","side":"sell","filled_amount":"0.1234","filled_total":"n/a"}""")]
    [InlineData("""{"id":"1","text":"t-xp1abc","status":"closed","currency_pair":"ETH_USDT","side":"sell","filled_amount":"some","filled_total":"370.2"}""")]
    public async Task An_accepted_sale_whose_answer_is_not_that_sale_leaves_open_what_was_sold(string body)
    {
        var (client, http) = Create(new FakeHttp().On(OrderPath, body, HttpStatusCode.Created));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.SellMarketAsync(Sale)));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_sale_answer_that_leaves_out_what_it_need_not_say_is_still_the_sale()
    {
        // No label, side or market in the answer: nothing contradicts the order that was sent.
        var (client, _) = Create(new FakeHttp().On(OrderPath, """{"id":"1","status":"closed","filled_amount":"0.1234","filled_total":"370.2"}""", HttpStatusCode.Created));
        var result = await client.SellMarketAsync(Sale);
        Assert.Equal("1", result.OrderId);
        Assert.Equal(SpotOrderState.Done, result.State);

        // Sold, but the answer does not say for how much: the order lookup has to tell.
        var (bare, _) = Create(new FakeHttp().On(OrderPath, """{"id":"2","text":"t-xp1abc","status":"closed","side":"sell","filled_amount":"0.1234"}""", HttpStatusCode.Created));
        var open = await bare.SellMarketAsync(Sale);
        Assert.Equal(SpotOrderState.Pending, open.State);
        Assert.Equal(0.1234m, open.Sold);
        Assert.Equal(0m, open.Received);
    }

    [Fact]
    public async Task An_accepted_withdrawal_that_names_another_client_id_leaves_the_outcome_open()
    {
        var (client, http) = Create(Withdrawing("""{"id":"w1","status":"REQUEST","withdraw_order_id":"xp1zzz"}"""));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout)));
        Assert.Equal(1, Posts(http));

        // An answer that echoes no client id, or an empty one, is the withdrawal that was sent.
        var (plain, _) = Create(Withdrawing("""{"id":"w2","status":"REQUEST","withdraw_order_id":""}"""));
        Assert.Equal("w2", (await plain.WithdrawAsync(Payout)).WithdrawalId);
    }

    [Theory]
    // Gate's labels for a fault on its own side do not say that the request was turned down.
    [InlineData("INTERNAL", "Internal server error", HttpStatusCode.BadRequest)]
    [InlineData("SERVER_ERROR", "Internal server error", HttpStatusCode.BadRequest)]
    [InlineData("TOO_BUSY", "Server is too busy at the moment", HttpStatusCode.TooManyRequests)]
    [InlineData("server_error", "Internal server error", HttpStatusCode.Conflict)]
    public async Task Gates_own_words_for_a_fault_on_its_side_leave_the_outcome_open(string label, string message, HttpStatusCode status)
    {
        var answer = $$"""{"label":"{{label}}","message":"{{message}}"}""";
        var (seller, selling) = Create(new FakeHttp().On(OrderPath, answer, status));
        var sale = await Assert.ThrowsAsync<ExchangeApiException>(() => seller.SellMarketAsync(Sale));
        AssertOpen(sale);
        Assert.Equal(label, sale.Code);
        Assert.Single(selling.Requests);

        var (sender, sending) = Create(Withdrawing(answer, status));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => sender.WithdrawAsync(Payout)));
        Assert.Equal(1, Posts(sending));
    }

    [Theory]
    [InlineData("BALANCE_NOT_ENOUGH", "Not enough balance", HttpStatusCode.BadRequest)]
    [InlineData("ADDRESS_NOT_USED", "Address never being used in web console", HttpStatusCode.BadRequest)]
    [InlineData("WITHDRAWAL_OVER_LIMIT", "Reaching withdrawal limit", HttpStatusCode.BadRequest)]
    [InlineData("API_WITHDRAW_DISABLED", "API withdrawal operation is disabled temporarily", HttpStatusCode.Forbidden)]
    [InlineData("TOO_FAST", "Withdrawing request exceeds frequency limit", HttpStatusCode.TooManyRequests)]
    [InlineData("INVALID_KEY", "Invalid key provided", HttpStatusCode.Unauthorized)]
    public async Task A_refused_withdrawal_proves_that_nothing_was_sent(string label, string message, HttpStatusCode status)
    {
        var (client, http) = Create(Withdrawing($$"""{"label":"{{label}}","message":"{{message}}"}""", status));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout));
        Assert.Equal(label, ex.Code);
        Assert.Equal(status, ex.HttpStatus);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(1, Posts(http));
    }

    [Theory]
    // Labels by which Gate may say that the request was made before.
    [InlineData("REPEATED_CREATION", "Repeated creation")]
    [InlineData("DUPLICATE_REQUEST", "Duplicate request")]
    [InlineData("ORDER_EXISTS", "Order already exists, do not resubmit")]
    public async Task A_sale_turned_down_as_made_before_is_answered_with_the_first_order(string label, string message)
    {
        var refusal = $$"""{"label":"{{label}}","message":"{{message}}"}""";
        // The first order is found by its label: that is what became of this client id.
        var (client, http) = Create(Lookup(finished: $"[{SoldOrder}]").On(OrderPath, refusal, HttpStatusCode.BadRequest));
        var order = await client.SellMarketAsync(Sale);
        Assert.Equal("1852454420", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(1, Posts(http));

        // No order under the label, or a lookup that cannot tell: not "nothing was sold".
        var (none, noneHttp) = Create(Lookup().On(OrderPath, refusal, HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => none.SellMarketAsync(Sale));
        AssertOpen(ex);
        Assert.Equal(label, ex.Code);
        Assert.Equal(1, Posts(noneHttp));

        var (failing, failingHttp) = Create(new FakeHttp()
            .On("/spot/orders/t-", """{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests)
            .On(OrderPath, refusal, HttpStatusCode.BadRequest));
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => failing.SellMarketAsync(Sale));
        AssertOpen(ex);
        Assert.Equal(label, ex.Code);
        Assert.Equal(1, Posts(failingHttp));
    }

    [Theory]
    [InlineData("DUPLICATE_REQUEST", "Duplicate request")]
    [InlineData("ORDER_EXISTS", "Order already exists, do not resubmit")]
    [InlineData("REPEATED_CREATION", "Repeated creation")]
    public async Task A_withdrawal_turned_down_as_made_before_is_answered_with_the_first_withdrawal(string label, string message)
    {
        var refusal = $$"""{"label":"{{label}}","message":"{{message}}"}""";
        var (client, http) = Create(Withdrawing(refusal, HttpStatusCode.BadRequest).On("/wallet/withdrawals", $"[{Withdrawal}]"));
        Assert.Equal("w64413318", (await client.WithdrawAsync(Payout)).WithdrawalId);
        Assert.Equal(1, Posts(http));
        Assert.Equal("xp1abc", http.Requests[^1].Query("withdraw_order_id"));

        // No withdrawal under the client id, or a list that cannot tell: not "nothing was sent".
        foreach (var list in new[] { "[]", "{}" })
        {
            var (none, noneHttp) = Create(Withdrawing(refusal, HttpStatusCode.BadRequest).On("/wallet/withdrawals", list));
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => none.WithdrawAsync(Payout));
            AssertOpen(ex);
            Assert.Equal(label, ex.Code);
            Assert.Equal(1, Posts(noneHttp));
        }
        var (failing, _) = Create(Withdrawing(refusal, HttpStatusCode.BadRequest)
            .On("/wallet/withdrawals", """{"label":"INVALID_KEY","message":"Invalid key provided"}""", HttpStatusCode.Unauthorized));
        AssertOpen(await Assert.ThrowsAsync<ExchangeApiException>(() => failing.WithdrawAsync(Payout)));
    }

    [Fact]
    public async Task A_dropped_connection_is_not_a_refusal()
    {
        var selling = new FakeHttp().On(_ => throw new HttpRequestException("The connection was reset."));
        var (seller, _) = Create(selling);
        var sale = await Assert.ThrowsAsync<HttpRequestException>(() => seller.SellMarketAsync(Sale));
        Assert.False(ExchangeApiException.IsRefusal(sale));
        Assert.Single(selling.Requests);

        var sending = new FakeHttp().On("/wallet/currency_chains", "[]").On(_ => throw new HttpRequestException("The connection was reset."));
        var (sender, _) = Create(sending);
        var withdrawal = await Assert.ThrowsAsync<HttpRequestException>(() => sender.WithdrawAsync(Payout));
        Assert.False(ExchangeApiException.IsRefusal(withdrawal));
        Assert.Equal(1, Posts(sending));
    }

    [Theory]
    [InlineData("""{"label":"SERVER_ERROR","message":"Internal server error"}""", HttpStatusCode.InternalServerError)]
    [InlineData("""{"label":"TOO_MANY_REQUESTS","message":"Request Rate limit Exceeded"}""", HttpStatusCode.TooManyRequests)]
    [InlineData("<html>Bad gateway</html>", HttpStatusCode.BadGateway)]
    public async Task A_read_that_fails_before_a_withdrawal_means_that_nothing_was_sent(string answer, HttpStatusCode status)
    {
        var (client, http) = Create(new FakeHttp().On("/wallet/currency_chains", answer, status).On(WithdrawPath, """{"id":"w1","status":"REQUEST"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout));
        // The withdrawal never left, so this is a refusal and not an open outcome.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(0, Posts(http));
    }

    [Fact]
    public async Task A_connection_that_drops_before_a_withdrawal_means_that_nothing_was_sent()
    {
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath.EndsWith("/wallet/currency_chains", StringComparison.Ordinal)
            ? throw new HttpRequestException("The connection was reset by secret456.")
            : """{"id":"w1","status":"REQUEST"}""");
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Payout));
        Assert.False(ex.OutcomeUnknown);
        Assert.Contains("Nothing was sent", ex.Message);
        // The transport error's own words do not travel on.
        Assert.DoesNotContain("secret456", ex.Message);
        Assert.Equal(0, Posts(http));

        // A caller that cancels gets its cancellation back.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var (stopped, stoppedHttp) = Create(new FakeHttp().On(_ => throw new OperationCanceledException(cancelled.Token)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WithdrawAsync(Payout, cancelled.Token));
        Assert.Equal(0, Posts(stoppedHttp));
    }

    [Fact]
    public async Task A_withdrawal_without_a_client_id_is_refused_before_any_request()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.WithdrawAsync(Payout with { ClientId = " " }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("key\n123")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("key 123")]
    [InlineData("kéy123")]
    [InlineData("key\u0000123")]
    public async Task A_key_that_cannot_travel_in_a_header_is_refused_before_anything_is_sent(string apiKey)
    {
        var http = new FakeHttp().On(OrderPath, SoldOrder, HttpStatusCode.Created).On("/wallet/currency_chains", "[]").On(WithdrawPath, """{"id":"w1"}""");
        var client = new GateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Gate,
            Credentials = new ExchangeCredentials(apiKey, "secret456")
        }, new FixedTime(Now));
        foreach (var send in new Func<Task>[]
                 {
                     () => client.SellMarketAsync(Sale),
                     () => client.WithdrawAsync(Payout),
                     () => client.GetOrderAsync(Market, "28", "xp1abc"),
                     () => client.GetOrderAsync(Market, null, "xp1abc"),
                     () => client.GetWithdrawalAsync(null, "xp1abc", "USDT"),
                     () => client.GetTradingBalancesAsync(null),
                     () => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now })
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
}
