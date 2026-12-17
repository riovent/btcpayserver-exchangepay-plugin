using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Data;

/// <summary>Where the redemption of a gift card for an invoice stands.</summary>
public enum GiftCardRedemptionState
{
    /// <summary>The code is on its way to the exchange, and no answer has been written down yet.</summary>
    Sending,
    /// <summary>The exchange redeemed the code into the account.</summary>
    Redeemed,
    /// <summary>The exchange turned the entry down: nothing was redeemed by it.</summary>
    Refused,
    /// <summary>The request ended without an answer that says whether the code was redeemed. It is looked up.</summary>
    Unknown,
    /// <summary>Looking up could not tell either. A person decides.</summary>
    Undecided,
    /// <summary>A lookup, or a person, found that nothing was redeemed.</summary>
    NotRedeemed
}

/// <summary>
/// One entry of a gift card at the checkout of an invoice that reached the exchange: the read of the card
/// by its number that the exchange turned down, or the redemption of its code.
/// </summary>
/// <remarks>
/// The row is written before the code is sent and never deleted, so that a code whose answer was lost is
/// never sent a second time, by a payer who tries again or after a restart. The code itself is kept only
/// as long as the exchange's list has to be asked about it, and protected like an API secret.
/// </remarks>
public sealed class GiftCardRedemptionData
{
    public required string Id { get; set; }
    public required string StoreId { get; set; }
    /// <summary>The invoice the payer wanted to pay with the card.</summary>
    public required string InvoiceId { get; set; }
    public required string AccountId { get; set; }
    /// <summary>The exchange account the code is redeemed into, whichever store connected it.</summary>
    public required string AccountKey { get; set; }
    /// <summary>A digest of the code: the same code is known again without the code being kept.</summary>
    public required string CodeHash { get; set; }
    /// <summary>The last characters of the code, by which a person can tell one card from another.</summary>
    public required string CodeHint { get; set; }
    /// <summary>The number of the card, where the exchange reads a card by one. It redeems nothing.</summary>
    public string? Number { get; set; }
    /// <summary>
    /// The code, protected, while the exchange's list of redeemed codes may have to be asked about it.
    /// Null at an exchange without such a list, and from the moment the outcome is known.
    /// </summary>
    public string? ProtectedCode { get; set; }
    public GiftCardRedemptionState State { get; set; }
    /// <summary>Why the exchange turned the entry down. Null unless it did.</summary>
    public GiftCardRefusal? Refusal { get; set; }
    /// <summary>True when it was the read by number that the exchange turned down: the code was never sent.</summary>
    public bool AtCheck { get; set; }
    /// <summary>What the card holds, as far as it is known: from the read by number, or from the redemption.</summary>
    public string? Asset { get; set; }
    public decimal? Amount { get; set; }
    /// <summary>The exchange's own name for the redemption, when it gave one.</summary>
    public string? Reference { get; set; }
    /// <summary>The row in Deposits that stands for the money of a redeemed card.</summary>
    public string? DepositRowId { get; set; }
    /// <summary>What the exchange or the lookup said, for the merchant. Never shown to a payer.</summary>
    public string? Detail { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>When the code was sent. Null for an entry whose code never was.</summary>
    public DateTimeOffset? SentAt { get; set; }
    /// <summary>
    /// The database's time right before the code was sent. It is held against the times at which balances
    /// were read, which are the database's as well.
    /// </summary>
    public DateTimeOffset? SentAtByDatabase { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
    /// <summary>When the outcome is looked up next. Null unless it is being looked up.</summary>
    public DateTimeOffset? NextLookupAt { get; set; }
    /// <summary>After this time looking up is given up and a person decides.</summary>
    public DateTimeOffset? LookupUntil { get; set; }
    public int Lookups { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
