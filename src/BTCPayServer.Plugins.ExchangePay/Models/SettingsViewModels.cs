using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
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

    public static StoreSettingsInput From(ExchangePayStoreSettings settings) => new()
    {
        Mode = settings.Mode.ToString(),
        LockScope = settings.LockScope.ToString(),
        SlotOrder = settings.SlotOrder.ToString(),
        ReleaseGraceMinutes = Text(settings.ReleaseGraceMinutes),
        PaidCooldownMinutes = Text(settings.PaidCooldownMinutes),
        MaxReservationsPerInvoice = Text(settings.MaxReservationsPerInvoice),
        MaxAmountSlots = Text(settings.MaxAmountSlots),
        PollSeconds = Text(settings.PollSeconds)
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

    public int MaxGraceMinutes => ExchangePayStoreSettings.MaxGraceMinutes;
    public int MaxCooldownMinutes => ExchangePayStoreSettings.MaxCooldownMinutes;
    public int MaxReservationsLimit => ExchangePayStoreSettings.MaxReservationsLimit;
    public int MaxSlotLimit => ExchangePayStoreSettings.MaxSlotLimit;
    public int MinPollSeconds => ExchangePayStoreSettings.MinPollSeconds;
    public int MaxPollSeconds => ExchangePayStoreSettings.MaxPollSeconds;
}
