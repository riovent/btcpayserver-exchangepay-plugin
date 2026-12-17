namespace ExchangePay.Core.Exchanges;

/// <summary>
/// Taking in a prepaid code of the exchange: a gift card, a voucher. Whoever holds the code can redeem it,
/// once, into an account of the exchange, and the exchange credits that account with what the code holds.
/// Only a few exchanges redeem through their API; <see cref="ExchangeDescriptor.GiftCards"/> says which
/// and what each of them can tell. The others throw <see cref="NotSupportedException"/>.
/// </summary>
public interface IGiftCards
{
    /// <summary>
    /// What a card holds, read by its number. The number is not the code that redeems: a read by it takes
    /// nothing from the card. Throws <see cref="NotSupportedException"/> where the exchange has no such read
    /// (<see cref="GiftCardSupport.NumberLabel"/> is null).
    /// </summary>
    Task<GiftCardCheck> CheckGiftCardAsync(string number, CancellationToken cancellationToken = default);

    /// <summary>
    /// Redeems a code into the account of the key and says what was credited. Errors follow the rule of
    /// <see cref="IWithdrawals.WithdrawAsync"/>: an <see cref="ExchangeApiException"/> whose
    /// <see cref="ExchangeApiException.OutcomeUnknown"/> is false proves that the code was not redeemed by
    /// this request, and <see cref="ReadGiftCardRefusal"/> says why. Any other exception leaves open
    /// whether the account was credited: the caller looks the code up and never sends it again by itself.
    /// No text of an error repeats the code or its passphrase.
    /// </summary>
    Task<GiftCardRedemption> RedeemGiftCardAsync(GiftCardRedemptionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// What the account's own list of redeemed codes says about a code: the redemption, or null when the
    /// list proves that this account has not redeemed it. <paramref name="since"/> is a moment before the
    /// code was first sent; the list is read back to shortly before it and no further. A list that cannot
    /// tell throws an <see cref="ExchangeApiException"/> with an open outcome. Throws
    /// <see cref="NotSupportedException"/> where the exchange lists no redemptions
    /// (<see cref="GiftCardSupport.ListsRedemptions"/> is false).
    /// </summary>
    Task<GiftCardRedemption?> GetGiftCardRedemptionAsync(string code, DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>
    /// Why the exchange turned a redemption or a read by number down, as far as its answer tells. Asked
    /// only about a refusal; the exchange's codes and words stay inside the adapter that knows them.
    /// </summary>
    GiftCardRefusal ReadGiftCardRefusal(ExchangeApiException refusal);
}
