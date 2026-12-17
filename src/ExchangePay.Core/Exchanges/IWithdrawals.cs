namespace ExchangePay.Core.Exchanges;

/// <summary>
/// Sending funds out of one exchange account: what can be sent, the request, and where a request stands.
/// All that paying a payout needs of the account's client.
/// </summary>
public interface IWithdrawals
{
    /// <summary>True when the members below are implemented.</summary>
    bool SupportsWithdrawal { get; }

    /// <summary>Balances that can be withdrawn right now.</summary>
    /// <param name="assets">Canonical asset codes to return, or null for every asset with a balance.</param>
    Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the exchange to send funds to an address. Needs a key that may withdraw.
    /// An <see cref="ExchangeApiException"/> with <see cref="ExchangeApiException.OutcomeUnknown"/> false means the
    /// exchange refused and nothing was sent. Any other exception leaves the outcome open: the caller looks the
    /// withdrawal up with <see cref="GetWithdrawalAsync"/> and never sends it again by itself.
    /// </summary>
    Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where a withdrawal stands. Looks it up by the exchange's id when given, otherwise by the client id of
    /// the request. Returns null only when the exchange's answer proves that it knows no such withdrawal: it
    /// was asked for exactly this id or client id and said so, or its history since
    /// <see cref="ExchangeLookup.ClientIdWindow"/> ago was read to the end and does not hold it. When the adapter
    /// cannot tell (a page limit was hit, the history can't be searched by client id...) it throws an
    /// <see cref="ExchangeApiException"/> with <see cref="ExchangeApiException.OutcomeUnknown"/> set.
    /// A withdrawal that was asked for by the exchange's id and that its list does not show comes back as
    /// <see cref="WithdrawalState.Unknown"/> with the raw status <see cref="ExchangeLookup.NotListed"/>, not as
    /// null: the id says that the exchange took it.
    /// Throws <see cref="NotSupportedException"/> when the exchange offers no lookup.
    /// </summary>
    /// <param name="asset">Canonical asset code of the withdrawal.</param>
    Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default);
}
