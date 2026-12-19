using ExchangePay.Core.Reservations;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>The store-wide settings of the plugin. One JSON document per store.</summary>
public sealed class ExchangePayStoreSettings
{
    public const int MaxGraceMinutes = 24 * 60;
    public const int MaxCooldownMinutes = 24 * 60;
    public const int MaxReservationsLimit = 20;
    public const int MaxSlotLimit = 1000;
    public const int MinPollSeconds = 5;
    public const int MaxPollSeconds = 600;
    public const int DefaultPushedPollSeconds = 60;
    public const int MinPushedPollSeconds = 15;
    public const int MaxPushedPollSeconds = 3600;
    public const int DefaultLatePollSeconds = 180;
    public const int MinLatePollSeconds = 30;
    public const int MaxLatePollSeconds = 3600;
    public const int DefaultCatalogueMaxAgeMinutes = 30;
    public const int MinCatalogueMaxAgeMinutes = 5;
    public const int MaxCatalogueMaxAgeMinutes = 24 * 60;
    public const int DefaultAddressMaxAgeMinutes = 6 * 60;
    public const int MaxAddressMaxAgeMinutes = 7 * 24 * 60;

    /// <summary>How payments are told apart.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public MatchMode Mode { get; set; } = MatchMode.ReservedAddress;

    /// <summary>How much of an account one invoice holds.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public LockScope LockScope { get; set; } = LockScope.Asset;

    /// <summary>Which free account gets the next invoice.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public SlotOrder SlotOrder { get; set; } = SlotOrder.Priority;

    /// <summary>Keep the claim this long after the invoice expired or was marked invalid.</summary>
    public int ReleaseGraceMinutes { get; set; } = 10;

    /// <summary>Keep the claim this long after the invoice was paid in full.</summary>
    public int PaidCooldownMinutes { get; set; } = 2;

    /// <summary>How many claims one invoice may hold at a time, over all assets. A claim that was given back does not count.</summary>
    public int MaxReservationsPerInvoice { get; set; } = 3;

    /// <summary>Exact-amount mode: amounts kept apart per account and asset.</summary>
    public int MaxAmountSlots { get; set; } = 50;

    /// <summary>Seconds between two reads of the deposit history while an invoice waits.</summary>
    public int PollSeconds { get; set; } = 15;

    /// <summary>
    /// Seconds between two reads while an invoice waits and the exchange reports deposits by itself: the
    /// read is then only a check.
    /// </summary>
    public int PushedPollSeconds { get; set; } = DefaultPushedPollSeconds;

    /// <summary>Seconds between two reads while no invoice waits and a late payment can still arrive.</summary>
    public int LatePollSeconds { get; set; } = DefaultLatePollSeconds;

    /// <summary>How old an account's assets, networks, fees and names may get before they are read again.</summary>
    public int CatalogueMaxAgeMinutes { get; set; } = DefaultCatalogueMaxAgeMinutes;

    /// <summary>How long a deposit address read from the exchange is used before the exchange is asked again. 0: never reused.</summary>
    public int AddressMaxAgeMinutes { get; set; } = DefaultAddressMaxAgeMinutes;

    /// <summary>
    /// Selling and forwarding what the store received. Not part of <see cref="Validate"/>: no page shows it
    /// yet, and the store's settings page keeps it as it is stored (<c>StoreSettingsService.SaveAsync</c>).
    /// </summary>
    public SettlementSettings Settlement { get; set; } = new();

    /// <summary>
    /// The names the store's owner gave assets and networks. Not part of <see cref="Validate"/> either: the
    /// page "Names" checks and saves them (<c>StoreSettingsService.SaveNamesAsync</c>), and the store's
    /// settings page keeps them as they are stored.
    /// </summary>
    public NameSettings Names { get; set; } = new();

    /// <summary>
    /// The values exchanges and accounts have of their own. Not part of <see cref="Validate"/> either:
    /// their page checks and saves them (<c>StoreSettingsService.ChangeOverridesAsync</c>), and the
    /// store's settings page keeps them as they are stored.
    /// </summary>
    public SettingOverrides Overrides { get; set; } = new();

