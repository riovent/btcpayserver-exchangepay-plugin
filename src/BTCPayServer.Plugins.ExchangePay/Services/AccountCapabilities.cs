using System.Text.Json;
using System.Text.Json.Serialization;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What the exchange lets one account and its key do, as last read: whether the account's site sells and
/// withdraws at all, and what the key itself may do. Both depend on the account's region and key, so they
/// cannot be read from the exchange's descriptor. They are stored with the account because some questions
/// have to be answered where no call to an exchange is allowed.
/// </summary>
public sealed record AccountCapabilities
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public bool SupportsTrading { get; init; }
    public bool SupportsWithdrawal { get; init; }
    public bool HasSeparateTradingWallet { get; init; }
    /// <summary>What the exchange reported about the key in the same read. A right it did not report stays unknown.</summary>
    public required KeyPermissionReport KeyReport { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// What is stored, or null when nothing is stored or it cannot be read. Null means that nothing is
    /// known, and that is never taken for "allowed".
    /// </summary>
    public static AccountCapabilities? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var stored = JsonSerializer.Deserialize<AccountCapabilities>(json, Json);
            return stored?.KeyReport is null ? null : stored;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
