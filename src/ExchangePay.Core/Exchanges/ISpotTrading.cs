namespace ExchangePay.Core.Exchanges;

/// <summary>
/// Selling an asset on the spot market of one exchange account: the market with its limits, what can be
/// sold, the order, and where an order stands.
/// </summary>
public interface ISpotTrading
{
    /// <summary>True when the members below are implemented.</summary>
    bool SupportsTrading { get; }

    /// <summary>
    /// True when spot orders trade from another wallet than the one deposits are credited to. Funds then have
    /// to be moved with <see cref="IWalletTransfers.TransferAsync"/> before a sale and back after it.
    /// </summary>
    bool HasSeparateTradingWallet { get; }

    /// <summary>
    /// The spot market that sells <paramref name="baseAsset"/> for <paramref name="quoteAsset"/>, with its limits.
    /// Null when the exchange has no such market or this account may not trade it.
    /// </summary>
    Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default);

    /// <summary>Balances that can be sold right now. The same as <see cref="IWithdrawals.GetBalancesAsync"/> without a separate trading wallet.</summary>
    Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sells an exact amount of the base asset at the market price. Needs a key that may trade. Errors follow
    /// the rule of <see cref="IWithdrawals.WithdrawAsync"/>: only a refusal proves that nothing was sold.
    /// </summary>
    Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where an order stands, looked up by the exchange's id when given, otherwise by the client id.
    /// Null only when the exchange's answer proves that it knows no such order, under the same rule as
    /// <see cref="IWithdrawals.GetWithdrawalAsync"/>; when the adapter cannot tell it throws an
    /// <see cref="ExchangeApiException"/> with <see cref="ExchangeApiException.OutcomeUnknown"/> set.
    /// </summary>
    Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default);
}
