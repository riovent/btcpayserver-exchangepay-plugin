using System.Collections.Concurrent;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>A rate source of BTCPay Server the test drives: fixed prices, a failure, or an answer that waits.</summary>
internal sealed class PretendRateSource(string id, params (string Pair, decimal Price)[] prices) : IRateProvider
{
    private int _calls;

    public RateSourceInfo RateSourceInfo { get; } = new(id, id, $"https://{id}.example/");

    /// <summary>Every question fails with this for as long as it is set.</summary>
    public Exception? Fails { get; set; }

    /// <summary>When set, every question waits for it before it answers.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>What every question came with, to see whether somebody cancelled it.</summary>
    public ConcurrentQueue<CancellationToken> Tokens { get; } = new();

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Tokens.Enqueue(cancellationToken);
        if (Gate is { } gate)
            await gate.Task.WaitAsync(cancellationToken);
        if (Fails is { } error)
            throw error;
        return prices.Select(p => new PairRate(CurrencyPair.Parse(p.Pair), new BidAsk(p.Price, p.Price))).ToArray();
    }
}

/// <summary>BTCPay Server's rule engine and rate fetcher over pretend rate sources. Nothing here opens a connection.</summary>
internal static class PretendRates
{
    /// <summary>
    /// The default rules a server ends up with: BTCPay Server's own recommended exchanges and then the
    /// plugin's rules for its assets.
    /// </summary>
    public static DefaultRulesCollection ServerRules()
    {
        var services = new ServiceCollection();
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);
        ExchangePayPlugin.AddRates(services, ExchangePayAssets.FromConfiguration(null, ExchangePayAssets.ReadFiatCodes()));
        using var provider = services.BuildServiceProvider();
        return new DefaultRulesCollection(provider.GetServices<DefaultRules>());
    }

    public static RateFetcher Fetcher(params IRateProvider[] sources) => new(new RateProviderFactory(new NoConnections(), sources));

    private sealed class NoConnections : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Refusing());

        private sealed class Refusing : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("A test must not open a connection.");
        }
    }
}

/// <summary>
/// What the overview page learns about a store's rates: read from the store's rules without asking anybody,
/// and asked for through BTCPay Server's own rate fetcher, the way an invoice of the store gets its rate.
/// </summary>
public sealed class StoreRatesTests
{
    private const string SecretText = "RATE-SOURCE-SECRET-0123456789";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StoreData Store(Action<StoreBlob>? change = null)
    {
        var store = new StoreData { Id = "store-rates", StoreName = "Rates" };
        var blob = store.GetStoreBlob();
        blob.DefaultCurrency = "EUR";
        change?.Invoke(blob);
        store.SetStoreBlob(blob);
        return store;
    }

    private static StoreBlob.RateSettings Script(string script) => new() { RateScripting = true, RateScript = script };

    private static PretendRateSource Kraken() =>
        new("kraken", ("BTC_USD", 50_000m), ("BTC_EUR", 46_000m), ("ETH_EUR", 1_800m));

    private static PretendRateSource Exchanges(params (string Pair, decimal Price)[] prices) => new("cex", prices);

    private static async Task<IReadOnlyDictionary<string, RateAnswer>> AskAsync(IStoreRates rates, StoreData store, params string[] assets)
    {
        var asked = rates.Ask(store, assets);
        Assert.Equal(assets.Order().ToArray(), asked.Keys.Order().ToArray());
        var answers = new Dictionary<string, RateAnswer>();
        foreach (var (asset, answer) in asked)
            answers[asset] = await answer.WaitAsync(Patience, Cancel);
        return answers;
    }

    // ---- The default rules --------------------------------------------------------------------------

