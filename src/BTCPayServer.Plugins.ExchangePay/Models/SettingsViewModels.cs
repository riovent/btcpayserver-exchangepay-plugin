using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>
/// What the settings form posts. Numbers arrive as text so that a typing mistake gets a sentence the merchant
/// can act on, not the framework's "the value is not valid".
/// </summary>
public sealed class StoreSettingsInput
{
    public string? Mode { get; set; }
    public string? LockScope { get; set; }
    public string? SlotOrder { get; set; }
    public string? ReleaseGraceMinutes { get; set; }
    public string? PaidCooldownMinutes { get; set; }
    public string? MaxReservationsPerInvoice { get; set; }
    public string? MaxAmountSlots { get; set; }
    public string? PollSeconds { get; set; }
    // The four below came later. A form that does not send one keeps what is stored for it.
    public string? PushedPollSeconds { get; set; }
    public string? LatePollSeconds { get; set; }
    public string? CatalogueMaxAgeMinutes { get; set; }
    public string? AddressMaxAgeMinutes { get; set; }

    public static StoreSettingsInput From(ExchangePayStoreSettings settings) => new()
    {
        Mode = settings.Mode.ToString(),
        LockScope = settings.LockScope.ToString(),
        SlotOrder = settings.SlotOrder.ToString(),
        ReleaseGraceMinutes = Text(settings.ReleaseGraceMinutes),
        PaidCooldownMinutes = Text(settings.PaidCooldownMinutes),
        MaxReservationsPerInvoice = Text(settings.MaxReservationsPerInvoice),
        MaxAmountSlots = Text(settings.MaxAmountSlots),
        PollSeconds = Text(settings.PollSeconds),
        PushedPollSeconds = Text(settings.PushedPollSeconds),
        LatePollSeconds = Text(settings.LatePollSeconds),
        CatalogueMaxAgeMinutes = Text(settings.CatalogueMaxAgeMinutes),
        AddressMaxAgeMinutes = Text(settings.AddressMaxAgeMinutes)
    };

    /// <summary>
    /// Writes the posted values into <paramref name="settings"/>. Whatever the form does not know stays as it is.
    /// </summary>
    /// <returns>What could not be read, one sentence per field. Ranges are checked by the settings themselves.</returns>
    public IReadOnlyList<string> ApplyTo(ExchangePayStoreSettings settings)
    {
        var errors = new List<string>();
        if (Choice<MatchMode>(Mode) is { } mode)
            settings.Mode = mode;
        else
            errors.Add("Choose how payments are told apart.");
        if (Choice<LockScope>(LockScope) is { } scope)
            settings.LockScope = scope;
        else
            errors.Add("Choose what one invoice holds.");
        if (Choice<SlotOrder>(SlotOrder) is { } order)
            settings.SlotOrder = order;
        else
            errors.Add("Choose which account a new invoice gets.");

        settings.ReleaseGraceMinutes = Number(ReleaseGraceMinutes, "the time an account is kept after an invoice expired", errors) ?? settings.ReleaseGraceMinutes;
        settings.PaidCooldownMinutes = Number(PaidCooldownMinutes, "the time an account is kept after an invoice was paid", errors) ?? settings.PaidCooldownMinutes;
        settings.MaxReservationsPerInvoice = Number(MaxReservationsPerInvoice, "the number of choices per invoice", errors) ?? settings.MaxReservationsPerInvoice;
        settings.MaxAmountSlots = Number(MaxAmountSlots, "the number of invoices per account", errors) ?? settings.MaxAmountSlots;
        settings.PollSeconds = Number(PollSeconds, "the time between two reads", errors) ?? settings.PollSeconds;
        if (PushedPollSeconds is not null)
            settings.PushedPollSeconds = Number(PushedPollSeconds, "the time between two reads while the exchange reports deposits by itself", errors) ?? settings.PushedPollSeconds;
        if (LatePollSeconds is not null)
            settings.LatePollSeconds = Number(LatePollSeconds, "the time between two reads for late payments", errors) ?? settings.LatePollSeconds;
        if (CatalogueMaxAgeMinutes is not null)
            settings.CatalogueMaxAgeMinutes = Number(CatalogueMaxAgeMinutes, "the time after which assets and networks are read again", errors) ?? settings.CatalogueMaxAgeMinutes;
        if (AddressMaxAgeMinutes is not null)
            settings.AddressMaxAgeMinutes = Number(AddressMaxAgeMinutes, "the time after which a deposit address is asked for again", errors) ?? settings.AddressMaxAgeMinutes;
        return errors;
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static T? Choice<T>(string? text) where T : struct, Enum =>
        // Names only: a number would pick a member by its position.
        !string.IsNullOrWhiteSpace(text) && !char.IsAsciiDigit(text.Trim()[0]) && text.Trim()[0] != '-' &&
        Enum.TryParse<T>(text.Trim(), false, out var value) && Enum.IsDefined(value)
            ? value
            : null;

    private static int? Number(string? text, string what, List<string> errors)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            return value;
        errors.Add($"Enter a whole number for {what}.");
        return null;
    }
}

