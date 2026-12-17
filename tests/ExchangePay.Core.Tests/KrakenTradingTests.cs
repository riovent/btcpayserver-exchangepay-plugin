using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Kraken;

namespace ExchangePay.Core.Tests;

/// <summary>Kraken: finding a market, selling on it, reading the order, and where a withdrawal stands.</summary>
public class KrakenTradingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    // The private key of the example in Kraken's authentication guide.
    private const string Secret = "kQH5HW/8p1uGOVjbgWA7FunAmGO8lsSUXNsu3eow76sz84Q18fWxnyRzBHCd3pd5nE9qa99HAZtuZuj6F1huXg==";

    private static KrakenClient Create(FakeHttp http, string? countryCode = null) =>
        new(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Kraken,
            Credentials = new ExchangeCredentials("key123", Secret)
        }, new FixedTime(Now), null, countryCode);

    /// <summary>A client built the way the plugin builds it: by the descriptor, from the connection options.</summary>
    private static IExchangeClient CreateFromOptions(FakeHttp http, string? country) =>
        KrakenExchange.Descriptor.CreateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Kraken,
            Credentials = new ExchangeCredentials("key123", Secret),
            Country = country
        }, new FixedTime(Now));

    private static string Ok(string result) => $$"""{"error":[],"result":{{result}}}""";

    private static string Error(string error) => $$"""{"error":["{{error}}"]}""";

    private static string Field(RecordedRequest request, string name) =>
        System.Web.HttpUtility.ParseQueryString(request.Body)[name] ?? throw new KeyNotFoundException(name);

    private static bool HasField(RecordedRequest request, string name) =>
        System.Web.HttpUtility.ParseQueryString(request.Body)[name] is not null;

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket BtcUsd = new() { Symbol = "XBTUSD", Base = "BTC", Quote = "USD" };

    // ---------- Markets ----------

    // The response example of Kraken's AssetPairs reference.
    private const string AssetPairs = """
        {"error":[],"result":{
          "XETHXXBT":{"altname":"ETHXBT","wsname":"ETH/XBT","aclass_base":"currency","base":"XETH","aclass_quote":"currency","quote":"XXBT","lot":"unit","cost_decimals":6,"pair_decimals":5,"lot_decimals":8,"lot_multiplier":1,"leverage_buy":[2,3,4,5],"leverage_sell":[2,3,4,5],"fees":[],"fees_maker":[],"fee_volume_currency":"ZUSD","margin_call":80,"margin_stop":40,"ordermin":"0.01","costmin":"0.00002","tick_size":"0.00001","status":"online","long_position_limit":1100,"short_position_limit":400},
          "XXBTZUSD":{"altname":"XBTUSD","wsname":"XBT/USD","aclass_base":"currency","base":"XXBT","aclass_quote":"currency","quote":"ZUSD","lot":"unit","cost_decimals":5,"pair_decimals":1,"lot_decimals":8,"lot_multiplier":1,"leverage_buy":[2,3,4,5],"leverage_sell":[2,3,4,5],"fees":[],"fees_maker":[],"fee_volume_currency":"ZUSD","margin_call":80,"margin_stop":40,"ordermin":"0.0001","costmin":"0.5","tick_size":"0.1","status":"online","long_position_limit":250,"short_position_limit":200}
        }}
        """;

    /// <summary>An entry in the shape of the reference example, for the cases the example does not show.</summary>
    private static string Pair(string id, string altname, string baseCode, string quoteCode, string status = "online", string baseClass = "currency") =>
        $$"""
        "{{id}}":{"altname":"{{altname}}","wsname":"{{baseCode}}/{{quoteCode}}","aclass_base":"{{baseClass}}","base":"{{baseCode}}","aclass_quote":"currency","quote":"{{quoteCode}}","lot":"unit","cost_decimals":5,"pair_decimals":2,"lot_decimals":8,"lot_multiplier":1,"fees":[],"fees_maker":[],"ordermin":"0.002","costmin":"0.5","tick_size":"0.01","status":"{{status}}"}
        """;

    private static string Pairs(params string[] entries) => Ok("{" + string.Join(",", entries) + "}");

    [Fact]
    public async Task Market_is_found_by_its_two_assets_and_carries_krakens_limits()
    {
        var http = new FakeHttp().On("/0/public/AssetPairs", AssetPairs);
        var client = Create(http);

        var market = await client.GetSpotMarketAsync("BTC", "USD");

        Assert.NotNull(market);
        // The name Kraken's own order examples use, not one put together from the two codes.
        Assert.Equal("XBTUSD", market.Symbol);
        Assert.Equal("BTC", market.Base);
        Assert.Equal("USD", market.Quote);
        Assert.True(market.Enabled);
        Assert.Equal(0.0001m, market.MinAmount);
        Assert.Equal(0.5m, market.MinValue);
        Assert.Equal(8, market.AmountDecimals);
        // Kraken publishes decimals, no step.
        Assert.Null(market.AmountStep);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.kraken.com/0/public/AssetPairs", request.Uri.ToString());
        // A public call: the key is not sent along.
        Assert.False(request.Headers.ContainsKey("API-Key"));
        Assert.False(request.Headers.ContainsKey("API-Sign"));

        var ethBtc = await client.GetSpotMarketAsync("eth", "btc");
        Assert.NotNull(ethBtc);
        Assert.Equal("ETHXBT", ethBtc.Symbol);
        Assert.Equal("ETH", ethBtc.Base);
        Assert.Equal("BTC", ethBtc.Quote);
        Assert.Equal(0.01m, ethBtc.MinAmount);
        Assert.Equal(0.00002m, ethBtc.MinValue);
    }

    [Fact]
    public async Task A_market_kraken_does_not_list_is_null()
    {
        var http = new FakeHttp().On("/0/public/AssetPairs", AssetPairs);
        var client = Create(http);

        Assert.Null(await client.GetSpotMarketAsync("BTC", "USDT"));
        Assert.Null(await client.GetSpotMarketAsync("SOL", "USD"));
        // The market the other way round is another market.
        Assert.Null(await client.GetSpotMarketAsync("USD", "BTC"));
    }

    [Fact]
    public async Task Newer_assets_are_matched_by_their_plain_codes()
    {
        var http = new FakeHttp().On("/0/public/AssetPairs",
            Pairs(Pair("ETHUSDT", "ETHUSDT", "XETH", "USDT"), Pair("SOLUSDC", "SOLUSDC", "SOL", "USDC"), Pair("XDGUSDT", "XDGUSDT", "XXDG", "USDT")));
        // An account outside the European Economic Area: it is offered the USDT markets too.
        var client = Create(http, "CH");

        Assert.Equal("ETHUSDT", (await client.GetSpotMarketAsync("ETH", "USDT"))!.Symbol);
        Assert.Equal("SOLUSDC", (await client.GetSpotMarketAsync("SOL", "USDC"))!.Symbol);
        Assert.Equal("XDGUSDT", (await client.GetSpotMarketAsync("DOGE", "USDT"))!.Symbol);
        Assert.Null(await client.GetSpotMarketAsync("ETH", "USDC"));
    }

    [Theory]
    [InlineData("cancel_only")]
    [InlineData("post_only")]
    [InlineData("limit_only")]
    [InlineData("reduce_only")]
    [InlineData("something_new")]
    public void A_market_that_takes_no_market_orders_is_null(string status)
    {
        var pairs = Parse(Pairs(Pair("ETHUSDT", "ETHUSDT", "XETH", "USDT", status))).GetProperty("result");
        Assert.Null(KrakenClient.FindMarket(pairs, "ETH", "USDT"));

        var online = Parse(Pairs(Pair("ETHUSDT", "ETHUSDT", "XETH", "USDT"))).GetProperty("result");
        Assert.NotNull(KrakenClient.FindMarket(online, "ETH", "USDT"));
    }

    [Fact]
    public void Two_markets_for_the_same_assets_are_not_guessed_between()
    {
        var pairs = Parse(Pairs(Pair("ETHUSDT", "ETHUSDT", "XETH", "USDT"), Pair("ETHUSDT2", "ETHUSDT2", "ETH", "USDT"))).GetProperty("result");
        Assert.Null(KrakenClient.FindMarket(pairs, "ETH", "USDT"));
    }

    [Fact]
    public void A_market_of_another_asset_class_is_not_a_spot_market()
    {
        var pairs = Parse(Pairs(Pair("AAPLxUSD", "AAPLxUSD", "AAPL", "ZUSD", baseClass: "tokenized_asset"))).GetProperty("result");
        Assert.Null(KrakenClient.FindMarket(pairs, "AAPL", "USD"));
    }

    [Fact]
    public void Limits_kraken_does_not_publish_stay_empty()
    {
        var pairs = Parse("""{"SOLUSDC":{"base":"SOL","quote":"USDC"}}""");
        var market = KrakenClient.FindMarket(pairs, "SOL", "USDC");

        Assert.NotNull(market);
        // Without an alternate name the pair id is the name.
        Assert.Equal("SOLUSDC", market.Symbol);
        Assert.Null(market.MinAmount);
        Assert.Null(market.MinValue);
        Assert.Null(market.AmountDecimals);
        Assert.Null(market.AmountStep);

        Assert.Null(KrakenClient.FindMarket(Parse("[]"), "SOL", "USDC"));
    }

    [Fact]
    public async Task The_country_of_the_account_limits_the_market_list()
    {
        var http = new FakeHttp().On("/0/public/AssetPairs", Pairs(Pair("ETHUSDC", "ETHUSDC", "XETH", "USDC")));
        var client = Create(http, " de ");

        // What Kraken leaves out for the country is simply not there.
        Assert.Null(await client.GetSpotMarketAsync("ETH", "USDT"));
        Assert.NotNull(await client.GetSpotMarketAsync("ETH", "USDC"));
        Assert.NotEmpty(http.Requests);
        Assert.All(http.Requests, r => Assert.Equal("https://api.kraken.com/0/public/AssetPairs?country_code=DE", r.Uri.ToString()));
    }

    // A list that holds every kind of market, as Kraken sends it when no country narrows it down.
    private static readonly string EveryMarket = Pairs(
        Pair("ETHUSDT", "ETHUSDT", "XETH", "USDT"), Pair("ETHUSDC", "ETHUSDC", "XETH", "USDC"),
        Pair("USDTZUSD", "USDTUSD", "USDT", "ZUSD"), Pair("USDCUSDT", "USDCUSDT", "USDC", "USDT"),
        Pair("XETHZEUR", "ETHEUR", "XETH", "ZEUR"), Pair("DAIUSD", "DAIUSD", "DAI", "ZUSD"));

    [Theory]
    [InlineData("DE")]
    [InlineData("EE")]
    [InlineData("fr")]
    [InlineData("NO")]
    [InlineData("LI")]
    [InlineData("IS")]
    public async Task The_country_reaches_kraken_when_the_client_is_built_from_the_connection_options(string country)
    {
        // The plugin stores the country with the account and hands it over in the options. It has to arrive.
        var http = new FakeHttp().On("/0/public/AssetPairs", EveryMarket);
        var client = CreateFromOptions(http, country);

        var market = await client.GetSpotMarketAsync("ETH", "USDC");

        Assert.NotNull(market);
        Assert.Equal("ETHUSDC", market.Symbol);
        var request = Assert.Single(http.Requests);
        Assert.Equal($"https://api.kraken.com/0/public/AssetPairs?country_code={country.ToUpperInvariant()}", request.Uri.ToString());
    }

    [Theory]
    [InlineData("ETH", "USDT")]
    [InlineData("USDT", "USD")]
    [InlineData("USDC", "USDT")]
    [InlineData("DAI", "USD")]
    public async Task An_account_of_the_economic_area_is_never_offered_a_market_kraken_closed_to_it(string baseAsset, string quoteAsset)
    {
        // Kraken's list for the country should leave these markets out. That it does is not verified live,
        // so a list that still holds them changes nothing: the account may hold these assets, not trade them.
        var http = new FakeHttp().On("/0/public/AssetPairs", EveryMarket);

        Assert.Null(await CreateFromOptions(http, "DE").GetSpotMarketAsync(baseAsset, quoteAsset));
        Assert.Null(await Create(http, "EE").GetSpotMarketAsync(baseAsset, quoteAsset));
        // Nothing was asked: the answer does not depend on the list.
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("ETH", "USDT")]
    [InlineData("USDT", "USD")]
    [InlineData("USDC", "USDT")]
    [InlineData("DAI", "USD")]
    public async Task Without_a_country_only_the_markets_every_account_may_trade_are_offered(string baseAsset, string quoteAsset)
    {
        // Nothing tells whether the account is one of the economic area, so it is treated as one.
        var http = new FakeHttp().On("/0/public/AssetPairs", EveryMarket);
        foreach (var client in new[] { CreateFromOptions(http, null), CreateFromOptions(http, " "), Create(http) })
            Assert.Null(await client.GetSpotMarketAsync(baseAsset, quoteAsset));
        Assert.Empty(http.Requests);

        // The other markets are there, asked for without a country.
        var usdc = await CreateFromOptions(http, null).GetSpotMarketAsync("ETH", "USDC");
        Assert.NotNull(usdc);
        Assert.Equal("ETHUSDC", usdc.Symbol);
        Assert.Equal("ETHEUR", (await CreateFromOptions(http, null).GetSpotMarketAsync("ETH", "EUR"))!.Symbol);
        Assert.All(http.Requests, r => Assert.Equal("https://api.kraken.com/0/public/AssetPairs", r.Uri.ToString()));
    }

    [Theory]
    [InlineData("CH")]
    [InlineData("TR")]
    [InlineData("US")]
    [InlineData("gb")]
    public async Task A_country_outside_the_economic_area_gets_every_market_kraken_lists_for_it(string country)
    {
        var http = new FakeHttp().On("/0/public/AssetPairs", EveryMarket);
        var client = CreateFromOptions(http, country);

        Assert.Equal("ETHUSDT", (await client.GetSpotMarketAsync("ETH", "USDT"))!.Symbol);
        Assert.Equal("USDTUSD", (await client.GetSpotMarketAsync("USDT", "USD"))!.Symbol);
        Assert.Equal("ETHUSDC", (await client.GetSpotMarketAsync("ETH", "USDC"))!.Symbol);
        Assert.All(http.Requests, r => Assert.Equal($"https://api.kraken.com/0/public/AssetPairs?country_code={country.ToUpperInvariant()}", r.Uri.ToString()));
    }

    [Fact]
    public void The_economic_area_is_its_thirty_countries_and_the_closed_assets_are_those_of_krakens_notice()
    {
        string[] area =
        [
            "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE", "IT",
            "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE", "IS", "LI", "NO"
        ];
        Assert.Equal(30, area.Distinct().Count());
        Assert.All(area, c => Assert.True(KrakenAssets.IsEeaCountry(c), c));
        Assert.All(area, c => Assert.True(KrakenAssets.IsEeaCountry(c.ToLowerInvariant()), c));
        Assert.All((string[])["CH", "GB", "US", "TR", "AE", "CA", "JP", "XX"], c => Assert.False(KrakenAssets.IsEeaCountry(c), c));

        Assert.All((string[])["DAI", "PYUSD", "UST", "EURT", "USDT", "TUSD", "USDD", "USDS"], a => Assert.True(KrakenAssets.IsClosedToEea(a), a));
        Assert.All((string[])["USDC", "EUR", "USD", "BTC", "ETH", "EURC"], a => Assert.False(KrakenAssets.IsClosedToEea(a), a));
    }

    [Theory]
    [InlineData("DEU")]
    [InlineData("D")]
    [InlineData("D1")]
    [InlineData("d&")]
    public void A_country_that_is_no_two_letter_code_is_refused(string code)
    {
        Assert.Throws<ArgumentException>(() => Create(new FakeHttp(), code));
        // The same when it comes with the connection options: it never becomes part of a request.
        Assert.Throws<ArgumentException>(() => CreateFromOptions(new FakeHttp(), code));
    }

    [Fact]
    public async Task There_is_one_wallet_so_the_balances_to_sell_are_the_spot_balances()
    {
        // The response example of Kraken's BalanceEx reference.
        var http = new FakeHttp().On("/0/private/BalanceEx",
            Ok("""{"ZUSD":{"balance":"25435.21","hold_trade":"8249.76"},"XXBT":{"balance":"1.2435","hold_trade":"0.8423"}}"""));
        var client = Create(http);

        Assert.True(client.SupportsTrading);
        Assert.False(client.HasSeparateTradingWallet);
        var balance = Assert.Single(await client.GetTradingBalancesAsync(["BTC"]));
        Assert.Equal(new AssetBalance("BTC", 0.4012m), balance);

        // Nothing to move between wallets.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.TransferAsync(new WalletTransferRequest
        {
            Asset = "BTC", Amount = 1m, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "xp1abc"
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetTransferAsync(null, "xp1abc", "BTC"));
    }

    // ---------- Selling ----------

    // The shape of the response examples of Kraken's AddOrder reference, for a market sale.
    private const string OrderAdded = """{"descr":{"order":"sell 0.25000000 XBTUSD @ market"},"txid":["OMMDB2-FSB6Z-7W3HPO"]}""";

    private static SpotSellRequest Sell(decimal amount, string clientId = "xp1c0ffee") =>
        new() { Market = BtcUsd, Amount = amount, ClientId = clientId };

    [Fact]
    public async Task Sell_is_one_signed_market_order_for_the_exact_amount()
    {
        var http = new FakeHttp().On("/0/private/AddOrder", Ok(OrderAdded));

        var result = await Create(http).SellMarketAsync(Sell(0.25000000m));

        // Kraken answers with the order's name only. What it sold is read afterwards.
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", result.OrderId);
        Assert.Equal(SpotOrderState.Pending, result.State);
        Assert.Equal(0m, result.Sold);
        Assert.Equal(0m, result.Received);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.kraken.com/0/private/AddOrder", request.Uri.ToString());
        Assert.Equal("market", Field(request, "ordertype"));
        Assert.Equal("sell", Field(request, "type"));
        // The amount itself, without the zeros it was written with.
        Assert.Equal("0.25", Field(request, "volume"));
        Assert.Equal("XBTUSD", Field(request, "pair"));
        // The fee comes out of the proceeds, so the whole amount can be sold.
        Assert.Equal("fciq", Field(request, "oflags"));
        Assert.Equal("xp1c0ffee", Field(request, "cl_ord_id"));
        // Nothing else: no price, no leverage, no dry run, and not the other kind of client reference.
        Assert.Equal(
            new[] { "nonce", "ordertype", "type", "volume", "pair", "oflags", "cl_ord_id" },
            System.Web.HttpUtility.ParseQueryString(request.Body).AllKeys);

        Assert.Equal("key123", request.Headers["API-Key"]);
        var nonce = Field(request, "nonce");
        Assert.StartsWith("nonce=" + nonce + "&", request.Body);
        Assert.Equal(KrakenSigner.Sign(Secret, "/0/private/AddOrder", nonce, request.Body), request.Headers["API-Sign"]);
        Assert.DoesNotContain(Secret, request.Body);
    }

    [Fact]
    public async Task Sell_sends_the_amount_as_it_was_given()
    {
        var http = new FakeHttp().On("/0/private/AddOrder", Ok(OrderAdded));
        var client = Create(http);

        await client.SellMarketAsync(Sell(0.123456789012m));
        await client.SellMarketAsync(Sell(1500m));
        await client.SellMarketAsync(Sell(0.0000001m));

        Assert.Equal("0.123456789012", Field(http.Requests[0], "volume"));
        Assert.Equal("1500", Field(http.Requests[1], "volume"));
        Assert.Equal("0.0000001", Field(http.Requests[2], "volume"));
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
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(Sell(1m, " ")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SellMarketAsync(
            new SpotSellRequest { Market = BtcUsd with { Symbol = "" }, Amount = 1m, ClientId = "xp1abc" }));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("""{"error":[],"result":{"descr":{"order":"sell 0.25000000 XBTUSD @ market"},"txid":[]}}""")]
    [InlineData("""{"error":[],"result":{"descr":{"order":"sell 0.25000000 XBTUSD @ market"}}}""")]
    [InlineData("""{"error":[],"result":{"txid":[""]}}""")]
    [InlineData("""{"error":[],"result":{"txid":[17]}}""")]
    [InlineData("""{"error":[],"result":{}}""")]
    [InlineData("""{"error":[],"result":null}""")]
    [InlineData("""{"error":[]}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task An_accepted_order_without_a_name_leaves_the_outcome_open(string answer)
    {
        // Kraken took the request and did not say under which id. That is not a refusal.
        var http = new FakeHttp().On("/0/private/AddOrder", answer);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.25m)));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("client id", ex.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public void A_short_client_id_is_sent_as_it_is_and_a_long_one_as_a_uuid()
    {
        // Free text of up to 18 characters is one of the forms Kraken takes.
        Assert.Equal("xp1c0ffee", KrakenClient.ClientOrderId("xp1c0ffee"));
        Assert.Equal("ABCDEFGHIJ12345678", KrakenClient.ClientOrderId("ABCDEFGHIJ12345678"));

        // Anything longer has to be a UUID, here in the short form of 32 hex digits.
        var derived = KrakenClient.ClientOrderId("ABCDEFGHIJ123456789");
        Assert.Matches("^[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15}$", derived);
        Assert.Equal(derived, KrakenClient.ClientOrderId("ABCDEFGHIJ123456789"));
        Assert.NotEqual(derived, KrakenClient.ClientOrderId("ABCDEFGHIJ123456780"));

        var longest = KrakenClient.ClientOrderId("xp1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c");
        Assert.Matches("^[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15}$", longest);
        // Characters Kraken's free text is not known to take never go out as they are.
        Assert.Matches("^[0-9a-f]{32}$", KrakenClient.ClientOrderId("xp1-abc"));
    }

    [Fact]
    public async Task A_long_client_id_reaches_kraken_in_its_uuid_form_for_the_order_and_for_the_lookup()
    {
        const string clientId = "xp1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c";
        var expected = KrakenClient.ClientOrderId(clientId);
        var http = new FakeHttp()
            .On("/0/private/AddOrder", Ok(OrderAdded))
            .On("/0/private/OpenOrders", Ok("""{"open":{}}"""))
            .On("/0/private/ClosedOrders", Ok("""{"closed":{},"count":0}"""));
        var client = Create(http);

        await client.SellMarketAsync(Sell(0.25m, clientId));
        // Neither list holds the order: that is answered with "cannot tell", after both were asked.
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetOrderAsync(BtcUsd, null, clientId));

        Assert.Equal(expected, Field(http.Requests[0], "cl_ord_id"));
        Assert.Equal(expected, Field(http.Requests[1], "cl_ord_id"));
        Assert.Equal(expected, Field(http.Requests[2], "cl_ord_id"));
    }

    [Theory]
    // The strings of Kraken's error guide.
    [InlineData("EOrder:Insufficient funds", null, false, false)]
    [InlineData("EOrder:Order minimum not met", null, false, false)]
    [InlineData("EOrder:Cost minimum not met", null, false, false)]
    [InlineData("EOrder:Orders limit exceeded", null, false, false)]
    [InlineData("EService:Market in cancel_only mode", null, false, false)]
    [InlineData("EService:Market in post_only mode", null, false, false)]
    [InlineData("EAccount:Invalid permissions", null, false, false)]
    [InlineData("EGeneral:Invalid arguments", null, false, false)]
    [InlineData("EOrder:Rate limit exceeded", HttpStatusCode.TooManyRequests, true, false)]
    [InlineData("EGeneral:Permission denied", HttpStatusCode.Forbidden, false, true)]
    [InlineData("EAPI:Invalid nonce", HttpStatusCode.Unauthorized, false, true)]
    public async Task A_refused_order_is_an_error_that_keeps_krakens_words(string error, HttpStatusCode? status, bool rateLimited, bool authentication)
    {
        var http = new FakeHttp().On("/0/private/AddOrder", Error(error));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).SellMarketAsync(Sell(0.25m)));

        Assert.Equal(error, ex.Code);
        Assert.Equal(status ?? HttpStatusCode.OK, ex.HttpStatus);
        Assert.Equal(rateLimited, ex.IsRateLimited);
        Assert.Equal(authentication, ex.IsAuthenticationError);
        Assert.Contains(error[(error.IndexOf(':') + 1)..], ex.ExchangeMessage);
        Assert.DoesNotContain(Secret, ex.Message);
        // Kraken turned the order down: nothing was sold.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        // One request: a refused order is not tried again.
        Assert.Single(http.Requests);
    }

    // ---------- Orders ----------

    // The response example of Kraken's QueryOrders reference: a limit purchase and a market sale.
    private const string QueriedOrders = """
        {
          "OBCMZD-JIEE7-77TH3F":{"refid":"None","userref":0,"status":"closed","reason":null,"opentm":1688665496.7808,"closetm":1688665499.1922,"starttm":0,"expiretm":0,"descr":{"pair":"XBTUSD","type":"buy","ordertype":"stop-loss-limit","price":"27500.0","price2":"0","leverage":"none","order":"buy 1.25000000 XBTUSD @ limit 27500.0","close":""},"vol":"1.25000000","vol_exec":"1.25000000","cost":"27526.2","fee":"26.2","price":"27500.0","stopprice":"0.00000","limitprice":"0.00000","misc":"","oflags":"fciq","trigger":"index","trades":["TZX2WP-XSEOP-FP7WYR"]},
          "OMMDB2-FSB6Z-7W3HPO":{"refid":"None","userref":0,"status":"closed","reason":null,"opentm":1688592012.2317,"closetm":1688592012.2335,"starttm":0,"expiretm":0,"descr":{"pair":"XBTUSD","type":"sell","ordertype":"market","price":"0","price2":"0","leverage":"none","order":"sell 0.25000000 XBTUSD @ market","close":""},"vol":"0.25000000","vol_exec":"0.25000000","cost":"7500.0","fee":"7.5","price":"30000.0","stopprice":"0.00000","limitprice":"0.00000","misc":"","oflags":"fcib","trades":["TJUW2K-FLX2N-AR2FLU"]}
        }
        """;

    // The response example of Kraken's ClosedOrders reference: two cancelled purchases without a client order id.
    private const string ClosedOrdersExample = """
        {"closed":{
          "O37652-RJWRT-IMO74O":{"refid":"None","userref":1,"status":"canceled","reason":"User requested","opentm":1688148493.7708,"closetm":1688148610.0482,"starttm":0,"expiretm":0,"descr":{"pair":"XBTGBP","type":"buy","ordertype":"stop-loss-limit","price":"23667.0","price2":"0","leverage":"none","order":"buy 0.00100000 XBTGBP @ limit 23667.0","close":""},"vol":"0.00100000","vol_exec":"0.00000000","cost":"0.00000","fee":"0.00000","price":"0.00000","stopprice":"0.00000","limitprice":"0.00000","misc":"","oflags":"fciq","trigger":"index"},
          "O6YDQ5-LOMWU-37YKEE":{"refid":"None","userref":36493663,"status":"canceled","reason":"User requested","opentm":1688148493.7708,"closetm":1688148610.0477,"starttm":0,"expiretm":0,"descr":{"pair":"XBTEUR","type":"buy","ordertype":"take-profit-limit","price":"27743.0","price2":"0","leverage":"none","order":"buy 0.00100000 XBTEUR @ limit 27743.0","close":""},"vol":"0.00100000","vol_exec":"0.00000000","cost":"0.00000","fee":"0.00000","price":"0.00000","stopprice":"0.00000","limitprice":"0.00000","misc":"","oflags":"fciq","trigger":"index"}
        },"count":2}
        """;

    /// <summary>A market sale of 0.25 XBT in the shape of the reference examples, in the state a test needs.</summary>
    private static string Order(string status, string? executed, string? cost, string fee = "0.00000", string? reason = null,
        string? clientOrderId = "xp1c0ffee", string flags = "fciq", string opened = "1688592012.2317", string type = "sell")
    {
        var fields = new List<string>
        {
            "\"refid\":\"None\",\"userref\":0",
            $"\"status\":\"{status}\"",
            reason is null ? "\"reason\":null" : $"\"reason\":\"{reason}\"",
            $"\"opentm\":{opened},\"starttm\":0,\"expiretm\":0",
            $$"""  "descr":{"pair":"XBTUSD","type":"{{type}}","ordertype":"market","price":"0","price2":"0","leverage":"none","order":"{{type}} 0.25000000 XBTUSD @ market","close":""}""",
            "\"vol\":\"0.25000000\""
        };
        if (executed is not null)
            fields.Add($"\"vol_exec\":\"{executed}\"");
        if (cost is not null)
            fields.Add($"\"cost\":\"{cost}\"");
        fields.Add($"\"fee\":\"{fee}\",\"price\":\"30000.0\",\"stopprice\":\"0.00000\",\"limitprice\":\"0.00000\",\"misc\":\"\",\"oflags\":\"{flags}\"");
        if (clientOrderId is not null)
            fields.Add($"\"cl_ord_id\":\"{clientOrderId}\"");
        return "{" + string.Join(",", fields) + "}";
    }

    /// <summary>The answer of OpenOrders ("open") or ClosedOrders ("closed") with these orders.</summary>
    private static string Listed(string name, params (string Id, string Order)[] orders) =>
        "{\"" + name + "\":{" + string.Join(",", orders.Select(o => $"\"{o.Id}\":{o.Order}")) + "}}";

    [Fact]
    public async Task A_filled_order_is_done_with_what_it_sold_and_brought_in()
    {
        var http = new FakeHttp().On("/0/private/QueryOrders", Ok(QueriedOrders));

        var order = await Create(http).GetOrderAsync(BtcUsd, "OMMDB2-FSB6Z-7W3HPO", "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.25m, order.Sold);
        Assert.Equal(7500.0m, order.Received);
        Assert.Equal(7.5m, order.Fee);
        // The example order asked for its fee in the asset sold: which asset paid it is then not certain.
        Assert.Null(order.FeeAsset);
        Assert.Equal("closed", order.RawStatus);

        var request = Assert.Single(http.Requests);
        Assert.Equal("https://api.kraken.com/0/private/QueryOrders", request.Uri.ToString());
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", Field(request, "txid"));
        // With the order id at hand the client id is not needed.
        Assert.False(HasField(request, "cl_ord_id"));
        Assert.Equal(KrakenSigner.Sign(Secret, "/0/private/QueryOrders", Field(request, "nonce"), request.Body), request.Headers["API-Sign"]);
    }

    [Fact]
    public void The_fee_of_an_order_placed_here_is_in_the_asset_received()
    {
        var order = KrakenClient.ParseOrder("OAAAAA-BBBBB-CCCCCC", Parse(Order("closed", "0.25000000", "7500.0", "60.0")), BtcUsd);

        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(7500.0m, order.Received);
        Assert.Equal(60.0m, order.Fee);
        Assert.Equal("USD", order.FeeAsset);
    }

    [Theory]
    // Still working.
    [InlineData("pending", "0.00000000", "0.00000", SpotOrderState.Pending, "0")]
    [InlineData("open", "0.00000000", "0.00000", SpotOrderState.Pending, "0")]
    [InlineData("open", "0.10000000", "3000.0", SpotOrderState.Pending, "0.1")]
    // Ended with everything or with a part sold.
    [InlineData("closed", "0.25000000", "7500.0", SpotOrderState.Done, "0.25")]
    [InlineData("canceled", "0.10000000", "3000.0", SpotOrderState.Done, "0.1")]
    [InlineData("expired", "0.10000000", "3000.0", SpotOrderState.Done, "0.1")]
    // Ended with nothing sold.
    [InlineData("canceled", "0.00000000", "0.00000", SpotOrderState.Failed, "0")]
    [InlineData("expired", "0.00000000", "0.00000", SpotOrderState.Failed, "0")]
    [InlineData("canceled", "0.00000000", null, SpotOrderState.Failed, "0")]
    // Answers that do not say how the order ended are never a failure and never a sale.
    [InlineData("closed", "0.00000000", "0.00000", SpotOrderState.Pending, "0")]
    [InlineData("canceled", null, null, SpotOrderState.Pending, "0")]
    [InlineData("canceled", "0.00000000", "3000.0", SpotOrderState.Pending, "0")]
    [InlineData("closed", "0.25000000", "0.00000", SpotOrderState.Pending, "0.25")]
    [InlineData("closed", "0.25000000", null, SpotOrderState.Pending, "0.25")]
    [InlineData("something_new", "0.25000000", "7500.0", SpotOrderState.Pending, "0.25")]
    [InlineData("", "0.00000000", "0.00000", SpotOrderState.Pending, "0")]
    public void Order_state_follows_the_status_and_what_was_executed(string status, string? executed, string? cost, SpotOrderState expected, string sold)
    {
        var order = KrakenClient.ParseOrder("OAAAAA-BBBBB-CCCCCC", Parse(Order(status, executed, cost)), BtcUsd);

        Assert.Equal(expected, order.State);
        Assert.Equal(decimal.Parse(sold, System.Globalization.CultureInfo.InvariantCulture), order.Sold);
        Assert.Equal(status, order.RawStatus);
    }

    [Fact]
    public void A_cancelled_order_says_why()
    {
        var order = KrakenClient.ParseOrder("OAAAAA-BBBBB-CCCCCC",
            Parse(Order("canceled", "0.00000000", "0.00000", reason: "Insufficient funds")), BtcUsd);

        Assert.Equal(SpotOrderState.Failed, order.State);
        Assert.Equal("canceled/Insufficient funds", order.RawStatus);
    }

    [Fact]
    public async Task A_purchase_is_never_reported_as_a_sale()
    {
        var http = new FakeHttp().On("/0/private/QueryOrders", Ok(QueriedOrders));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(BtcUsd, "OBCMZD-JIEE7-77TH3F", "xp1c0ffee"));

        Assert.Contains("not a sell order", ex.Message);
        // The order exists; what it is not is the sale that was asked about. Never "nothing was sold".
        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    // What QueryOrders answers for an id it does not have is not documented. Whatever it is: an order id
    // comes from Kraken, so the order exists and has only not been reported on yet.
    [InlineData("""{"error":["EOrder:Unknown order"]}""")]
    [InlineData("""{"error":[],"result":{}}""")]
    [InlineData("""{"error":[]}""")]
    [InlineData("""{"error":[],"result":[]}""")]
    public async Task An_order_id_kraken_does_not_show_is_an_order_it_has_not_reported_on_and_never_no_order(string answer)
    {
        var http = new FakeHttp().On("/0/private/QueryOrders", answer);

        var order = await Create(http).GetOrderAsync(BtcUsd, "OAAAAA-BBBBB-CCCCCC", "xp1c0ffee");

        // Null would tell the caller that nothing was sold and that it may sell again.
        Assert.NotNull(order);
        Assert.Equal("OAAAAA-BBBBB-CCCCCC", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
        Assert.Equal("not listed", order.RawStatus);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Another_order_in_the_answer_is_never_taken_for_the_one_asked_for_by_id()
    {
        // Kraken's example answer holds two orders. Asked for a third, neither of them is it, and the only
        // entry of an answer is not it either.
        var both = new FakeHttp().On("/0/private/QueryOrders", Ok(QueriedOrders));
        var order = await Create(both).GetOrderAsync(BtcUsd, "OAAAAA-BBBBB-CCCCCC", "xp1c0ffee");
        Assert.NotNull(order);
        Assert.Equal("OAAAAA-BBBBB-CCCCCC", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal("not listed", order.RawStatus);

        var single = new FakeHttp().On("/0/private/QueryOrders",
            Ok("{\"OMMDB2-FSB6Z-7W3HPO\":" + Order("closed", "0.25000000", "7500.0", "60.0") + "}"));
        order = await Create(single).GetOrderAsync(BtcUsd, "OAAAAA-BBBBB-CCCCCC", "xp1c0ffee");
        Assert.NotNull(order);
        Assert.Equal("OAAAAA-BBBBB-CCCCCC", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0m, order.Sold);
        Assert.Equal(0m, order.Received);
    }

    [Fact]
    public async Task An_order_found_by_its_id_has_to_carry_the_client_id_it_was_asked_about()
    {
        static FakeHttp Answer(string? clientOrderId) => new FakeHttp().On("/0/private/QueryOrders",
            Ok("{\"OMMDB2-FSB6Z-7W3HPO\":" + Order("closed", "0.25000000", "7500.0", "60.0", clientOrderId: clientOrderId) + "}"));

        // The same client order id: this is the sale.
        var order = await Create(Answer("xp1c0ffee")).GetOrderAsync(BtcUsd, "OMMDB2-FSB6Z-7W3HPO", "xp1c0ffee");
        Assert.Equal(SpotOrderState.Done, order!.State);
        Assert.Equal(7500.0m, order.Received);

        // An order that names no client order id is taken on the word of its order id.
        order = await Create(Answer(null)).GetOrderAsync(BtcUsd, "OMMDB2-FSB6Z-7W3HPO", "xp1c0ffee");
        Assert.Equal(SpotOrderState.Done, order!.State);

        // A long client id went out as a UUID, and may come back with dashes and in capitals.
        const string longId = "xp1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c";
        var sent = KrakenClient.ClientOrderId(longId);
        var dashed = $"{sent[..8]}-{sent[8..12]}-{sent[12..16]}-{sent[16..20]}-{sent[20..]}".ToUpperInvariant();
        order = await Create(Answer(dashed)).GetOrderAsync(BtcUsd, "OMMDB2-FSB6Z-7W3HPO", longId);
        Assert.Equal(SpotOrderState.Done, order!.State);

        // Another client order id: somebody else's order. Its fills are not reported as this sale.
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(Answer("xp1other")).GetOrderAsync(BtcUsd, "OMMDB2-FSB6Z-7W3HPO", "xp1c0ffee"));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("another client order id", ex.Message);
    }

    [Theory]
    [InlineData("EOrder:Invalid order")]
    [InlineData("EGeneral:Permission denied")]
    [InlineData("EAPI:Rate limit exceeded")]
    [InlineData("EService:Unavailable")]
    public async Task An_error_on_a_lookup_is_not_read_as_no_such_order(string error)
    {
        var byId = new FakeHttp().On("/0/private/QueryOrders", Error(error));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(byId).GetOrderAsync(BtcUsd, "OAAAAA-BBBBB-CCCCCC", "xp1c0ffee"));
        Assert.Equal(error, ex.Code);

        var byClientId = new FakeHttp().On("/0/private/OpenOrders", Ok("""{"open":{}}""")).On("/0/private/ClosedOrders", Error(error));
        ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(byClientId).GetOrderAsync(BtcUsd, null, "xp1c0ffee"));
        Assert.Equal(error, ex.Code);
    }

    [Fact]
    public async Task Without_an_order_id_the_open_and_then_the_closed_orders_are_asked_by_client_id()
    {
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok("""{"open":{}}"""))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", ("OMMDB2-FSB6Z-7W3HPO", Order("closed", "0.25000000", "7500.0", "60.0")))));

        var order = await Create(http).GetOrderAsync(BtcUsd, null, "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.25m, order.Sold);
        Assert.Equal(7500.0m, order.Received);
        Assert.Equal(60.0m, order.Fee);
        Assert.Equal("USD", order.FeeAsset);

        // Open first: an order that closes between the two calls is then still seen by the second.
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("/0/private/OpenOrders", http.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/0/private/ClosedOrders", http.Requests[1].Uri.AbsolutePath);
        Assert.All(http.Requests, r =>
        {
            Assert.Equal("xp1c0ffee", Field(r, "cl_ord_id"));
            Assert.False(HasField(r, "txid"));
            Assert.Equal(KrakenSigner.Sign(Secret, r.Uri.AbsolutePath, Field(r, "nonce"), r.Body), r.Headers["API-Sign"]);
        });
    }

    private const string NoOpenOrders = """{"open":{}}""";
    private const string NoClosedOrders = """{"closed":{},"count":0}""";

    /// <summary>What a lookup by client id answers when it cannot tell: never null, never a refusal.</summary>
    private static async Task<ExchangeApiException> CannotTellAsync(FakeHttp http, string clientId = "xp1c0ffee")
    {
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetOrderAsync(BtcUsd, null, clientId));
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Kraken, ex.Exchange);
        Assert.Null(ex.HttpStatus);
        return ex;
    }

    [Fact]
    public async Task An_order_that_is_still_open_is_found_and_the_closed_orders_are_read_as_well()
    {
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(Listed("open", ("OMMDB2-FSB6Z-7W3HPO", Order("open", "0.10000000", "3000.0")))))
            .On("/0/private/ClosedOrders", Ok(NoClosedOrders));

        var order = await Create(http).GetOrderAsync(BtcUsd, " ", "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", order.OrderId);
        Assert.Equal(SpotOrderState.Pending, order.State);
        Assert.Equal(0.1m, order.Sold);
        // A second order under the same client order id could be among the closed ones.
        Assert.Equal(["/0/private/OpenOrders", "/0/private/ClosedOrders"], http.Requests.Select(r => r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task A_client_id_neither_list_holds_is_unknown_and_never_no_order()
    {
        // Kraken takes an order before its trading engine has processed it, and how soon an order is listed
        // is not documented. "No such order" would tell the caller that it may sell again.
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", Ok(NoClosedOrders));

        var ex = await CannotTellAsync(http);

        Assert.Contains("does not prove", ex.Message);
        // Both lists were asked before that, each once.
        Assert.Equal(["/0/private/OpenOrders", "/0/private/ClosedOrders"], http.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.All(http.Requests, r => Assert.Equal("xp1c0ffee", Field(r, "cl_ord_id")));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Krakens_words_for_an_order_it_does_not_have_are_no_proof_either(bool openSaysUnknown, bool closedSaysUnknown)
    {
        // "Unknown order" is not documented as the answer of these lists, so it is not read as one.
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", openSaysUnknown ? Error("EOrder:Unknown order") : Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", closedSaysUnknown ? Error("EOrder:Unknown order") : Ok(NoClosedOrders));

        await CannotTellAsync(http);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task An_order_one_list_does_not_know_is_still_found_in_the_other()
    {
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Error("EOrder:Unknown order"))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", ("OMMDB2-FSB6Z-7W3HPO", Order("closed", "0.25000000", "7500.0", "60.0")))));

        var order = await Create(http).GetOrderAsync(BtcUsd, null, "xp1c0ffee");

        Assert.Equal(SpotOrderState.Done, order!.State);
        Assert.Equal(7500.0m, order.Received);
    }

    [Fact]
    public async Task A_list_that_holds_other_orders_only_is_no_proof_that_the_order_does_not_exist()
    {
        // Kraken's own example list, as it would come back if the client order id had been ignored.
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", Ok(ClosedOrdersExample));

        var ex = await CannotTellAsync(http);

        Assert.Contains("cannot be told", ex.Message);
    }

    [Fact]
    public async Task An_order_under_another_client_id_is_not_taken_for_the_one_asked_about()
    {
        // Whether Kraken applies the filter by client order id is not verified, so every order is checked
        // for the id it carries itself.
        var other = ("OAAAAA-BBBBB-CCCCCC", Order("closed", "0.25000000", "7500.0", clientOrderId: "xp1other"));
        var none = ("OGGGGG-HHHHH-IIIIII", Order("closed", "0.25000000", "7700.0", clientOrderId: null));
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", other, none)));
        await CannotTellAsync(http);

        var listed = KrakenClient.FindByClientId(Parse(Listed("closed", other, none)), "closed", "xp1c0ffee");
        Assert.Empty(listed.Matches);
        Assert.True(listed.Others);

        // Next to the order asked about, other orders do no harm.
        var mixed = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", other, ("ODDDDD-EEEEE-FFFFFF", Order("canceled", "0.10000000", "3000.0")), none)));
        var found = await Create(mixed).GetOrderAsync(BtcUsd, null, "xp1c0ffee");
        Assert.NotNull(found);
        Assert.Equal("ODDDDD-EEEEE-FFFFFF", found.OrderId);
        Assert.Equal(SpotOrderState.Done, found.State);
        Assert.Equal(0.1m, found.Sold);
    }

    [Fact]
    public async Task Two_orders_under_one_client_id_are_unknown_and_neither_is_reported()
    {
        // Kraken promises a client order id to be unique among open orders only. Which of the two is the
        // sale that was asked about cannot be told, and that there are two is for a person to look at.
        var first = ("OFIRST-EEEEE-FFFFFF", Order("closed", "0.25000000", "7500.0", opened: "1688592012.2317"));
        var later = ("OLATER-BBBBB-CCCCCC", Order("closed", "0.25000000", "7600.0", opened: "1688592099.0001"));

        var bothClosed = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(NoOpenOrders))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", later, first)));
        var ex = await CannotTellAsync(bothClosed);
        Assert.Contains("more than one order", ex.Message);
        Assert.Contains("OFIRST-EEEEE-FFFFFF, OLATER-BBBBB-CCCCCC", ex.Message);

        // One of them still open, the other closed: the same.
        var oneOpen = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(Listed("open", ("OLATER-BBBBB-CCCCCC", Order("open", "0.10000000", "3000.0")))))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", first)));
        ex = await CannotTellAsync(oneOpen);
        Assert.Contains("more than one order", ex.Message);

        // And both open.
        var bothOpen = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(Listed("open", ("OFIRST-EEEEE-FFFFFF", Order("open", "0", "0")), ("OLATER-BBBBB-CCCCCC", Order("open", "0", "0")))))
            .On("/0/private/ClosedOrders", Ok(NoClosedOrders));
        await CannotTellAsync(bothOpen);
    }

    [Fact]
    public async Task An_order_that_closed_between_the_two_readings_is_one_order()
    {
        // Open when the first list was read, closed when the second was: the same order, and the closed
        // entry is the later word on it.
        var http = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(Listed("open", ("OMMDB2-FSB6Z-7W3HPO", Order("open", "0.10000000", "3000.0")))))
            .On("/0/private/ClosedOrders", Ok(Listed("closed", ("OMMDB2-FSB6Z-7W3HPO", Order("closed", "0.25000000", "7500.0", "60.0")))));

        var order = await Create(http).GetOrderAsync(BtcUsd, null, "xp1c0ffee");

        Assert.NotNull(order);
        Assert.Equal("OMMDB2-FSB6Z-7W3HPO", order.OrderId);
        Assert.Equal(SpotOrderState.Done, order.State);
        Assert.Equal(0.25m, order.Sold);
        Assert.Equal(7500.0m, order.Received);
    }

    [Fact]
    public void A_uuid_that_comes_back_with_dashes_is_the_same_id()
    {
        var sent = KrakenClient.ClientOrderId("xp1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c");
        var dashed = $"{sent[..8]}-{sent[8..12]}-{sent[12..16]}-{sent[16..20]}-{sent[20..]}".ToUpperInvariant();
        var list = Parse(Listed("closed", ("OAAAAA-BBBBB-CCCCCC", Order("closed", "0.25000000", "7500.0", clientOrderId: dashed))));

        var listed = KrakenClient.FindByClientId(list, "closed", sent);
        Assert.Equal("OAAAAA-BBBBB-CCCCCC", Assert.Single(listed.Matches).Id);
        Assert.False(listed.Others);

        // Free text has to come back as it went out.
        var freeText = Parse(Listed("closed", ("OAAAAA-BBBBB-CCCCCC", Order("closed", "0.25000000", "7500.0", clientOrderId: "XP1C0FFEE"))));
        listed = KrakenClient.FindByClientId(freeText, "closed", "xp1c0ffee");
        Assert.Empty(listed.Matches);
        Assert.True(listed.Others);
    }

    [Fact]
    public async Task An_answer_without_the_list_is_unknown_and_not_an_empty_list()
    {
        await CannotTellAsync(new FakeHttp().On("/0/private/OpenOrders", Ok("{}")));
        await CannotTellAsync(new FakeHttp().On("/0/private/OpenOrders", """{"error":[]}"""));

        // The same when it is the closed orders that cannot be read, even with the order found open: a
        // second order under the id could not be ruled out.
        var closedUnreadable = new FakeHttp()
            .On("/0/private/OpenOrders", Ok(Listed("open", ("OMMDB2-FSB6Z-7W3HPO", Order("open", "0.10000000", "3000.0")))))
            .On("/0/private/ClosedOrders", Ok("""{"count":0}"""));
        await CannotTellAsync(closedUnreadable);
    }

    // ---------- Where a withdrawal stands ----------

    // The response example of Kraken's WithdrawStatus reference. The transaction ids and addresses are
    // shortened there the same way.
    private const string Withdrawals = """
        [
          {"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg","txid":"29323ce235cee8dae22503caba7....8ad3a506879a03b1e87992923d80428","info":"bc1qm32pq....3ewt0j37s2g","amount":"0.72485000","fee":"0.00020000","time":1688014586,"status":"Pending","key":"btc-wallet-1"},
          {"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FTQcuak-V6Za8qrPnhsTx47yYLz8Tg","txid":"29323ce212ceb2daf81255cbea8a5...ad7a626471e05e1f82929501e82934","info":"bc1qa35ls....3egf0872h3w","amount":"0.72485000","fee":"0.00020000","time":1688015423,"status":"Failure","status-prop":"canceled","key":"btc-wallet-2"}
        ]
        """;

    [Fact]
    public async Task A_withdrawal_is_looked_up_by_the_reference_id_kraken_gave()
    {
        var http = new FakeHttp().On("/0/private/WithdrawStatus", Ok(Withdrawals));
        var client = Create(http);

        var pending = await client.GetWithdrawalAsync("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", "xp1abc", "BTC");

        Assert.NotNull(pending);
        Assert.Equal("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", pending.WithdrawalId);
        Assert.Equal(WithdrawalState.Pending, pending.State);
        Assert.Equal("29323ce235cee8dae22503caba7....8ad3a506879a03b1e87992923d80428", pending.TxId);
        Assert.Equal(0.0002m, pending.Fee);
        Assert.Equal(0.72485m, pending.Amount);
        Assert.Equal("Pending", pending.RawStatus);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.kraken.com/0/private/WithdrawStatus", request.Uri.ToString());
        // Kraken's own code of the asset, as in the request example of the reference.
        Assert.Equal("XBT", Field(request, "asset"));
        Assert.Equal(new[] { "nonce", "asset" }, System.Web.HttpUtility.ParseQueryString(request.Body).AllKeys);
        Assert.Equal(KrakenSigner.Sign(Secret, "/0/private/WithdrawStatus", Field(request, "nonce"), request.Body), request.Headers["API-Sign"]);

        var cancelled = await client.GetWithdrawalAsync("FTQcuak-V6Za8qrPnhsTx47yYLz8Tg", "xp1abc", "BTC");
        Assert.NotNull(cancelled);
        Assert.Equal(WithdrawalState.Failed, cancelled.State);
        Assert.Equal("Failure/canceled", cancelled.RawStatus);
        Assert.Equal(0.72485m, cancelled.Amount);
    }

    [Theory]
    // Every status of the reference without a property.
    [InlineData("Initial", null, WithdrawalState.Pending)]
    [InlineData("Pending", null, WithdrawalState.Pending)]
    [InlineData("Settled", null, WithdrawalState.Pending)]
    [InlineData("Success", null, WithdrawalState.Completed)]
    [InlineData("Failure", null, WithdrawalState.Failed)]
    // A withdrawal on its way stays on its way whatever is being done about it.
    [InlineData("Initial", "onhold", WithdrawalState.Pending)]
    [InlineData("Pending", "onhold", WithdrawalState.Pending)]
    [InlineData("Pending", "cancel-pending", WithdrawalState.Pending)]
    [InlineData("Pending", "cancel-denied", WithdrawalState.Pending)]
    [InlineData("Pending", "canceled", WithdrawalState.Pending)]
    [InlineData("Pending", "return", WithdrawalState.Pending)]
    [InlineData("Settled", "cancel-denied", WithdrawalState.Pending)]
    [InlineData("Settled", "return", WithdrawalState.Pending)]
    // Sent: only when nothing speaks against it.
    [InlineData("Success", "", WithdrawalState.Completed)]
    [InlineData("Success", "cancel-denied", WithdrawalState.Completed)]
    [InlineData("Success", "return", WithdrawalState.Unknown)]
    [InlineData("Success", "canceled", WithdrawalState.Unknown)]
    [InlineData("Success", "cancel-pending", WithdrawalState.Unknown)]
    [InlineData("Success", "onhold", WithdrawalState.Unknown)]
    // Failed with the funds back: cancelled, returned, or without a property.
    [InlineData("Failure", "canceled", WithdrawalState.Failed)]
    [InlineData("Failure", "return", WithdrawalState.Failed)]
    [InlineData("Failure", "cancel-pending", WithdrawalState.Unknown)]
    [InlineData("Failure", "cancel-denied", WithdrawalState.Unknown)]
    [InlineData("Failure", "onhold", WithdrawalState.Unknown)]
    [InlineData("Failure", "something-new", WithdrawalState.Unknown)]
    // Other spellings and statuses.
    [InlineData("success", null, WithdrawalState.Completed)]
    [InlineData("FAILURE", "Canceled", WithdrawalState.Failed)]
    [InlineData("EarlyConfirmed", null, WithdrawalState.Unknown)]
    [InlineData("", null, WithdrawalState.Unknown)]
    public void Withdrawal_status_is_final_only_when_kraken_says_so(string status, string? property, WithdrawalState expected)
    {
        Assert.Equal(expected, KrakenClient.MapWithdrawalStatus(status, property));
    }

    [Fact]
    public void A_withdrawal_row_gives_transaction_fee_and_amount_when_it_has_them()
    {
        var sent = KrakenClient.ParseWithdrawal(Parse(
            """{"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg","txid":"29323ce235cee8dae22503caba7....8ad3a506879a03b1e87992923d80428","info":"bc1qm32pq....3ewt0j37s2g","amount":"0.72485000","fee":"0.00020000","time":1688014586,"status":"Success","key":"btc-wallet-1"}"""),
            "FTQcuak-V6Za8qrWnhzTx67yYHz8Tg");
        Assert.Equal(WithdrawalState.Completed, sent.State);
        Assert.Equal("Success", sent.RawStatus);
        Assert.NotNull(sent.TxId);

        var early = KrakenClient.ParseWithdrawal(Parse("""{"refid":"R1","txid":"","status":"Initial","status-prop":"onhold"}"""), "R1");
        Assert.Equal(WithdrawalState.Pending, early.State);
        Assert.Equal("Initial/onhold", early.RawStatus);
        Assert.Null(early.TxId);
        Assert.Null(early.Fee);
        Assert.Null(early.Amount);

        var noStatus = KrakenClient.ParseWithdrawal(Parse("""{"refid":"R2"}"""), "R2");
        Assert.Equal(WithdrawalState.Unknown, noStatus.State);
    }

    [Fact]
    public async Task A_withdrawal_the_list_does_not_hold_is_unknown_and_never_missing()
    {
        // A reference id exists only for a withdrawal Kraken accepted, and the list covers recent ones only.
        // "No such withdrawal" would be taken as leave to send the funds again.
        var http = new FakeHttp().On("/0/private/WithdrawStatus", Ok(Withdrawals));
        var status = await Create(http).GetWithdrawalAsync("FTQcuak-not-in-the-list", "xp1abc", "BTC");

        Assert.NotNull(status);
        Assert.Equal("FTQcuak-not-in-the-list", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal("not listed", status.RawStatus);
        Assert.Null(status.TxId);

        var empty = new FakeHttp().On("/0/private/WithdrawStatus", Ok("[]"));
        status = await Create(empty).GetWithdrawalAsync("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", "xp1abc", "USDT");
        Assert.NotNull(status);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Equal("USDT", Field(empty.Requests[0], "asset"));
    }

    [Fact]
    public void An_answer_that_is_no_list_cannot_tell_either()
    {
        var unreadable = KrakenClient.FindWithdrawal(Parse("""{"something":"else"}"""), "R1");
        Assert.Equal(WithdrawalState.Unknown, unreadable.State);
        Assert.Null(unreadable.RawStatus);
        Assert.Equal(WithdrawalState.Unknown, KrakenClient.FindWithdrawal(default, "R1").State);

        // The list wrapped the way Kraken wraps a paged answer is read all the same.
        var wrapped = Parse("""{"withdrawals":[{"refid":"R1","status":"Success","txid":"abc"}],"next_cursor":null}""");
        Assert.Equal(WithdrawalState.Completed, KrakenClient.FindWithdrawal(wrapped, "R1").State);
        Assert.Equal("not listed", KrakenClient.FindWithdrawal(wrapped, "R2").RawStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Without_krakens_reference_id_a_withdrawal_is_unknown_and_never_missing(string? withdrawalId)
    {
        // Kraken's withdrawals carry no client id, so nothing read from the list can prove that the
        // withdrawal was not made. "Not found" would be read as "never accepted" and send the funds again.
        var http = new FakeHttp().On("/0/private/WithdrawStatus", Ok(Withdrawals));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetWithdrawalAsync(withdrawalId, "xp1abc", "BTC"));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(ExchangeKind.Kraken, ex.Exchange);
        Assert.Null(ex.HttpStatus);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_row_under_another_reference_id_is_never_taken_for_the_withdrawal_asked_about()
    {
        // The list cannot be asked for one reference id. Whatever it returns, only the row that carries the
        // id is used: here the single row of the answer is a completed withdrawal, but another one.
        var http = new FakeHttp().On("/0/private/WithdrawStatus", Ok(
            """[{"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg","txid":"abc","amount":"0.72485000","fee":"0.00020000","time":1688014586,"status":"Success"}]"""));

        var status = await Create(http).GetWithdrawalAsync("FTQcuak-another-one", "xp1abc", "BTC");

        Assert.NotNull(status);
        Assert.Equal("FTQcuak-another-one", status.WithdrawalId);
        Assert.Equal(WithdrawalState.Unknown, status.State);
        Assert.Null(status.TxId);
        Assert.Null(status.Amount);
        // A reference id in other letters is another id.
        Assert.Equal(WithdrawalState.Unknown, (await Create(http).GetWithdrawalAsync("ftqcuak-v6za8qrwnhztx67yyhz8tg", "xp1abc", "BTC"))!.State);
    }

    [Theory]
    [InlineData("EGeneral:Permission denied", true)]
    [InlineData("EFunding:Unknown asset", false)]
    public async Task An_error_on_the_withdrawal_list_is_passed_on(string error, bool authentication)
    {
        var http = new FakeHttp().On("/0/private/WithdrawStatus", Error(error));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetWithdrawalAsync("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", "xp1abc", "BTC"));
        Assert.Equal(error, ex.Code);
        Assert.Equal(authentication, ex.IsAuthenticationError);
    }

    [Fact]
    public void The_key_hints_name_what_converting_needs()
    {
        Assert.Contains(KrakenExchange.Descriptor.SettlementKeyHints, h => h.Contains("Create & Modify Orders") && h.Contains("Query Closed Orders & Trades"));
        // Without the country no market with USDT is used, which a merchant has to be told.
        Assert.Contains(KrakenExchange.Descriptor.SettlementKeyHints, h => h.Contains("country") && h.Contains("USDT") && h.Contains("USDC"));
    }

    // ---------- What an answer says about a request that moves money ----------

    private const string SavedAddress = """[{"address":"bc1kar0ssrr7xf3vy5l6d3lydnwkre5og2zz3f5ldq","asset":"XBT","method":"Bitcoin","key":"btc_2709","verified":true}]""";
    private const string BitcoinMethod = """[{"asset":"XXBT","method":"Bitcoin","network":"Bitcoin","minimum":"0.0004","fee":{"aclass":"currency","asset":"XXBT","fee":"0.00015"}}]""";

    private static readonly WithdrawalRequest Payout = new()
    {
        Asset = "BTC", Chain = "Bitcoin", Address = "bc1kar0ssrr7xf3vy5l6d3lydnwkre5og2zz3f5ldq", Amount = 0.725m, ClientId = "xp1abc"
    };

    /// <summary>The reads a withdrawal makes first, answered. The withdrawal itself is left to the test.</summary>
    private static FakeHttp WithdrawalReads() => new FakeHttp()
        .On("/0/private/WithdrawAddresses", Ok(SavedAddress))
        .On("/0/private/WithdrawMethods", Ok(BitcoinMethod));

    private const string AddOrderPath = "/0/private/AddOrder";
    private const string WithdrawPath = "/0/private/Withdraw";

    /// <summary>The two requests that move money on Kraken, each with the path it is posted to. Kraken keeps one wallet, so there is no transfer.</summary>
    private static (string Path, FakeHttp Http, Func<KrakenClient, Task> Send) MoneyRequest(string name) => name switch
    {
        "sell" => (AddOrderPath, new FakeHttp(), c => c.SellMarketAsync(Sell(0.25m))),
        "withdraw" => (WithdrawPath, WithdrawalReads(), c => c.WithdrawAsync(Payout)),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary>The request that moves money went out exactly once.</summary>
    private static void AssertSentOnce(FakeHttp http, string path)
    {
        var sent = Assert.Single(http.Requests, r => r.Uri.AbsolutePath == path);
        Assert.Equal(HttpMethod.Post, sent.Method);
        // Whatever else went out were the reads before it.
        Assert.All(http.Requests.Where(r => r != sent), r => Assert.Contains(r.Uri.AbsolutePath, (string[])["/0/private/WithdrawAddresses", "/0/private/WithdrawMethods"]));
    }

    [Theory]
    [InlineData("sell", HttpStatusCode.InternalServerError)]
    [InlineData("sell", HttpStatusCode.BadGateway)]
    [InlineData("sell", HttpStatusCode.ServiceUnavailable)]
    [InlineData("sell", HttpStatusCode.GatewayTimeout)]
    [InlineData("sell", HttpStatusCode.RequestTimeout)]
    [InlineData("sell", (HttpStatusCode)520)]
    [InlineData("withdraw", HttpStatusCode.InternalServerError)]
    [InlineData("withdraw", HttpStatusCode.BadGateway)]
    [InlineData("withdraw", HttpStatusCode.ServiceUnavailable)]
    [InlineData("withdraw", HttpStatusCode.GatewayTimeout)]
    [InlineData("withdraw", HttpStatusCode.RequestTimeout)]
    [InlineData("withdraw", (HttpStatusCode)520)]
    public async Task A_server_error_leaves_the_outcome_open_and_the_request_is_sent_once(string request, HttpStatusCode status)
    {
        foreach (var body in new[] { "<html><body>502 Bad Gateway</body></html>", Error("EService:Unavailable"), """{"error":[]}""", "" })
        {
            var (path, http, send) = MoneyRequest(request);
            http.On(path, body, status);
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(Create(http)));

            Assert.True(ex.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(ex));
            Assert.Equal(status, ex.HttpStatus);
            Assert.DoesNotContain(Secret, ex.Message);
            // Kraken may have taken the request all the same: it is not sent a second time.
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("sell", "")]
    [InlineData("sell", "   ")]
    [InlineData("sell", "<html>")]
    [InlineData("sell", "{\"error\":[],\"result\":{\"txid\":[\"OMMDB2")]
    [InlineData("withdraw", "")]
    [InlineData("withdraw", "   ")]
    [InlineData("withdraw", "<html>")]
    [InlineData("withdraw", "{\"error\":[],\"result\":{\"refid\":\"FTQ")]
    public async Task A_success_without_a_readable_body_leaves_the_outcome_open(string request, string body)
    {
        var (path, http, send) = MoneyRequest(request);
        http.On(path, body);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(Create(http)));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("""{"error":[],"result":{}}""")]
    [InlineData("""{"error":[],"result":{"refid":""}}""")]
    [InlineData("""{"error":[],"result":{"refid":null}}""")]
    [InlineData("""{"error":[],"result":{"refid":{"id":"FTQcuak"}}}""")]
    [InlineData("""{"error":[],"result":null}""")]
    [InlineData("""{"error":[]}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task An_accepted_withdrawal_without_a_reference_id_leaves_the_outcome_open(string answer)
    {
        // Kraken took the request. Without the reference id the withdrawal cannot even be looked up.
        var http = WithdrawalReads().On(WithdrawPath, answer);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).WithdrawAsync(Payout));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, WithdrawPath);
    }

    [Theory]
    // Kraken's error guide: the order may have been placed despite the timeout.
    [InlineData("sell", "EService:Deadline elapsed")]
    // Something failed on Kraken's side. That is not the request being turned down.
    [InlineData("sell", "EService:Unavailable")]
    [InlineData("sell", "EService:Busy")]
    [InlineData("sell", "EGeneral:Internal error")]
    [InlineData("sell", "EGeneral:Internal error:5")]
    // A service error nobody has seen yet is not read as a refusal either.
    [InlineData("sell", "EService:Something new")]
    [InlineData("withdraw", "EService:Deadline elapsed")]
    [InlineData("withdraw", "EService:Unavailable")]
    [InlineData("withdraw", "EService:Busy")]
    [InlineData("withdraw", "EGeneral:Internal error")]
    [InlineData("withdraw", "EService:Something new")]
    public async Task Krakens_own_words_for_a_failure_on_its_side_leave_the_outcome_open(string request, string error)
    {
        var (path, http, send) = MoneyRequest(request);
        // Kraken answers HTTP 200 and puts the error in the body.
        http.On(path, Error(error));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(Create(http)));

        Assert.Equal(error, ex.Code);
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.False(ex.IsRateLimited);
        Assert.False(ex.IsAuthenticationError);
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("sell", "EOrder:Insufficient funds", HttpStatusCode.OK)]
    [InlineData("sell", "EOrder:Order minimum not met", HttpStatusCode.OK)]
    [InlineData("sell", "EService:Market in cancel_only mode", HttpStatusCode.OK)]
    [InlineData("sell", "EService:Market in post_only mode", HttpStatusCode.OK)]
    [InlineData("sell", "EService: Throttled: 1765540800", HttpStatusCode.OK)]
    [InlineData("sell", "EOrder:Rate limit exceeded", HttpStatusCode.OK)]
    [InlineData("sell", "EGeneral:Permission denied", HttpStatusCode.OK)]
    [InlineData("sell", "EGeneral:Invalid arguments", HttpStatusCode.OK)]
    [InlineData("sell", "EGeneral:Invalid arguments", HttpStatusCode.BadRequest)]
    [InlineData("sell", "EAPI:Invalid key", HttpStatusCode.Forbidden)]
    [InlineData("sell", "EAPI:Rate limit exceeded", HttpStatusCode.TooManyRequests)]
    [InlineData("withdraw", "EFunding:Max fee exceeded", HttpStatusCode.OK)]
    [InlineData("withdraw", "EFunding:Invalid amount", HttpStatusCode.OK)]
    [InlineData("withdraw", "EGeneral:Permission denied", HttpStatusCode.OK)]
    [InlineData("withdraw", "EService: Throttled: 1765540800", HttpStatusCode.OK)]
    [InlineData("withdraw", "EGeneral:Invalid arguments", HttpStatusCode.BadRequest)]
    [InlineData("withdraw", "EAPI:Invalid key", HttpStatusCode.Forbidden)]
    [InlineData("withdraw", "EAPI:Rate limit exceeded", HttpStatusCode.TooManyRequests)]
    public async Task A_refusal_is_not_an_open_outcome(string request, string error, HttpStatusCode status)
    {
        var (path, http, send) = MoneyRequest(request);
        http.On(path, Error(error), status);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => send(Create(http)));

        Assert.Equal(error, ex.Code);
        // Kraken said no: nothing was sold and nothing was sent.
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        AssertSentOnce(http, path);
    }

    [Theory]
    [InlineData("EService:Deadline elapsed", true)]
    [InlineData("EService:Unavailable", true)]
    [InlineData("EService:Busy", true)]
    [InlineData("eservice:unavailable", true)]
    [InlineData("EService: Unavailable", true)]
    [InlineData("EGeneral:Internal error", true)]
    [InlineData("EGeneral:Internal error:5", true)]
    [InlineData("EService:Market in cancel_only mode", false)]
    [InlineData("EService:Market in post_only mode", false)]
    [InlineData("EService:Market in limit_only mode", false)]
    [InlineData("EService: Throttled: 1765540800", false)]
    [InlineData("EOrder:Insufficient funds", false)]
    [InlineData("EOrder:Unknown order", false)]
    [InlineData("EAPI:Invalid nonce", false)]
    [InlineData("EGeneral:Invalid arguments", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_failure_on_krakens_side_leaves_the_outcome_open(string? error, bool open)
    {
        Assert.Equal(open, KrakenClient.LeavesOutcomeOpen(error));
    }

    [Fact]
    public async Task A_dropped_connection_on_a_request_that_moves_money_is_not_a_refusal()
    {
        foreach (var request in new[] { "sell", "withdraw" })
        {
            var (path, http, send) = MoneyRequest(request);
            http.On(r => r.RequestUri!.AbsolutePath == path ? throw new HttpRequestException("The connection was reset.") : null);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => send(Create(http)));

            // The request may have arrived. Only a refusal proves that nothing moved, and this is none.
            Assert.False(ExchangeApiException.IsRefusal(ex));
            AssertSentOnce(http, path);
        }
    }

    [Theory]
    [InlineData("/0/private/WithdrawAddresses", HttpStatusCode.InternalServerError)]
    [InlineData("/0/private/WithdrawAddresses", HttpStatusCode.BadGateway)]
    [InlineData("/0/private/WithdrawMethods", HttpStatusCode.ServiceUnavailable)]
    [InlineData("/0/private/WithdrawMethods", HttpStatusCode.GatewayTimeout)]
    public async Task A_read_that_fails_before_the_withdrawal_means_nothing_was_sent(string failing, HttpStatusCode status)
    {
        // By itself a server error leaves the outcome open. Here it answered a read that moves nothing, and
        // the withdrawal was never asked for: that is certain, and it is said so.
        var http = new FakeHttp().On(failing, Error("EService:Unavailable"), status);
        WithdrawalReadsOn(http).On(WithdrawPath, Ok("""{"refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).WithdrawAsync(Payout));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal("EService:Unavailable", ex.Code);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == WithdrawPath);
    }

    [Theory]
    [InlineData("/0/private/WithdrawAddresses")]
    [InlineData("/0/private/WithdrawMethods")]
    public async Task A_read_that_drops_before_the_withdrawal_means_nothing_was_sent(string failing)
    {
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath == failing ? throw new HttpRequestException("The connection was reset by key123.") : null);
        WithdrawalReadsOn(http).On(WithdrawPath, Ok("""{"refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).WithdrawAsync(Payout));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Contains("Nothing was sent", ex.Message);
        // The kind of failure is named, its text is not passed on.
        Assert.Contains(nameof(HttpRequestException), ex.Message);
        Assert.DoesNotContain("reset", ex.Message);
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == WithdrawPath);
    }

    [Fact]
    public async Task A_withdrawal_the_caller_cancels_during_its_reads_ends_as_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        var http = new FakeHttp().On(r =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(http).WithdrawAsync(Payout, cancel.Token));
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == WithdrawPath);
    }

    private static FakeHttp WithdrawalReadsOn(FakeHttp http) => http
        .On("/0/private/WithdrawAddresses", Ok(SavedAddress))
        .On("/0/private/WithdrawMethods", Ok(BitcoinMethod));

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
        var client = new KrakenClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Kraken,
            Credentials = new ExchangeCredentials(apiKey, Secret)
        }, new FixedTime(Now));
        foreach (var send in new Func<Task>[]
                 {
                     () => client.SellMarketAsync(new SpotSellRequest { Market = BtcUsd, Amount = 0.01m, ClientId = "xp1abc" }),
                     () => client.WithdrawAsync(Payout),
                     () => client.GetOrderAsync(BtcUsd, "OQCLML-BW3P3-BUCMWZ", "xp1abc"),
                     () => client.GetOrderAsync(BtcUsd, null, "xp1abc"),
                     () => client.GetWithdrawalAsync("AGBSO6T-UFMTTQ-I7KGS6", "xp1abc", "BTC"),
                     () => client.GetTradingBalancesAsync(null),
                     () => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }),
                     () => client.GetAccountAsync()
                 })
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(send);
            // Nothing left this machine, so this is a refusal, and its words do not repeat the key.
            Assert.False(ex.OutcomeUnknown);
            Assert.Contains("Nothing was sent", ex.Message);
            Assert.DoesNotContain(apiKey, ex.Message);
            Assert.DoesNotContain("123", ex.Message);
            Assert.DoesNotContain("Injected", ex.Message);
        }
        Assert.Empty(http.Requests);
    }
}