    [Fact]
    public async Task An_asset_gets_the_rate_an_invoice_of_the_store_would_get()
    {
        var defaults = PretendRates.ServerRules();
        var fetcher = PretendRates.Fetcher(Kraken(), Exchanges(("ETH_USDT", 2_000m)));
        var rates = new BTCPayStoreRates(fetcher, defaults);
        var store = Store();

        var rules = rates.Describe(store, ["USDT", "ETH"]);
        var answers = await AskAsync(rates, store, "USDT", "ETH");

        Assert.Equal("EUR", rules.Currency);
        Assert.False(rules.Scripted);
        Assert.False(rules.DefaultsBehind);
        Assert.Empty(rules.Unpriced);
        Assert.All(answers.Values, a =>
        {
            Assert.True(a.Ok);
            Assert.Equal(RateProblem.None, a.Problem);
            Assert.Equal("EUR", a.Currency);
            // A rule is only shown to explain why there is no rate.
            Assert.Null(a.Rule);
            Assert.Empty(a.MissingRules);
            Assert.Empty(a.MissingPrices);
            Assert.Empty(a.FailedSources);
        });
        Assert.Equal(0.92m, answers["USDT"].Rate);
        Assert.Equal(1_840m, answers["ETH"].Rate);
        // The same question an invoice asks, with the same rules and for the same store.
        var invoice = await fetcher.FetchRate(new CurrencyPair("ETH", "EUR"), store.GetStoreBlob().GetRateRules(defaults),
            new StoreIdRateContext(store.Id), Cancel);
        Assert.Equal(invoice.BidAsk.Bid, answers["ETH"].Rate);
    }

    [Fact]
    public void Reading_the_rules_asks_no_rate_source()
    {
        var kraken = Kraken();
        var exchanges = Exchanges(("ETH_USDT", 2_000m));
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(kraken, exchanges), PretendRates.ServerRules());

        rates.Describe(Store(), ["USDT", "ETH"]);
        rates.Describe(Store(b => b.PrimaryRateSettings = Script("BTC_X = kraken(BTC_X);")), ["USDT", "ETH"]);

