using System.Globalization;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>What kind of value a setting takes.</summary>
public enum SettingKind
{
    /// <summary>A whole number.</summary>
    Whole,
    /// <summary>A number with a point for decimals.</summary>
    Amount,
    /// <summary>Yes or no, stored as <c>true</c> or <c>false</c>.</summary>
    YesNo,
    /// <summary>One of a list.</summary>
    Choice
}

/// <summary>The parts the page for values per exchange and account is laid out in.</summary>
public enum SettingGroup
{
    Receiving,
    Reading,
    Conversion,
    Forwarding
}

/// <summary>One of the values a <see cref="SettingKind.Choice"/> takes.</summary>
public sealed record SettingChoice(string Value, string Label);

/// <summary>
/// One setting of the store that an exchange or an account can have a value of its own for: how it is
/// called, which values it takes, and where it sits in the store's settings.
/// </summary>
public sealed class SettingDefinition
{
    /// <summary>Under this key a value is stored. Never changed once a version with it was released.</summary>
    public required string Key { get; init; }
    public required SettingGroup Group { get; init; }
    public required string Label { get; init; }
    /// <summary>What the setting does, in a sentence or two.</summary>
    public required string Help { get; init; }
    public required SettingKind Kind { get; init; }
    /// <summary>What a number counts: minutes, seconds, percent. Null where there is nothing to say.</summary>
    public string? Unit { get; init; }
    /// <summary>The values of a choice. Empty for a choice whose values the page knows (the server's assets).</summary>
    public IReadOnlyList<SettingChoice> Choices { get; init; } = [];
    /// <summary>The range of a number, in words, for the page.</summary>
    public string? Range { get; init; }
    /// <summary>False when only an exchange can have a value of its own, not one account.</summary>
    public bool PerAccount { get; init; } = true;
    /// <summary>What the page says where the store has no value for the setting at all.</summary>
    public string? WithoutValue { get; init; }
    /// <summary>
    /// True when the setting also does something for a main account. A main account takes no payments and
    /// sells nothing; it is only read, so that a transfer to it can be planned.
    /// </summary>
    public bool ForMainAccount { get; init; }

    /// <summary>The value the settings hold, as the text a value is stored as. Empty where they hold none.</summary>
    public required Func<ExchangePayStoreSettings, string> Read { get; init; }

    /// <summary>Reads a text: the value, or what is wrong with it in words a merchant can act on.</summary>
    public required Func<string, (object? Value, string? Error)> Parse { get; init; }

    /// <summary>Writes a value <see cref="Parse"/> returned into settings.</summary>
    public required Action<ExchangePayStoreSettings, object> Write { get; init; }

    public bool Allows(SettingLayer layer) =>
        layer == SettingLayer.Exchange || (layer == SettingLayer.Account && PerAccount);

    /// <summary>What is wrong with a text as a value of this setting, or null when it can be used.</summary>
    public string? Check(string? text) => string.IsNullOrWhiteSpace(text) ? "Enter a value." : Parse(text.Trim()).Error;

    /// <summary>Writes a text into settings when it can be used.</summary>
    /// <returns>True when it was written.</returns>
    internal bool TryApply(ExchangePayStoreSettings settings, string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || Parse(text.Trim()) is not { Value: { } value, Error: null })
            return false;
        Write(settings, value);
        return true;
    }
}

/// <summary>A setting that holds for the whole store, and why no exchange or account has its own.</summary>
public sealed record StoreWideSetting(string Label, string Why);

/// <summary>
/// The settings an exchange or an account can have a value of its own for. One entry here is all a new
/// one needs: the page, the check of what is typed and the way a value is resolved read this list.
/// </summary>
public static class SettingCatalog
{
    public const string LockScope = "LockScope";
    public const string MaxAmountSlots = "MaxAmountSlots";
    public const string ReleaseGraceMinutes = "ReleaseGraceMinutes";
    public const string PaidCooldownMinutes = "PaidCooldownMinutes";
    public const string PollSeconds = "PollSeconds";
    public const string PushedPollSeconds = "PushedPollSeconds";
    public const string LatePollSeconds = "LatePollSeconds";
    public const string CatalogueMaxAgeMinutes = "CatalogueMaxAgeMinutes";
    public const string AddressMaxAgeMinutes = "AddressMaxAgeMinutes";
    public const string Convert = "Settlement.Convert";
    public const string TargetAsset = "Settlement.TargetAsset";
    public const string MinSaleValue = "Settlement.MinSaleValue";
    public const string MaxSaleValue = "Settlement.MaxSaleValue";
    public const string OwnSaleValuePerDay = "Settlement.OwnSaleValuePerDay";
    public const string MaxPriceGapPercent = "Settlement.MaxPriceGapPercent";
    public const string Forward = "Settlement.Forward";
    public const string ForwardMinAmount = "Settlement.ForwardMinAmount";
    public const string ForwardMaxFeePercent = "Settlement.ForwardMaxFeePercent";
    public const string ForwardApproval = "Settlement.ForwardApproval";
    public const string ForwardUnconverted = "Settlement.ForwardUnconverted";

