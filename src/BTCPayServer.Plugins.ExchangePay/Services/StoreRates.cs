using System.Text.RegularExpressions;
using BTCPayServer.Data;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Why an asset has no rate.</summary>
public enum RateProblem
{
    None = 0,
    /// <summary>The store's rate rules have no rule for the pair, or for a pair the rule is built from.</summary>
    NoRule,
    /// <summary>A rule exists, but a rate source it asks gave no price.</summary>
    NoPrice,
    /// <summary>The rule can't be worked out: it is not valid, or it comes to nothing above zero.</summary>
    BadRule,
    /// <summary>Nobody knows: the question got no answer.</summary>
    NotChecked
}

/// <summary>A price a rule needs and a rate source did not have.</summary>
public sealed record MissingPrice(string Source, string Pair);

/// <summary>
/// What asking for the rate of one asset came to. It holds names of rate sources and currency pairs and the
/// text of the rule, never the text of an error: what a source failed with can hold a web address or part
/// of an answer, and none of that belongs on a page.
/// </summary>
public sealed record RateAnswer
{
    public required string Asset { get; init; }
    /// <summary>The store's default currency the asset was priced in.</summary>
    public required string Currency { get; init; }
    /// <summary>What one unit of the asset is worth, as an invoice would take it. Null when there is no rate.</summary>
    public decimal? Rate { get; init; }
    public RateProblem Problem { get; init; }
    /// <summary>With <see cref="RateProblem.NoRule"/>: the pairs no rule matches.</summary>
    public IReadOnlyList<string> MissingRules { get; init; } = [];
    /// <summary>With <see cref="RateProblem.NoPrice"/>: which source lacks which price.</summary>
    public IReadOnlyList<MissingPrice> MissingPrices { get; init; } = [];
    /// <summary>The rate sources that could not be asked at all.</summary>
    public IReadOnlyList<string> FailedSources { get; init; } = [];
    /// <summary>With <see cref="RateProblem.NotChecked"/>: true when the answer did not come in time and may still come.</summary>
    public bool TimedOut { get; init; }
    /// <summary>The rule that was used, as BTCPay Server writes it. Only kept when there is no rate.</summary>
    public string? Rule { get; init; }

    public bool Ok => Problem == RateProblem.None && Rate is > 0;

    public static RateAnswer Unknown(string asset, string currency, bool timedOut) =>
        new() { Asset = asset, Currency = currency, Problem = RateProblem.NotChecked, TimedOut = timedOut };
}

/// <summary>What a store's rate rules say before any rate source is asked.</summary>
/// <param name="Currency">The store's default currency.</param>
/// <param name="Scripted">The store's rules are a script the merchant wrote; no default rule is used beside it.</param>
/// <param name="DefaultsBehind">With <paramref name="Scripted"/>: the store has fallback rates that still use the default rules.</param>
/// <param name="Unpriced">The assets no rule can price, with the reason. An asset that has a rule is not listed.</param>
public sealed record StoreRateRules(string Currency, bool Scripted, bool DefaultsBehind, IReadOnlyList<RateAnswer> Unpriced);

/// <summary>
/// Where the plugin's pages ask whether BTCPay Server can price an asset for a store. The answer comes
/// through the same rules and the same rate sources an invoice of the store uses.
/// </summary>
public interface IStoreRates
{
    /// <summary>Reads the store's rules only. Asks no rate source, so it costs no request.</summary>
    StoreRateRules Describe(StoreData store, IReadOnlyCollection<string> assets);

    /// <summary>
    /// Asks for the rate of every asset in the store's default currency. Every question runs by itself; an
    /// answer that is not there yet is still being worked on.
    /// </summary>
    IReadOnlyDictionary<string, Task<RateAnswer>> Ask(StoreData store, IReadOnlyCollection<string> assets);
}

/// <summary>Asks BTCPay Server's own rate fetcher, with the rules an invoice of the store gets.</summary>
public sealed partial class BTCPayStoreRates(RateFetcher fetcher, DefaultRulesCollection defaultRules) : IStoreRates
{
    /// <summary>A rule longer than this is cut on a page: a script can be as long as its writer likes.</summary>
    public const int MaxRuleLength = 300;

