using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ExchangePay.Core.Exchanges.Coinbase;

namespace ExchangePay.Core.Tests;

/// <summary>Coinbase: finding a product of Advanced Trade, selling on it and reading the order.</summary>
public class CoinbaseTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string KeyName = "organizations/3e1a7c52-org/apiKeys/9b0d4f11-key";

    // A key made for the test run.
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Pem = Key.ExportECPrivateKeyPem();

    private static CoinbaseClient Create(FakeHttp http) =>
        new(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Coinbase,
            Credentials = new ExchangeCredentials(KeyName, Pem)
        }, new FixedTime(Now));

    /// <summary>Answers requests for exactly this path, whatever the query.</summary>
    private static FakeHttp Path(FakeHttp http, string path, string json, HttpMethod? method = null) =>
        http.On(r => r.RequestUri!.AbsolutePath == path && (method is null || r.Method == method) ? json : null);

    /// <summary>The "uri" claim of the token a request carried, after checking that the token is signed by the key.</summary>
    private static string SignedFor(RecordedRequest request)
    {
        var header = request.Headers["Authorization"];
        Assert.StartsWith("Bearer ", header);
        var jwt = header["Bearer ".Length..];
        Assert.True(CoinbaseSignerTests.Verifies(Key, jwt));
        Assert.Equal(KeyName, CoinbaseSignerTests.Part(jwt, 0).GetProperty("kid").GetString());
        return CoinbaseSignerTests.Part(jwt, 1).GetProperty("uri").GetString()!;
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket EthUsdc = new() { Symbol = "ETH-USDC", Base = "ETH", Quote = "USDC" };

    private const string ProductPath = "/api/v3/brokerage/products/ETH-USDC";
    private const string OrdersPath = "/api/v3/brokerage/orders";
    private const string OrderListPath = "/api/v3/brokerage/orders/historical/batch";
    private const string AccountsPath = "/api/v3/brokerage/accounts";

    // ---------- Markets ----------

    /// <summary>
    /// A product with the fields of the Get Product reference. The reference has no example answer and only
    /// placeholder values, so the values here are made up; the field names are the documented ones.
    /// </summary>
    private static string Product(string id = "ETH-USDC", string baseId = "ETH", string quoteId = "USDC", string status = "online",
        string type = "SPOT", string? switchedOn = null) =>
        $$"""
        {"product_id":"{{id}}","price":"3105.42","price_percentage_change_24h":"1.2","volume_24h":"1000","volume_percentage_change_24h":"0.5",
         "base_increment":"0.00000001","quote_increment":"0.01","quote_min_size":"1","quote_max_size":"150000000",
         "base_min_size":"0.00022","base_max_size":"42000","base_name":"Ethereum","quote_name":"USDC","watched":false,
         "is_disabled":{{Flag("is_disabled", switchedOn)}},"new":false,"status":"{{status}}",
         "cancel_only":{{Flag("cancel_only", switchedOn)}},"limit_only":{{Flag("limit_only", switchedOn)}},"post_only":{{Flag("post_only", switchedOn)}},
         "trading_disabled":{{Flag("trading_disabled", switchedOn)}},"auction_mode":{{Flag("auction_mode", switchedOn)}},
         "product_type":"{{type}}","quote_currency_id":"{{quoteId}}","base_currency_id":"{{baseId}}",
         "alias":"ETH-USD","alias_to":[],"base_display_symbol":"ETH","quote_display_symbol":"USD",
         "view_only":{{Flag("view_only", switchedOn)}},"price_increment":"0.01"}
        """;

    private static string Flag(string name, string? switchedOn) => name == switchedOn ? "true" : "false";

    [Fact]
    public async Task Market_is_the_product_of_the_two_assets_with_its_limits()
    {
        var http = Path(new FakeHttp(), ProductPath, Product());

        var market = await Create(http).GetSpotMarketAsync("eth", "usdc");

        Assert.NotNull(market);
        Assert.Equal("ETH-USDC", market.Symbol);
        Assert.Equal("ETH", market.Base);
        Assert.Equal("USDC", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.00022m, market.MinAmount);
        Assert.Equal(1m, market.MinValue);
        // The largest sizes the product takes, in the base and in the quote asset.
        Assert.Equal(42000m, market.MaxAmount);
        Assert.Equal(150000000m, market.MaxValue);
        Assert.Equal(0.00000001m, market.AmountStep);
        // Coinbase publishes a step, no number of decimals.
        Assert.Null(market.AmountDecimals);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        // Asked with the tradability flag, so the answer speaks for this account.
        Assert.Equal("https://api.coinbase.com/api/v3/brokerage/products/ETH-USDC?get_tradability_status=true", request.Uri.ToString());
        Assert.Equal("GET api.coinbase.com/api/v3/brokerage/products/ETH-USDC", SignedFor(request));
    }

    [Fact]
    public async Task A_product_coinbase_does_not_have_is_null()
    {
        var notFound = new FakeHttp().On(ProductPath,
            """{"error":"NOT_FOUND","error_details":"valid product_id is required","message":"valid product_id is required"}""", HttpStatusCode.NotFound);
        Assert.Null(await Create(notFound).GetSpotMarketAsync("ETH", "USDC"));

        var notTaken = new FakeHttp().On(ProductPath,
            """{"error":"INVALID_ARGUMENT","error_details":"ProductID is invalid","message":"ProductID is invalid"}""", HttpStatusCode.BadRequest);
        Assert.Null(await Create(notTaken).GetSpotMarketAsync("ETH", "USDC"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "UNAUTHENTICATED", true, false)]
    [InlineData(HttpStatusCode.Forbidden, "PERMISSION_DENIED", true, false)]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED", false, true)]
    [InlineData(HttpStatusCode.InternalServerError, "INTERNAL", false, false)]
    [InlineData(HttpStatusCode.BadRequest, "FAILED_PRECONDITION", false, false)]
    public async Task An_error_about_the_key_or_the_service_is_not_a_missing_market(HttpStatusCode status, string code, bool authentication, bool rateLimited)
    {
        var http = new FakeHttp().On(ProductPath, $$"""{"error":"{{code}}","message":"refused","error_details":"refused"}""", status);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetSpotMarketAsync("ETH", "USDC"));

        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code, ex.Code);
        Assert.Equal(authentication, ex.IsAuthenticationError);
        Assert.Equal(rateLimited, ex.IsRateLimited);
    }

    [Theory]
    [InlineData("is_disabled")]
    [InlineData("trading_disabled")]
    [InlineData("cancel_only")]
    // Limit orders only: a market order would be refused.
    [InlineData("limit_only")]
    [InlineData("post_only")]
    [InlineData("auction_mode")]
    // With the tradability flag: this account may look but not trade.
    [InlineData("view_only")]
    public void A_product_that_does_not_trade_for_this_account_is_null(string switchedOn)
    {
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(switchedOn: switchedOn)), "ETH", "USDC"));
        Assert.NotNull(CoinbaseClient.ParseMarket(Parse(Product()), "ETH", "USDC"));
    }

    [Fact]
    public void A_product_that_is_not_the_spot_market_asked_for_is_null()
    {
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(status: "delisted")), "ETH", "USDC"));
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(type: "FUTURE")), "ETH", "USDC"));
        // Another product in place of the one asked for would pay out another asset.
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(id: "ETH-USD", quoteId: "USD")), "ETH", "USDC"));
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(quoteId: "USD")), "ETH", "USDC"));
        Assert.Null(CoinbaseClient.ParseMarket(Parse(Product(baseId: "WETH")), "ETH", "USDC"));
        Assert.Null(CoinbaseClient.ParseMarket(Parse("{}"), "ETH", "USDC"));
    }

    [Fact]
    public void Limits_coinbase_does_not_publish_stay_empty()
    {
        var market = CoinbaseClient.ParseMarket(Parse("""{"product_id":"SOL-USDC","base_min_size":"0","quote_min_size":""}"""), "SOL", "USDC");

        Assert.NotNull(market);
        Assert.Equal("SOL-USDC", market.Symbol);
        Assert.Null(market.MinAmount);
        Assert.Null(market.MinValue);
        Assert.Null(market.MaxAmount);
        Assert.Null(market.MaxValue);
        Assert.Null(market.AmountStep);
        Assert.Null(market.AmountDecimals);

        var zero = CoinbaseClient.ParseMarket(Parse("""{"product_id":"SOL-USDC","base_max_size":"0","quote_max_size":"-1"}"""), "SOL", "USDC");
        Assert.NotNull(zero);
        Assert.Null(zero.MaxAmount);
        Assert.Null(zero.MaxValue);
    }

    // ---------- Balances ----------

    /// <summary>
    /// An account with the fields of the List Accounts reference, which has no example answer. The values are
    /// made up, apart from the reference's own example values "BTC Wallet", 1.23 and the cursor 789100.
    /// </summary>
    private static string Account(string currency, string available, string type = "ACCOUNT_TYPE_CRYPTO", bool active = true, bool ready = true,
        string platform = "ACCOUNT_PLATFORM_CONSUMER", string? id = null) =>
        $$"""
        {"uuid":"{{id ?? $"{currency}-{available}-{type}"}}","name":"{{currency}} Wallet","currency":"{{currency}}",
         "available_balance":{"value":"{{available}}","currency":"{{currency}}"},"default":true,"active":{{(active ? "true" : "false")}},
         "created_at":"2021-05-31T09:59:59Z","updated_at":"2021-05-31T09:59:59Z","deleted_at":null,"type":"{{type}}","ready":{{(ready ? "true" : "false")}},
         "hold":{"value":"0.5","currency":"{{currency}}"},"retail_portfolio_id":"b87a2d3f-8a1e-49b3-a4ea-402d8c389aca","platform":"{{platform}}"}
        """;

    private static string Accounts(bool hasNext, string cursor, params string[] accounts) =>
        "{\"accounts\":[" + string.Join(",", accounts) + "],\"has_next\":" + (hasNext ? "true" : "false") + ",\"cursor\":\"" + cursor + "\",\"size\":" + accounts.Length + "}";

    [Fact]
    public async Task Trading_balances_are_what_the_spot_accounts_have_available()
    {
        var http = new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath != AccountsPath)
                return null;
            return r.RequestUri.Query.Contains("cursor=789100", StringComparison.Ordinal)
                ? Accounts(false, "", Account("ETH", "2.5"), Account("USDC", "0"), Account("SOL", "7", platform: "ACCOUNT_PLATFORM_INTX"))
                : Accounts(true, "789100",
                    Account("BTC", "1.23"),
                    Account("BTC", "0.27"),
                    Account("USD", "500", type: "ACCOUNT_TYPE_FIAT"),
                    Account("BTC", "9", type: "ACCOUNT_TYPE_VAULT"),
                    Account("BTC", "9", type: "ACCOUNT_TYPE_PERP_FUTURES", platform: "ACCOUNT_PLATFORM_CFM_CONSUMER"),
                    Account("DOGE", "100", active: false),
                    Account("LTC", "3", ready: false));
        });
        var client = Create(http);

        var balances = await client.GetTradingBalancesAsync(null);

        // What open orders hold, what sits in a vault and what belongs to other products cannot be sold.
        Assert.Equal(2, balances.Count);
        Assert.Equal(1.5m, balances.Single(b => b.Asset == "BTC").Available);
        Assert.Equal(2.5m, balances.Single(b => b.Asset == "ETH").Available);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("https://api.coinbase.com/api/v3/brokerage/accounts?limit=250", http.Requests[0].Uri.ToString());
        Assert.Equal("https://api.coinbase.com/api/v3/brokerage/accounts?limit=250&cursor=789100", http.Requests[1].Uri.ToString());
        // The query is not part of what the token names.
        Assert.All(http.Requests, r => Assert.Equal("GET api.coinbase.com/api/v3/brokerage/accounts", SignedFor(r)));

        var onlyEth = await client.GetTradingBalancesAsync(["eth"]);
        Assert.Equal(new AssetBalance("ETH", 2.5m), Assert.Single(onlyEth));
    }

    [Fact]
    public async Task An_account_list_that_never_ends_is_not_read_forever()
    {
        var http = Path(new FakeHttp(), AccountsPath, Accounts(true, "same", Account("BTC", "1.23")));

        var balances = await Create(http).GetTradingBalancesAsync(null);

        // The cursor came back a second time: the second page is the last one read, and the account it
        // repeats is counted once.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(1.23m, Assert.Single(balances).Available);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"accounts":null,"has_next":false}""")]
    [InlineData("""{"accounts":{},"has_next":false}""")]
    public async Task An_account_list_that_cannot_be_read_is_an_error_and_not_an_empty_account(string answer)
    {
        var http = Path(new FakeHttp(), AccountsPath, answer);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetTradingBalancesAsync(null));

        Assert.Contains("no list of accounts", ex.Message);

        // An account that holds nothing is an empty list, and that is an answer.
        var empty = Path(new FakeHttp(), AccountsPath, Accounts(false, ""));
        Assert.Empty(await Create(empty).GetTradingBalancesAsync(null));
    }

    [Fact]
    public async Task There_is_one_wallet_and_still_no_sending()
    {
        var client = Create(new FakeHttp());

        Assert.True(client.SupportsTrading);
        Assert.False(client.HasSeparateTradingWallet);
        Assert.False(client.SupportsWithdrawal);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetBalancesAsync(null));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetWithdrawalAsync("w1", "xp1abc", "USDC"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "ETH", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "xp1abc", "ETH"));
    }

    // ---------- Selling ----------

    // The answer to a created order that Coinbase's Advanced Trade FAQ quotes: a market purchase of BTC-USD.
    private const string CreatedExample = """
        {"success":true,"failure_reason":"UNKNOWN_FAILURE_REASON","order_id":"62475e97-7485-45eb-a5ac-594805fa2748",
         "success_response":{"order_id":"62475e97-7485-45eb-a5ac-594805fa2748","product_id":"BTC-USD","side":"BUY","client_order_id":"12345678"},
         "order_configuration":{"market_market_ioc":{"quote_size":"1.0"}}}
        """;

    /// <summary>The same answer for a market sale, as the reference describes it.</summary>
    private static string Created(string product = "ETH-USDC", string side = "SELL", string clientId = "xp1c0ffee") =>
        $$"""
        {"success":true,"failure_reason":"UNKNOWN_FAILURE_REASON","order_id":"62475e97-7485-45eb-a5ac-594805fa2748",
         "success_response":{"order_id":"62475e97-7485-45eb-a5ac-594805fa2748","product_id":"{{product}}","side":"{{side}}","client_order_id":"{{clientId}}"},
         "order_configuration":{"market_market_ioc":{"base_size":"0.4125"} } }
        """;

    /// <summary>A refused order: the fields of the reference with its example texts and a reason of its list.</summary>
    private static string Refused(string reason) =>
        $$"""
        {"success":false,"failure_reason":"UNKNOWN_FAILURE_REASON","order_id":"",
         "error_response":{"error":"UNKNOWN_FAILURE_REASON","message":"The order configuration was invalid","error_details":"Market orders cannot be placed with empty order sizes","preview_failure_reason":"UNKNOWN_PREVIEW_FAILURE_REASON","new_order_failure_reason":"{{reason}}"},
         "order_configuration":{"market_market_ioc":{"base_size":"0.4125"} } }
        """;

    private static SpotSellRequest Sell(decimal amount, string clientId = "xp1c0ffee") =>
        new() { Market = EthUsdc, Amount = amount, ClientId = clientId };

    [Fact]
    public async Task Sell_is_one_market_order_for_the_exact_amount_under_the_client_id()
    {
        var http = Path(new FakeHttp(), OrdersPath, Created(), HttpMethod.Post);

        var result = await Create(http).SellMarketAsync(Sell(0.4125m));

        // Coinbase answers with the order's id only. What it sold is read afterwards.
        Assert.Equal("62475e97-7485-45eb-a5ac-594805fa2748", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Equal(0m, result.Received);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.coinbase.com/api/v3/brokerage/orders", request.Uri.ToString());
        // A market order that sells the base amount and cancels what it cannot fill at once. Nothing else.
        Assert.Equal(
            """{"client_order_id":"xp1c0ffee","product_id":"ETH-USDC","side":"SELL","order_configuration":{"market_market_ioc":{"base_size":"0.4125"}}}""",
            request.Body);
        Assert.Equal("POST api.coinbase.com/api/v3/brokerage/orders", SignedFor(request));
        Assert.Equal(CoinbaseClient.ApiVersion, request.Headers["CB-VERSION"]);
        Assert.DoesNotContain("PRIVATE KEY", request.Body);
    }

    [Fact]
    public async Task Sell_sends_the_amount_as_it_was_given()
    {
        var http = Path(new FakeHttp(), OrdersPath, Created(), HttpMethod.Post);
        var client = Create(http);

        await client.SellMarketAsync(Sell(0.123456789012m));
        await client.SellMarketAsync(Sell(1500m));
        await client.SellMarketAsync(Sell(0.10000000m));

        // Not rounded and not cut. Zeros at the end that change nothing are not part of the amount.
        Assert.Contains("\"base_size\":\"0.123456789012\"", http.Requests[0].Body);
        Assert.Contains("\"base_size\":\"1500\"", http.Requests[1].Body);
        Assert.Contains("\"base_size\":\"0.1\"", http.Requests[2].Body);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Sell_refuses_an_amount_that_is_not_positive(int amount)
    {
        var http = new FakeHttp();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Create(http).SellMarketAsync(Sell(amount)));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Sell_needs_a_client_id_and_a_market_name()
    {
        var http = new FakeHttp();
        var client = Create(http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(Sell(1m, "")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(
            new SpotSellRequest { Market = EthUsdc with { Symbol = " " }, Amount = 1m, ClientId = "xp1abc" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    // Reasons of the reference's list that a sale can meet.
    [InlineData("INSUFFICIENT_FUND")]
    [InlineData("INSUFFICIENT_FUNDS")]
    [InlineData("INVALID_SIZE_PRECISION")]
    [InlineData("INVALID_PRODUCT_ID")]
    [InlineData("INVALID_NO_LIQUIDITY")]
    [InlineData("ORDER_ENTRY_DISABLED")]
    [InlineData("INELIGIBLE_PAIR")]
    [InlineData("UNTRADABLE_PRODUCT")]
    [InlineData("GEOFENCING_RESTRICTION")]
    [InlineData("TRADING_DISABLED")]
    [InlineData("PRODUCT_TRADING_HALTED")]
    [InlineData("UNSUPPORTED_ORDER_CONFIGURATION")]
    [InlineData("INVALID_REQUEST")]
    [InlineData("COMMANDER_REJECTED_NEW_ORDER")]
    public async Task A_refused_order_is_an_error_with_coinbases_reason(string reason)
    {
        // Coinbase answers HTTP 200 for an order it did not take.
        var http = Path(new FakeHttp(), OrdersPath, Refused(reason), HttpMethod.Post);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal(reason, ex.Code);
        // What Coinbase says in "message" and what it adds in "error_details", both.
        Assert.Equal("The order configuration was invalid (Market orders cannot be placed with empty order sizes)", ex.ExchangeMessage);
        Assert.False(ex.IsRateLimited);
        Assert.False(ex.IsAuthenticationError);
        // Coinbase said no and why: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.DoesNotContain("PRIVATE KEY", ex.Message);
        // One request: a refused order is not tried again, and nothing is looked up.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_refusal_in_the_older_shape_is_read_too()
    {
        var http = Path(new FakeHttp(), OrdersPath,
            """{"success":false,"failure_reason":"INSUFFICIENT_FUND","error_response":{"error":"INSUFFICIENT_FUND","error_details":"Insufficient balance in source account"}}""",
            HttpMethod.Post);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal("INSUFFICIENT_FUND", ex.Code);
        Assert.Equal("Insufficient balance in source account", ex.ExchangeMessage);
        Assert.False(ex.OutcomeUnknown);

        // An answer that carries the refusal and leaves "success" out.
        var bare = Path(new FakeHttp(), OrdersPath,
            """{"error_response":{"message":"Insufficient balance in source account","new_order_failure_reason":"INSUFFICIENT_FUND"}}""", HttpMethod.Post);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(bare).SellMarketAsync(Sell(0.4125m)));
        Assert.Equal("INSUFFICIENT_FUND", ex.Code);
        Assert.False(ex.OutcomeUnknown);

        // The filler stands in the field the reference names and the reason in the older one: the reason counts.
        var mixed = Path(new FakeHttp(), OrdersPath,
            """{"success":false,"error_response":{"error":"INSUFFICIENT_FUND","message":"Insufficient balance in source account","new_order_failure_reason":"UNKNOWN_FAILURE_REASON"}}""",
            HttpMethod.Post);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(mixed).SellMarketAsync(Sell(0.4125m)));
        Assert.Equal("INSUFFICIENT_FUND", ex.Code);
        Assert.False(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "UNAUTHENTICATED", true, false)]
    // A key without "Trade".
    [InlineData(HttpStatusCode.Forbidden, "PERMISSION_DENIED", true, false)]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED", false, true)]
    public async Task An_http_error_on_the_order_keeps_its_status(HttpStatusCode status, string code, bool authentication, bool rateLimited)
    {
        var http = new FakeHttp().On(OrdersPath, $$"""{"error":"{{code}}","message":"refused","error_details":"refused"}""", status);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code, ex.Code);
        Assert.Equal(authentication, ex.IsAuthenticationError);
        Assert.Equal(rateLimited, ex.IsRateLimited);
    }

    [Fact]
    public async Task An_answer_that_names_an_order_of_another_kind_is_not_this_sale_and_no_refusal()
    {
        // Coinbase's own example answer is a purchase of BTC-USD. Had it come back for a sale of ETH-USDC,
        // the client id would belong to that older order. That nothing was sold now is what Coinbase
        // documents for a repeated id, and nothing here takes it for proven.
        var purchase = Path(new FakeHttp(), OrdersPath, CreatedExample, HttpMethod.Post);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(purchase).SellMarketAsync(Sell(0.4125m, "12345678")));
        Assert.Contains("not a sell order", ex.Message);
        Assert.Contains("62475e97-7485-45eb-a5ac-594805fa2748", ex.Message);
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(purchase.Requests);

        var otherSide = Path(new FakeHttp(), OrdersPath, Created(side: "BUY"), HttpMethod.Post);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(otherSide).SellMarketAsync(Sell(0.4125m)));
        Assert.Contains("not a sell order", ex.Message);
        Assert.True(ex.OutcomeUnknown);

        var otherClientId = Path(new FakeHttp(), OrdersPath, Created(clientId: "xp1other"), HttpMethod.Post);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(otherClientId).SellMarketAsync(Sell(0.4125m)));
        Assert.Contains("another client id", ex.Message);
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(otherClientId.Requests);
    }

    // ---------- One book under two product names ----------

    /// <summary>The product of the market, naming the product it shares its book with.</summary>
    private static string ProductWithAlias(string alias, string aliasTo = "[]") =>
        Product().Replace("\"alias\":\"ETH-USD\",\"alias_to\":[]", $"\"alias\":\"{alias}\",\"alias_to\":{aliasTo}");

    [Theory]
    // ETH-USDC is traded on the book of ETH-USD: "Product id for the corresponding unified book".
    [InlineData("ETH-USD", "[]")]
    [InlineData("eth-usd", "[]")]
    // The other direction: "Product ids that this product serves as an alias for".
    [InlineData("", "[\"ETH-EUR\",\"ETH-USD\"]")]
    public async Task An_order_answered_under_the_name_of_the_shared_book_is_the_sale(string alias, string aliasTo)
    {
        var http = Path(new FakeHttp(), OrdersPath, Created(product: "ETH-USD"), HttpMethod.Post);
        Path(http, ProductPath, ProductWithAlias(alias, aliasTo));

        var result = await Create(http).SellMarketAsync(Sell(0.4125m));

        Assert.Equal("62475e97-7485-45eb-a5ac-594805fa2748", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
        // The order went out once. The product was read afterwards, to see what ETH-USD is to ETH-USDC.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(HttpMethod.Post, http.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, http.Requests[1].Method);
        Assert.Equal("https://api.coinbase.com/api/v3/brokerage/products/ETH-USDC", http.Requests[1].Uri.ToString());
    }

    [Fact]
    public async Task An_order_answered_under_an_unrelated_product_leaves_the_outcome_open()
    {
        // The product of the market names another partner, or none.
        foreach (var product in new[] { ProductWithAlias("ETH-EUR"), ProductWithAlias(""), Product(id: "ETH-USD"), "{}" })
        {
            var http = Path(new FakeHttp(), OrdersPath, Created(product: "ETH-USDT"), HttpMethod.Post);
            Path(http, ProductPath, product);

            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

            // An order exists under the client id. It may be this sale under a name not known here.
            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            Assert.Contains("ETH-USDT", ex.Message);
            Assert.Contains("62475e97-7485-45eb-a5ac-594805fa2748", ex.Message);
            Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NOT_FOUND")]
    [InlineData(HttpStatusCode.Forbidden, "PERMISSION_DENIED")]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED")]
    [InlineData(HttpStatusCode.InternalServerError, "INTERNAL")]
    public async Task A_product_that_cannot_be_read_after_the_order_is_no_refusal(HttpStatusCode status, string code)
    {
        var http = Path(new FakeHttp(), OrdersPath, Created(product: "ETH-USD"), HttpMethod.Post);
        http.On(ProductPath, $$"""{"error":"{{code}}","message":"refused"}""", status);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        // The order was taken. A read that fails afterwards must not look like "Coinbase said no".
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("ETH-USD", ex.Message);
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void Two_products_share_a_book_only_when_the_product_itself_says_so()
    {
        Assert.True(CoinbaseClient.SharesBook(Parse(ProductWithAlias("ETH-USD")), "ETH-USDC", "ETH-USD"));
        Assert.True(CoinbaseClient.SharesBook(Parse(ProductWithAlias("", "[\"ETH-USD\"]")), "eth-usdc", "ETH-USD"));
        Assert.False(CoinbaseClient.SharesBook(Parse(ProductWithAlias("ETH-USD")), "ETH-USDC", "ETH-USDT"));
        Assert.False(CoinbaseClient.SharesBook(Parse(ProductWithAlias("ETH-USD")), "ETH-USDC", ""));
        // An answer about another product says nothing about this one.
        Assert.False(CoinbaseClient.SharesBook(Parse(Product(id: "BTC-USDC")), "ETH-USDC", "ETH-USD"));
        Assert.False(CoinbaseClient.SharesBook(Parse("""{"product_id":"ETH-USDC","alias_to":"ETH-USD"}"""), "ETH-USDC", "ETH-USD"));
        Assert.False(CoinbaseClient.SharesBook(Parse("[]"), "ETH-USDC", "ETH-USD"));
    }

    [Fact]
    public async Task The_example_answer_is_accepted_for_the_order_it_describes()
    {
        // The same example, read as the answer to a sale on its own product: only the side stands against it.
        var btcUsd = new SpotMarket { Symbol = "BTC-USD", Base = "BTC", Quote = "USD" };
        var http = Path(new FakeHttp(), OrdersPath, CreatedExample.Replace("\"BUY\"", "\"SELL\""), HttpMethod.Post);

        var result = await Create(http).SellMarketAsync(new SpotSellRequest { Market = btcUsd, Amount = 0.001m, ClientId = "12345678" });

        // "success" decides. The failure reason next to it is the filler Coinbase's FAQ says to ignore.
        Assert.Equal("62475e97-7485-45eb-a5ac-594805fa2748", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
    }

    [Theory]
    // A yes that names no order.
    [InlineData("""{"success":true,"success_response":{"product_id":"ETH-USDC","side":"SELL"}}""")]
    [InlineData("""{"success":true,"success_response":{"order_id":"","product_id":"ETH-USDC","side":"SELL"}}""")]
    [InlineData("""{"success":true}""")]
    // Neither a yes nor a no.
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"success":null}""")]
    [InlineData("""{"success":"maybe","order_configuration":{"market_market_ioc":{"base_size":"0.4125"}}}""")]
    [InlineData("""{"success_response":{"product_id":"ETH-USDC","side":"SELL"}}""")]
    // A no that gives no reason, or only the filler for "no reason".
    [InlineData("""{"success":false}""")]
    [InlineData("""{"success":false,"error_response":{}}""")]
    [InlineData("""{"success":false,"error_response":{"message":"Something went wrong"}}""")]
    [InlineData("""{"success":false,"failure_reason":"UNKNOWN_FAILURE_REASON","error_response":{"error":"UNKNOWN_FAILURE_REASON","message":"Something went wrong","new_order_failure_reason":"UNKNOWN_FAILURE_REASON"}}""")]
    [InlineData("""{"error_response":{"message":"Something went wrong"}}""")]
    // A no that names an order all the same.
    [InlineData("""{"success":false,"success_response":{"order_id":"62475e97-7485-45eb-a5ac-594805fa2748"},"error_response":{"new_order_failure_reason":"INSUFFICIENT_FUND"}}""")]
    public async Task An_answer_that_does_not_say_what_became_of_the_order_leaves_the_outcome_open(string body)
    {
        var http = Path(new FakeHttp(), OrdersPath, body, HttpMethod.Post);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        // Coinbase answered with HTTP 200 and did not turn the order down in words: look it up.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("client id", ex.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_repeated_client_id_refused_as_duplicate_is_answered_with_the_order_it_belongs_to()
    {
        var http = Path(new FakeHttp(), OrdersPath, Refused("DUPLICATE_CLIENT_ORDER_ID"), HttpMethod.Post);
        Path(http, OrderListPath, Orders(false, "", Order("FILLED", "0.4125", "1278.75", "15.345")));

        var result = await Create(http).SellMarketAsync(Sell(0.4125m));

        // The sale was placed by the first request. Its order is the answer, not a second sale.
        Assert.Equal("62475e97-7485-45eb-a5ac-594805fa2748", result.OrderId);
        Assert.Equal(SpotOrderState.Done, result.State);
        Assert.Equal(0.4125m, result.Sold);
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task A_duplicate_whose_order_cannot_be_found_leaves_the_outcome_open()
    {
        // Coinbase says an order carries the id. Until that order is read, nobody knows what it sold.
        var notListed = Path(new FakeHttp(), OrdersPath, Refused("DUPLICATE_CLIENT_ORDER_ID"), HttpMethod.Post);
        Path(notListed, OrderListPath, Orders(false, ""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(notListed).SellMarketAsync(Sell(0.4125m)));
        Assert.Equal("DUPLICATE_CLIENT_ORDER_ID", ex.Code);
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(notListed.Requests, r => r.Method == HttpMethod.Post);

        // The same when the order under the id turns out to be another one, or the list cannot be read.
        var otherProduct = Path(new FakeHttp(), OrdersPath, Refused("DUPLICATE_CLIENT_ORDER_ID"), HttpMethod.Post);
        Path(otherProduct, OrderListPath, Orders(false, "", Order("FILLED", "0.4125", "1278.75", "15.345", product: "ETH-USDT")));
        Path(otherProduct, ProductPath, Product());
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(otherProduct).SellMarketAsync(Sell(0.4125m)));
        Assert.Equal("DUPLICATE_CLIENT_ORDER_ID", ex.Code);
        Assert.True(ex.OutcomeUnknown);

        var noList = Path(new FakeHttp(), OrdersPath, Refused("DUPLICATE_CLIENT_ORDER_ID"), HttpMethod.Post);
        noList.On(OrderListPath, """{"error":"PERMISSION_DENIED","message":"refused"}""", HttpStatusCode.Forbidden);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(noList).SellMarketAsync(Sell(0.4125m)));
        Assert.Equal("DUPLICATE_CLIENT_ORDER_ID", ex.Code);
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(noList.Requests, r => r.Method == HttpMethod.Post);
    }

    // ---------- What the answer to a sale leaves open ----------

    private static void AssertOrderSentOnce(FakeHttp http)
    {
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(OrdersPath, request.Uri.AbsolutePath);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task A_server_error_on_the_order_leaves_the_outcome_open_and_the_order_is_sent_once(HttpStatusCode status)
    {
        foreach (var body in new[]
                 {
                     "<html><body>502 Bad Gateway</body></html>",
                     """{"error":"INTERNAL","error_details":"","message":"Something went wrong"}""",
                     // Even an answer that reads like a refusal: a failing server is not believed.
                     """{"error":"INVALID_ARGUMENT","error_details":"","message":"Insufficient balance in source account"}""",
                     Refused("INSUFFICIENT_FUND"),
                     "{}",
                     ""
                 })
        {
            var http = new FakeHttp().On(OrdersPath, body, status);
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            Assert.Equal(status, ex.HttpStatus);
            Assert.DoesNotContain("PRIVATE KEY", ex.Message);
            AssertOrderSentOnce(http);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html>")]
    [InlineData("{\"success\":true,\"success_response\":{\"order_id\":\"62475e97")]
    public async Task A_success_without_a_readable_body_leaves_the_outcome_open(string body)
    {
        var http = new FakeHttp().On(OrdersPath, body);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
        AssertOrderSentOnce(http);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_ARGUMENT")]
    [InlineData(HttpStatusCode.BadRequest, "FAILED_PRECONDITION")]
    [InlineData(HttpStatusCode.Unauthorized, "UNAUTHENTICATED")]
    [InlineData(HttpStatusCode.Forbidden, "PERMISSION_DENIED")]
    [InlineData(HttpStatusCode.NotFound, "NOT_FOUND")]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED")]
    public async Task A_refusal_with_an_http_error_is_not_an_open_outcome(HttpStatusCode status, string code)
    {
        var http = new FakeHttp().On(OrdersPath, $$"""{"error":"{{code}}","message":"refused","error_details":"refused"}""", status);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal(code, ex.Code);
        Assert.Equal(status, ex.HttpStatus);
        // Coinbase said no: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertOrderSentOnce(http);
    }

    [Theory]
    // The names of the gRPC codes for a fault, a timeout or a call that was broken off. A gateway sends
    // ABORTED as 409 and CANCELLED as 499, which are no server errors by their number.
    [InlineData("INTERNAL", HttpStatusCode.BadRequest)]
    [InlineData("UNKNOWN", HttpStatusCode.BadRequest)]
    [InlineData("UNAVAILABLE", HttpStatusCode.TooManyRequests)]
    [InlineData("DEADLINE_EXCEEDED", HttpStatusCode.BadRequest)]
    [InlineData("ABORTED", HttpStatusCode.Conflict)]
    [InlineData("CANCELLED", (HttpStatusCode)499)]
    [InlineData("DATA_LOSS", HttpStatusCode.BadRequest)]
    [InlineData("internal", HttpStatusCode.BadRequest)]
    public async Task Codes_that_do_not_say_what_happened_leave_the_outcome_open(string code, HttpStatusCode status)
    {
        var http = new FakeHttp().On(OrdersPath, $$"""{"error":"{{code}}","message":"Something went wrong","error_details":""}""", status);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal(code, ex.Code);
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertOrderSentOnce(http);
    }

    [Fact]
    public async Task A_dropped_connection_on_the_order_is_not_a_refusal()
    {
        var http = new FakeHttp().On(_ => throw new HttpRequestException("The connection was reset."));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        // The order may have arrived. The adapter neither sends it again nor calls it refused.
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertOrderSentOnce(http);
    }

    [Fact]
    public async Task An_error_text_of_a_refused_order_never_passes_the_key_on()
    {
        var http = Path(new FakeHttp(), OrdersPath,
            "{\"success\":false,\"error_response\":{\"message\":\"The key " + KeyName + " may not trade\",\"new_order_failure_reason\":\"INVALID_REQUEST\"}}", HttpMethod.Post);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.4125m)));

        Assert.Equal("The key *** may not trade", ex.ExchangeMessage);
        Assert.DoesNotContain(KeyName, ex.Message);
    }

    // ---------- The client id ----------

    [Fact]
    public async Task The_client_id_travels_unchanged_and_is_the_text_the_order_is_found_by()
    {
        // The id the caller makes: letters and digits, at most 32 characters. It is not reshaped into a
        // UUID or anything else: the lookup finds the order by exactly the text that was sent.
        const string clientId = "xp1a4f0c9d2e7b41c8a3d5e6f708192a";
        Assert.Equal(32, clientId.Length);
        var sell = Path(new FakeHttp(), OrdersPath, Created(clientId: clientId), HttpMethod.Post);

        await Create(sell).SellMarketAsync(Sell(0.4125m, clientId));

        using (var sent = JsonDocument.Parse(Assert.Single(sell.Requests).Body))
            Assert.Equal(clientId, sent.RootElement.GetProperty("client_order_id").GetString());

        var list = Path(new FakeHttp(), OrderListPath, Orders(false, "",
            // The same characters with the hyphens of a UUID, in capitals and with a space are other ids.
            Order("FILLED", "1", "3100", clientId: "xp1a4f0c-9d2e-7b41-c8a3-d5e6f708192a", id: "0000-000000-000001"),
            Order("FILLED", "1", "3100", clientId: clientId.ToUpperInvariant(), id: "0000-000000-000002"),
            Order("FILLED", "1", "3100", clientId: clientId + " ", id: "0000-000000-000003"),
            Order("FILLED", "0.4125", "1278.75", clientId: clientId, id: "0000-000000-000004")));

        var order = await Create(list).GetOrderAsync(EthUsdc, null, clientId);

        Assert.NotNull(order);
        Assert.Equal("0000-000000-000004", order.OrderId);
    }

    // ---------- Orders ----------

    /// <summary>
    /// A market sale of 0.4125 ETH with the fields of the Get Order reference. The reference has no example
    /// answer, so the values are made up; ids and times are its example values where it gives one.
    /// </summary>
    private static string Order(string status, string? filledSize, string? filledValue, string? totalFees = "0", string fills = "0",
        string rejectReason = "REJECT_REASON_UNSPECIFIED", string product = "ETH-USDC", string side = "SELL", string clientId = "xp1c0ffee",
        string id = "62475e97-7485-45eb-a5ac-594805fa2748")
    {
        var fields = new List<string>
        {
            $"\"order_id\":\"{id}\",\"product_id\":\"{product}\",\"user_id\":\"2222-000000-000000\"",
            "\"order_configuration\":{\"market_market_ioc\":{\"base_size\":\"0.4125\"}}",
            $"\"side\":\"{side}\",\"client_order_id\":\"{clientId}\",\"status\":\"{status}\"",
            "\"time_in_force\":\"IMMEDIATE_OR_CANCEL\",\"created_time\":\"2021-05-31T09:59:59Z\",\"completion_percentage\":\"50\""
        };
        if (filledSize is not null)
            fields.Add($"\"filled_size\":\"{filledSize}\"");
        if (filledValue is not null)
            fields.Add($"\"filled_value\":\"{filledValue}\"");
        if (totalFees is not null)
            fields.Add($"\"total_fees\":\"{totalFees}\"");
        fields.Add($"\"average_filled_price\":\"3100\",\"number_of_fills\":\"{fills}\",\"pending_cancel\":false,\"size_in_quote\":false");
        fields.Add($"\"size_inclusive_of_fees\":false,\"order_type\":\"MARKET\",\"reject_reason\":\"{rejectReason}\",\"settled\":false,\"product_type\":\"SPOT\"");
        fields.Add("\"reject_message\":\"\",\"cancel_message\":\"\"");
        return "{" + string.Join(",", fields) + "}";
    }

    private static string Orders(bool hasNext, string cursor, params string[] orders) =>
        "{\"orders\":[" + string.Join(",", orders) + "],\"sequence\":\"0\",\"has_next\":" + (hasNext ? "true" : "false") + ",\"cursor\":\"" + cursor + "\"}";

    [Fact]
    public async Task A_filled_order_is_done_with_what_it_sold_and_brought_in()
    {
        const string path = "/api/v3/brokerage/orders/historical/62475e97-7485-45eb-a5ac-594805fa2748";
        var http = Path(new FakeHttp(), path, "{\"order\":" + Order("FILLED", "0.4125", "1278.75", "15.345", fills: "2") + "}");

        var order = await Create(http).GetOrderAsync(EthUsdc, "62475e97-7485-45eb-a5ac-594805fa2748", "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("62475e97-7485-45eb-a5ac-594805fa2748", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.4125m, order.Sold);
        // Before the fee, which Coinbase takes from what the sale brings in.
        Assert.Equal(1278.75m, order.Received);
        Assert.Equal(15.345m, order.Fee);
        Assert.Equal("USDC", order.FeeAsset);
        Assert.Equal("FILLED", order.RawStatus);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.coinbase.com" + path, request.Uri.ToString());
        Assert.Equal("GET api.coinbase.com" + path, SignedFor(request));
    }

    [Theory]
    // Still working, in every status of the reference that is not an end.
    [InlineData("PENDING", "0", "0", SpotOrderState.Pending)]
    [InlineData("OPEN", "0.1", "310", SpotOrderState.Pending)]
    [InlineData("QUEUED", "0", "0", SpotOrderState.Pending)]
    [InlineData("CANCEL_QUEUED", "0.1", "310", SpotOrderState.Pending)]
    [InlineData("EDIT_QUEUED", "0", "0", SpotOrderState.Pending)]
    [InlineData("UNKNOWN_ORDER_STATUS", "0", "0", SpotOrderState.Pending)]
    // Ended with everything or with a part sold.
    [InlineData("FILLED", "0.4125", "1278.75", SpotOrderState.Done)]
    [InlineData("CANCELLED", "0.1", "310", SpotOrderState.Done)]
    [InlineData("EXPIRED", "0.1", "310", SpotOrderState.Done)]
    [InlineData("FAILED", "0.1", "310", SpotOrderState.Done)]
    // Ended with nothing sold.
    [InlineData("CANCELLED", "0", "0", SpotOrderState.Failed)]
    [InlineData("EXPIRED", "0", "0", SpotOrderState.Failed)]
    [InlineData("FAILED", "0", "0", SpotOrderState.Failed)]
    [InlineData("FAILED", "0", null, SpotOrderState.Failed)]
    // Answers that do not say how the order ended are never a failure and never a sale.
    [InlineData("FILLED", "0", "0", SpotOrderState.Pending)]
    [InlineData("FILLED", "0.4125", null, SpotOrderState.Pending)]
    [InlineData("CANCELLED", null, null, SpotOrderState.Pending)]
    [InlineData("CANCELLED", "0", "310", SpotOrderState.Pending)]
    [InlineData("SOMETHING_NEW", "0.4125", "1278.75", SpotOrderState.Pending)]
    [InlineData("", "0", "0", SpotOrderState.Pending)]
    public void Order_state_follows_the_status_and_what_was_filled(string status, string? filledSize, string? filledValue, SpotOrderState expected)
    {
        var order = CoinbaseClient.ParseOrder(Parse(Order(status, filledSize, filledValue)), EthUsdc);

        Assert.Equal(expected, order.State);
        Assert.Equal(filledSize is null ? 0m : decimal.Parse(filledSize, System.Globalization.CultureInfo.InvariantCulture), order.Sold);
        Assert.Equal(status, order.RawStatus);
    }

    [Fact]
    public void A_cancelled_order_with_fills_on_record_is_not_called_a_failure()
    {
        var order = CoinbaseClient.ParseOrder(Parse(Order("CANCELLED", "0", "0", fills: "1")), EthUsdc);
        Assert.Equal(SpotOrderState.Pending, order.State);
    }

    [Fact]
    public void A_rejected_order_says_why_and_reports_no_fee_asset_without_a_fee()
    {
        var order = CoinbaseClient.ParseOrder(
            Parse(Order("FAILED", "0", "0", totalFees: null, rejectReason: "REJECT_REASON_INSUFFICIENT_FUNDS")), EthUsdc);

        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal("FAILED/REJECT_REASON_INSUFFICIENT_FUNDS", order.RawStatus);
        Assert.Null(order.Fee);
        Assert.Null(order.FeeAsset);
    }

    [Fact]
    public void An_order_of_another_product_or_a_purchase_is_never_reported_as_this_sale()
    {
        var other = Assert.Throws<ExchangeApiException>(() =>
            CoinbaseClient.ParseOrder(Parse(Order("FILLED", "0.4125", "1278.75", product: "ETH-USD")), EthUsdc));
        Assert.Contains("ETH-USD", other.Message);
        // The order exists, so it must not pass for missing or refused either.
        Assert.True(other.OutcomeUnknown);

        var purchase = Assert.Throws<ExchangeApiException>(() =>
            CoinbaseClient.ParseOrder(Parse(Order("FILLED", "0.4125", "1278.75", side: "BUY")), EthUsdc));
        Assert.Contains("not a sell order", purchase.Message);
        Assert.True(purchase.OutcomeUnknown);

        var unnamed = Assert.Throws<ExchangeApiException>(() => CoinbaseClient.ParseOrder(Parse("""{"status":"FILLED"}"""), EthUsdc));
        Assert.True(unnamed.OutcomeUnknown);

        // A product that is known to share the market's book is read as the sale. A purchase never is.
        var sameBook = CoinbaseClient.ParseOrder(Parse(Order("FILLED", "0.4125", "1278.75", product: "ETH-USD")), EthUsdc, sameBook: true);
        Assert.Equal(SpotOrderState.Done, sameBook.State);
        Assert.Equal(1278.75m, sameBook.Received);
        Assert.Throws<ExchangeApiException>(() =>
            CoinbaseClient.ParseOrder(Parse(Order("FILLED", "0.4125", "1278.75", product: "ETH-USD", side: "BUY")), EthUsdc, sameBook: true));
    }

    [Fact]
    public async Task An_order_listed_under_the_name_of_the_shared_book_is_read_as_the_sale()
    {
        const string path = "/api/v3/brokerage/orders/historical/62475e97-7485-45eb-a5ac-594805fa2748";
        var byId = Path(new FakeHttp(), path, "{\"order\":" + Order("FILLED", "0.4125", "1278.75", "15.345", product: "ETH-USD") + "}");
        Path(byId, ProductPath, ProductWithAlias("ETH-USD"));

        var order = await Create(byId).GetOrderAsync(EthUsdc, "62475e97-7485-45eb-a5ac-594805fa2748", "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.4125m, order.Sold);
        Assert.Equal(1278.75m, order.Received);
        Assert.Equal("USDC", order.FeeAsset);

        var byClientId = Path(new FakeHttp(), OrderListPath, Orders(false, "", Order("FILLED", "0.4125", "1278.75", "15.345", product: "ETH-USD")));
        Path(byClientId, ProductPath, ProductWithAlias("", "[\"ETH-USD\"]"));
        order = await Create(byClientId).GetOrderAsync(EthUsdc, null, "xp1c0ffee");
        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
    }

    [Fact]
    public async Task An_order_listed_under_an_unrelated_product_is_never_null_and_never_this_sale()
    {
        const string path = "/api/v3/brokerage/orders/historical/62475e97-7485-45eb-a5ac-594805fa2748";
        var byId = Path(new FakeHttp(), path, "{\"order\":" + Order("FILLED", "0.4125", "1278.75", product: "ETH-USDT") + "}");
        Path(byId, ProductPath, ProductWithAlias("ETH-USD"));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(byId).GetOrderAsync(EthUsdc, "62475e97-7485-45eb-a5ac-594805fa2748", "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("ETH-USDT", ex.Message);

        // Coinbase does not know the market's own product: nothing vouches for the other name.
        var noProduct = Path(new FakeHttp(), OrderListPath, Orders(false, "", Order("FILLED", "0.4125", "1278.75", product: "ETH-USD")));
        noProduct.On(ProductPath, """{"error":"NOT_FOUND","message":"valid product_id is required"}""", HttpStatusCode.NotFound);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(noProduct).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);

        // A purchase under the client id.
        var purchase = Path(new FakeHttp(), OrderListPath, Orders(false, "", Order("FILLED", "0.4125", "1278.75", side: "BUY")));
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(purchase).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("not a sell order", ex.Message);
    }

    [Fact]
    public async Task An_order_id_coinbase_does_not_show_is_pending_and_never_null()
    {
        var http = new FakeHttp().On("/api/v3/brokerage/orders/historical/0000-000000-000000",
            """{"error":"NOT_FOUND","error_details":"order not found","message":"order not found"}""", HttpStatusCode.NotFound);

        var order = await Create(http).GetOrderAsync(EthUsdc, " 0000-000000-000000 ", "xp1c0ffee");

        // Coinbase gave the id out when it took the order. "No such order" would let the caller sell again.
        Assert.NotNull(order);
        Assert.Equal("0000-000000-000000", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(CoinbaseClient.NotListed, order.RawStatus);
        Assert.Equal(0m, order.Sold);
        Assert.Single(http.Requests);

        // The same words from a failing server are not believed.
        var failing = new FakeHttp().On("/api/v3/brokerage/orders/historical/0000-000000-000000",
            """{"error":"NOT_FOUND","message":"order not found"}""", HttpStatusCode.BadGateway);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(failing).GetOrderAsync(EthUsdc, "0000-000000-000000", "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task An_answer_about_another_order_than_the_one_asked_for_is_not_used()
    {
        const string path = "/api/v3/brokerage/orders/historical/0000-000000-000000";
        var otherId = Path(new FakeHttp(), path, "{\"order\":" + Order("FILLED", "0.4125", "1278.75") + "}");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(otherId).GetOrderAsync(EthUsdc, "0000-000000-000000", "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("another order", ex.Message);

        var otherClientId = Path(new FakeHttp(), path, "{\"order\":" + Order("FILLED", "0.4125", "1278.75", clientId: "xp1other", id: "0000-000000-000000") + "}");
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(otherClientId).GetOrderAsync(EthUsdc, "0000-000000-000000", "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("client id", ex.Message);

        // Asked without a client id, the order's own id is all there is to check.
        var order = await Create(otherClientId).GetOrderAsync(EthUsdc, "0000-000000-000000", "");
        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "PERMISSION_DENIED")]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED")]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_ARGUMENT")]
    [InlineData(HttpStatusCode.InternalServerError, "INTERNAL")]
    public async Task An_error_on_a_lookup_is_not_read_as_no_such_order(HttpStatusCode status, string code)
    {
        var byId = new FakeHttp().On("/api/v3/brokerage/orders/historical/0000-000000-000000", $$"""{"error":"{{code}}","message":"refused"}""", status);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(byId).GetOrderAsync(EthUsdc, "0000-000000-000000", "xp1c0ffee"));
        Assert.Equal(code, ex.Code);

        var byClientId = new FakeHttp().On(OrderListPath, $$"""{"error":"{{code}}","message":"refused"}""", status);
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(byClientId).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task An_answer_without_an_order_is_an_error()
    {
        // An answer that shows neither the order nor a list does not say that there is no order.
        foreach (var body in new[] { "{}", """{"order":null}""", """{"order":[]}""", "[]" })
        {
            var http = Path(new FakeHttp(), "/api/v3/brokerage/orders/historical/0000-000000-000000", body);
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(EthUsdc, "0000-000000-000000", "xp1c0ffee"));
            Assert.True(ex.OutcomeUnknown);
        }

        foreach (var body in new[] { "{}", """{"orders":null,"has_next":false}""", """{"orders":{},"has_next":false}""", """{"has_next":false,"cursor":""}""", "[]" })
        {
            var noList = Path(new FakeHttp(), OrderListPath, body);
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(noList).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
            Assert.True(ex.OutcomeUnknown);
        }
    }

    [Fact]
    public async Task Without_an_order_id_the_order_list_is_read_for_the_client_id()
    {
        var http = new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath != OrderListPath)
                return null;
            return r.RequestUri.Query.Contains("cursor=c1", StringComparison.Ordinal)
                ? Orders(false, "", Order("CANCELLED", "0.1", "310", "3.72", fills: "1", id: "0000-000000-000002"))
                : Orders(true, "c1",
                    Order("FILLED", "1", "3100", "37.2", clientId: "xp1other", id: "0000-000000-000001"),
                    Order("FILLED", "2", "6200", "74.4", clientId: "XP1C0FFEE", id: "0000-000000-000003"));
        });

        var order = await Create(http).GetOrderAsync(EthUsdc, null, "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("0000-000000-000002", order.OrderId);
        // Cancelled after a part was filled: the sale is over and sold less than asked.
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.1m, order.Sold);
        Assert.Equal(310m, order.Received);
        Assert.Equal(3.72m, order.Fee);

        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r =>
        {
            Assert.Equal(OrderListPath, r.Uri.AbsolutePath);
            Assert.Equal("100", r.Query("limit"));
            // The orders of the lookup window: one day back, and five minutes more for the two clocks.
            Assert.Equal("2026-12-11T11:55:00Z", r.Query("start_date"));
            Assert.Equal("GET api.coinbase.com/api/v3/brokerage/orders/historical/batch", SignedFor(r));
        });
        Assert.Equal("?limit=100&start_date=2026-12-11T11%3A55%3A00Z", http.Requests[0].Uri.Query);
        Assert.Equal("?limit=100&start_date=2026-12-11T11%3A55%3A00Z&cursor=c1", http.Requests[1].Uri.Query);
    }

    [Fact]
    public async Task A_client_id_the_list_does_not_hold_is_null()
    {
        var http = Path(new FakeHttp(), OrderListPath, Orders(false, "", Order("FILLED", "1", "3100", clientId: "xp1other")));
        Assert.Null(await Create(http).GetOrderAsync(EthUsdc, " ", "xp1c0ffee"));
        Assert.Single(http.Requests);

        var empty = Path(new FakeHttp(), OrderListPath, Orders(false, ""));
        Assert.Null(await Create(empty).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));

        // Read page by page until Coinbase says that the list has ended: only then is null the answer.
        var pages = new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath != OrderListPath)
                return null;
            return r.RequestUri.Query.Contains("cursor=c1", StringComparison.Ordinal)
                ? Orders(false, "", Order("FILLED", "1", "3100", clientId: "xp1older", id: "0000-000000-000002"))
                : Orders(true, "c1", Order("FILLED", "1", "3100", clientId: "xp1other", id: "0000-000000-000001"));
        });
        Assert.Null(await Create(pages).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.Equal(2, pages.Requests.Count);
    }

    [Fact]
    public async Task A_search_that_stops_before_the_end_of_the_list_cannot_tell()
    {
        var page = 0;
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath == OrderListPath
            ? Orders(true, "c" + ++page, Order("FILLED", "1", "3100", clientId: "xp1other"))
            : null);

        // The list went on past the last page read. The order may be further down: never "no such order".
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(CoinbaseClient.MaxOrderPages, http.Requests.Count);
    }

    [Theory]
    // More pages, and the same cursor again or none at all to ask for them.
    [InlineData("""{"orders":[],"has_next":true,"cursor":"same"}""", 2)]
    [InlineData("""{"orders":[],"has_next":true,"cursor":""}""", 1)]
    [InlineData("""{"orders":[],"has_next":true}""", 1)]
    // Coinbase does not say whether the list goes on.
    [InlineData("""{"orders":[]}""", 1)]
    [InlineData("""{"orders":[],"has_next":null,"cursor":""}""", 1)]
    [InlineData("""{"orders":[],"has_next":"perhaps","cursor":""}""", 1)]
    // Entries that do not show their client id may be the order.
    [InlineData("""{"orders":[{"order_id":"0000-000000-000001","product_id":"ETH-USDC","side":"SELL","status":"FILLED"}],"has_next":false,"cursor":""}""", 1)]
    [InlineData("""{"orders":["0000-000000-000001"],"has_next":false,"cursor":""}""", 1)]
    public async Task A_list_that_cannot_be_read_to_its_end_is_never_no_such_order(string body, int requests)
    {
        var http = Path(new FakeHttp(), OrderListPath, body);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(requests, http.Requests.Count);
    }

    [Fact]
    public async Task Two_orders_under_one_client_id_cannot_be_told_apart()
    {
        var two = Path(new FakeHttp(), OrderListPath, Orders(false, "",
            Order("FILLED", "0.4125", "1278.75", id: "0000-000000-000001"),
            Order("FILLED", "0.4125", "1278.75", id: "0000-000000-000002")));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(two).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.Contains("More than one", ex.Message);

        // The same order listed twice is one order.
        var twice = Path(new FakeHttp(), OrderListPath, Orders(false, "",
            Order("FILLED", "0.4125", "1278.75"), Order("FILLED", "0.4125", "1278.75")));
        var order = await Create(twice).GetOrderAsync(EthUsdc, null, "xp1c0ffee");
        Assert.NotNull(order);
        Assert.Equal(SpotOrderState.Done, order.State);
    }

    [Fact]
    public async Task A_history_that_asks_for_a_second_factor_cannot_answer()
    {
        var http = Path(new FakeHttp(), OrderListPath, """{"orders":[],"has_next":false,"cursor":"","proof_token_required":true}""");

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(EthUsdc, null, "xp1c0ffee"));

        Assert.Contains("second factor", ex.Message);
        // An empty list behind a second factor is no proof that the order does not exist.
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public void An_order_can_be_taken_for_as_long_as_its_token_lives()
    {
        // What a caller waits before a lookup by the client id that finds nothing counts as final.
        Assert.Equal(TimeSpan.FromSeconds(CoinbaseSigner.LifetimeSeconds), CoinbaseClient.OrderRequestLifetime);
        Assert.Equal(TimeSpan.FromMinutes(2), CoinbaseClient.OrderRequestLifetime);
    }

    [Fact]
    public void The_key_hints_name_what_selling_needs()
    {
        Assert.Contains(CoinbaseExchange.Descriptor.SettlementKeyHints, h => h.Contains("\"Trade\"") && h.Contains("Selling"));
        // A key trades in its own portfolio, which need not be the one payments arrive in.
        Assert.Contains(CoinbaseExchange.Descriptor.SettlementKeyHints, h => h.Contains("default portfolio") && h.Contains("own portfolio"));
        Assert.Contains(CoinbaseExchange.Descriptor.SettlementKeyHints, h => h.Contains("\"Transfer\"") && h.Contains("switched off"));
    }
}
