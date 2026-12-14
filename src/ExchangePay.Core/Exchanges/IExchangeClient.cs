namespace ExchangePay.Core.Exchanges;

/// <summary>
/// One exchange account, seen through its API key. Implementations are stateless besides the HTTP
/// client they were given, never retry on their own and never log secrets.
/// </summary>
public interface IExchangeClient
{
    ExchangeKind Exchange { get; }

    /// <summary>Who the key belongs to and what it may do.</summary>
    Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Every (asset, network) pair the account can be paid on, with limits and withdrawal fees.
    /// Pairs the exchange lists but has switched off are returned with <see cref="AssetNetwork.DepositEnabled"/> false.
    /// </summary>
    Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The account's deposit address for an asset on a network. Creates the address when the exchange
    /// only hands one out on request. Throws <see cref="ExchangeApiException"/> when the pair is not available.
    /// </summary>
    /// <param name="asset">Canonical asset code.</param>
    /// <param name="chain">The exchange's own network code, as in <see cref="AssetNetwork.Chain"/>.</param>
    Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every deposit recorded in the window, blockchain deposits and internal transfers alike, each with
    /// its current status. Records come back in no particular order and without duplicates.
    /// </summary>
    Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default);

    /// <summary>True when <see cref="GetBalancesAsync"/> and <see cref="WithdrawAsync"/> are implemented.</summary>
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

    /// <summary>True when the spot trading members below are implemented.</summary>
    bool SupportsTrading { get; }

    /// <summary>
    /// True when spot orders trade from another wallet than the one deposits are credited to. Funds then have
    /// to be moved with <see cref="TransferAsync"/> before a sale and back after it.
    /// </summary>
    bool HasSeparateTradingWallet { get; }

    /// <summary>
    /// The spot market that sells <paramref name="baseAsset"/> for <paramref name="quoteAsset"/>, with its limits.
    /// Null when the exchange has no such market or this account may not trade it.
    /// </summary>
    Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default);

    /// <summary>Balances that can be sold right now. The same as <see cref="GetBalancesAsync"/> without a separate trading wallet.</summary>
    Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves an asset between the funding and the trading wallet of the account. Errors follow the rule of
    /// <see cref="WithdrawAsync"/>: only a refusal proves that nothing moved.
    /// </summary>
    Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where a wallet transfer stands. Returns <see cref="WalletTransferState.Unknown"/> when the exchange can't
    /// tell, and null only when its answer proves that no such transfer exists.
    /// </summary>
    Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sells an exact amount of the base asset at the market price. Needs a key that may trade. Errors follow
    /// the rule of <see cref="WithdrawAsync"/>: only a refusal proves that nothing was sold.
    /// </summary>
    Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where an order stands, looked up by the exchange's id when given, otherwise by the client id.
    /// Null only when the exchange's answer proves that it knows no such order, under the same rule as
    /// <see cref="GetWithdrawalAsync"/>; when the adapter cannot tell it throws an
    /// <see cref="ExchangeApiException"/> with <see cref="ExchangeApiException.OutcomeUnknown"/> set.
    /// </summary>
    Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default);
}

/// <summary>Limits every lookup by client id works within.</summary>
public static class ExchangeLookup
{
    /// <summary>
    /// How far back an adapter searches when it looks a request up by its client id. A caller asks within
    /// this time of sending the request; after it, an unanswered request stays "outcome unknown" and a human decides.
    /// </summary>
    public static readonly TimeSpan ClientIdWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// How long after sending a request a lookup by its client id that finds nothing proves nothing. A
    /// request whose answer was lost can still reach the exchange and be taken: for as long as the caller
    /// may take to send it, plus the time the exchange accepts a signed request for, which is up to two
    /// minutes (Coinbase). A caller takes a null as "no such request" only from a lookup it sent at least
    /// this long after the request. Before that the null may be true now and wrong a moment later.
    /// </summary>
    public static readonly TimeSpan AbsenceWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The raw status of an answer to a lookup by the exchange's own id that the exchange's list does not
    /// show. The exchange gave the id out itself, so such an answer is never null ("no such request"): a
    /// withdrawal comes back as <see cref="WithdrawalState.Unknown"/> and an order as
    /// <see cref="SpotOrderState.Pending"/>, each with this raw status. A caller that follows a withdrawal the
    /// exchange had taken reads it as "not listed now", which is not "listed in a state nobody can read".
    /// </summary>
    public const string NotListed = "not listed";
}