/// <summary>The settings page.</summary>
public sealed class StoreSettingsViewModel
{
    public required string StoreId { get; init; }
    public required StoreSettingsInput Input { get; init; }
    /// <summary>The exchanges that say on which network every deposit arrived.</summary>
    public IReadOnlyList<string> NetworkLockExchanges { get; init; } = [];
    /// <summary>The store's receiving accounts at those exchanges, by label.</summary>
    public IReadOnlyList<string> NetworkLockAccounts { get; init; } = [];
    /// <summary>How many accounts take payments for the store right now.</summary>
    public int ReceivingAccounts { get; init; }
    /// <summary>Invoices that hold an account at this moment.</summary>
    public int WaitingInvoices { get; init; }
    public required SettlementSectionViewModel Settlement { get; init; }

    public int MaxGraceMinutes => ExchangePayStoreSettings.MaxGraceMinutes;
    public int MaxCooldownMinutes => ExchangePayStoreSettings.MaxCooldownMinutes;
    public int MaxReservationsLimit => ExchangePayStoreSettings.MaxReservationsLimit;
    public int MaxSlotLimit => ExchangePayStoreSettings.MaxSlotLimit;
    public int MinPollSeconds => ExchangePayStoreSettings.MinPollSeconds;
    public int MaxPollSeconds => ExchangePayStoreSettings.MaxPollSeconds;
    public int MinPushedPollSeconds => ExchangePayStoreSettings.MinPushedPollSeconds;
    public int MaxPushedPollSeconds => ExchangePayStoreSettings.MaxPushedPollSeconds;
    public int MinLatePollSeconds => ExchangePayStoreSettings.MinLatePollSeconds;
    public int MaxLatePollSeconds => ExchangePayStoreSettings.MaxLatePollSeconds;
    public int MinCatalogueMaxAgeMinutes => ExchangePayStoreSettings.MinCatalogueMaxAgeMinutes;
    public int MaxCatalogueMaxAgeMinutes => ExchangePayStoreSettings.MaxCatalogueMaxAgeMinutes;
    public int MaxAddressMaxAgeMinutes => ExchangePayStoreSettings.MaxAddressMaxAgeMinutes;

    /// <summary>How many exchanges have values of their own in this store.</summary>
    public int ExchangesWithOwnValues { get; init; }
    /// <summary>How many of the store's accounts have values of their own.</summary>
    public int AccountsWithOwnValues { get; init; }
}