    /// <summary>The longest code of an asset a value can name.</summary>
    public const int MaxAssetCodeLength = 20;

    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        Choice(LockScope, SettingGroup.Receiving, "What one invoice holds",
            "Per network, two invoices can wait on one account for the same asset when their payers chose different networks. That is only safe where the exchange says on which network every deposit arrived; elsewhere an invoice keeps holding the asset on every network, whatever is chosen.",
            [
                new SettingChoice(nameof(global::ExchangePay.Core.Reservations.LockScope.Asset), "The asset on every network"),
                new SettingChoice(nameof(global::ExchangePay.Core.Reservations.LockScope.Network), "The asset on one network")
            ],
            s => s.LockScope, (s, v) => s.LockScope = v),
        Whole(MaxAmountSlots, SettingGroup.Receiving, "Invoices per account and asset, when payments are told apart by the amount",
            "How many invoices for the same amount can wait on the account at the same time, each asked for a slightly higher amount. It has no effect with one invoice per account.",
            null, 1, ExchangePayStoreSettings.MaxSlotLimit, s => s.MaxAmountSlots, (s, v) => s.MaxAmountSlots = v),
        Whole(ReleaseGraceMinutes, SettingGroup.Receiving, "Keep the account after an invoice expired",
            "How long the account stays held for an invoice after it expired or was marked invalid, so that a payment sent just before still counts for it.",
            "minutes", 0, ExchangePayStoreSettings.MaxGraceMinutes, s => s.ReleaseGraceMinutes, (s, v) => s.ReleaseGraceMinutes = v),
        Whole(PaidCooldownMinutes, SettingGroup.Receiving, "Keep the account after an invoice was paid",
            "How long what arrives on the account is still counted for an invoice after it was paid in full.",
            "minutes", 0, ExchangePayStoreSettings.MaxCooldownMinutes, s => s.PaidCooldownMinutes, (s, v) => s.PaidCooldownMinutes = v),

        Whole(PollSeconds, SettingGroup.Reading, "Time between two reads of an account while an invoice waits",
            "A shorter time shows a payment sooner and asks the exchange more often. The server never reads an account more often than its exchange allows.",
            "seconds", ExchangePayStoreSettings.MinPollSeconds, ExchangePayStoreSettings.MaxPollSeconds, s => s.PollSeconds, (s, v) => s.PollSeconds = v),
        Whole(PushedPollSeconds, SettingGroup.Reading, "Time between two reads while the exchange reports deposits by itself",
            "An account whose exchange reports deposits to the server by itself is still read now and then as a check while an invoice waits.",
            "seconds", ExchangePayStoreSettings.MinPushedPollSeconds, ExchangePayStoreSettings.MaxPushedPollSeconds, s => s.PushedPollSeconds, (s, v) => s.PushedPollSeconds = v),
        Whole(LatePollSeconds, SettingGroup.Reading, "Time between two reads for late payments",
            "While no invoice waits on the account and a payment for an invoice that ended can still arrive, the account is read this often.",
            "seconds", ExchangePayStoreSettings.MinLatePollSeconds, ExchangePayStoreSettings.MaxLatePollSeconds, s => s.LatePollSeconds, (s, v) => s.LatePollSeconds = v),
        Whole(CatalogueMaxAgeMinutes, SettingGroup.Reading, "Read the account's assets and networks again after",
            "How old the assets, networks, fees and names an account reported may get before the server reads them again by itself. The server looks for old ones every 5 minutes.",
            "minutes", ExchangePayStoreSettings.MinCatalogueMaxAgeMinutes, ExchangePayStoreSettings.MaxCatalogueMaxAgeMinutes, s => s.CatalogueMaxAgeMinutes, (s, v) => s.CatalogueMaxAgeMinutes = v, forMainAccount: true),
        Whole(AddressMaxAgeMinutes, SettingGroup.Reading, "Ask the exchange for a deposit address again after",
            "A deposit address read from the exchange is shown to payers for this long before the exchange is asked again. With 0 the exchange is asked for every new invoice.",
            "minutes", 0, ExchangePayStoreSettings.MaxAddressMaxAgeMinutes, s => s.AddressMaxAgeMinutes, (s, v) => s.AddressMaxAgeMinutes = v),

