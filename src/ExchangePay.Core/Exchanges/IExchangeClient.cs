namespace ExchangePay.Core.Exchanges;

/// <summary>
/// One exchange account, seen through its API key. Implementations are stateless besides the HTTP
/// client they were given, never retry on their own and never log secrets.
/// The account itself is described here: whose it is, what it can be paid on, and its addresses. What
/// is done with it stands in an interface of its own for each kind of use, and a caller that needs one
/// kind asks for that one: <see cref="IDepositSource"/>, <see cref="IWithdrawals"/>,
/// <see cref="ISpotTrading"/>, <see cref="IWalletTransfers"/> and <see cref="IGiftCards"/>.
/// </summary>
public interface IExchangeClient : IDepositSource, IWithdrawals, ISpotTrading, IWalletTransfers, IGiftCards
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
