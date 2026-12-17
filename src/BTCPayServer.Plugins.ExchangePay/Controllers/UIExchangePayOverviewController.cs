using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The first page of the plugin in a store: what keeps the store from being paid, what waits for a person,
/// and how its accounts stand. It only reads. The one thing it does on request is ask BTCPay Server for the
/// rates of the accepted assets, and it never does that by itself: every question to the rate sources makes
/// BTCPay Server keep them fresh for a day, and the plugin's own source asks every exchange it knows.
/// </summary>
public sealed class UIExchangePayOverviewController(
    OverviewService overview,
    AccountService accounts,
    StoreSettingsService storeSettings,
    StoreRateCheck rates,
    ExchangePayAssets assets,
    ExchangePayDefaultRules.Plan defaultRules,
    ExchangePayDefaultRules.Others otherRules,
    ILogger<UIExchangePayOverviewController> logger,
    StoreNames names,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    [HttpGet("")]
    public async Task<IActionResult> Overview() => Page("Overview", await ModelAsync(checkRates: false));

    /// <summary>
    /// Asks for the rates and shows the page with the answers. The answers are not kept anywhere, so the
    /// page is rendered right away instead of after a redirect.
    /// </summary>
    [HttpPost("rates")]
    public async Task<IActionResult> CheckRates() => Page("Overview", await ModelAsync(checkRates: true));

    /// <summary>
    /// The address the browser stands at after a check, opened without the form: the address bar confirmed
    /// with Enter, a bookmark, the way back from signing in again. It leads to the page and asks for no
    /// rate, because following an address is no request to send questions to the rate sources.
    /// </summary>
    [HttpGet("rates")]
    public IActionResult Rates() => RedirectToAction(nameof(Overview), new { storeId = StoreId });

    private async Task<OverviewViewModel> ModelAsync(bool checkRates)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var store = CurrentStore;
        // Every part is read by itself, so one that fails takes no other part with it.
        var all = await ReadAsync("accounts", () => accounts.ListAsync(StoreId, cancellationToken));
        // Names that cannot be read are no reason to lose the page: it then says what comes with the plugin.
        var book = await names.GetOrBuiltInAsync(StoreId, cancellationToken);
        var described = all is null
            ? null
            : Read("assets", () => StoreAssets.Describe(store, assets.All, all.Where(a => a.CanReceive).ToList(), book));
        var settings = await ReadAsync("settings", () => storeSettings.GetAsync(StoreId, cancellationToken));
        var load = settings is null || all is null || described is null
            ? null
            : await ReadAsync("claims", () => overview.LoadAsync(StoreId, settings, all, described, book, cancellationToken));

        return new OverviewViewModel
        {
            StoreId = StoreId,
            Setup = all is null || described is null ? null : Read("setup", () => Setup(store, all, described)),
            Rates = await ReadAsync("rates", () => RatesAsync(store, checkRates, cancellationToken)),
            Deposits = all is null ? null : await ReadAsync("deposits", () => overview.DepositsAsync(StoreId, all, cancellationToken)),
            Accounts = all is null ? null : Read("push connections", () => overview.Accounts(all)),
            Load = settings is null
                ? null
                : new LoadViewModel
                {
                    Mode = settings.Mode,
                    Scope = settings.LockScope,
                    MaxAmountSlots = settings.MaxAmountSlots,
                    OwnRules = load?.OwnRules ?? false,
                    Assets = load?.Assets
                }
        };
    }

    private static SetupViewModel Setup(StoreData store, IReadOnlyList<AccountView> all, IReadOnlyList<StoreAsset> described)
    {
        var items = new List<SetupItemViewModel>();
        if (all.Count == 0)
            items.Add(new SetupItemViewModel(SetupProblem.NoAccount));
        else if (!all.Any(a => a.CanReceive))
            items.Add(new SetupItemViewModel(SetupProblem.NoReceivingAccount));

        var accepted = described.Where(a => a.Accepted).ToArray();
        // Without an account there is nothing to accept yet: the account comes first.
        if (accepted.Length == 0 && all.Count > 0)
            items.Add(new SetupItemViewModel(SetupProblem.NoAsset));
        foreach (var asset in described.Where(a => a.Unreadable))
            items.Add(new SetupItemViewModel(SetupProblem.AssetUnreadable, asset.Asset.Code));
        // With no account that can receive, the line above already says why nothing can be paid.
        if (all.Any(a => a.CanReceive))
        {
            foreach (var asset in accepted.Where(a => a.Payable.Count == 0))
                items.Add(new SetupItemViewModel(
                    asset.Offered.Count == 0 ? SetupProblem.AssetWithoutAccount : SetupProblem.AssetWithoutNetwork, asset.Asset.Code));
        }
        return new SetupViewModel
        {
            Items = items,
            // BTCPay Server asks for one payment method that is switched on, of any kind. A method whose
            // plugin is gone would not count there but counts here, so in that rare case nothing is said.
            InvoicesRefused = accepted.Length == 0 && store.GetPaymentMethodConfigs(true).Count == 0
        };
    }

    private async Task<RatesViewModel> RatesAsync(StoreData store, bool check, CancellationToken cancellationToken)
    {
        // What the store accepts is in the store itself; no account is needed to know it.
        var accepted = StoreAssets.Describe(store, assets.All, [])
            .Where(a => a.Accepted).Select(a => a.Asset.Code).ToArray();
        var rules = rates.Describe(store, accepted);
        var result = check && accepted.Length > 0 ? await rates.CheckAsync(store, accepted, cancellationToken) : null;
        return new RatesViewModel
        {
            Currency = rules.Currency,
            Assets = accepted,
            Scripted = rules.Scripted,
            DefaultsBehind = rules.DefaultsBehind,
            Example = rules.Scripted && accepted.Length > 0
                ? Example(rules.Unpriced.Select(u => u.Asset).FirstOrDefault() ?? accepted[0])
                : null,
            Unpriced = rules.Unpriced,
            Checked = result?.Answers,
            LimitSeconds = (int)Math.Ceiling((result?.Limit ?? StoreRateCheck.DefaultLimit).TotalSeconds)
        };
    }

    /// <summary>
    /// What prices an asset when the store has no script, as far as the plugin knows it: the lines it
    /// registered on this server when it was loaded. An asset it registered nothing for gets no lines; a rule
    /// that was never in force is not an example of anything. BTC is such an asset, and a rule that priced it
    /// through USDT would, beside the rules of USDT, define each of the two through the other. Where another
    /// rule set of the server has a rule for a currency of the lines too, the lines are shown as registered
    /// and not as what prices the asset: which of the two BTCPay Server uses depends on the pair.
    /// </summary>
    private RateExampleViewModel Example(string asset)
    {
        const string anchor = ExchangePayDefaultRules.Anchor;
        var own = defaultRules.RulesOf(asset);
        if (own.Count == 0)
        {
            var leftOut = defaultRules.LeftOut.Contains(asset.Trim().ToUpperInvariant(), StringComparer.Ordinal);
            return new RateExampleViewModel(asset, leftOut ? DefaultPricing.None : DefaultPricing.Elsewhere, [], false);
        }
        if (string.Equals(asset.Trim(), anchor, StringComparison.OrdinalIgnoreCase))
            return new RateExampleViewModel(asset, DefaultPricing.Registered, own, false) { Others = Others(asset) };
        // Every other asset is priced through its market against the anchor, so the anchor's rules belong to
        // the answer: without them the asset's own two lines price nothing.
        var through = defaultRules.RulesOf(anchor);
        return new RateExampleViewModel(asset, DefaultPricing.Registered, [.. through, .. own], through.Count == 0)
        {
            Others = through.Count == 0 ? Others(asset) : Others(asset, anchor)
        };
    }

    /// <summary>Of the currencies whose lines are shown, the ones other default rules on this server have a rule for as well.</summary>
    private string[] Others(params string[] currencies) => currencies.Where(otherRules.Price).ToArray();

    private async Task<T?> ReadAsync<T>(string part, Func<Task<T>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Note(part, ex);
            return null;
        }
    }

    private T? Read<T>(string part, Func<T> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Note(part, ex);
            return null;
        }
    }

    /// <summary>
    /// The page says that the part could not be read; the log says which part and what kind of error it
    /// was. The error's own text stays out: nobody has checked what it holds.
    /// </summary>
    private void Note(string part, Exception ex) =>
        logger.LogWarning("Store {StoreId}: the overview could not read the {Part} ({Error})", StoreId, part, ex.GetType().Name);
}