        YesNo(Convert, SettingGroup.Conversion, "Sell what was received",
            "Sell the assets credited to the account for the asset chosen to sell for. It has an effect only while settlement is switched on for the store.",
            s => s.Settlement.Convert, (s, v) => s.Settlement.Convert = v),
        new SettingDefinition
        {
            Key = TargetAsset,
            Group = SettingGroup.Conversion,
            Label = "Sell for",
            Help = "The asset the accounts at this exchange sell for. An account's own choice on its page comes before it.",
            Kind = SettingKind.Choice,
            PerAccount = false,
            Read = s => s.Settlement.TargetAsset,
            Parse = text =>
            {
                var code = text.Trim().ToUpperInvariant();
                return code.Length is > 0 and <= MaxAssetCodeLength && code.All(char.IsAsciiLetterOrDigit)
                    ? (code, null)
                    : (null, "Choose the asset to sell for.");
            },
            Write = (s, v) => s.Settlement.TargetAsset = (string)v
        },
        Amount(MinSaleValue, SettingGroup.Conversion, "Smallest sale",
            "Valued in the asset that is sold for. With 0 only the market's own minimum applies.",
            null, 0m, true, null, s => s.Settlement.MinSaleValue, (s, v) => s.Settlement.MinSaleValue = v),
        Amount(MaxSaleValue, SettingGroup.Conversion, "Largest sale",
            "The largest single sale, valued in the asset that is sold for. It is never more than the largest total of sales in 24 hours.",
            null, 0m, false, null, s => s.Settlement.MaxSaleValue, (s, v) => s.Settlement.MaxSaleValue = v),
        Amount(OwnSaleValuePerDay, SettingGroup.Conversion, "Largest total of an account's own sales in 24 hours",
            "Limits each account by itself, valued in the asset that is sold for. The store's largest total of sales in 24 hours holds as well, over all its accounts together.",
            null, 0m, false, null, s => s.Settlement.OwnMaxSaleValuePerDay, (s, v) => s.Settlement.OwnMaxSaleValuePerDay = v,
            withoutValue: "No limit of its own"),
        Amount(MaxPriceGapPercent, SettingGroup.Conversion, "Largest price gap",
            "A sale is not sent when the price is further than this from the expected one.",
            "percent", SettlementSettings.LowestPriceGapPercent, true, SettlementSettings.HighestPriceGapPercent,
            s => s.Settlement.MaxPriceGapPercent, (s, v) => s.Settlement.MaxPriceGapPercent = v),

