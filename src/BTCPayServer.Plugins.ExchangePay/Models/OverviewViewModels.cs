using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>Something that keeps the store from being paid, and what it is about.</summary>
public enum SetupProblem
{
    /// <summary>No exchange account is connected.</summary>
    NoAccount,
    /// <summary>Accounts are connected, but payers can be sent to none of them.</summary>
    NoReceivingAccount,
    /// <summary>The store accepts no asset.</summary>
    NoAsset,
    /// <summary>The settings of an asset can't be read.</summary>
    AssetUnreadable,
    /// <summary>An accepted asset no account payers can be sent to takes.</summary>
    AssetWithoutAccount,
    /// <summary>An accepted asset whose every network is switched off for the store.</summary>
    AssetWithoutNetwork
}

/// <param name="Asset">The asset the item is about, for the items about one asset.</param>
public sealed record SetupItemViewModel(SetupProblem Problem, string? Asset = null);

/// <summary>What is missing before the store can be paid. Nothing is missing when the list is empty.</summary>
public sealed class SetupViewModel
{
    public IReadOnlyList<SetupItemViewModel> Items { get; init; } = [];
    /// <summary>
    /// The store accepts no asset and has no other payment method switched on, so BTCPay Server does not
    /// create an invoice for it at all.
    /// </summary>
    public bool InvoicesRefused { get; init; }
}

/// <summary>Where the rate of an asset comes from when the store's rate rules are not a script.</summary>
public enum DefaultPricing
{
    /// <summary>The plugin registered default rules that price the asset.</summary>
    Registered,
    /// <summary>
    /// The plugin registered none, because the asset had a default rule before the plugin was loaded:
    /// BTCPay Server's own (BTC) or another plugin's.
    /// </summary>
    Elsewhere,
    /// <summary>
    /// The plugin could register none: the asset's code can't be written in a rule, its share of the rules
    /// was full, or the rules as a whole were not taken and none of them was registered.
    /// </summary>
    None
}

/// <summary>
/// The default rules of one asset, shown beside a script as an example for the merchant who writes the
/// store's rules by hand. Only lines the plugin really registered on this server are in it.
/// </summary>
/// <param name="Rules">
/// With <see cref="DefaultPricing.Registered"/>: the registered lines the asset's rate goes through, in the
/// order they were registered. Empty otherwise.
/// </param>
/// <param name="AnchorElsewhere">
/// The lines use the rate of USDT, and the plugin registered no rule for USDT because one was there already.
/// </param>
public sealed record RateExampleViewModel(string Asset, DefaultPricing Pricing, IReadOnlyList<string> Rules, bool AnchorElsewhere)
{
    /// <summary>
    /// The currencies <see cref="Rules"/> price that another default rule set of this server has a rule for
    /// as well, one that could not be seen when the plugin registered its own. For a pair of such a
    /// currency BTCPay Server may use the other rule, so the lines are not said to be what prices the asset.
    /// </summary>
    public IReadOnlyList<string> Others { get; init; } = [];
}

/// <summary>The rates of the store's accepted assets.</summary>
public sealed class RatesViewModel
{
    /// <summary>The store's default currency, the one the assets are priced in.</summary>
    public required string Currency { get; init; }
    /// <summary>The assets the store accepts: the ones a check asks about.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];
    /// <summary>The store's rate rules are a script of the merchant's.</summary>
    public bool Scripted { get; init; }
    /// <summary>With <see cref="Scripted"/>: the store's fallback rates still use the default rules.</summary>
    public bool DefaultsBehind { get; init; }
    /// <summary>
    /// With <see cref="Scripted"/>: what prices one of the accepted assets without a script. The first asset
    /// the script has no rule for, or the first accepted one when it has a rule for each.
    /// </summary>
    public RateExampleViewModel? Example { get; init; }
    /// <summary>The accepted assets no rule can price, known without asking a rate source.</summary>
    public IReadOnlyList<RateAnswer> Unpriced { get; init; } = [];
    /// <summary>What the check a person asked for came to. Null when none was asked for with this request.</summary>
    public IReadOnlyList<RateAnswer>? Checked { get; init; }
    /// <summary>How long the check waited, in seconds.</summary>
    public int LimitSeconds { get; init; }
}

/// <summary>How the store tells payments apart, and what its accounts hold right now.</summary>
public sealed class LoadViewModel
{
    public MatchMode Mode { get; init; }
    public LockScope Scope { get; init; }
    public int MaxAmountSlots { get; init; }
    /// <summary>An exchange or an account that receives has a rule or a number of steps of its own.</summary>
    public bool OwnRules { get; init; }
    /// <summary>Null when what is held could not be read.</summary>
    public IReadOnlyList<AssetLoad>? Assets { get; init; }
}

/// <summary>
/// The overview of a store. Every part is read by itself: a part that is null could not be read just now,
/// and the page says so in its place.
/// </summary>
public sealed class OverviewViewModel
{
    public required string StoreId { get; init; }
    public SetupViewModel? Setup { get; init; }
    public RatesViewModel? Rates { get; init; }
    public DepositsOverview? Deposits { get; init; }
    public IReadOnlyList<AccountStatus>? Accounts { get; init; }
    /// <summary>Null when the store's settings could not be read.</summary>
    public LoadViewModel? Load { get; init; }
}
