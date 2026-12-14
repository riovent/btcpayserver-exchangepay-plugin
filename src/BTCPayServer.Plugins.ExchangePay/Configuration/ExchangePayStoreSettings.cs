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

    /// <summary>How many claims one invoice may take, over all assets.</summary>
    public int MaxReservationsPerInvoice { get; set; } = 3;

    /// <summary>Exact-amount mode: amounts kept apart per account and asset.</summary>
    public int MaxAmountSlots { get; set; } = 50;

    /// <summary>Seconds between two reads of the deposit history while an invoice waits.</summary>
    public int PollSeconds { get; set; } = 15;

    /// <summary>
    /// Selling and forwarding what the store received. Not part of <see cref="Validate"/>: no page shows it
    /// yet, and the store's settings page keeps it as it is stored (<c>StoreSettingsService.SaveAsync</c>).
    /// </summary>
    public SettlementSettings Settlement { get; set; } = new();

    /// <summary>Settings written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    [JsonIgnore]
    public TimeSpan ReleaseGrace => TimeSpan.FromMinutes(ReleaseGraceMinutes);
    [JsonIgnore]
    public TimeSpan PaidCooldown => TimeSpan.FromMinutes(PaidCooldownMinutes);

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
        Settlement = (Settlement ?? new SettlementSettings()).Normalize();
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

    public ExchangePayStoreSettings Clone() => Parse(ToJson());
}
