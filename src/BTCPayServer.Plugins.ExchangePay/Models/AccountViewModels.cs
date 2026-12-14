using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>What the form of an exchange shows beyond the fields every exchange has.</summary>
public static class ExchangeFormRules
{
    /// <summary>
    /// Exchanges whose form asks for the country of the account holder. None does today. Kraken uses the
    /// country only to tell which markets an account may trade on, and no account can sell yet, so the
    /// field would change nothing a merchant can see. The account service stores a country and passes it
    /// to the exchange as before; Kraken's form asks for it again together with the first page that lets
    /// an account sell.
    /// </summary>
    public static bool WantsCountry(ExchangeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return false;
    }
}

public sealed class AccountsViewModel
{
    public required string StoreId { get; init; }
    public IReadOnlyList<AccountRowViewModel> Accounts { get; init; } = [];
}

public sealed class AccountRowViewModel
{
    public required string Id { get; init; }
    public required string ExchangeName { get; init; }
    public required string Label { get; init; }
    public bool Enabled { get; init; }
    /// <summary>The first characters of the API key and stars.</summary>
    public string? KeyHint { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>The exchange refused the key; the account is not read until it is saved again.</summary>
    public bool KeyRejected { get; init; }
    public int AssetCount { get; init; }
    public DateTimeOffset? CatalogueAt { get; init; }

    public static AccountRowViewModel From(AccountView account) => new()
    {
        Id = account.Id,
        ExchangeName = account.ExchangeName,
        Label = account.Label,
        Enabled = account.Enabled,
        KeyHint = account.ApiKeyHint,
        LastReadAt = account.LastReadAt,
        LastError = account.LastError,
        LastErrorAt = account.LastErrorAt,
        KeyRejected = account.AuthFailedAt is not null,
        AssetCount = account.Catalogue.Where(n => n.DepositEnabled).Select(n => n.Asset).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        CatalogueAt = account.CatalogueAt
    };
}

public sealed class ExchangeChoiceViewModel
{
    public required string StoreId { get; init; }
    public IReadOnlyList<ExchangeOption> Exchanges { get; init; } = [];
}

public sealed record ExchangeOption(string Id, string Name);

/// <summary>
/// What the browser sends for an account. It is only ever read: nothing of it is handed to a view, so a
/// typed key can't travel back.
/// </summary>
public sealed class AccountFormInput
{
    public string? Id { get; set; }
    public string? Exchange { get; set; }
    public string? Region { get; set; }
    public string? Label { get; set; }
    public bool Enabled { get; set; }
    public string? Country { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public string? Passphrase { get; set; }
    public string? WebhookSecret { get; set; }
    public bool RemoveWebhookSecret { get; set; }

    public static readonly string[] SecretFields = [nameof(ApiKey), nameof(ApiSecret), nameof(Passphrase), nameof(WebhookSecret)];

    public bool HasTypedKey => !string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(ApiSecret);

    // Never print what was typed into the form.
    public override string ToString() => $"AccountFormInput {{ Exchange = {Exchange}, Label = {Label} }}";
}

/// <summary>The add and edit form of an account. It has no member that could hold a key, secret or token.</summary>
public sealed class AccountFormViewModel
{
    public required string StoreId { get; init; }
    public string? Id { get; init; }
    public bool IsNew => Id is null;
    public required string Exchange { get; init; }
    public required string ExchangeName { get; init; }

    public IReadOnlyList<ExchangeOption> Regions { get; init; } = [];
    public string? Region { get; init; }
    public string? Label { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Country { get; init; }

    public bool NeedsPassphrase { get; init; }
    public bool WantsCountry { get; init; }
    public bool HasWebhook { get; init; }
    public IReadOnlyList<string> KeyHints { get; init; } = [];
    public IReadOnlyList<string> WebhookHints { get; init; } = [];

    /// <summary>The first characters of the saved API key and stars; null while nothing is saved.</summary>
    public string? SavedKeyHint { get; init; }
    public bool HasSavedKey { get; init; }
    public bool HasSavedPassphrase { get; init; }
    public bool HasSavedWebhookSecret { get; init; }
    public bool KeyRejected { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public DateTimeOffset? CatalogueAt { get; init; }
    public int AssetCount { get; init; }

    public KeyTestViewModel? KeyTest { get; set; }
    /// <summary>The webhook address with its last part left out, to show where the exchange has to call.</summary>
    public string? WebhookAddressWithoutToken { get; init; }
    public WebhookAddressViewModel? NewWebhookAddress { get; set; }
}

/// <summary>A webhook address that was made a moment ago. It is shown once and not kept by the page.</summary>
public sealed record WebhookAddressViewModel(string Address);

/// <summary>What testing a key found, in the words shown to the merchant.</summary>
public sealed class KeyTestViewModel
{
    public bool Ok { get; init; }
    /// <summary>True when the key saved with the account was tested, false when the typed one was.</summary>
    public bool TestedSavedKey { get; init; }
    /// <summary>No key was typed and none is saved, so the exchange was not asked anything.</summary>
    public bool NothingToTest { get; init; }
    public string? AccountUid { get; init; }
    public bool HasReport { get; init; }
    public bool? CanRead { get; init; }
    public bool? CanTrade { get; init; }
    public bool? CanWithdraw { get; init; }
    public bool? IpRestricted { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>The key may trade or withdraw, which receiving payments never needs.</summary>
    public bool MoreRightsThanNeeded => CanTrade == true || CanWithdraw == true;

    public static KeyTestViewModel From(KeyTestResult result, bool testedSavedKey, bool nothingToTest = false) => new()
    {
        Ok = result.Ok,
        TestedSavedKey = testedSavedKey,
        NothingToTest = nothingToTest,
        AccountUid = result.AccountUid,
        HasReport = result.Permissions is not null,
        CanRead = result.Permissions?.CanRead,
        CanTrade = result.Permissions?.CanTrade,
        CanWithdraw = result.Permissions?.CanWithdraw,
        IpRestricted = result.Permissions?.IpRestricted,
        Errors = result.Errors,
        Warnings = result.Warnings
    };
}
