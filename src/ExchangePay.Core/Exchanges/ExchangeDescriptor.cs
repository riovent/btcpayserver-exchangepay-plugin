using ExchangePay.Core.Push;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges;

/// <summary>An API host of an exchange. Exchanges run separate hosts for some countries.</summary>
public sealed record ExchangeRegion(string Id, string DisplayName, Uri RestBase, Uri? WebSocketBase = null);

/// <summary>How an exchange tells us about a new deposit without being asked.</summary>
public enum PushSupport
{
    /// <summary>Nothing: the deposit history has to be read on a timer.</summary>
    None,
    /// <summary>A balance change is pushed. It says that something arrived, the history says what.</summary>
    Hint,
    /// <summary>The deposit record itself is pushed.</summary>
    Record
}

/// <summary>Who pays the withdrawal fee, as the exchange books it against the amount of the request.</summary>
public enum WithdrawFeeMode
{
    /// <summary>
    /// Not known. A withdrawal whose amount has to arrive in full cannot be planned: the request would be
    /// wrong by the fee, one way or the other.
    /// </summary>
    Unknown,
    /// <summary>The fee comes on top: the amount of the request arrives, and the amount plus the fee leaves the account.</summary>
    OnTop,
    /// <summary>The fee comes out of the amount: the amount of the request leaves the account, and the amount minus the fee arrives.</summary>
    FromAmount
}

/// <summary>Static facts about an exchange and the way to build its clients.</summary>
public sealed record ExchangeDescriptor
{
    public required ExchangeKind Kind { get; init; }
    /// <summary>Lower-case id used in payment ids, URLs and the database. Never changes.</summary>
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>API hosts. The first one is the default.</summary>
    public required IReadOnlyList<ExchangeRegion> Regions { get; init; }
    /// <summary>True when the API needs a passphrase besides key and secret.</summary>
    public bool RequiresPassphrase { get; init; }
    /// <summary>
    /// True only when every deposit record carries its network, internal transfers included. Only then can
    /// two invoices share one account and asset on different networks.
    /// </summary>
    public bool NetworkKnownForEveryDeposit { get; init; }
    public PushSupport Push { get; init; }
    /// <summary>Shortest time between two reads of the deposit history of one account.</summary>
    public TimeSpan MinPollInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Who pays the withdrawal fee. It is one value for the whole exchange, so it is set only where it holds
    /// on every site of the exchange that has API withdrawals, and only together with an adapter that sends
    /// the request that way. Everywhere else it stays <see cref="WithdrawFeeMode.Unknown"/>: a guessed mode
    /// would make a withdrawal wrong by the fee.
    /// </summary>
    public WithdrawFeeMode WithdrawFeeMode { get; init; }
    /// <summary>Name of the id a customer of the same exchange can pay to without a blockchain transfer (UID, e-mail...).</summary>
    public string? InternalTransferIdLabel { get; init; }
    /// <summary>
    /// Short hints for the merchant about creating the API key for an account that receives payments,
    /// shown on the account page. They name nothing that only selling or sending funds out needs.
    /// </summary>
    public IReadOnlyList<string> KeyHints { get; init; } = [];
    /// <summary>
    /// What the key and the account need for selling what was received and for sending funds out. Kept
    /// apart from <see cref="KeyHints"/>: a page may show these only where an account can be given
    /// those uses.
    /// </summary>
    public IReadOnlyList<string> SettlementKeyHints { get; init; } = [];
    /// <summary>
    /// What the key and the account need for selling what was received, and nothing about sending funds
    /// out: shown where an account is allowed to sell. Empty for an exchange that does not sell through
    /// its API.
    /// </summary>
    public IReadOnlyList<string> SellingKeyHints { get; init; } = [];
    /// <summary>
    /// Set when the exchange describes deposit networks only one asset per call, so that a catalogue cannot
    /// cover every asset: the canonical codes a catalogue covers when the caller names none in
    /// <see cref="ExchangeConnectionOptions.Assets"/>. A caller that names assets gets exactly those, so it
    /// adds the ones of this list it still wants. Null when one catalogue read covers every asset.
    /// </summary>
    public IReadOnlyList<string>? CatalogueAssets { get; init; }
    /// <summary>
    /// True when one catalogue read covers every asset but leaves out how many decimals a withdrawal may
    /// carry, which the exchange tells one asset per call. The catalogue then carries
    /// <see cref="AssetNetwork.WithdrawPrecision"/> for the assets the caller names in
    /// <see cref="ExchangeConnectionOptions.Assets"/> and for no other. Naming assets does not narrow the
    /// catalogue of such an exchange.
    /// </summary>
    public bool WithdrawPrecisionByAsset { get; init; }
    /// <summary>Maps the exchange's network codes to canonical network ids.</summary>
    public required ChainMap Chains { get; init; }

    public required Func<HttpClient, ExchangeConnectionOptions, TimeProvider, IExchangeClient> CreateClient { get; init; }
    /// <summary>Builds the push client of an account. Null when <see cref="Push"/> is <see cref="PushSupport.None"/>.</summary>
    public Func<PushClientContext, IDepositPushClient>? CreatePushClient { get; init; }
    /// <summary>Public prices of the exchange, used to convert an invoice amount into the asset paid.</summary>
    public ITickerSource? Tickers { get; init; }
    /// <summary>Set when the exchange can call a web address of the merchant's server about new deposits.</summary>
    public IWebhookHandler? Webhook { get; init; }

    public ExchangeRegion ResolveRegion(string? regionId)
    {
        if (string.IsNullOrWhiteSpace(regionId))
            return Regions[0];
        return Regions.FirstOrDefault(r => string.Equals(r.Id, regionId.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException($"Unknown region '{regionId}' for {DisplayName}.", nameof(regionId));
    }

    public Uri ResolveRestBase(ExchangeConnectionOptions options)
    {
        if (options.BaseUri is { } custom)
        {
            if (custom.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("A custom exchange address must use https.", nameof(options));
            return custom;
        }
        return ResolveRegion(options.Region).RestBase;
    }

    public Uri? ResolveWebSocketBase(ExchangeConnectionOptions options)
    {
        if (options.WebSocketUri is { } custom)
        {
            if (custom.Scheme != Uri.UriSchemeWss)
                throw new ArgumentException("A custom WebSocket address must use wss.", nameof(options));
            return custom;
        }
        return ResolveRegion(options.Region).WebSocketBase;
    }
}

/// <summary>What a push client is built from.</summary>
public sealed record PushClientContext(
    ExchangeConnectionOptions Options,
    IWebSocketConnector Connector,
    HttpClient Http,
    TimeProvider Time);