        Assert.Equal(0, kraken.Calls);
        Assert.Equal(0, exchanges.Calls);
    }

    [Fact]
    public async Task The_store_s_default_currency_is_the_one_the_assets_are_priced_in()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges()), PretendRates.ServerRules());
        var store = Store(b => b.DefaultCurrency = "USD");

        var rules = rates.Describe(store, ["USDT"]);
        var answers = await AskAsync(rates, store, "USDT");

        Assert.Equal("USD", rules.Currency);
        Assert.Equal("USD", answers["USDT"].Currency);
        // The plugin's rules take the dollar price of USDT as one, without asking a market.
        Assert.Equal(1m, answers["USDT"].Rate);
    }

    // ---- Rules the merchant wrote -------------------------------------------------------------------

    [Fact]
    public async Task A_script_without_a_rule_for_an_asset_is_found_by_reading_and_by_asking()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges(("ETH_USDT", 2_000m))), PretendRates.ServerRules());
        var store = Store(b => b.PrimaryRateSettings = Script("BTC_X = kraken(BTC_X);"));

        var rules = rates.Describe(store, ["USDT", "ETH", "BTC"]);
        var answers = await AskAsync(rates, store, "ETH");

        Assert.True(rules.Scripted);
        Assert.False(rules.DefaultsBehind);
        // The script does price bitcoin, so that one is not reported.
        Assert.Equal(["USDT", "ETH"], rules.Unpriced.Select(u => u.Asset).ToArray());
        Assert.All(rules.Unpriced, u =>
        {
            Assert.Equal(RateProblem.NoRule, u.Problem);
            Assert.Equal([u.Asset + "_EUR"], u.MissingRules);
            Assert.Contains($"ERR_NO_RULE_MATCH({u.Asset}_EUR)", u.Rule);
            Assert.Null(u.Rate);
            Assert.False(u.Ok);
        });
        var asked = answers["ETH"];
        Assert.Equal(RateProblem.NoRule, asked.Problem);
        Assert.Equal(["ETH_EUR"], asked.MissingRules);
        Assert.Null(asked.Rate);
        Assert.False(asked.Ok);
    }

    [Fact]
    public async Task A_script_that_leads_to_a_pair_without_a_rule_names_that_pair()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges(("ETH_USDT", 2_000m))), PretendRates.ServerRules());
        // The asset's own lines were copied, the lines that price USDT were not.
        var store = Store(b => b.PrimaryRateSettings = Script("ETH_X = ETH_USDT * USDT_X;\nETH_USDT = cex(ETH_USDT);"));

        var unpriced = Assert.Single(rates.Describe(store, ["ETH"]).Unpriced);
        var asked = (await AskAsync(rates, store, "ETH"))["ETH"];

        Assert.Equal(RateProblem.NoRule, unpriced.Problem);
        Assert.Equal(["USDT_EUR"], unpriced.MissingRules);
        Assert.Equal(RateProblem.NoRule, asked.Problem);
        Assert.Equal(["USDT_EUR"], asked.MissingRules);
    }

    /// <summary>
    /// Why the overview shows no rule that prices BTC through USDT: USDT is priced through BTC, so the two
    /// would be defined through each other. BTCPay Server's rule engine does not hang on that; it gives up
    /// after eight nested rules and the pair has no rate.
    /// </summary>
    [Fact]
    public async Task Bitcoin_priced_through_USDT_beside_the_rules_of_USDT_comes_to_no_rate()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges(("BTC_USDT", 50_000m))), PretendRates.ServerRules());
        var store = Store(b => b.PrimaryRateSettings = Script(
            "USDT_USD = 1;\nUSDT_BTC = USD_BTC;\nUSDT_X = USDT_BTC * BTC_X;\nBTC_X = BTC_USDT * USDT_X;\nBTC_USDT = cex(BTC_USDT);"));

        var unpriced = rates.Describe(store, ["BTC", "USDT"]).Unpriced;
        var asked = (await AskAsync(rates, store, "BTC"))["BTC"];

        Assert.Equal(["BTC", "USDT"], unpriced.Select(u => u.Asset).ToArray());
        Assert.All(unpriced, u =>
        {
            Assert.Equal(RateProblem.BadRule, u.Problem);
            Assert.Contains("ERR_TOO_MUCH_NESTED_CALLS", u.Rule);
        });
        Assert.False(asked.Ok);
        Assert.Null(asked.Rate);
        Assert.Equal(RateProblem.BadRule, asked.Problem);
    }

    [Fact]
    public async Task A_script_that_prices_the_asset_is_not_reported_and_is_the_rule_that_is_used()
    {
        var exchanges = Exchanges(("ETH_USDT", 2_000m));
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), exchanges), PretendRates.ServerRules());
        var store = Store(b => b.PrimaryRateSettings = Script("ETH_X = kraken(ETH_X);"));

        var rules = rates.Describe(store, ["ETH"]);
        var asked = (await AskAsync(rates, store, "ETH"))["ETH"];

        Assert.True(rules.Scripted);
        Assert.Empty(rules.Unpriced);
        // The merchant's market, not the default one.
        Assert.Equal(1_800m, asked.Rate);
        Assert.Equal(0, exchanges.Calls);
    }

    [Fact]
    public async Task A_script_with_default_rules_as_the_fallback_is_priced_by_the_fallback()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges(("ETH_USDT", 2_000m))), PretendRates.ServerRules());
        var store = Store(b =>
        {
            b.PrimaryRateSettings = Script("BTC_X = kraken(BTC_X);");
            b.FallbackRateSettings = new StoreBlob.RateSettings();
        });

        var rules = rates.Describe(store, ["ETH"]);
        var asked = (await AskAsync(rates, store, "ETH"))["ETH"];

        Assert.True(rules.Scripted);
        Assert.True(rules.DefaultsBehind);
        // An invoice asks the fallback when the script gives nothing, so nothing is missing.
        Assert.Empty(rules.Unpriced);
        Assert.True(asked.Ok);
        Assert.Equal(1_840m, asked.Rate);
    }

    [Fact]
    public void A_script_as_the_fallback_of_a_script_puts_no_default_rules_behind_it()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges()), PretendRates.ServerRules());
        var store = Store(b =>
        {
            b.PrimaryRateSettings = Script("BTC_X = kraken(BTC_X);");
            b.FallbackRateSettings = Script("LTC_X = kraken(LTC_X);");
        });

        var rules = rates.Describe(store, ["ETH"]);

        Assert.True(rules.Scripted);
        Assert.False(rules.DefaultsBehind);
        Assert.Equal("ETH", Assert.Single(rules.Unpriced).Asset);
    }

    [Fact]
    public void Scripting_that_is_switched_on_without_a_script_counts_as_the_default_rules()
    {
        // BTCPay Server takes the default rules then, so there is nothing to warn about.
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges()), PretendRates.ServerRules());

        var rules = rates.Describe(Store(b => b.PrimaryRateSettings = Script("")), ["ETH"]);

        Assert.False(rules.Scripted);
        Assert.Empty(rules.Unpriced);
    }

    // ---- Sources that have no price -----------------------------------------------------------------

    [Fact]
    public async Task A_source_that_has_no_price_for_a_market_is_named_with_the_market()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges(("ARB_USDT", 1.1m))), PretendRates.ServerRules());
        var store = Store();

        var rules = rates.Describe(store, ["ETH"]);
        var asked = (await AskAsync(rates, store, "ETH"))["ETH"];

        // A rule exists: only asking shows that the market behind it has no price.
        Assert.Empty(rules.Unpriced);
        Assert.False(asked.Ok);
        Assert.Null(asked.Rate);
        Assert.Equal(RateProblem.NoPrice, asked.Problem);
        Assert.Equal([new MissingPrice("cex", "ETH_USDT")], asked.MissingPrices);
        Assert.Empty(asked.FailedSources);
        Assert.Empty(asked.MissingRules);
        Assert.Contains("cex(ETH_USDT)", asked.Rule);
    }

    [Fact]
    public async Task A_source_that_fails_is_named_and_nothing_of_its_error_is_passed_on()
    {
        var exchanges = Exchanges(("ETH_USDT", 2_000m));
        exchanges.Fails = new HttpRequestException($"GET https://api.rates.example/ticker?apikey={SecretText} answered 403");
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), exchanges), PretendRates.ServerRules());

        var asked = (await AskAsync(rates, Store(), "ETH"))["ETH"];

        Assert.False(asked.Ok);
        Assert.Equal(RateProblem.NoPrice, asked.Problem);
        Assert.Equal(["cex"], asked.FailedSources);
        Assert.Equal([new MissingPrice("cex", "ETH_USDT")], asked.MissingPrices);
        var everything = JsonConvert.SerializeObject(asked);
        Assert.DoesNotContain(SecretText, everything);
        Assert.DoesNotContain("api.rates.example", everything);
        Assert.DoesNotContain("403", everything);
    }

    [Fact]
    public async Task A_rule_that_comes_to_nothing_above_zero_gives_no_rate()
    {
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), Exchanges()), PretendRates.ServerRules());
        // An invoice refuses such a rate, so the page must not show it as one.
        var store = Store(b => b.PrimaryRateSettings = Script("ETH_X = 0;"));

        var asked = (await AskAsync(rates, store, "ETH"))["ETH"];

        Assert.False(asked.Ok);
        Assert.Null(asked.Rate);
        Assert.Equal(RateProblem.BadRule, asked.Problem);
        Assert.Empty(asked.MissingRules);
        Assert.Empty(asked.MissingPrices);
        Assert.Empty(asked.FailedSources);
    }

    [Fact]
    public void A_long_rule_is_shown_on_one_line_and_cut()
    {
        var rule = "(" + string.Join(" +\n    ", Enumerable.Repeat("ERR_NO_RULE_MATCH(ETH_EUR)", 40)) + ")";

        var answer = BTCPayStoreRates.Read("ETH", "EUR", new RateResult { Rule = rule, EvaluatedRule = rule });

        Assert.Equal(RateProblem.NoRule, answer.Problem);
        // Named once, however often the rule runs into it.
        Assert.Equal(["ETH_EUR"], answer.MissingRules);
        Assert.NotNull(answer.Rule);
        Assert.DoesNotContain('\n', answer.Rule);
        Assert.DoesNotContain("  ", answer.Rule);
        Assert.Equal(BTCPayStoreRates.MaxRuleLength + 3, answer.Rule.Length);
        Assert.EndsWith("...", answer.Rule);
    }

    [Fact]
    public void A_result_without_any_explanation_is_a_rule_that_cannot_be_worked_out()
    {
        var answer = BTCPayStoreRates.Read("ETH", "EUR", new RateResult());

        Assert.False(answer.Ok);
        Assert.Equal(RateProblem.BadRule, answer.Problem);
        Assert.Null(answer.Rule);
    }

    // ---- Waiting for the answers --------------------------------------------------------------------

    [Fact]
    public async Task An_answer_that_comes_late_is_not_cancelled_and_is_there_for_the_next_check()
    {
        var exchanges = Exchanges(("ETH_USDT", 2_000m));
        exchanges.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), exchanges), PretendRates.ServerRules());
        var check = new StoreRateCheck(rates) { Limit = TimeSpan.FromMilliseconds(300) };
        var store = Store();

        var first = await check.CheckAsync(store, ["USDT", "ETH"], Cancel).WaitAsync(Patience, Cancel);

        Assert.Equal(TimeSpan.FromMilliseconds(300), first.Limit);
        Assert.Equal(["USDT", "ETH"], first.Answers.Select(a => a.Asset).ToArray());
        // The asset whose source answers has its rate; the slow source held nobody else up.
        Assert.Equal(0.92m, first.Answers[0].Rate);
        Assert.Equal(RateProblem.NotChecked, first.Answers[1].Problem);
        Assert.True(first.Answers[1].TimedOut);
        Assert.Null(first.Answers[1].Rate);
        Assert.Equal("EUR", first.Answers[1].Currency);
        // The question is still out: cancelling it would be noted as a failure of the source.
        Assert.NotEmpty(exchanges.Tokens);
        Assert.All(exchanges.Tokens, token => Assert.False(token.IsCancellationRequested));

        exchanges.Gate.SetResult();
        check.Limit = Patience;
        var second = await check.CheckAsync(store, ["USDT", "ETH"], Cancel).WaitAsync(Patience * 2, Cancel);

        Assert.True(second.Answers[1].Ok);
        Assert.Equal(1_840m, second.Answers[1].Rate);
    }

    [Fact]
    public async Task A_visitor_who_leaves_ends_the_wait_and_not_the_question()
    {
        var exchanges = Exchanges(("ETH_USDT", 2_000m));
        exchanges.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rates = new BTCPayStoreRates(PretendRates.Fetcher(Kraken(), exchanges), PretendRates.ServerRules());
        var check = new StoreRateCheck(rates) { Limit = Patience };
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var waiting = check.CheckAsync(Store(), ["ETH"], gone.Token);
        await gone.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience, Cancel));
        Assert.All(exchanges.Tokens, token => Assert.False(token.IsCancellationRequested));
        exchanges.Gate.SetResult();
    }

    [Fact]
    public async Task Nothing_to_ask_about_asks_nothing()
    {
        var kraken = Kraken();
        var check = new StoreRateCheck(new BTCPayStoreRates(PretendRates.Fetcher(kraken), PretendRates.ServerRules()));

        var result = await check.CheckAsync(Store(), [], Cancel);

        Assert.Empty(result.Answers);
        Assert.Equal(StoreRateCheck.DefaultLimit, result.Limit);
        Assert.Equal(0, kraken.Calls);
    }
}
