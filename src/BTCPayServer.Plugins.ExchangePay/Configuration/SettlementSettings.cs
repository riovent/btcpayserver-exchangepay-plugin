using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>When settlement work starts for a store.</summary>
public enum SettlementTrigger
{
    /// <summary>When a deposit is counted in the ledger.</summary>
    OnCredit,
    /// <summary>Every <see cref="SettlementSettings.IntervalMinutes"/>.</summary>
    Interval,
    /// <summary>Only when a person asks for it.</summary>
    Manual
}

/// <summary>Whether a transfer to the main account waits for a person.</summary>
public enum ForwardApproval
{
    Automatic,
    Manual
}

/// <summary>Whether an address of the main account waits for a person before anything is sent to it.</summary>
public enum AddressConfirmation
{
    /// <summary>
    /// An address read with the main account's own key is used as it is: no person confirms it and no
    /// proof transfer comes first.
    /// </summary>
    Automatic,
    /// <summary>A person confirms each address, and the first transfer to it is a small proof transfer.</summary>
    Manual
}

/// <summary>
/// What a store does with the payments its exchange accounts received: sell them for one asset, send them
/// to its main account, or both. Part of the store's settings document, under <c>Settlement</c>. Everything
/// is off by default. Only the section "Settlement" of the settings page writes them; a save of the
/// store's other settings keeps them as they are stored.
/// </summary>
public sealed class SettlementSettings
{
    public const int MinIntervalMinutes = 5;
    public const int MaxIntervalMinutes = 24 * 60;
    public const decimal LowestPriceGapPercent = 0.1m;
    public const decimal HighestPriceGapPercent = 20m;
    public const string DefaultTargetAsset = "USDT";

    /// <summary>The master switch for runs. Switching it on starts a new ledger.</summary>
    public bool Enabled { get; set; }

    /// <summary>Sell credited assets for the target asset.</summary>
    public bool Convert { get; set; }

    /// <summary>The asset held after conversion; a catalog asset.</summary>
    public string TargetAsset { get; set; } = DefaultTargetAsset;

    /// <summary>Send settled funds to the main account.</summary>
    public bool Forward { get; set; }

    /// <summary>An account of this store with the role Main.</summary>
    public string? MainAccountId { get; set; }

    [JsonConverter(typeof(StringEnumConverter))]
    public SettlementTrigger Trigger { get; set; } = SettlementTrigger.OnCredit;

    /// <summary>For <see cref="SettlementTrigger.Interval"/>.</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>The smallest sale, valued in the target asset. 0: only the market's own minimum applies.</summary>
    public decimal MinSaleValue { get; set; }

    /// <summary>The largest single sale, valued in the target asset.</summary>
    public decimal MaxSaleValue { get; set; } = 1000m;

    /// <summary>The sum of the store's sales into one target asset in any 24 hours, in the same unit.</summary>
    public decimal MaxSaleValuePerDay { get; set; } = 10000m;

    /// <summary>A sale is not sent when the price is more than this below the expected one; a higher price never stops it.</summary>
    public decimal MaxPriceGapPercent { get; set; } = 2m;

    /// <summary>The smallest transfer of the target asset. 0: only the exchange's own minimum applies.</summary>
    public decimal ForwardMinAmount { get; set; }

    /// <summary>A transfer waits while its fee is above this share of its amount.</summary>
    public decimal ForwardMaxFeePercent { get; set; } = 1m;

    [JsonConverter(typeof(StringEnumConverter))]
    public ForwardApproval ForwardApproval { get; set; } = ForwardApproval.Automatic;

    /// <summary>
    /// Whether a person confirms each address of the main account before it is used. Settings stored
    /// before this value existed read as <see cref="AddressConfirmation.Automatic"/>.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public AddressConfirmation ForwardAddressConfirmation { get; set; } = AddressConfirmation.Automatic;

    /// <summary>True when a person confirms each address of the main account before it is used.</summary>
    [JsonIgnore]
    public bool ConfirmsAddresses => ForwardAddressConfirmation != AddressConfirmation.Automatic;

    /// <summary>Also forward assets that were not converted.</summary>
    public bool ForwardUnconverted { get; set; }

    /// <summary>
    /// Set by the plugin every time <see cref="Enabled"/> is switched on, with the database's clock. Deposits
    /// first seen before it are never counted. Never taken from a person's input.
    /// </summary>
    public DateTimeOffset? LedgerStartAt { get; set; }

    /// <summary>Settings written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    /// <summary>
    /// The largest total of one account's own sales in any 24 hours, where the account or its exchange has
    /// one. Never stored with the store's settings: only the settings as they hold for one account
    /// (<see cref="ExchangePayStoreSettings.EffectiveFor"/>) carry it. <see cref="MaxSaleValuePerDay"/>
    /// holds beside it, over all accounts of the store together.
    /// </summary>
    [JsonIgnore]
    public decimal? OwnMaxSaleValuePerDay { get; set; }

    /// <summary>For the settings as they hold for one account: what has a value from an exchange or an account, by key.</summary>
    [JsonIgnore]
    internal IReadOnlyDictionary<string, SettingLayer>? Sources { get; set; }

