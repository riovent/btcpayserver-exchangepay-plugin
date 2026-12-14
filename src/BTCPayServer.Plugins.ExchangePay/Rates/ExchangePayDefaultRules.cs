using System.Text.RegularExpressions;
using BTCPayServer.Rating;
using ExchangePay.Core.Catalog;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Rates;

/// <summary>
/// The default rate rules of the plugin's assets. An asset BTCPay Server (or another plugin) already has a
/// default rule for keeps that rule; every other asset is priced through its USDT market on the exchanges:
/// <c>A_X = A_USDT * USDT_X; A_USDT = cex(A_USDT)</c>. A store can still pin any pair in its rate settings.
/// </summary>
public static partial class ExchangePayDefaultRules
{
    /// <summary>
    /// Position among all default rules (lower comes first). Rules without an order (0) are BTCPay's own and
    /// other plugins' and come first, so theirs win for a pair both define. BTCPay's recommended exchanges
    /// (<c>X_EUR = kraken(X_EUR)</c>, order 10) have the same priority as <c>A_X</c> when a pair is looked
    /// up and the earlier rule wins, so these rules have to come before them.
    /// </summary>
    public const int Order = 5;

    /// <summary>
    /// BTCPay joins every default rule into one script that may not be longer than 20,000 characters, and
    /// the server does not start when it is. The plugin keeps well inside its share.
    /// </summary>
    public const int MaxScriptLength = 8_000;

    public const string Anchor = "USDT";

    /// <summary>The rules to register, and the assets that got none with the reason.</summary>
    public sealed record Plan(IReadOnlyList<string> Rules, IReadOnlyList<string> AlreadyPriced, IReadOnlyList<string> LeftOut)
    {
        public string Script => string.Join('\n', Rules);

        /// <summary>
        /// The registered lines that price a currency, in the order they were registered: the ones whose left
        /// side starts with it. Empty for a currency the plugin registered nothing for, which is one that had
        /// a rule already (BTC always has) or one in <see cref="LeftOut"/>.
        /// </summary>
        public IReadOnlyList<string> RulesOf(string currency)
        {
            var start = currency.Trim().ToUpperInvariant() + "_";
            return Rules.Where(line => line.StartsWith(start, StringComparison.Ordinal)).ToArray();
        }
    }

    /// <summary>
    /// The default rules on this server that are not the plugin's own, asked which currencies they have a
    /// rule for. A finished rule set registered before the plugin was seen when the plan was built, and the
    /// plugin registered nothing for its currencies. A rule set a factory builds and one a plugin loaded
    /// later registers could not be seen then; once the server runs they are all here. BTCPay Server takes
    /// the most exact rule for a pair and of two alike the one that comes first, so beside such rules the
    /// plugin's own are not always the ones that price the currency.
    /// </summary>
    public sealed class Others
    {
        private readonly HashSet<string> _priced;

        /// <param name="all">Every default rule set of the server.</param>
        /// <param name="own">The plugin's, or null when it registered none.</param>
        public Others(IEnumerable<DefaultRules> all, DefaultRules? own) =>
            _priced = PricedCurrencies(all.Where(r => !ReferenceEquals(r, own)).Select(r => r.Rules.ToString()));

        /// <summary>A server on which only the plugin has rules for its currencies.</summary>
        public static Others None { get; } = new([], null);

        public bool Price(string currency) => _priced.Contains(currency.Trim().ToUpperInvariant());
    }

    /// <summary>
    /// USDT itself follows the convention of BTCPay's stablecoin plugins: one USDT is one US dollar, and any
    /// other currency goes through the store's own BTC rates.
    /// </summary>
    private static readonly string[] AnchorRules =
    [
        $"{Anchor}_USD = 1;",
        $"{Anchor}_BTC = USD_BTC;",
        $"{Anchor}_X = {Anchor}_BTC * BTC_X;"
    ];

