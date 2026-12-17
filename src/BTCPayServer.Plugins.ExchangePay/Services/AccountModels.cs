using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Security;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What the merchant enters to connect an exchange account.</summary>
public sealed record AccountInput
{
    public required string Exchange { get; init; }
    public string? Region { get; init; }
    /// <summary>Country of the account holder as a two-letter code, for exchanges that ask for it.</summary>
    public string? Country { get; init; }
    public string? Label { get; init; }
    public AccountRole Role { get; init; } = AccountRole.Receive;
    public bool Enabled { get; init; } = true;
    public required string ApiKey { get; init; }
    public required string ApiSecret { get; init; }
    public string? Passphrase { get; init; }
    /// <summary>The secret set for webhooks at the exchange, when the exchange has webhooks.</summary>
    public string? WebhookSecret { get; init; }

    // Never print what was typed into the form.
    public override string ToString() => $"AccountInput {{ Exchange = {Exchange}, Label = {Label} }}";
}

/// <summary>A change to a connected account. Null leaves a value as it is.</summary>
public sealed record AccountUpdate
{
    public string? Label { get; init; }
    public bool? Enabled { get; init; }
    public AccountRole? Role { get; init; }
    public string? Region { get; init; }
    /// <summary>Null keeps the saved country, an empty text removes it.</summary>
    public string? Country { get; init; }
    /// <summary>A new key replaces key, secret and passphrase together. Null keeps the saved key.</summary>
    public string? ApiKey { get; init; }
    public string? ApiSecret { get; init; }
    public string? Passphrase { get; init; }
    public string? WebhookSecret { get; init; }
    public bool ClearWebhookSecret { get; init; }
    /// <summary>
    /// Whether the account may sell. Null keeps what is saved. Switching it on tests the saved key (or the
    /// new one) for selling; a key that fails the check saves nothing.
    /// </summary>
    public bool? MayTrade { get; init; }
    /// <summary>The asset this account sells for. Null keeps what is saved; an empty text means the store's choice.</summary>
    public string? SettlementTarget { get; init; }
    /// <summary>
    /// Whether the account may withdraw (send what it holds to the main account). Null keeps what is saved.
    /// Switching it on tests the saved key (or the new one) for withdrawing; a key that fails saves nothing.
    /// </summary>
    public bool? MayWithdraw { get; init; }
    /// <summary>
    /// The networks transfers from this account may use, in the order of preference. Null keeps what is
    /// saved; an empty list means any network both sides have.
    /// </summary>
    public IReadOnlyList<string>? ForwardNetworks { get; init; }
    /// <summary>
    /// Whether the account may pay BTCPay payouts. Null keeps what is saved. It needs "may withdraw";
    /// switching it on tests the saved key (or the new one) for withdrawing, and a key that fails saves
    /// nothing. An account that may no longer withdraw pays no payouts either.
    /// </summary>
    public bool? PayPayouts { get; init; }
    /// <summary>
    /// Whether payers may pay with the exchange's gift cards, redeemed into this account. Null keeps what
    /// is saved. Only a receiving account at an exchange that redeems through its API can take them.
    /// </summary>
    public bool? TakeGiftCards { get; init; }

    public override string ToString() => $"AccountUpdate {{ Label = {Label} }}";
}

/// <summary>An account as pages may show it: no secret, and the API key only as a masked hint.</summary>
public sealed record AccountView
{
    public required string Id { get; init; }
    public required string StoreId { get; init; }
    public required string Exchange { get; init; }
    public required string ExchangeName { get; init; }
    public string? Region { get; init; }
    public string? Country { get; init; }
    public required string Label { get; init; }
    public AccountRole Role { get; init; }
    public bool Enabled { get; init; }
    public int Priority { get; init; }
    public string? AccountUid { get; init; }
    public required string AccountKey { get; init; }
    /// <summary>The first characters of the API key followed by stars, or null when the key can't be read any more.</summary>
    public string? ApiKeyHint { get; init; }
    public bool HasPassphrase { get; init; }
    public bool HasWebhook { get; init; }
    public bool HasWebhookSecret { get; init; }
    public IReadOnlyList<AssetNetwork> Catalogue { get; init; } = [];
    public DateTimeOffset? CatalogueAt { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>Set when the exchange rejected the key; the account is not read until it is saved again.</summary>
    public DateTimeOffset? AuthFailedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>The merchant allowed this account to sell.</summary>
    public bool MayTrade { get; init; }
    /// <summary>The asset this account sells for; null means the store's choice.</summary>
    public string? SettlementTarget { get; init; }
    /// <summary>The merchant allowed this account to withdraw.</summary>
    public bool MayWithdraw { get; init; }
    /// <summary>The merchant allowed this account to pay BTCPay payouts.</summary>
    public bool PayPayouts { get; init; }
    /// <summary>The merchant lets payers pay with the exchange's gift cards, redeemed into this account.</summary>
    public bool TakeGiftCards { get; init; }
    /// <summary>The networks transfers from this account may use, in the order of preference; empty means any.</summary>
    public IReadOnlyList<string> ForwardNetworks { get; init; } = [];
    /// <summary>What the exchange lets this account and key do, as last read; null while nothing was read.</summary>
    public AccountCapabilities? Capabilities { get; init; }
    public DateTimeOffset? CapabilitiesAt { get; init; }
    /// <summary>What the stored key report says about the key for the account's use, as the key policy words it.</summary>
    public KeyCheckResult KeyCheck { get; init; } = new([], []);

    /// <summary>Payers can be sent to this account: it is enabled, receives, and its key was not refused.</summary>
    public bool CanReceive => Enabled && Role == AccountRole.Receive && AuthFailedAt is null;
}

public sealed record AccountResult(AccountView? Account, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool Ok => Account is not null && Errors.Count == 0;

    public static AccountResult Failed(params string[] errors) => new(null, errors, []);
}

/// <summary>What testing an API key found.</summary>
public sealed record KeyTestResult(
    bool Ok,
    string? AccountUid,
    string? AccountKey,
    KeyPermissionReport? Permissions,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public static KeyTestResult Failed(params string[] errors) => new(false, null, null, null, errors, []);
}