    /// <summary>True for the settings as they hold for one account. Such settings are never saved as the store's.</summary>
    [JsonIgnore]
    public bool IsEffective => Sources is not null || OwnMaxSaleValuePerDay is not null || _effective;

    private bool _effective;

    /// <summary>Whose value a setting has in these settings, by its key in <see cref="SettingCatalog"/>.</summary>
    public SettingLayer SourceOf(string key) => SettingSources.Of(Sources, key);

    /// <summary>
    /// A copy to lay the values of an exchange and of an account over. Made for every invoice and on every
    /// pass of the background work, so it copies the values and nothing more: what a newer version wrote
    /// is the same object in both, and nothing writes it through the copy.
    /// </summary>
    internal SettlementSettings CopyForAccount()
    {
        var copy = (SettlementSettings)MemberwiseClone();
        copy._effective = true;
        return copy;
    }

    /// <summary>A copy that shares nothing with these settings: whoever has it may change it.</summary>
    internal SettlementSettings Copy()
    {
        var copy = (SettlementSettings)MemberwiseClone();
        copy.AdditionalData = UnknownSettings.Copy(AdditionalData);
        if (Sources is not null)
            copy.Sources = new Dictionary<string, SettingLayer>(Sources, StringComparer.Ordinal);
        return copy;
    }

    /// <summary>
    /// What is wrong with the values that can be judged without the store's accounts, in words a merchant
    /// can act on. The rules about the main account and whether the target asset is in the catalog need
    /// more and are checked where the settings are saved. Empty when all is well.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(Trigger))
            errors.Add("Unknown way of starting settlement.");
        if (!Enum.IsDefined(ForwardApproval))
            errors.Add("Unknown way of approving transfers.");
        if (!Enum.IsDefined(ForwardAddressConfirmation))
            errors.Add("Unknown way of confirming the main account's addresses.");
        if (string.IsNullOrWhiteSpace(TargetAsset))
            errors.Add("Choose the asset to sell for.");
        if (IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes)
            errors.Add($"The interval must be between {MinIntervalMinutes} and {MaxIntervalMinutes} minutes.");
        if (MinSaleValue < 0)
            errors.Add("The smallest sale can't be negative.");
        if (MaxSaleValue <= 0)
            errors.Add("The largest sale must be more than zero.");
        if (MaxSaleValuePerDay <= 0)
            errors.Add("The largest sum of sales a day must be more than zero.");
        if (MaxSaleValuePerDay > 0 && MaxSaleValue > MaxSaleValuePerDay)
            errors.Add("The largest sale can't be more than the largest sum of sales a day.");
        if (MaxPriceGapPercent is < LowestPriceGapPercent or > HighestPriceGapPercent)
            errors.Add("The largest price gap must be between 0.1 and 20 percent.");
        if (ForwardMinAmount < 0)
            errors.Add("The smallest transfer can't be negative.");
        if (ForwardMaxFeePercent < 0)
            errors.Add("The largest fee of a transfer can't be negative.");
        if (Forward && string.IsNullOrWhiteSpace(MainAccountId))
            errors.Add("Choose the main account to send to.");
        return errors;
    }

    /// <summary>
    /// Values read from the database are never trusted to be in range. Where a value can't be used, the
    /// one that moves less money is taken.
    /// </summary>
    public SettlementSettings Normalize()
    {
        if (!Enum.IsDefined(Trigger))
            Trigger = SettlementTrigger.Manual;
        if (!Enum.IsDefined(ForwardApproval))
            ForwardApproval = ForwardApproval.Manual;
        if (!Enum.IsDefined(ForwardAddressConfirmation))
            ForwardAddressConfirmation = AddressConfirmation.Manual;
        TargetAsset = string.IsNullOrWhiteSpace(TargetAsset) ? DefaultTargetAsset : TargetAsset.Trim().ToUpperInvariant();
        MainAccountId = string.IsNullOrWhiteSpace(MainAccountId) ? null : MainAccountId.Trim();
        if (MainAccountId is null)
            Forward = false;
        IntervalMinutes = Math.Clamp(IntervalMinutes, MinIntervalMinutes, MaxIntervalMinutes);
        MinSaleValue = Math.Max(MinSaleValue, 0m);
        // A maximum that is not above zero allows no sale at all.
        MaxSaleValue = Math.Max(MaxSaleValue, 0m);
        MaxSaleValuePerDay = Math.Max(MaxSaleValuePerDay, 0m);
        MaxSaleValue = Math.Min(MaxSaleValue, MaxSaleValuePerDay);
        MaxPriceGapPercent = Math.Clamp(MaxPriceGapPercent, LowestPriceGapPercent, HighestPriceGapPercent);
        ForwardMinAmount = Math.Max(ForwardMinAmount, 0m);
        ForwardMaxFeePercent = Math.Max(ForwardMaxFeePercent, 0m);
        LedgerStartAt = LedgerStartAt?.ToUniversalTime();
        return this;
    }
}