    public StoreRateRules Describe(StoreData store, IReadOnlyCollection<string> assets)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(assets);
        var blob = store.GetStoreBlob();
        var currency = blob.DefaultCurrency;
        // The same decision BTCPay Server takes: a script counts only when scripting is on and it can be read.
        (blob.PrimaryRateSettings ?? new StoreBlob.RateSettings()).GetRateRules(defaultRules, blob.Spread, out var primaryDefaults);
        var fallbackDefaults = false;
        blob.FallbackRateSettings?.GetRateRules(defaultRules, blob.Spread, out fallbackDefaults);

        var rules = blob.GetRateRules(defaultRules);
        var unpriced = new List<RateAnswer>();
        foreach (var asset in assets)
        {
            var pair = new CurrencyPair(asset, currency);
            if (Unusable(asset, currency, rules.Primary.GetRuleFor(pair)) is not { } problem)
                continue;
            // An invoice asks the fallback rules when the first ones give nothing.
            if (rules.Fallback is { } fallback && Unusable(asset, currency, fallback.GetRuleFor(pair)) is null)
                continue;
            unpriced.Add(problem);
        }
        return new StoreRateRules(currency, !primaryDefaults, !primaryDefaults && fallbackDefaults, unpriced);
    }

    public IReadOnlyDictionary<string, Task<RateAnswer>> Ask(StoreData store, IReadOnlyCollection<string> assets)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(assets);
        var blob = store.GetStoreBlob();
        var currency = blob.DefaultCurrency;
        var pairs = assets.Distinct(StringComparer.Ordinal).ToDictionary(a => a, a => new CurrencyPair(a, currency), StringComparer.Ordinal);
        // Never cancelled, on purpose. BTCPay Server notes a cancelled request to a rate source as a failure of
        // that source and puts off the source's next refresh, also for the invoices that need it. An answer
        // that comes late is kept there and is at hand for the next check. Whoever stops waiting just stops
        // waiting.
        var fetching = fetcher.FetchRates(pairs.Values.ToHashSet(), blob.GetRateRules(defaultRules),
            new StoreIdRateContext(store.Id), CancellationToken.None);
        return pairs.ToDictionary(p => p.Key, p => AnswerAsync(p.Key, currency, fetching[p.Value]), StringComparer.Ordinal);
    }

    private static async Task<RateAnswer> AnswerAsync(string asset, string currency, Task<RateResult> fetching) =>
        Read(asset, currency, await fetching);

    /// <summary>Turns BTCPay Server's result into what a page may show.</summary>
    internal static RateAnswer Read(string asset, string currency, RateResult result)
    {
        // An invoice takes the bid, and only one above zero.
        if (result.BidAsk is { } price && price.Bid > 0)
            return new RateAnswer { Asset = asset, Currency = currency, Rate = price.Bid };

        var failed = (result.ExchangeExceptions ?? [])
            .Select(e => e.ExchangeName).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var missingRules = Pairs(NoRuleMatch(), result.Rule);
        var missingPrices = string.IsNullOrEmpty(result.EvaluatedRule)
            ? []
            : RateUnavailable().Matches(result.EvaluatedRule)
                .Select(m => new MissingPrice(m.Groups[1].Value, m.Groups[2].Value)).Distinct().ToArray();
        return new RateAnswer
        {
            Asset = asset,
            Currency = currency,
            Problem = missingRules.Count > 0 ? RateProblem.NoRule
                : missingPrices.Length > 0 || failed.Length > 0 ? RateProblem.NoPrice
                : RateProblem.BadRule,
            MissingRules = missingRules,
            MissingPrices = missingPrices,
            FailedSources = failed,
            Rule = Cut(result.Rule)
        };
    }

    /// <summary>Null when the rule can be asked; otherwise why no source needs to be asked at all.</summary>
    private static RateAnswer? Unusable(string asset, string currency, RateRule rule)
    {
        var text = rule.ToString();
        var missing = Pairs(NoRuleMatch(), text);
        if (missing.Count > 0)
            return new RateAnswer { Asset = asset, Currency = currency, Problem = RateProblem.NoRule, MissingRules = missing, Rule = Cut(text) };
        // BTCPay Server writes what is wrong with a rule into the rule itself, as a call whose name begins like this.
        return text.Contains("ERR_", StringComparison.Ordinal)
            ? new RateAnswer { Asset = asset, Currency = currency, Problem = RateProblem.BadRule, Rule = Cut(text) }
            : null;
    }

    private static IReadOnlyList<string> Pairs(Regex pattern, string? rule) =>
        string.IsNullOrEmpty(rule)
            ? []
            : pattern.Matches(rule).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();

    private static string? Cut(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule))
            return null;
        // One line: BTCPay Server breaks a long rule into several.
        var line = Whitespace().Replace(rule, " ").Trim();
        return line.Length <= MaxRuleLength ? line : line[..MaxRuleLength] + "...";
    }

    [GeneratedRegex(@"ERR_NO_RULE_MATCH\(\s*([A-Za-z0-9_]+)\s*\)")]
    private static partial Regex NoRuleMatch();

    [GeneratedRegex(@"ERR_RATE_UNAVAILABLE\(\s*([A-Za-z0-9_]+)\s*,\s*([A-Za-z0-9_]+)\s*\)")]
    private static partial Regex RateUnavailable();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>What a rate check came to: one answer per asset that was asked for, in the order asked.</summary>