/// <summary>
/// What the section "Settlement" of the settings page posts. The forwarding settings are not on the form
/// yet; a save keeps them as they are stored. Numbers arrive as text, as on the rest of the page.
/// </summary>
public sealed class SettlementSettingsInput
{
    public bool Enabled { get; set; }
    public bool Convert { get; set; }
    public string? TargetAsset { get; set; }
    public string? Trigger { get; set; }
    public string? IntervalMinutes { get; set; }
    public string? MinSaleValue { get; set; }
    public string? MaxSaleValue { get; set; }
    public string? MaxSaleValuePerDay { get; set; }
    public string? MaxPriceGapPercent { get; set; }
    /// <summary>The person answered "Start settling from now?" with yes.</summary>
    public bool StartConfirmed { get; set; }
    /// <summary>Set by the form when it showed the fields for sending to the main account; without it they stay as stored.</summary>
    public bool ForwardingShown { get; set; }
    public bool Forward { get; set; }
    public string? MainAccountId { get; set; }
    public string? ForwardMinAmount { get; set; }
    public string? ForwardMaxFeePercent { get; set; }
    /// <summary>"Ask me before each transfer".</summary>
    public bool ForwardApproval { get; set; }
    public bool ConfirmAddresses { get; set; }
    public bool ForwardUnconverted { get; set; }

    public static SettlementSettingsInput From(SettlementSettings settings) => new()
    {
        Enabled = settings.Enabled,
        Convert = settings.Convert,
        TargetAsset = settings.TargetAsset,
        Trigger = settings.Trigger.ToString(),
        IntervalMinutes = settings.IntervalMinutes.ToString(CultureInfo.InvariantCulture),
        MinSaleValue = Digits.Plain(settings.MinSaleValue),
        MaxSaleValue = Digits.Plain(settings.MaxSaleValue),
        MaxSaleValuePerDay = Digits.Plain(settings.MaxSaleValuePerDay),
        MaxPriceGapPercent = Digits.Plain(settings.MaxPriceGapPercent),
        ForwardingShown = true,
        Forward = settings.Forward,
        MainAccountId = settings.MainAccountId,
        ForwardMinAmount = Digits.Plain(settings.ForwardMinAmount),
        ForwardMaxFeePercent = Digits.Plain(settings.ForwardMaxFeePercent),
        ForwardApproval = settings.ForwardApproval == global::BTCPayServer.Plugins.ExchangePay.Configuration.ForwardApproval.Manual,
        ConfirmAddresses = settings.ConfirmsAddresses,
        ForwardUnconverted = settings.ForwardUnconverted
    };

    /// <summary>
    /// Writes the posted values into <paramref name="settings"/>; what the form does not show stays as it is.
    /// </summary>
    /// <returns>What could not be read, with the field it belongs to.</returns>
    public IReadOnlyList<(string Field, string Error)> ApplyTo(SettlementSettings settings)
    {
        var errors = new List<(string, string)>();
        settings.Enabled = Enabled;
        settings.Convert = Convert;
        settings.TargetAsset = TargetAsset?.Trim().ToUpperInvariant() ?? "";
        if (!string.IsNullOrWhiteSpace(Trigger) && !char.IsAsciiDigit(Trigger.Trim()[0]) &&
            Enum.TryParse<SettlementTrigger>(Trigger.Trim(), false, out var trigger) && Enum.IsDefined(trigger))
            settings.Trigger = trigger;
        else
            errors.Add((nameof(Trigger), "Choose when settlement starts."));
        if (int.TryParse(IntervalMinutes?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var interval))
            settings.IntervalMinutes = interval;
        else
            errors.Add((nameof(IntervalMinutes), "Enter a whole number of minutes for the interval."));
        settings.MinSaleValue = Amount(MinSaleValue, nameof(MinSaleValue), "the smallest sale", errors) ?? settings.MinSaleValue;
        settings.MaxSaleValue = Amount(MaxSaleValue, nameof(MaxSaleValue), "the largest sale", errors) ?? settings.MaxSaleValue;
        settings.MaxSaleValuePerDay = Amount(MaxSaleValuePerDay, nameof(MaxSaleValuePerDay), "the largest total in 24 hours", errors) ?? settings.MaxSaleValuePerDay;
        settings.MaxPriceGapPercent = Amount(MaxPriceGapPercent, nameof(MaxPriceGapPercent), "the largest price gap", errors) ?? settings.MaxPriceGapPercent;
        if (ForwardingShown)
        {
            settings.Forward = Forward;
            settings.MainAccountId = string.IsNullOrWhiteSpace(MainAccountId) ? null : MainAccountId.Trim();
            settings.ForwardMinAmount = Amount(ForwardMinAmount, nameof(ForwardMinAmount), "the smallest transfer", errors) ?? settings.ForwardMinAmount;
            settings.ForwardMaxFeePercent = Amount(ForwardMaxFeePercent, nameof(ForwardMaxFeePercent), "the largest fee share", errors) ?? settings.ForwardMaxFeePercent;
            settings.ForwardApproval = ForwardApproval
                ? global::BTCPayServer.Plugins.ExchangePay.Configuration.ForwardApproval.Manual
                : global::BTCPayServer.Plugins.ExchangePay.Configuration.ForwardApproval.Automatic;
            settings.ForwardAddressConfirmation = ConfirmAddresses ? AddressConfirmation.Manual : AddressConfirmation.Automatic;
            settings.ForwardUnconverted = ForwardUnconverted;
        }
        return errors;
    }