    /// <param name="assets">The plugin's assets.</param>
    /// <param name="existingScripts">The default rule scripts that are registered already.</param>
    public static Plan Build(IEnumerable<AssetDefinition> assets, IEnumerable<string> existingScripts)
    {
        var priced = PricedCurrencies(existingScripts);
        // BTCPay prices BTC through the store's preferred exchange, and SATS through a built-in rule.
        priced.Add("BTC");
        priced.Add("SATS");

        var rules = new List<string>();
        var alreadyPriced = new List<string>();
        var leftOut = new List<string>();
        var length = 0;

        void Add(IEnumerable<string> lines)
        {
            foreach (var line in lines)
            {
                rules.Add(line);
                length += line.Length + 1;
            }
        }

        if (!priced.Contains(Anchor))
            Add(AnchorRules);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            var code = asset.Code.Trim().ToUpperInvariant();
            if (!seen.Add(code) || code == Anchor)
                continue;
            if (priced.Contains(code))
            {
                alreadyPriced.Add(code);
                continue;
            }

            string[] lines = [$"{code}_X = {code}_{Anchor} * {Anchor}_X;", $"{code}_{Anchor} = {ExchangePayRates.CombinedId}({code}_{Anchor});"];
            // A code the rule language cannot express (it must be an identifier) gets no rule; the merchant
            // sees "no rate" for that asset rather than a server that does not start.
            if (!IsCurrencyCode(code) || !RateRules.TryParse(string.Join('\n', lines), out _)
                || length + lines.Sum(l => l.Length + 1) > MaxScriptLength)
            {
                leftOut.Add(code);
                continue;
            }
            Add(lines);
        }
        return new Plan(rules, alreadyPriced, leftOut);
    }

    /// <summary>The currencies that have a rule of their own (a rule whose left side starts with the currency).</summary>
    public static HashSet<string> PricedCurrencies(IEnumerable<string> scripts)
    {
        var priced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in scripts)
        {
            if (string.IsNullOrEmpty(script))
                continue;
            foreach (Match match in AssignmentPattern().Matches(script))
            {
                var left = match.Groups[1].Value.ToUpperInvariant();
                if (left != "X")
                    priced.Add(left);
            }
        }
        return priced;
    }

    /// <summary>The scripts of the default rules registered so far, without BTCPay's recommended exchanges.</summary>
    public static IReadOnlyList<string> RegisteredScripts(IServiceCollection services) =>
        services
            .Where(d => d.ServiceType == typeof(DefaultRules) && !d.IsKeyedService)
            .Select(d => d.ImplementationInstance)
            .OfType<DefaultRules>()
            .Where(r => r is not DefaultRules.Recommendation)
            .Select(r => r.Rules.ToString())
            .ToArray();

    /// <summary>The rules as BTCPay wants them, or null when there is nothing to add.</summary>
    public static DefaultRules? Create(Plan plan)
    {
        if (plan.Rules.Count == 0)
            return null;
        try
        {
            return new DefaultRules(plan.Rules.ToArray()) { Order = Order };
        }
        catch (FormatException)
        {
            // Every rule was parsed on its own before; should the whole still not parse, the assets go
            // without default rules. That is recoverable in the store's rate settings, a failed start is not.
            return null;
        }
    }

    /// <summary>
    /// What goes onto the server: the rules as BTCPay wants them, and the plan that describes exactly them.
    /// When the rules can't be created as a whole, none is registered. The plan that is handed on then holds
    /// no rule, and every currency that would have got one is among the ones left out: what the pages and
    /// the start-up report say about the rules is read from the plan.
    /// </summary>
    public static (Plan Plan, DefaultRules? Rules) Register(Plan plan)
    {
        if (plan.Rules.Count == 0)
            return (plan, null);
        if (Create(plan) is { } rules)
            return (plan, rules);
        var without = new List<string>(plan.LeftOut);
        foreach (var line in plan.Rules)
        {
            var match = AssignmentPattern().Match(line);
            var currency = match.Groups[1].Value.ToUpperInvariant();
            if (match.Success && currency != "X" && !without.Contains(currency, StringComparer.Ordinal))
                without.Add(currency);
        }
        return (new Plan([], plan.AlreadyPriced, without), null);
    }

    private static bool IsCurrencyCode(string code) => code != "X" && CurrencyCodePattern().IsMatch(code);

    [GeneratedRegex(@"(?<![A-Za-z0-9_])([A-Za-z0-9]+)_[A-Za-z0-9]+\s*=(?!=)")]
    private static partial Regex AssignmentPattern();

    [GeneratedRegex("^[A-Z][A-Z0-9]*$")]
    private static partial Regex CurrencyCodePattern();
}