    /// <summary>Settings written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    [JsonIgnore]
    public TimeSpan ReleaseGrace => TimeSpan.FromMinutes(ReleaseGraceMinutes);
    [JsonIgnore]
    public TimeSpan PaidCooldown => TimeSpan.FromMinutes(PaidCooldownMinutes);
    [JsonIgnore]
    public TimeSpan PollInterval => TimeSpan.FromSeconds(PollSeconds);
    [JsonIgnore]
    public TimeSpan PushedPollInterval => TimeSpan.FromSeconds(PushedPollSeconds);
    [JsonIgnore]
    public TimeSpan LatePollInterval => TimeSpan.FromSeconds(LatePollSeconds);
    [JsonIgnore]
    public TimeSpan CatalogueMaxAge => TimeSpan.FromMinutes(CatalogueMaxAgeMinutes);
    [JsonIgnore]
    public TimeSpan AddressMaxAge => TimeSpan.FromMinutes(AddressMaxAgeMinutes);

    /// <summary>
    /// True for what <see cref="EffectiveFor"/> returned: the settings as they hold for one account. Such
    /// settings are for reading; they are never saved as the store's.
    /// </summary>
    [JsonIgnore]
    public bool IsEffective { get; private set; }

    /// <summary>For settings <see cref="EffectiveFor"/> returned: the settings that have a value from an exchange or an account, by key.</summary>
    [JsonIgnore]
    private Dictionary<string, SettingLayer>? Sources { get; set; }

    /// <summary>Whose value a setting has in these settings.</summary>
    public SettingLayer SourceOf(string key) => SettingSources.Of(Sources, key);

    /// <summary>
    /// The settings as they hold for one account: the store's values, over them the values of the
    /// account's exchange, over those the account's own. A value that can't be used counts as not there.
    /// The result shares nothing that is written through it with these settings, and is cheap to make:
    /// it is made for every invoice and on every pass of the background work.
    /// </summary>
    /// <param name="exchange">The exchange's id. Null or unknown: no exchange has values.</param>
    /// <param name="accountId">The account's id. Null: the values of the exchange alone.</param>
    public ExchangePayStoreSettings EffectiveFor(string? exchange, string? accountId)
    {
        var copy = (ExchangePayStoreSettings)MemberwiseClone();
        copy.Settlement = Settlement.CopyForAccount();
        copy.IsEffective = true;
        copy.Sources = null;
        Dictionary<string, SettingLayer>? sources = null;
        Lay(Overrides.Of(SettingLayer.Exchange, exchange), SettingLayer.Exchange);
        Lay(Overrides.Of(SettingLayer.Account, accountId), SettingLayer.Account);
        copy.Sources = sources;
        copy.Settlement.Sources = sources;
        // A single sale is never more than a day's total: neither the store's nor the account's own.
        copy.Settlement.MaxSaleValue = Math.Min(copy.Settlement.MaxSaleValue, copy.Settlement.MaxSaleValuePerDay);
        if (copy.Settlement.OwnMaxSaleValuePerDay is { } own)
            copy.Settlement.MaxSaleValue = Math.Min(copy.Settlement.MaxSaleValue, own);
        return copy;

        void Lay(IReadOnlyDictionary<string, string> values, SettingLayer layer)
        {
            foreach (var (key, text) in values)
            {
                if (SettingCatalog.Find(key) is not { } definition || !definition.Allows(layer) || !definition.TryApply(copy, text))
                    continue;
                (sources ??= new Dictionary<string, SettingLayer>(StringComparer.Ordinal))[key] = layer;
            }
        }
    }