    /// <summary>The field a sentence of <see cref="SettlementSettings.Validate"/> or of the save speaks about.</summary>
    public static string FieldOf(string error)
    {
        bool Has(string words) => error.Contains(words, StringComparison.OrdinalIgnoreCase);
        if (Has("smallest transfer"))
            return nameof(ForwardMinAmount);
        if (Has("fee"))
            return nameof(ForwardMaxFeePercent);
        if (Has("approving transfers"))
            return nameof(ForwardApproval);
        if (Has("confirming the main account's addresses"))
            return nameof(ConfirmAddresses);
        if (Has("main account"))
            return nameof(MainAccountId);
        if (Has("interval"))
            return nameof(IntervalMinutes);
        if (Has("smallest sale"))
            return nameof(MinSaleValue);
        if (Has("a day"))
            return nameof(MaxSaleValuePerDay);
        if (Has("largest sale"))
            return nameof(MaxSaleValue);
        if (Has("price gap"))
            return nameof(MaxPriceGapPercent);
        if (Has("asset"))
            return nameof(TargetAsset);
        if (Has("starting settlement"))
            return nameof(Trigger);
        return nameof(Enabled);
    }

    private static decimal? Amount(string? text, string field, string what, List<(string, string)> errors)
    {
        if (decimal.TryParse(text?.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            return value;
        errors.Add((field, $"Enter a number for {what}, with a point for decimals."));
        return null;
    }
}

/// <summary>The section "Settlement" of the settings page.</summary>
public sealed class SettlementSectionViewModel
{
    public required SettlementSettingsInput Input { get; init; }
    /// <summary>Where the ledger started; null while settlement was never switched on.</summary>
    public DateTimeOffset? LedgerStartAt { get; init; }
    public IReadOnlyList<string> Targets { get; init; } = [];
    /// <summary>The person switched settlement on and has not answered the question yet.</summary>
    public bool AskToStart { get; init; }
    /// <summary>What is wrong, by field.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Errors { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    public IReadOnlyList<string> ErrorsOf(string field) => Errors.TryGetValue(field, out var list) ? list : [];

    /// <summary>The store's main accounts, to send to; filled where the page is built.</summary>
    public IReadOnlyList<MainAccountOption> MainAccounts { get; set; } = [];

    public int MinIntervalMinutes => SettlementSettings.MinIntervalMinutes;
    public int MaxIntervalMinutes => SettlementSettings.MaxIntervalMinutes;
}

/// <summary>A main account of the store, as the list "Send to" shows it.</summary>
public sealed record MainAccountOption(string Id, string Label, string ExchangeName, bool Enabled);
