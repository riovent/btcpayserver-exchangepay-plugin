using System.Globalization;

namespace ExchangePay.Core.Reservations;

/// <summary>How a store tells its customers' payments apart.</summary>
public enum MatchMode
{
    /// <summary>
    /// Every open invoice asks for an amount no other open invoice of the same account asks for, and a
    /// deposit belongs to the invoice whose amount it carries. One exchange account serves many invoices.
    /// </summary>
    ExactAmount = 1,

    /// <summary>
    /// The account's address is set aside for one invoice until the invoice ends. Whatever arrives in that
    /// time belongs to the invoice, so partial payments count. One invoice per account at a time.
    /// </summary>
    ReservedAddress = 2
}

/// <summary>How much of an exchange account one invoice holds.</summary>
public enum LockScope
{
    /// <summary>The asset on every network of the account. Works on every exchange.</summary>
    Asset = 0,

    /// <summary>
    /// The asset on one network. Only honoured for exchanges that name the network of every deposit;
    /// for the others the lock silently stays on the asset.
    /// </summary>
    Network = 1
}

/// <summary>
/// The set of deposits a reservation takes: one account, one asset, one network or all of them,
/// one amount or all of them. Two reservations can live side by side exactly when their claims do not overlap.
/// </summary>
public sealed record Claim
{
    /// <summary>Exchange id and the exchange's account id. The same for every store that connects the account.</summary>
    public required string AccountKey { get; init; }
    public required string Asset { get; init; }
    /// <summary>Canonical network id, or null for every network.</summary>
    public string? NetworkId { get; init; }
    /// <summary>The exact amount, or null for every amount.</summary>
    public decimal? Amount { get; init; }

    public static Claim Create(string accountKey, string asset, string networkId, MatchMode mode, LockScope scope, decimal? exactAmount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(networkId);
        if (mode == MatchMode.ExactAmount && exactAmount is not > 0)
            throw new ArgumentException("An exact-amount claim needs a positive amount.", nameof(exactAmount));
        return new Claim
        {
            AccountKey = accountKey,
            Asset = asset.ToUpperInvariant(),
            NetworkId = scope == LockScope.Network ? networkId : null,
            Amount = mode == MatchMode.ExactAmount ? exactAmount : null
        };
    }

    public bool SameBucket(Claim other) =>
        string.Equals(AccountKey, other.AccountKey, StringComparison.Ordinal) &&
        string.Equals(Asset, other.Asset, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when some deposit could belong to both claims.</summary>
    public bool Overlaps(Claim other) =>
        SameBucket(other) &&
        (NetworkId is null || other.NetworkId is null || string.Equals(NetworkId, other.NetworkId, StringComparison.Ordinal)) &&
        (Amount is null || other.Amount is null || Amount == other.Amount);

    /// <summary>Account and asset: reservations are serialised per bucket.</summary>
    public string BucketKey => $"{AccountKey}|{Asset}";

    /// <summary>Canonical text of the claim. Two active reservations must never share it.</summary>
    public string LockKey =>
        $"{AccountKey}|{Asset}|{NetworkId ?? "*"}|{(Amount is { } a ? Normalize(a) : "*")}";

    /// <summary>The amount without trailing zeros, so 1.50 and 1.5 give the same key.</summary>
    public static string Normalize(decimal amount) => (amount / 1.000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
}