    /// <summary>What is wrong with the values, in words a merchant can act on. Empty when all is well.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(Mode))
            errors.Add("Unknown mode.");
        if (!Enum.IsDefined(LockScope))
            errors.Add("Unknown lock scope.");
        if (!Enum.IsDefined(SlotOrder))
            errors.Add("Unknown account order.");
        if (ReleaseGraceMinutes is < 0 or > MaxGraceMinutes)
            errors.Add($"The grace time must be between 0 and {MaxGraceMinutes} minutes.");
        if (PaidCooldownMinutes is < 0 or > MaxCooldownMinutes)
            errors.Add($"The cooldown must be between 0 and {MaxCooldownMinutes} minutes.");
        if (MaxReservationsPerInvoice is < 1 or > MaxReservationsLimit)
            errors.Add($"The number of reservations per invoice must be between 1 and {MaxReservationsLimit}.");
        if (MaxAmountSlots is < 1 or > MaxSlotLimit)
            errors.Add($"The number of amount slots must be between 1 and {MaxSlotLimit}.");
        if (PollSeconds is < MinPollSeconds or > MaxPollSeconds)
            errors.Add($"The read interval must be between {MinPollSeconds} and {MaxPollSeconds} seconds.");
        if (PushedPollSeconds is < MinPushedPollSeconds or > MaxPushedPollSeconds)
            errors.Add($"The time between two reads while the exchange reports deposits by itself must be between {MinPushedPollSeconds} and {MaxPushedPollSeconds} seconds.");
        if (LatePollSeconds is < MinLatePollSeconds or > MaxLatePollSeconds)
            errors.Add($"The time between two reads for late payments must be between {MinLatePollSeconds} and {MaxLatePollSeconds} seconds.");
        if (CatalogueMaxAgeMinutes is < MinCatalogueMaxAgeMinutes or > MaxCatalogueMaxAgeMinutes)
            errors.Add($"The time after which assets and networks are read again must be between {MinCatalogueMaxAgeMinutes} and {MaxCatalogueMaxAgeMinutes} minutes.");
        if (AddressMaxAgeMinutes is < 0 or > MaxAddressMaxAgeMinutes)
            errors.Add($"The time after which a deposit address is asked for again must be between 0 and {MaxAddressMaxAgeMinutes} minutes.");
        return errors;
    }

    /// <summary>Values read from the database are never trusted to be in range.</summary>
    public ExchangePayStoreSettings Normalize()
    {
        if (!Enum.IsDefined(Mode))
            Mode = MatchMode.ReservedAddress;
        if (!Enum.IsDefined(LockScope))
            LockScope = LockScope.Asset;
        if (!Enum.IsDefined(SlotOrder))
            SlotOrder = SlotOrder.Priority;
        ReleaseGraceMinutes = Math.Clamp(ReleaseGraceMinutes, 0, MaxGraceMinutes);
        PaidCooldownMinutes = Math.Clamp(PaidCooldownMinutes, 0, MaxCooldownMinutes);
        MaxReservationsPerInvoice = Math.Clamp(MaxReservationsPerInvoice, 1, MaxReservationsLimit);
        MaxAmountSlots = Math.Clamp(MaxAmountSlots, 1, MaxSlotLimit);
        PollSeconds = Math.Clamp(PollSeconds, MinPollSeconds, MaxPollSeconds);
        PushedPollSeconds = Math.Clamp(PushedPollSeconds, MinPushedPollSeconds, MaxPushedPollSeconds);
        LatePollSeconds = Math.Clamp(LatePollSeconds, MinLatePollSeconds, MaxLatePollSeconds);
        CatalogueMaxAgeMinutes = Math.Clamp(CatalogueMaxAgeMinutes, MinCatalogueMaxAgeMinutes, MaxCatalogueMaxAgeMinutes);
        AddressMaxAgeMinutes = Math.Clamp(AddressMaxAgeMinutes, 0, MaxAddressMaxAgeMinutes);
        Settlement = (Settlement ?? new SettlementSettings()).Normalize();
        Names = (Names ?? new NameSettings()).Normalize();
        Overrides = (Overrides ?? new SettingOverrides()).Normalize();
        return this;
    }

    public static ExchangePayStoreSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ExchangePayStoreSettings();
        try
        {
            return (JsonConvert.DeserializeObject<ExchangePayStoreSettings>(json) ?? new ExchangePayStoreSettings()).Normalize();
        }
        catch (JsonException)
        {
            // A damaged row must not take the store's checkout down: fall back to the safe defaults.
            return new ExchangePayStoreSettings();
        }
    }

    public string ToJson() => JsonConvert.SerializeObject(this, Formatting.None);

    /// <summary>
    /// A copy that shares nothing with these settings: whoever has it may change it. It is made member by
    /// member and not through the settings' text, because a read hands one out for every invoice and for
    /// every step of a checkout. Nothing is brought into range on the way: what was read from the database
    /// already is (<see cref="Parse"/>). A copy of the settings as they hold for one account holds for
    /// that account too.
    /// </summary>
    public ExchangePayStoreSettings Copy()
    {
        var copy = (ExchangePayStoreSettings)MemberwiseClone();
        copy.Settlement = Settlement.Copy();
        copy.Names = Names.Copy();
        copy.Overrides = Overrides.Copy();
        copy.AdditionalData = UnknownSettings.Copy(AdditionalData);
        if (Sources is not null)
            copy.Sources = new Dictionary<string, SettingLayer>(Sources, StringComparer.Ordinal);
        return copy;
    }

    /// <summary>
    /// These settings as a read from the database would give them: written as text and read back, so every
    /// value is in range and in its one spelling. For what is about to be written; a reader takes
    /// <see cref="Copy"/>. The result is always the store's: what makes settings hold for one account is
    /// not part of the text.
    /// </summary>
    public ExchangePayStoreSettings AsStored() => Parse(ToJson());
}
