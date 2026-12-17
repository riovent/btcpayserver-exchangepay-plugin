namespace ExchangePay.Core.Exchanges;

/// <summary>
/// The deposits of one exchange account. All that reading an account's history needs of its client.
/// </summary>
public interface IDepositSource
{
    /// <summary>
    /// Every deposit recorded in the window, blockchain deposits and internal transfers alike, each with
    /// its current status. Records come back in no particular order and without duplicates.
    /// </summary>
    Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default);
}
