using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Rates;
using ExchangePay.Core.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Rates: the default rules the plugin adds, the rate sources it registers and the cache of the exchanges'
/// prices. Rules are evaluated by BTCPay Server's own rule engine and rate fetcher, the way an invoice's
/// rate is; the exchanges are pretend price sources, and no test opens a connection.
/// </summary>
public sealed class RatesTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The assets as the plugin builds them when it starts without extra assets.</summary>
    private static ExchangePayAssets PluginAssets(string? extra = null) =>
        ExchangePayAssets.FromConfiguration(extra, ExchangePayAssets.ReadFiatCodes());

    private static AssetDefinition Asset(string code) => new(code, code, 8, 2);

    /// <summary>
    /// The default rules a server ends up with: BTCPay Server's own recommended exchanges, whatever other
    /// plugins registered before this one, and then the plugin's.
    /// </summary>
    private static DefaultRulesCollection ServerRules(ExchangePayAssets assets, params string[][] otherPlugins)
    {
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        foreach (var rules in otherPlugins)
            services.AddSingleton(new DefaultRules(rules));
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);
        ExchangePayPlugin.AddRates(services, assets);
        using var provider = services.BuildServiceProvider();
        return new DefaultRulesCollection(provider.GetServices<DefaultRules>());
    }

    private static RateFetcher Fetcher(params IRateProvider[] providers) => new(new RateProviderFactory(new NoNetwork(), providers));

    /// <summary>BTCPay Server's own sources as far as the rules below need them.</summary>
    private static IRateProvider[] BitcoinPrices() =>
    [
        new FixedRates("kraken", ("BTC_USD", 50_000m, 50_000m), ("BTC_EUR", 46_000m, 46_000m), ("BTC_CHF", 44_000m, 44_000m)),
        new FixedRates("bitbank", ("BTC_JPY", 7_500_000m, 7_500_000m))
    ];

    private static CombinedRateProvider Median(TickerCache cache, CapturedLogs? logs, params ITickerSource[] sources) =>
        new(sources, cache, (logs ?? new CapturedLogs()).For<CombinedRateProvider>());

    private static TickerCache NewCache(FixedTime? time = null, NoNetwork? http = null) =>
        new(http ?? new NoNetwork(), time ?? new FixedTime(Start));

    private static async Task<RateResult> RateAsync(RateFetcher fetcher, RateRules rules, string pair) =>
        await fetcher.FetchRate(CurrencyPair.Parse(pair), rules, null, Cancel);

    // ---- The default rules ------------------------------------------------------------------------

    [Fact]
    public void An_asset_nobody_prices_is_priced_through_its_USDT_market_on_the_exchanges()
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB"), Asset("ETH")], []);

        Assert.Equal(
        [
            "USDT_USD = 1;",
            "USDT_BTC = USD_BTC;",
            "USDT_X = USDT_BTC * BTC_X;",
            "ARB_X = ARB_USDT * USDT_X;",
            "ARB_USDT = cex(ARB_USDT);",
            "ETH_X = ETH_USDT * USDT_X;",
            "ETH_USDT = cex(ETH_USDT);"
        ], plan.Rules);
        Assert.Empty(plan.AlreadyPriced);
        Assert.Empty(plan.LeftOut);
        Assert.Equal(string.Join('\n', plan.Rules), plan.Script);
        Assert.Equal("cex", ExchangePayRates.CombinedId);
        Assert.Equal("USDT", ExchangePayDefaultRules.Anchor);
    }

    [Fact]
    public void An_asset_that_has_a_default_rule_already_keeps_it()
    {
        string[] litecoin = ["LTC_X = LTC_BTC * BTC_X;", "LTC_BTC = coingecko(LTC_BTC);"];
        var monero = "XMR_X = XMR_BTC * BTC_X;\nXMR_BTC = kraken(XMR_BTC);";

        var plan = ExchangePayDefaultRules.Build(
            [Asset("USDT"), Asset("LTC"), Asset("ARB"), Asset("XMR"), Asset("BTC"), Asset("SATS")],
            [string.Join('\n', litecoin), monero]);

        // BTC and SATS are priced by BTCPay Server itself, whatever is registered.
        Assert.Equal(["LTC", "XMR", "BTC", "SATS"], plan.AlreadyPriced);
        Assert.DoesNotContain(plan.Rules, r => r.StartsWith("LTC_") || r.StartsWith("XMR_") || r.StartsWith("BTC_") || r.StartsWith("SATS_"));
        Assert.Contains("ARB_X = ARB_USDT * USDT_X;", plan.Rules);
        Assert.Contains("USDT_USD = 1;", plan.Rules);
        Assert.Empty(plan.LeftOut);
    }

    [Fact]
    public void When_another_plugin_prices_USDT_its_rule_is_the_anchor_and_the_other_assets_still_go_through_USDT()
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB")],
            ["USDT_X = USDT_BTC * BTC_X;\nUSDT_BTC = bitfinex(UST_BTC);"]);

        Assert.Equal(["ARB_X = ARB_USDT * USDT_X;", "ARB_USDT = cex(ARB_USDT);"], plan.Rules);
        Assert.DoesNotContain(plan.Rules, r => r.StartsWith("USDT_"));
    }

    [Fact]
    public void A_rule_for_every_currency_prices_no_asset()
    {
        // BTCPay Server's recommended exchanges look like this. They say how anything is priced in euro,
        // not how ARB is priced.
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB")],
            ["X_EUR = kraken(X_EUR);", "X_X = coingecko(X_X);", "X_ARB = kraken(X_ARB);"]);

        Assert.Empty(plan.AlreadyPriced);
        Assert.Contains("ARB_X = ARB_USDT * USDT_X;", plan.Rules);
        Assert.Contains("USDT_X = USDT_BTC * BTC_X;", plan.Rules);
    }

    [Theory]
    [InlineData("LTC_BTC = kraken(LTC_BTC);", "LTC")]
    [InlineData("ltc_x=ltc_btc*btc_x;", "LTC")]
    [InlineData("// rates\nDOGE_X = DOGE_BTC * BTC_X;DOGE_BTC = bitpay(DOGE_BTC);", "DOGE")]
    [InlineData("A1_X  =  A1_BTC * BTC_X;", "A1")]
    public void Priced_means_a_rule_whose_left_side_starts_with_the_currency(string script, string expected)
    {
        Assert.Contains(expected, ExchangePayDefaultRules.PricedCurrencies([script]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("X_USD = kraken(X_USD);")]
    [InlineData("BTC_X = kraken(BTC_LTC) * 2;")]
    [InlineData("BTC_EUR = kraken(BTC_EUR) * (0.9, 1.1);")]
    public void A_currency_that_only_appears_on_the_right_or_inside_a_rule_is_not_priced(string script)
    {
        var priced = ExchangePayDefaultRules.PricedCurrencies([script, null!]);

        Assert.DoesNotContain("LTC", priced);
        Assert.DoesNotContain("X", priced);
        Assert.DoesNotContain("USD", priced);
        Assert.DoesNotContain("EUR", priced);
    }

    [Theory]
    [InlineData("1INCH")]
    [InlineData("X")]
    [InlineData("A-B")]
    [InlineData("A_B")]
    [InlineData("ÄBC")]
    [InlineData("")]
    public void A_code_the_rule_language_cannot_express_gets_no_rule_and_is_named(string code)
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset(code), Asset("ARB")], []);

        Assert.Equal([code.Trim().ToUpperInvariant()], plan.LeftOut);
        Assert.Equal(5, plan.Rules.Count);
        Assert.Contains("ARB_USDT = cex(ARB_USDT);", plan.Rules);
        // What is registered still parses as a whole.
        Assert.NotNull(ExchangePayDefaultRules.Create(plan));
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("DO")]
    [InlineData("IF")]
    [InlineData("AS")]
    [InlineData("IN")]
    [InlineData("IS")]
    [InlineData("VAR")]
    [InlineData("NEW")]
    public void A_code_that_reads_like_a_word_of_the_language_never_stops_the_rules_from_being_built(string code)
    {
        // Codes are upper case and the rule language's own words are lower case, so such a code is a name
        // like any other; should BTCPay Server ever refuse one, the asset goes without a rule instead.
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset(code)], []);

        var created = ExchangePayDefaultRules.Create(plan);

        Assert.NotNull(created);
        Assert.True(plan.LeftOut.Count == 0 ? plan.Rules.Count == 5 : plan.Rules.Count == 3);
    }

    [Fact]
    public void An_asset_listed_twice_gets_its_rules_once()
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB"), Asset("arb "), Asset("USDT")], []);

        Assert.Equal(5, plan.Rules.Count);
        Assert.Single(plan.Rules, r => r.StartsWith("ARB_X"));
    }

    [Fact]
    public void The_rules_stay_inside_the_plugin_s_share_of_the_script_and_name_what_did_not_fit()
    {
        var many = Enumerable.Range(0, 1000).Select(i => Asset("COIN" + i.ToString("D4"))).Prepend(Asset("USDT")).ToArray();

        var plan = ExchangePayDefaultRules.Build(many, []);

        Assert.True(plan.Script.Length <= ExchangePayDefaultRules.MaxScriptLength);
        Assert.NotEmpty(plan.LeftOut);
        Assert.Equal(1000, plan.LeftOut.Count + (plan.Rules.Count - 3) / 2);
        // The first assets are the ones that fit.
        Assert.Contains("COIN0000_X = COIN0000_USDT * USDT_X;", plan.Rules);
        Assert.Equal("COIN0999", plan.LeftOut[^1]);
        Assert.NotNull(ExchangePayDefaultRules.Create(plan));
        Assert.Equal(8_000, ExchangePayDefaultRules.MaxScriptLength);
    }

    [Fact]
    public void Nothing_to_add_registers_nothing()
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("BTC")], ["USDT_X = USDT_BTC * BTC_X;"]);

        Assert.Empty(plan.Rules);
        Assert.Null(ExchangePayDefaultRules.Create(plan));
    }

    [Fact]
    public void A_plan_whose_rules_are_registered_is_handed_on_as_it_is()
    {
        var plan = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB")], []);

        var (registered, rules) = ExchangePayDefaultRules.Register(plan);

        Assert.Same(plan, registered);
        Assert.NotNull(rules);
        Assert.Equal(RateRules.Parse(plan.Script).ToString(), rules.Rules.ToString());

        var nothing = ExchangePayDefaultRules.Build([Asset("USDT"), Asset("BTC")], ["USDT_X = USDT_BTC * BTC_X;"]);
        Assert.Empty(nothing.Rules);
        Assert.Equal((nothing, null), ExchangePayDefaultRules.Register(nothing));
    }

    [Fact]
    public void Rules_that_are_not_taken_as_a_whole_leave_a_plan_that_claims_none_of_them()
    {
        // Every line of a plan was read on its own when the plan was built. Should the whole still not be
        // taken, nothing is registered, and nothing may go on saying that it was.
        var plan = new ExchangePayDefaultRules.Plan(
            ["USDT_USD = 1;", "ARB_X = ARB_USDT * USDT_X;", "ARB_USDT = cex(ARB_USDT);", "this is no rule"], ["LTC"], ["BAD-CODE"]);
        Assert.Null(ExchangePayDefaultRules.Create(plan));

        var (registered, rules) = ExchangePayDefaultRules.Register(plan);

        Assert.Null(rules);
        Assert.Empty(registered.Rules);
        Assert.Empty(registered.RulesOf("USDT"));
        Assert.Empty(registered.RulesOf("ARB"));
        Assert.Equal(["LTC"], registered.AlreadyPriced);
        // Reported at start-up with the others that got no rule, each once.
        Assert.Equal(["BAD-CODE", "USDT", "ARB"], registered.LeftOut);
    }

    [Fact]
    public void The_plugin_s_rules_come_after_other_plugins_and_before_the_recommended_exchanges()
    {
        var created = ExchangePayDefaultRules.Create(ExchangePayDefaultRules.Build([Asset("USDT"), Asset("ARB")], []));

        Assert.NotNull(created);
        Assert.Equal(5, created.Order);
        Assert.True(created.Order > new DefaultRules("LTC_X = LTC_BTC * BTC_X;").Order);
        Assert.True(created.Order < DefaultRules.HardcodedRecommendedExchangeOrder);
        Assert.IsNotType<DefaultRules.Recommendation>(created);
    }

    [Fact]
    public void Only_rules_registered_as_default_rules_count_and_the_recommended_exchanges_do_not()
    {
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        services.AddSingleton(new DefaultRules(["LTC_X = LTC_BTC * BTC_X;", "LTC_BTC = coingecko(LTC_BTC);"]));
        services.AddSingleton<DefaultRules>(_ => new DefaultRules("DOGE_X = DOGE_BTC * BTC_X;"));
        services.AddKeyedSingleton("other", new DefaultRules("XMR_X = XMR_BTC * BTC_X;"));

        var scripts = ExchangePayDefaultRules.RegisteredScripts(services);

        // A rule set that is built later by a factory cannot be read while services are registered.
        var script = Assert.Single(scripts);
        Assert.Contains("LTC_X", script);
        Assert.Equal(["LTC"], ExchangePayDefaultRules.PricedCurrencies(scripts));
    }

    [Fact]
    public void On_a_server_the_catalog_s_assets_get_rules_and_BTCPay_Server_s_own_stay_as_they_are()
    {
        var assets = PluginAssets();
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        services.AddSingleton(new DefaultRules(["LTC_X = LTC_BTC * BTC_X;", "LTC_BTC = coingecko(LTC_BTC);"]));
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);

        ExchangePayPlugin.AddRates(services, assets);

        using var provider = services.BuildServiceProvider();
        var plan = provider.GetRequiredService<ExchangePayDefaultRules.Plan>();
        Assert.Equal(["BTC", "LTC"], plan.AlreadyPriced.Order());
        Assert.Empty(plan.LeftOut);
        Assert.Equal(3 + 2 * (assets.All.Count - 3), plan.Rules.Count);
        var mine = Assert.Single(provider.GetServices<DefaultRules>(), r => r.Order == ExchangePayDefaultRules.Order);
        Assert.Equal(RateRules.Parse(plan.Script).ToString(), mine.Rules.ToString());

        // The whole script BTCPay Server joins still parses and stays far below its limit of 20,000 characters.
        var all = new DefaultRulesCollection(provider.GetServices<DefaultRules>());
        Assert.True(all.Consolidated.ToString().Length < 12_000, $"{all.Consolidated.ToString().Length} characters");
        Assert.True(plan.Script.Length <= ExchangePayDefaultRules.MaxScriptLength);
        // Litecoin's rule is the other plugin's, Bitcoin's is the recommended exchange's.
        Assert.Equal("coingecko(LTC_BTC) * kraken(BTC_EUR)", all.Consolidated.GetRuleFor(CurrencyPair.Parse("LTC_EUR")).ToString());
        Assert.Equal("kraken(BTC_EUR)", all.Consolidated.GetRuleFor(CurrencyPair.Parse("BTC_EUR")).ToString());
    }

    [Fact]
    public void Rules_of_others_that_could_not_be_seen_while_registering_are_known_once_the_server_runs()
    {
        var assets = PluginAssets();
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        // Built by a factory: there is nothing to read yet while the plugin registers its rules.
        services.AddSingleton<DefaultRules>(_ => new DefaultRules("ARB_USD = other(ARB_USD);"));
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);

        ExchangePayPlugin.AddRates(services, assets);
        // A plugin that is loaded later.
        services.AddSingleton(new DefaultRules(["USDT_USD = 0.99;", "USDT_X = USDT_USD * USD_X;"]));

        using var provider = services.BuildServiceProvider();
        var plan = provider.GetRequiredService<ExchangePayDefaultRules.Plan>();
        Assert.NotEmpty(plan.RulesOf("ARB"));
        Assert.NotEmpty(plan.RulesOf("USDT"));
        var others = provider.GetRequiredService<ExchangePayDefaultRules.Others>();
        Assert.True(others.Price("ARB"));
        Assert.True(others.Price(" usdt "));
        // The plugin's own rules are not another's, and neither are the recommended exchanges (X_EUR...).
        Assert.False(others.Price("ETH"));
        Assert.False(others.Price("X"));
        Assert.False(others.Price("EUR"));
        Assert.False(ExchangePayDefaultRules.Others.None.Price("USDT"));

        // What the page says with this is true of BTCPay Server: for these pairs it uses the other's rule.
        var all = new DefaultRulesCollection(provider.GetServices<DefaultRules>());
        Assert.Equal("other(ARB_USD)", all.Consolidated.GetRuleFor(CurrencyPair.Parse("ARB_USD")).ToString());
        Assert.Equal("0.99", all.Consolidated.GetRuleFor(CurrencyPair.Parse("USDT_USD")).ToString());
        Assert.Equal("cex(ETH_USDT) * 0.99", all.Consolidated.GetRuleFor(CurrencyPair.Parse("ETH_USD")).ToString());
    }

    // ---- What the rules come to, evaluated by BTCPay Server ------------------------------------------

    [Fact]
    public async Task USDT_is_one_US_dollar_and_reaches_every_other_currency_through_the_store_s_bitcoin_rates()
    {
        var rules = ServerRules(PluginAssets()).Consolidated;
        var fetcher = Fetcher(BitcoinPrices());

        var usd = await RateAsync(fetcher, rules, "USDT_USD");
        var eur = await RateAsync(fetcher, rules, "USDT_EUR");
        var jpy = await RateAsync(fetcher, rules, "USDT_JPY");
        var btc = await RateAsync(fetcher, rules, "USDT_BTC");
        var sats = await RateAsync(fetcher, rules, "USDT_SATS");

        // No market is asked for the dollar: a de-peg does not move a store's dollar prices.
        Assert.Equal("1", usd.Rule);
        Assert.Equal(1m, usd.BidAsk.Bid);
        Assert.Equal(1m, usd.BidAsk.Ask);
        Assert.Equal("((1 / kraken(BTC_USD))) * kraken(BTC_EUR)", eur.Rule);
        Assert.Equal(0.92m, eur.BidAsk.Bid);
        Assert.Equal(150m, jpy.BidAsk.Bid);
        Assert.Equal(0.00002m, btc.BidAsk.Bid);
        Assert.Equal(2000m, sats.BidAsk.Bid);
        Assert.All(new[] { usd, eur, jpy, btc, sats }, r => Assert.Empty(r.Errors));
    }

    [Fact]
    public async Task An_asset_is_priced_by_the_median_of_its_USDT_market_times_the_USDT_rate()
    {
        var rules = ServerRules(PluginAssets()).Consolidated;
        var cache = NewCache();
        var fetcher = Fetcher([.. BitcoinPrices(), Median(cache, null,
            new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2001m)),
            new FakeTickers("two", new Ticker("ETH", "USDT", 2010m, 2011m)),
            new FakeTickers("three", new Ticker("ETH", "USDT", 2500m, 2501m)))]);

        var usdt = await RateAsync(fetcher, rules, "ETH_USDT");
        var usd = await RateAsync(fetcher, rules, "ETH_USD");
        var eur = await RateAsync(fetcher, rules, "ETH_EUR");
        var btc = await RateAsync(fetcher, rules, "ETH_BTC");

        Assert.Equal("cex(ETH_USDT)", usdt.Rule);
        Assert.Equal(2010m, usdt.BidAsk.Bid);
        Assert.Equal(2011m, usdt.BidAsk.Ask);
        Assert.Equal("cex(ETH_USDT) * 1", usd.Rule);
        Assert.Equal(2010m, usd.BidAsk.Bid);
        Assert.Equal("cex(ETH_USDT) * (((1 / kraken(BTC_USD))) * kraken(BTC_EUR))", eur.Rule);
        Assert.Equal(1849.2m, eur.BidAsk.Bid);
        Assert.Equal(1850.12m, eur.BidAsk.Ask);
        Assert.Equal(0.0402m, btc.BidAsk.Bid);
        Assert.All(new[] { usdt, usd, eur, btc }, r => Assert.Empty(r.Errors));
    }

    [Fact]
    public async Task The_plugin_s_rule_wins_over_the_recommended_exchange_of_the_invoice_currency()
    {
        // "X_EUR = kraken(X_EUR)" fits ETH_EUR just as well as "ETH_X = ..." does, and Kraken's ETH/EUR
        // market is not what the plugin prices with.
        var rules = ServerRules(PluginAssets()).Consolidated;

        var rule = rules.GetRuleFor(CurrencyPair.Parse("ETH_EUR"));

        Assert.DoesNotContain("kraken(ETH_EUR)", rule.ToString());
        Assert.StartsWith("cex(ETH_USDT)", rule.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_store_s_preferred_exchange_prices_bitcoin_and_the_plugin_s_assets_still_go_through_USDT()
    {
        var rules = ServerRules(PluginAssets()).WithPreferredExchange("bitstamp");
        var cache = NewCache();
        var fetcher = Fetcher(
            new FixedRates("bitstamp", ("BTC_USD", 40_000m, 40_000m), ("BTC_EUR", 38_000m, 38_000m), ("ETH_EUR", 1m, 1m)),
            Median(cache, null, new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2000m))));

        var eur = await RateAsync(fetcher, rules, "ETH_EUR");
        var usdtEur = await RateAsync(fetcher, rules, "USDT_EUR");

        // The dollar's bitcoin price is asked of the preferred exchange; BTCPay Server turns its BTC/USD market round.
        Assert.Equal("cex(ETH_USDT) * (bitstamp(USD_BTC) * bitstamp(BTC_EUR))", eur.Rule);
        Assert.Empty(eur.Errors);
        Assert.Equal(1900m, eur.BidAsk.Bid);
        Assert.Equal(0.95m, usdtEur.BidAsk.Bid);
    }

    [Fact]
    public async Task Every_asset_of_the_catalog_gets_a_rate_in_the_usual_invoice_currencies()
    {
        var assets = PluginAssets();
        var rules = ServerRules(assets).Consolidated;
        var tickers = assets.All.Where(a => a.Code != "USDT").Select(a => new Ticker(a.Code, "USDT", 2m, 2m)).ToArray();
        var fetcher = Fetcher([.. BitcoinPrices(), Median(NewCache(), null, new FakeTickers("one", tickers))]);

        foreach (var asset in assets.All)
        {
            foreach (var currency in new[] { "USD", "EUR", "CHF", "JPY", "BTC", "SATS", "USDT" })
            {
                if (asset.Code == currency)
                    continue;
                var result = await RateAsync(fetcher, rules, $"{asset.Code}_{currency}");
                Assert.True(result.Errors.Count == 0 && result.BidAsk is { Bid: > 0m },
                    $"{asset.Code}_{currency}: {result.EvaluatedRule} ({string.Join(", ", result.Errors)})");
            }
        }
    }

    [Fact]
    public async Task When_no_exchange_lists_the_market_the_asset_has_no_rate_rather_than_a_wrong_one()
    {
        var rules = ServerRules(PluginAssets()).Consolidated;
        var fetcher = Fetcher([.. BitcoinPrices(), Median(NewCache(), null,
            new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2000m)))]);

        var result = await RateAsync(fetcher, rules, "ARB_EUR");

        Assert.Null(result.BidAsk);
        Assert.Contains(RateRulesErrors.RateUnavailable, result.Errors);
    }

    [Fact]
    public async Task When_no_exchange_answers_the_asset_has_no_rate_and_bitcoin_is_not_touched()
    {
        var rules = ServerRules(PluginAssets()).Consolidated;
        var fetcher = Fetcher([.. BitcoinPrices(), Median(NewCache(), null,
            new FakeTickers("one") { Error = new HttpRequestException("Connection refused") },
            new FakeTickers("two") { Error = new TimeoutException("Two did not answer the price request in time.") })]);

        var eth = await RateAsync(fetcher, rules, "ETH_EUR");
        var btc = await RateAsync(fetcher, rules, "BTC_EUR");
        var usdt = await RateAsync(fetcher, rules, "USDT_EUR");

        Assert.Null(eth.BidAsk);
        Assert.Contains(RateRulesErrors.RateUnavailable, eth.Errors);
        var failure = Assert.Single(eth.ExchangeExceptions);
        Assert.Equal("cex", failure.ExchangeName);
        Assert.Equal("None of the exchanges answered the price request.", failure.Exception.Message);
        // USDT and bitcoin do not depend on the exchanges' markets.
        Assert.Equal(46_000m, btc.BidAsk.Bid);
        Assert.Equal(0.92m, usdt.BidAsk.Bid);
    }

    [Fact]
    public void A_store_with_rate_scripting_gets_none_of_the_default_rules()
    {
        // BTCPay Server's behaviour, written down because it decides what a settings page has to warn about.
        var defaults = ServerRules(PluginAssets());
        var settings = new StoreBlob.RateSettings { RateScripting = true, RateScript = "BTC_X = kraken(BTC_X);" };

        var rule = settings.GetRateRules(defaults, 0m).GetRuleFor(CurrencyPair.Parse("ETH_EUR"));

        Assert.Contains("ERR_NO_RULE_MATCH", rule.ToString());
        Assert.StartsWith("cex(ETH_USDT)", new StoreBlob.RateSettings().GetRateRules(defaults, 0m).GetRuleFor(CurrencyPair.Parse("ETH_EUR")).ToString());
    }

    // ---- National currency codes and MNT -------------------------------------------------------------

    [Fact]
    public void The_fiat_codes_are_the_national_currencies_of_BTCPay_Server_s_own_table()
    {
        var codes = ExchangePayAssets.ReadFiatCodes();

        Assert.True(codes.Count > 150, $"{codes.Count} codes");
        Assert.All(new[] { "USD", "EUR", "JPY", "CHF", "GBP", "MNT", "mnt", "Usd" }, c => Assert.Contains(c, codes));
        // What the table lists as crypto, and what it does not list at all, is no national currency.
        Assert.All(new[] { "BTC", "SATS", "ETH", "LTC", "DOGE", "XMR", "ZEC", "DASH", "USDT", "USDC", "X", "" }, c => Assert.DoesNotContain(c, codes));
        Assert.All(codes, c => Assert.Equal(c.Trim().ToUpperInvariant(), c));
    }

    [Fact]
    public void Mantle_gets_no_payment_method_and_no_rule_because_BTCPay_Server_reads_MNT_as_the_Mongolian_currency()
    {
        var assets = PluginAssets();

        // Today that is MNT only.
        Assert.Equal(["MNT"], assets.LeftOut);
        Assert.DoesNotContain(assets.All, a => a.Code == "MNT");
        Assert.Null(assets.Catalog.Find("MNT"));
        Assert.False(assets.Catalog.Contains("mnt"));
        Assert.Null(assets.ConfigurationError);
        // No asset that is left shares its code with a national currency.
        var fiat = ExchangePayAssets.ReadFiatCodes();
        Assert.All(assets.All, a => Assert.DoesNotContain(a.Code, fiat));

        var plan = ExchangePayDefaultRules.Build(assets.All, []);
        Assert.DoesNotContain(plan.Rules, r => r.Contains("MNT"));
        Assert.All(plan.Rules, r => Assert.DoesNotContain(r.Split('_')[0], fiat));
        // The tögrög keeps its rate: an invoice in MNT is priced by BTCPay Server's own rules.
        var rules = ServerRules(assets).WithPreferredExchange("coingecko");
        Assert.Equal("coingecko(BTC_MNT)", rules.GetRuleFor(CurrencyPair.Parse("BTC_MNT")).ToString());
    }

    [Fact]
    public void Without_the_table_Mantle_would_be_priced_as_a_token()
    {
        // The reason the codes are read at start-up: nothing else tells the two MNT apart.
        var assets = ExchangePayAssets.FromConfiguration(null);

        Assert.Empty(assets.LeftOut);
        Assert.Contains(assets.All, a => a.Code == "MNT");
        Assert.Contains("MNT_USDT = cex(MNT_USDT);", ExchangePayDefaultRules.Build(assets.All, []).Rules);
    }

    [Theory]
    [InlineData("EUR", "EUR")]
    [InlineData("eur:2:2:Euro token", "EUR")]
    [InlineData("ARKM, JPY:8:2", "JPY")]
    [InlineData("mnt", "MNT")]
    public void An_extra_asset_with_the_code_of_a_national_currency_is_left_out_too(string extra, string leftOut)
    {
        var assets = PluginAssets(extra);

        Assert.Null(assets.ConfigurationError);
        Assert.Contains(leftOut, assets.LeftOut);
        var fiat = ExchangePayAssets.ReadFiatCodes();
        Assert.All(assets.All, a => Assert.DoesNotContain(a.Code, fiat));
        // The other extra assets of the same setting are kept.
        Assert.Equal(extra.StartsWith("ARKM", StringComparison.Ordinal), assets.Catalog.Contains("ARKM"));
    }

    [Theory]
    [InlineData("X")]
    [InlineData("ARKM,X")]
    [InlineData("x:8:2")]
    public void The_code_X_is_refused_because_rate_rules_read_it_as_any_currency(string extra)
    {
        var assets = PluginAssets(extra);

        // The setting is ignored as a whole and the reason is kept for the start-up log.
        Assert.NotNull(assets.ConfigurationError);
        Assert.Contains("'X' can't be an asset code", assets.ConfigurationError);
        Assert.DoesNotContain(assets.All, a => a.Code is "X" or "ARKM");
        Assert.Equal(PluginAssets().All.Select(a => a.Code), assets.All.Select(a => a.Code));
    }

    [Fact]
    public void An_extra_asset_is_priced_like_the_catalog_s()
    {
        var assets = PluginAssets("ARKM,PENDLE:8:2");

        var plan = ExchangePayDefaultRules.Build(assets.All, []);

        Assert.Contains("ARKM_X = ARKM_USDT * USDT_X;", plan.Rules);
        Assert.Contains("PENDLE_USDT = cex(PENDLE_USDT);", plan.Rules);
        Assert.Empty(plan.LeftOut);
    }

    // ---- The rate sources ----------------------------------------------------------------------------

    [Fact]
    public void One_source_per_exchange_with_public_prices_and_one_combined_source_are_registered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);

        ExchangePayPlugin.AddRates(services, PluginAssets());

        using var provider = services.BuildServiceProvider();
        var sources = provider.GetServices<IRateProvider>().Select(p => p.RateSourceInfo).ToList();
        var withPrices = ExchangeRegistry.All.Where(d => d.Tickers is not null).ToList();
        Assert.NotEmpty(withPrices);
        Assert.Equal(withPrices.Select(d => "cex" + d.Id).Append("cex").Order(), sources.Select(s => s.Id).Order());
        Assert.All(withPrices, d => Assert.Equal(d.Id, d.Tickers!.Id));
        foreach (var source in sources)
        {
            // What BTCPay Server asks of a source id: a lower-case identifier that is not an error marker.
            Assert.True(SyntaxFacts.IsValidIdentifier(source.Id));
            Assert.Equal(source.Id!.ToLowerInvariant(), source.Id);
            Assert.False(source.Id.StartsWith("err_", StringComparison.Ordinal));
            Assert.EndsWith("(ExchangePay)", source.DisplayName);
            Assert.NotNull(source.Url);
        }
        Assert.Equal("Median of the exchanges (ExchangePay)", sources.Single(s => s.Id == "cex").DisplayName);
        Assert.All(sources.Where(s => s.Id != "cex"), s => Assert.StartsWith("https://", s.Url));
        Assert.Single(provider.GetServices<TickerCache>());
    }

    // ---- The page link of a rate source ---------------------------------------------------------------

    /// <summary>
    /// BTCPay Server's rate settings make a link of the address of a source, whatever it is: of the source a
    /// store uses ("Current Rates source is ...") and of every source in the help for rate scripts. An empty
    /// address becomes a link that opens the settings page again.
    /// </summary>
    [Theory]
    [InlineData(null, "/plugins/exchangepay/rates/cex")]
    [InlineData("/", "/plugins/exchangepay/rates/cex")]
    [InlineData("/btcpay", "/btcpay/plugins/exchangepay/rates/cex")]
    [InlineData("/btcpay/", "/btcpay/plugins/exchangepay/rates/cex")]
    [InlineData("/pay/server", "/pay/server/plugins/exchangepay/rates/cex")]
    public void Every_source_gives_the_rate_settings_an_address_their_link_can_open(string? rootPath, string median)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);
        if (rootPath is not null)
            services.Configure<BTCPayServerOptions>(options => options.RootPath = rootPath);
        ExchangePayPlugin.AddRates(services, PluginAssets());
        using var provider = services.BuildServiceProvider();

        // The list the rate settings page is given.
        var listed = new RateProviderFactory(new NoNetwork(), provider.GetServices<IRateProvider>()).AvailableRateProviders;

        Assert.Equal(ExchangePayRates.Sources.Count + 1, listed.Count);
        foreach (var source in ExchangePayRates.Sources)
        {
            // An exchange's page is its own public price list.
            var address = listed.Single(l => l.Id == ExchangePayRates.SourceId(source.Id)).Url;
            Assert.Equal(source.Url, address);
            Assert.True(Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps, address);
        }
        // The median is worked out on this server, so its page is one of this server: an address below the
        // root the server is served at, which a link on any of its pages opens.
        Assert.Equal(median, listed.Single(l => l.Id == "cex").Url);
    }

    [Fact]
    public void The_page_of_the_median_is_served_at_the_address_its_link_has_to_anybody_who_is_signed_in()
    {
        var type = typeof(ExchangePayRateSourceController);
        var action = type.GetMethod(nameof(ExchangePayRateSourceController.Combined))!;

        Assert.Empty(type.GetCustomAttributes<RouteAttribute>());
        Assert.Equal("plugins/exchangepay/rates/cex", Assert.Single(action.GetCustomAttributes<HttpGetAttribute>()).Template);
        Assert.Equal("/" + ExchangePayRates.CombinedRoute, ExchangePayRates.CombinedAddress("/"));
        // Whoever sees the link is signed in. The page says nothing a store keeps to itself, so it asks for no store.
        var authorize = Assert.Single(type.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie, authorize.AuthenticationSchemes);
        Assert.Null(authorize.Policy);
        Assert.DoesNotContain(type.GetCustomAttributes(inherit: false).Concat(action.GetCustomAttributes(inherit: false)),
            a => a is AllowAnonymousAttribute);
        // Following a link never sends a request to an exchange: the page is given nothing it could ask with.
        Assert.Empty(Assert.Single(type.GetConstructors()).GetParameters());
    }

    [Fact]
    public void The_page_of_the_median_says_what_the_source_is_and_names_the_price_list_of_every_exchange_in_it()
    {
        var result = Assert.IsType<ContentResult>(new ExchangePayRateSourceController().Combined());

        Assert.Equal("application/json", result.ContentType);
        using var page = JsonDocument.Parse(result.Content!);
        var root = page.RootElement;
        Assert.Equal(["id", "name", "description", "exchanges"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("cex", root.GetProperty("id").GetString());
        Assert.Equal("Median of the exchanges (ExchangePay)", root.GetProperty("name").GetString());
        Assert.Equal(
            "For each market, the median of the best bid and the median of the best ask over the exchanges below that list it. " +
            "An exchange that does not answer is left out until it answers again, and there is no rate when none answers. " +
            "Each exchange is a rate source of its own as well, under the id given here; \"prices\" is its public price list.",
            root.GetProperty("description").GetString());
        var exchanges = root.GetProperty("exchanges").EnumerateArray().ToList();
        Assert.NotEmpty(exchanges);
        Assert.Equal(ExchangePayRates.Sources.Select(s => (ExchangePayRates.SourceId(s.Id), s.DisplayName, s.Url)),
            exchanges.Select(e => (e.GetProperty("id").GetString()!, e.GetProperty("name").GetString()!, e.GetProperty("prices").GetString()!)));
        Assert.All(exchanges, e => Assert.Equal(["id", "name", "prices"], e.EnumerateObject().Select(p => p.Name)));
        // Written to be read by a person in a browser.
        Assert.Contains("\n  \"exchanges\": [", result.Content!.ReplaceLineEndings("\n"));
        Assert.Contains("https://", result.Content);
    }

    [Fact]
    public void The_plugin_s_sources_start_next_to_BTCPay_Server_s_own()
    {
        // Two sources with one id stop the server from starting.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddMemoryCache();
        services.AddSingleton(TimeProvider.System);
        typeof(BTCPayServerServices).GetMethod("RegisterRateSources", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [services]);
        var own = services.Count(d => d.ServiceType == typeof(IRateProvider));
        Assert.True(own > 10, $"{own} sources of BTCPay Server");
        ExchangePayPlugin.AddRates(services, PluginAssets());

        using var provider = services.BuildServiceProvider();
        var factory = new RateProviderFactory(provider.GetRequiredService<IHttpClientFactory>(), provider.GetServices<IRateProvider>());

        Assert.Equal(own + ExchangePayRates.Sources.Count + 1, factory.Providers.Count);
        Assert.Contains("binance", factory.Providers.Keys);
        Assert.Contains("cexbinance", factory.Providers.Keys);
        Assert.Contains("cex", factory.Providers.Keys);
        // BTCPay Server fetches each of them in the background, like its own.
        Assert.IsType<BackgroundFetcherRateProvider>(factory.Providers["cex"]);
        Assert.IsType<BackgroundFetcherRateProvider>(factory.Providers["cexbinance"]);
    }

    [Fact]
    public async Task An_exchange_s_source_returns_each_of_its_markets_once_and_leaves_out_what_is_no_price()
    {
        var source = new FakeTickers("binance",
            new Ticker("ETH", "USDT", 2000m, 2001m),
            new Ticker(" eth ", "usdt", 1m, 1m),
            new Ticker("ARB", "USDT", 0.5m, 0.5m),
            new Ticker("ZERO", "USDT", 0m, 1m),
            new Ticker("NEG", "USDT", -1m, 1m),
            new Ticker("CROSSED", "USDT", 2m, 1.99m),
            new Ticker("", "USDT", 1m, 1m),
            new Ticker("NOQUOTE", " ", 1m, 1m),
            new Ticker("USDT", "usdt", 1m, 1m),
            null!,
            new Ticker("btc", "eur", 46000m, 46010m));
        var provider = new ExchangeRateProvider(source, NewCache());

        var rates = await provider.GetRatesAsync(Cancel);

        Assert.Equal(["ETH_USDT", "ARB_USDT", "BTC_EUR"], rates.Select(r => r.CurrencyPair.ToString()));
        Assert.Equal(2000m, rates[0].BidAsk.Bid);
        Assert.Equal(2001m, rates[0].BidAsk.Ask);
        Assert.Equal("cexbinance", provider.RateSourceInfo.Id);
        Assert.Equal("Binance (ExchangePay)", provider.RateSourceInfo.DisplayName);
        Assert.Equal(source.Url, provider.RateSourceInfo.Url);
    }

    [Fact]
    public async Task An_exchange_s_source_fails_when_its_exchange_does()
    {
        var provider = new ExchangeRateProvider(new FakeTickers("binance") { Error = new HttpRequestException("Connection refused") }, NewCache());

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetRatesAsync(Cancel));
    }

    [Theory]
    [InlineData(new[] { 2000 }, 2000)]
    [InlineData(new[] { 2000, 2010 }, 2005)]
    [InlineData(new[] { 2500, 2000, 2010 }, 2010)]
    [InlineData(new[] { 2010, 1, 2000, 2020 }, 2005)]
    [InlineData(new[] { 2000, 2000, 2000, 2000, 1_000_000 }, 2000)]
    [InlineData(new[] { 1, 2000, 2010, 2020, 1_000_000 }, 2010)]
    public async Task The_combined_source_is_the_median_of_the_exchanges_that_list_the_market(int[] bids, int expected)
    {
        var sources = bids.Select((bid, i) => (ITickerSource)new FakeTickers("ex" + i, new Ticker("ETH", "USDT", bid, bid + 1))).ToList();
        // Exchanges that do not list the market, or list it without a usable price, do not count.
        sources.Add(new FakeTickers("other", new Ticker("ARB", "USDT", 7m, 7m)));
        sources.Add(new FakeTickers("empty"));
        sources.Add(new FakeTickers("broken", new Ticker("ETH", "USDT", 0m, 0m), new Ticker("ETH", "USDT", 9m, 8m)));

        var rates = await Median(NewCache(), null, [.. sources]).GetRatesAsync(Cancel);

        var eth = Assert.Single(rates, r => r.CurrencyPair.ToString() == "ETH_USDT");
        Assert.Equal(expected, eth.BidAsk.Bid);
        Assert.Equal(expected + 1, eth.BidAsk.Ask);
        Assert.Equal(7m, Assert.Single(rates, r => r.CurrencyPair.ToString() == "ARB_USDT").BidAsk.Bid);
        Assert.Equal(2, rates.Length);
    }

    [Fact]
    public async Task One_exchange_that_is_far_off_or_lies_does_not_move_the_price()
    {
        var honest = new[] { 2000m, 2002m, 2004m, 2006m };
        ITickerSource[] sources = [.. honest.Select((bid, i) => new FakeTickers("ex" + i, new Ticker("ETH", "USDT", bid, bid))),
            new FakeTickers("liar", new Ticker("ETH", "USDT", 0.01m, 0.01m))];

        var low = (await Median(NewCache(), null, sources).GetRatesAsync(Cancel)).Single().BidAsk.Bid;
        sources[^1] = new FakeTickers("liar", new Ticker("ETH", "USDT", 9_999_999m, 9_999_999m));
        var high = (await Median(NewCache(), null, sources).GetRatesAsync(Cancel)).Single().BidAsk.Bid;

        Assert.Equal(2002m, low);
        Assert.Equal(2004m, high);
    }

    [Fact]
    public async Task A_market_and_its_reverse_are_two_markets()
    {
        var rates = await Median(NewCache(), null,
            new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2000m)),
            new FakeTickers("two", new Ticker("USDT", "ETH", 0.0004m, 0.0004m))).GetRatesAsync(Cancel);

        Assert.Equal(["ETH_USDT", "USDT_ETH"], rates.Select(r => r.CurrencyPair.ToString()));
        Assert.Equal(2000m, rates[0].BidAsk.Bid);
        Assert.Equal(0.0004m, rates[1].BidAsk.Bid);
    }

    [Fact]
    public async Task An_exchange_that_fails_is_left_out_of_that_round_and_the_rate_stands()
    {
        var logs = new CapturedLogs();
        var down = new FakeTickers("down") { Error = new HttpRequestException("Connection refused (prices.down.example:443)") };
        var slow = new FakeTickers("slow") { Error = new TimeoutException("Slow did not answer the price request in time.") };
        var odd = new FakeTickers("odd") { Error = new FormatException("Unexpected character '<' at 0: <html>secret-looking-page</html>") };
        var provider = Median(NewCache(), logs, down,
            new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2001m)), slow,
            new FakeTickers("two", new Ticker("ETH", "USDT", 2010m, 2011m)), odd);

        var rates = await provider.GetRatesAsync(Cancel);

        var eth = Assert.Single(rates);
        Assert.Equal(2005m, eth.BidAsk.Bid);
        Assert.Equal(2006m, eth.BidAsk.Ask);
        // Said quietly, by name, and without what the failure carried.
        var lines = logs.Of<CombinedRateProvider>();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal(LogLevel.Debug, l.Level));
        Assert.Contains(lines, l => l.Message == "Prices of Down are left out of the median: The exchange could not be reached.");
        Assert.Contains(lines, l => l.Message == "Prices of Slow are left out of the median: Slow did not answer the price request in time.");
        Assert.Contains(lines, l => l.Message == "Prices of Odd are left out of the median: Unexpected error (FormatException).");
        Assert.DoesNotContain("secret-looking-page", logs.Everything);
        Assert.DoesNotContain("prices.down.example", logs.Everything);
    }

    [Fact]
    public async Task An_exchange_that_answers_with_a_redirect_is_left_out_and_the_log_says_that_it_was_one()
    {
        var logs = new CapturedLogs();
        var moved = new FakeTickers("moved")
        {
            Error = new HttpRequestException("Response status code does not indicate success: 301 (Moved Permanently).", null, HttpStatusCode.MovedPermanently)
        };
        var provider = Median(NewCache(), logs, moved, new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2001m)));

        var rates = await provider.GetRatesAsync(Cancel);

        Assert.Equal(2000m, Assert.Single(rates).BidAsk.Bid);
        // The exchange was reached, so the line does not say that it could not be.
        var line = Assert.Single(logs.Of<CombinedRateProvider>());
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal("Prices of Moved are left out of the median: Moved answered the price request with a redirect (301), " +
                     "which is not followed: its prices are only read from the address the plugin names.", line.Message);
    }

    [Fact]
    public async Task An_exchange_whose_answer_is_too_large_is_left_out_and_the_log_says_that_it_was()
    {
        var logs = new CapturedLogs();
        var big = new FakeTickers("big")
        {
            // What the HTTP client makes of an answer above its limit.
            Error = new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded,
                "Cannot write more bytes to the buffer than the configured maximum buffer size: 16777216.")
        };
        var provider = Median(NewCache(), logs, big, new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2001m)));

        var rates = await provider.GetRatesAsync(Cancel);

        Assert.Equal(2000m, Assert.Single(rates).BidAsk.Bid);
        // The exchange was reached, so the line does not say that it could not be.
        var line = Assert.Single(logs.Of<CombinedRateProvider>());
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal("Prices of Big are left out of the median: Big's answer to the price request is larger than " +
                     "this server takes, so it was not read.", line.Message);
    }

    [Fact]
    public async Task An_answer_above_the_limit_is_a_failed_download_that_says_so_and_is_not_kept()
    {
        var cache = NewCache();
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m))
        {
            Error = new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded,
                "Cannot write more bytes to the buffer than the configured maximum buffer size: 16777216.")
        };

        var failure = await Assert.ThrowsAsync<PriceAnswerTooLargeException>(() => cache.GetAsync(source, Cancel));

        Assert.Equal("Binance's answer to the price request is larger than this server takes, so it was not read.", failure.Message);
        Assert.Same(source.Error, failure.InnerException);
        // Like any failure it is not kept: the exchange is asked again the next time.
        source.Error = null;
        Assert.Equal(2000m, (await cache.GetAsync(source, Cancel)).Single().Bid);
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task An_exchange_that_failed_is_asked_again_the_next_time()
    {
        var time = new FixedTime(Start);
        var flaky = new FakeTickers("flaky") { Error = new HttpRequestException("Connection refused") };
        var steady = new FakeTickers("steady", new Ticker("ETH", "USDT", 2000m, 2000m));
        var provider = Median(NewCache(time), null, flaky, steady);
        Assert.Equal(2000m, (await provider.GetRatesAsync(Cancel)).Single().BidAsk.Bid);

        flaky.Error = null;
        flaky.Tickers = [new Ticker("ETH", "USDT", 2100m, 2100m)];
        time.Now += TimeSpan.FromSeconds(1);
        var rates = await provider.GetRatesAsync(Cancel);

        Assert.Equal(2050m, rates.Single().BidAsk.Bid);
        Assert.Equal(2, flaky.Calls);
        // The one that answered is not asked twice within the same twenty seconds.
        Assert.Equal(1, steady.Calls);
    }

    [Fact]
    public async Task When_no_exchange_answers_the_combined_source_fails_and_says_so()
    {
        var provider = Median(NewCache(), null,
            new FakeTickers("one") { Error = new HttpRequestException("Connection refused") },
            new FakeTickers("two") { Error = new InvalidOperationException("boom") });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRatesAsync(Cancel));

        Assert.Equal("None of the exchanges answered the price request.", failure.Message);
        Assert.Equal(2, Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions.Count);
    }

    [Fact]
    public async Task Without_any_exchange_the_combined_source_fails_instead_of_returning_no_prices()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Median(NewCache(), null).GetRatesAsync(Cancel));

        Assert.Null(failure.InnerException);
    }

    [Fact]
    public async Task Exchanges_that_answer_without_a_single_price_give_no_rates_and_no_failure()
    {
        var rates = await Median(NewCache(), null, new FakeTickers("one"), new FakeTickers("two")).GetRatesAsync(Cancel);

        Assert.Empty(rates);
    }

    [Fact]
    public async Task A_caller_that_gives_up_gets_a_cancellation_and_not_a_missing_exchange()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<Ticker>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new FakeTickers("waiting") { Answer = _ => gate.Task };
        var logs = new CapturedLogs();
        var provider = Median(NewCache(), logs, waiting, new FakeTickers("one", new Ticker("ETH", "USDT", 2000m, 2000m)));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var pending = provider.GetRatesAsync(caller.Token);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(logs.Lines);
        gate.SetResult([]);
    }

    [Fact]
    public async Task The_combined_source_and_an_exchange_s_own_source_share_one_download()
    {
        var cache = NewCache();
        var binance = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m));
        var kraken = new FakeTickers("kraken", new Ticker("ETH", "USDT", 2010m, 2010m));
        var fetcher = Fetcher(Median(cache, null, binance, kraken), new ExchangeRateProvider(binance, cache), new ExchangeRateProvider(kraken, cache));
        var rules = RateRules.Parse("ETH_USDT = (cex(ETH_USDT) + cexbinance(ETH_USDT) + cexkraken(ETH_USDT)) / 3;");

        var result = await RateAsync(fetcher, rules, "ETH_USDT");

        Assert.Equal(2005m, result.BidAsk.Bid);
        Assert.Equal(1, binance.Calls);
        Assert.Equal(1, kraken.Calls);
    }

    [Fact]
    public async Task With_the_real_sources_and_no_exchange_reachable_the_rate_fails_and_nothing_else_does()
    {
        // The plugin's own registration, with a transport that answers "not available" to everything.
        var transport = new Unavailable();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient(ExchangePayConstants.TickerHttpClient).ConfigurePrimaryHttpMessageHandler(() => transport);
        ExchangePayPlugin.AddRates(services, PluginAssets());
        await using var provider = services.BuildServiceProvider();
        var fetcher = new RateFetcher(new RateProviderFactory(provider.GetRequiredService<IHttpClientFactory>(),
            [.. provider.GetServices<IRateProvider>(), .. BitcoinPrices()]));
        var rules = new DefaultRulesCollection([.. provider.GetServices<DefaultRules>(), new DefaultRules.Recommendation("EUR", "kraken") { Order = 10 },
            new DefaultRules.Recommendation("USD", "kraken") { Order = 10 }]).Consolidated;

        var eth = await RateAsync(fetcher, rules, "ETH_EUR");
        var usdt = await RateAsync(fetcher, rules, "USDT_EUR");

        Assert.Null(eth.BidAsk);
        Assert.Contains(RateRulesErrors.RateUnavailable, eth.Errors);
        Assert.Equal(0.92m, usdt.BidAsk.Bid);
        // Every exchange with public prices was asked, and only for public prices: no request carried a key.
        Assert.True(transport.Requests.Count >= ExchangePayRates.Sources.Count, $"{transport.Requests.Count} requests");
        Assert.All(transport.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("https", r.RequestUri!.Scheme);
            Assert.DoesNotContain(r.Headers, h => h.Key.Contains("KEY", StringComparison.OrdinalIgnoreCase) || h.Key.Contains("SIGN", StringComparison.OrdinalIgnoreCase));
            Assert.Null(r.Headers.Authorization);
        });
    }

    // ---- The cache of an exchange's prices -----------------------------------------------------------

    [Fact]
    public async Task Requests_that_arrive_close_together_share_one_download()
    {
        var time = new FixedTime(Start);
        var http = new NoNetwork();
        var cache = NewCache(time, http);
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m));

        var first = await cache.GetAsync(source, Cancel);
        time.Now += TimeSpan.FromSeconds(10);
        var second = await cache.GetAsync(source, Cancel);
        time.Now += TimeSpan.FromSeconds(9);
        var third = await cache.GetAsync(source, Cancel);

        Assert.Equal(1, source.Calls);
        Assert.Same(first, second);
        Assert.Same(first, third);
        // The download uses the client that is set up for public prices.
        Assert.Equal([ExchangePayConstants.TickerHttpClient], http.Names);
    }

    [Fact]
    public async Task Prices_older_than_twenty_seconds_are_downloaded_again_and_never_handed_out_as_new()
    {
        var time = new FixedTime(Start);
        var cache = NewCache(time);
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m));
        Assert.Equal(2000m, (await cache.GetAsync(source, Cancel)).Single().Bid);
        source.Tickers = [new Ticker("ETH", "USDT", 1500m, 1500m)];

        time.Now += TickerCache.Freshness - TimeSpan.FromMilliseconds(1);
        Assert.Equal(2000m, (await cache.GetAsync(source, Cancel)).Single().Bid);
        time.Now += TimeSpan.FromMilliseconds(1);
        var fresh = await cache.GetAsync(source, Cancel);

        Assert.Equal(1500m, fresh.Single().Bid);
        Assert.Equal(2, source.Calls);
        Assert.Equal(TimeSpan.FromSeconds(20), TickerCache.Freshness);
        // Shorter than BTCPay Server's own refresh, so each of its refreshes gets new prices.
        Assert.True(TickerCache.Freshness < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task When_the_new_download_fails_the_old_prices_are_not_served_in_its_place()
    {
        var time = new FixedTime(Start);
        var cache = NewCache(time);
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m));
        await cache.GetAsync(source, Cancel);

        time.Now += TickerCache.Freshness;
        source.Error = new HttpRequestException("Connection refused");

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, Cancel));
        // And the median goes on without that exchange instead of using what it said earlier.
        var other = new FakeTickers("kraken", new Ticker("ETH", "USDT", 1500m, 1500m));
        var rates = await Median(cache, null, source, other).GetRatesAsync(Cancel);
        Assert.Equal(1500m, rates.Single().BidAsk.Bid);
    }

    [Fact]
    public async Task A_failed_download_is_not_kept()
    {
        var time = new FixedTime(Start);
        var cache = NewCache(time);
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m)) { Error = new HttpRequestException("Connection refused") };

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, Cancel));
        source.Error = null;
        var tickers = await cache.GetAsync(source, Cancel);

        Assert.Equal(2000m, tickers.Single().Bid);
        Assert.Equal(2, source.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.MultipleChoices)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task An_answer_that_is_a_redirect_is_a_failed_download_that_says_it_is_not_followed(HttpStatusCode status)
    {
        var cache = NewCache();
        var source = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m))
        {
            // What a source makes of an answer that is no success.
            Error = new HttpRequestException($"Response status code does not indicate success: {(int)status}.", null, status)
        };

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => cache.GetAsync(source, Cancel));

        Assert.Equal($"Binance answered the price request with a redirect ({(int)status}), which is not followed: " +
                     "its prices are only read from the address the plugin names.", failure.Message);
        Assert.Equal(status, failure.StatusCode);
        // Like any failure it is not kept: the exchange is asked again the next time.
        source.Error = null;
        Assert.Equal(2000m, (await cache.GetAsync(source, Cancel)).Single().Bid);
        Assert.Equal(2, source.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotModified)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(null)]
    public async Task Any_other_failed_answer_stays_the_failure_it_was(HttpStatusCode? status)
    {
        var error = new HttpRequestException("Response status code does not indicate success.", null, status);
        var source = new FakeTickers("binance") { Error = error };

        Assert.Same(error, await Assert.ThrowsAsync<HttpRequestException>(() => NewCache().GetAsync(source, Cancel)));
    }

    [Fact]
    public async Task A_source_that_throws_before_it_starts_is_a_failed_download_like_any_other()
    {
        var cache = NewCache();
        var source = new FakeTickers("binance") { Answer = _ => throw new InvalidOperationException("boom") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(source, Cancel));
        source.Answer = null;
        Assert.Empty(await cache.GetAsync(source, Cancel));
    }

    [Fact]
    public async Task Many_callers_at_once_cause_one_download()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<IReadOnlyList<Ticker>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakeTickers("binance") { Answer = _ => gate.Task };

        var callers = Enumerable.Range(0, 64).Select(_ => Task.Run(() => cache.GetAsync(source, Cancel), Cancel)).ToArray();
        gate.SetResult([new Ticker("ETH", "USDT", 2000m, 2000m)]);
        var results = await Task.WhenAll(callers);

        Assert.Equal(1, source.Calls);
        Assert.All(results, r => Assert.Equal(2000m, r.Single().Bid));
    }

    [Fact]
    public async Task One_caller_leaving_does_not_fail_the_others_or_stop_the_download()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<IReadOnlyList<Ticker>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakeTickers("binance")
        {
            Answer = token =>
            {
                seen.TrySetResult(token);
                return gate.Task;
            }
        };
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var leaving = cache.GetAsync(source, impatient.Token);
        var staying = cache.GetAsync(source, Cancel);
        var downloadToken = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        impatient.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.False(downloadToken.IsCancellationRequested);
        gate.SetResult([new Ticker("ETH", "USDT", 2000m, 2000m)]);
        Assert.Equal(2000m, (await staying).Single().Bid);
        Assert.Equal(1, source.Calls);
        // Who comes next within the twenty seconds gets the same answer without a new download.
        Assert.Equal(2000m, (await cache.GetAsync(source, Cancel)).Single().Bid);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task Each_exchange_has_prices_of_its_own()
    {
        var cache = NewCache();
        var binance = new FakeTickers("binance", new Ticker("ETH", "USDT", 2000m, 2000m));
        var kraken = new FakeTickers("kraken", new Ticker("ETH", "USDT", 2010m, 2010m));

        Assert.Equal(2000m, (await cache.GetAsync(binance, Cancel)).Single().Bid);
        Assert.Equal(2010m, (await cache.GetAsync(kraken, Cancel)).Single().Bid);
        Assert.Equal(2000m, (await cache.GetAsync(binance, Cancel)).Single().Bid);

        Assert.Equal(1, binance.Calls);
        Assert.Equal(1, kraken.Calls);
        Assert.Throws<ArgumentNullException>(() => { _ = cache.GetAsync(null!, Cancel); });
    }

    [Fact]
    public void The_client_for_public_prices_gives_an_exchange_fifteen_seconds()
    {
        var services = new ServiceCollection();
        ExchangePayPlugin.AddServices(services, PluginAssets());
        using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ExchangePayConstants.TickerHttpClient);

        Assert.Equal(TimeSpan.FromSeconds(15), TickerCache.RequestTimeout);
        Assert.Equal(TickerCache.RequestTimeout, client.Timeout);
        Assert.Empty(client.DefaultRequestHeaders);
    }

    // ---- Support ------------------------------------------------------------------------------------

    /// <summary>A pretend exchange with public prices.</summary>
    private sealed class FakeTickers(string id, params Ticker[] tickers) : ITickerSource
    {
        private int _calls;

        public string Id => id;
        public string DisplayName => char.ToUpperInvariant(id[0]) + id[1..];
        public string Url => $"https://prices.{id}.example/tickers";
        public IReadOnlyList<Ticker> Tickers { get; set; } = tickers;
        public Exception? Error { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<Ticker>>>? Answer { get; set; }
        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (Answer is { } answer)
                return answer(cancellationToken);
            return Error is { } error ? Task.FromException<IReadOnlyList<Ticker>>(error) : Task.FromResult(Tickers);
        }
    }

    /// <summary>A rate source of BTCPay Server with fixed prices.</summary>
    private sealed class FixedRates(string id, params (string Pair, decimal Bid, decimal Ask)[] rates) : IRateProvider
    {
        public RateSourceInfo RateSourceInfo { get; } = new(id, id, $"https://{id}.example/");

        public Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(rates.Select(r => new PairRate(CurrencyPair.Parse(r.Pair), new BidAsk(r.Bid, r.Ask))).ToArray());
    }

    /// <summary>Hands out clients that refuse to send anything.</summary>
    private sealed class NoNetwork : IHttpClientFactory
    {
        private readonly ConcurrentQueue<string> _names = new();

        public IReadOnlyList<string> Names => _names.ToArray();

        public HttpClient CreateClient(string name)
        {
            _names.Enqueue(name);
            return new HttpClient(new Refusing());
        }

        private sealed class Refusing : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("A test must not open a connection.");
        }
    }

    /// <summary>A transport that answers every request with "service unavailable" and opens nothing.</summary>
    private sealed class Unavailable : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{}"),
                RequestMessage = request
            });
        }
    }
}
