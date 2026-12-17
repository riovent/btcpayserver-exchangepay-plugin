namespace ExchangePay.Core.Exchanges;

/// <summary>
/// Moving an asset between the wallets of one exchange account, where the exchange trades from another
/// wallet than the one deposits are credited to.
/// </summary>
public interface IWalletTransfers
{
    /// <summary>
    /// Moves an asset between the funding and the trading wallet of the account. Errors follow the rule of
    /// <see cref="IWithdrawals.WithdrawAsync"/>: only a refusal proves that nothing moved.
    /// </summary>
    Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where a wallet transfer stands. Returns <see cref="WalletTransferState.Unknown"/> when the exchange can't
    /// tell, and null only when its answer proves that no such transfer exists.
    /// </summary>
    Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default);
}