        YesNo(Forward, SettingGroup.Forwarding, "Send to the main account",
            "Send what the account holds to the store's main account. It has an effect only while settlement is switched on for the store and a main account is chosen.",
            s => s.Settlement.Forward, (s, v) => s.Settlement.Forward = v),
        Amount(ForwardMinAmount, SettingGroup.Forwarding, "Smallest transfer",
            "Of the asset that is sold for. With 0 only the exchange's own minimum applies.",
            null, 0m, true, null, s => s.Settlement.ForwardMinAmount, (s, v) => s.Settlement.ForwardMinAmount = v),
        Amount(ForwardMaxFeePercent, SettingGroup.Forwarding, "Largest fee of a transfer",
            "A transfer waits while its fee is above this share of its amount.",
            "percent", 0m, true, null, s => s.Settlement.ForwardMaxFeePercent, (s, v) => s.Settlement.ForwardMaxFeePercent = v),
        Choice(ForwardApproval, SettingGroup.Forwarding, "Approving transfers",
            "Whether a transfer to the main account waits for you.",
            [
                new SettingChoice(nameof(global::BTCPayServer.Plugins.ExchangePay.Configuration.ForwardApproval.Automatic), "Send without asking"),
                new SettingChoice(nameof(global::BTCPayServer.Plugins.ExchangePay.Configuration.ForwardApproval.Manual), "Ask me before each transfer")
            ],
            s => s.Settlement.ForwardApproval, (s, v) => s.Settlement.ForwardApproval = v),
        YesNo(ForwardUnconverted, SettingGroup.Forwarding, "Also send assets that were not sold",
            "An asset that is not sold, or cannot be sold on the account, is sent to the main account as it is.",
            s => s.Settlement.ForwardUnconverted, (s, v) => s.Settlement.ForwardUnconverted = v)
    ];

    /// <summary>What holds for the whole store, with the reason, for the page to say.</summary>
    public static readonly IReadOnlyList<StoreWideSetting> StoreWide =
    [
        new("How payments are told apart", "The amount a payer is asked for is fixed before an account is chosen for the invoice."),
        new("Which account a new invoice gets", "It is an order among the store's accounts."),
        new("Accounts one invoice may hold", "It counts over all accounts one invoice holds."),
        new("Settlement on or off, when it starts, and the largest total of sales in 24 hours", "The store has one ledger, and its pools are planned together."),
        new("The main account and confirming its addresses", "A store has one main account.")
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey = All.ToDictionary(d => d.Key, StringComparer.Ordinal);

    /// <summary>The setting stored under a key, or null when this version knows none.</summary>
    public static SettingDefinition? Find(string? key) =>
        key is not null && ByKey.TryGetValue(key.Trim(), out var definition) ? definition : null;

    /// <summary>
    /// Where a value can be changed, for a sentence that says what kept something from happening: the
    /// store's Settings, or the own settings of the exchange or the account the value comes from.
    /// </summary>
    public static string WhereSet(SettingLayer by) => by switch
    {
        SettingLayer.Account => "this account's own settings",
        SettingLayer.Exchange => "this exchange's own settings",
        _ => "Settings"
    };

    private static SettingDefinition Whole(string key, SettingGroup group, string label, string help, string? unit, int min, int max,
        Func<ExchangePayStoreSettings, int> get, Action<ExchangePayStoreSettings, int> set, bool forMainAccount = false)
    {
        var wrong = $"Enter a whole number from {min} to {max}.";
        return new SettingDefinition
        {
            Key = key,
            Group = group,
            Label = label,
            Help = help,
            Kind = SettingKind.Whole,
            Unit = unit,
            Range = $"{min} to {max}",
            ForMainAccount = forMainAccount,
            Read = s => get(s).ToString(CultureInfo.InvariantCulture),
            Parse = text => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
                ? (value, null)
                : (null, wrong),
            Write = (s, v) => set(s, (int)v)
        };
    }

    /// <param name="orEqual">True when <paramref name="min"/> itself is allowed.</param>
    private static SettingDefinition Amount(string key, SettingGroup group, string label, string help, string? unit, decimal min, bool orEqual, decimal? max,
        Func<ExchangePayStoreSettings, decimal?> get, Action<ExchangePayStoreSettings, decimal> set, string? withoutValue = null)
    {
        var range = max is { } highest
            ? $"{Digits.Plain(min)} to {Digits.Plain(highest)}"
            : orEqual ? $"{Digits.Plain(min)} or more" : $"more than {Digits.Plain(min)}";
        var wrong = $"Enter a number, {range}, with a point for decimals.";
        return new SettingDefinition
        {
            Key = key,
            Group = group,
            Label = label,
            Help = help,
            Kind = SettingKind.Amount,
            Unit = unit,
            Range = range,
            WithoutValue = withoutValue,
            Read = s => get(s) is { } value ? Digits.Plain(value) : "",
            Parse = text => decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) &&
                            (orEqual ? value >= min : value > min) && (max is null || value <= max)
                ? (value, null)
                : (null, wrong),
            Write = (s, v) => set(s, (decimal)v)
        };
    }

    private static SettingDefinition YesNo(string key, SettingGroup group, string label, string help,
        Func<ExchangePayStoreSettings, bool> get, Action<ExchangePayStoreSettings, bool> set) => new()
    {
        Key = key,
        Group = group,
        Label = label,
        Help = help,
        Kind = SettingKind.YesNo,
        Choices = [new SettingChoice("true", "Yes"), new SettingChoice("false", "No")],
        Read = s => get(s) ? "true" : "false",
        Parse = text => text switch
        {
            "true" => (true, null),
            "false" => (false, null),
            _ => (null, "Choose yes or no.")
        },
        Write = (s, v) => set(s, (bool)v)
    };

    private static SettingDefinition Choice<T>(string key, SettingGroup group, string label, string help, IReadOnlyList<SettingChoice> choices,
        Func<ExchangePayStoreSettings, T> get, Action<ExchangePayStoreSettings, T> set) where T : struct, Enum => new()
    {
        Key = key,
        Group = group,
        Label = label,
        Help = help,
        Kind = SettingKind.Choice,
        Choices = choices,
        Read = s => get(s).ToString(),
        // Names only, and only the ones offered: a number would pick a member by its position.
        Parse = text => choices.Any(c => c.Value == text) && Enum.TryParse<T>(text, false, out var value)
            ? (value, null)
            : (null, "Choose one of the values offered."),
        Write = (s, v) => set(s, (T)v)
    };
}
