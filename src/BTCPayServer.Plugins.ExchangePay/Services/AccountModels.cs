using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;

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