public sealed record RateCheck(IReadOnlyList<RateAnswer> Answers, TimeSpan Limit);

/// <summary>
/// Asks for the rates of a store's assets all at once and waits a short time for the answers. A rate source
/// can take long or fail; whoever asked gets every answer that came in time and "not checked" for the rest,
/// never an error and never a long wait.
/// </summary>
public sealed class StoreRateCheck(IStoreRates rates)
{
    /// <summary>
    /// How long a page waits. A rate source that has current prices answers at once; one that has to be
    /// asked first usually needs a few seconds, and the plugin's own source gives up on an exchange after
    /// fifteen. What does not answer in this time is still being asked and is there on the next check.
    /// </summary>
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(10);

    /// <summary>The wait. Tests shorten it.</summary>
    internal TimeSpan Limit { get; set; } = DefaultLimit;

    public StoreRateRules Describe(StoreData store, IReadOnlyCollection<string> assets) => rates.Describe(store, assets);

    /// <param name="cancellationToken">Ends the wait when the visitor goes away. The questions themselves go on.</param>
    public async Task<RateCheck> CheckAsync(StoreData store, IReadOnlyList<string> assets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(assets);
        var currency = store.GetStoreBlob().DefaultCurrency;
        var limit = Limit;
        if (assets.Count == 0)
            return new RateCheck([], limit);

        IReadOnlyDictionary<string, Task<RateAnswer>> asked;
        try
        {
            asked = rates.Ask(store, assets);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RateCheck(assets.Select(a => RateAnswer.Unknown(a, currency, false)).ToArray(), limit);
        }

        var all = Task.WhenAll(asked.Values);
        try
        {
            await all.WaitAsync(limit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Forget(asked.Values);
            throw;
        }
        catch (Exception)
        {
            // Out of time, or one of the questions failed: each answer is looked at by itself below.
        }

        var answers = new List<RateAnswer>(assets.Count);
        foreach (var asset in assets)
        {
            if (!asked.TryGetValue(asset, out var task))
                answers.Add(RateAnswer.Unknown(asset, currency, false));
            else if (task.IsCompletedSuccessfully)
                answers.Add(task.Result);
            else
                answers.Add(RateAnswer.Unknown(asset, currency, timedOut: !task.IsCompleted));
        }
        Forget(asked.Values);
        return new RateCheck(answers, limit);
    }

    /// <summary>Nobody waits for these any more; what they end with must not come up as an unobserved failure.</summary>
    private static void Forget(IEnumerable<Task<RateAnswer>> tasks)
    {
        foreach (var task in tasks)
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
