namespace ExchangePay.Core;

public enum ExchangeKind
{
    Binance,
    Okx,
    Bybit,
    KuCoin,
    Bitget,
    Gate,
    Kraken,
    Coinbase,
    CryptoCom,
    WhiteBit,
    Bitstamp
}

/// <summary>Where a deposit stands, in terms every exchange can be mapped to.</summary>
public enum DepositState
{
    /// <summary>The exchange has seen the deposit but has not credited it yet.</summary>
    Pending,
    /// <summary>Credited to the account but not final yet (for example still locked for withdrawal).</summary>
    Processing,
    /// <summary>Final: the amount belongs to the account.</summary>
    Settled,
    /// <summary>Rejected, reverted or refunded. The amount does not belong to the account.</summary>
    Failed,
    /// <summary>Held by the exchange until the account owner acts (travel-rule form, compliance review...).</summary>
    Held
}

/// <summary>One (asset, network) pair an exchange account can be paid on, with the exchange's limits.</summary>
public sealed record AssetNetwork
{
    /// <summary>Canonical asset code in upper case, for example USDT or BTC.</summary>
    public required string Asset { get; init; }
    /// <summary>The exchange's own code for the asset when it differs from <see cref="Asset"/> (Kraken's XBT...).</summary>
    public string? ExchangeAsset { get; init; }
    /// <summary>The exchange's own code for the network, exactly as its API expects it back.</summary>
    public required string Chain { get; init; }
    /// <summary>Canonical network id, see <see cref="Catalog.NetworkCatalog"/>.</summary>
    public required string NetworkId { get; init; }
    /// <summary>The exchange's display name of the network, when it gives one.</summary>
    public string? ChainName { get; init; }
    public bool DepositEnabled { get; init; } = true;
    public bool WithdrawEnabled { get; init; } = true;
    /// <summary>Deposits below this amount are not credited by the exchange.</summary>
    public decimal? MinDeposit { get; init; }
    /// <summary>Confirmations the exchange waits for before it credits a deposit.</summary>
    public int? Confirmations { get; init; }
    /// <summary>Flat withdrawal fee in units of the asset.</summary>
    public decimal? WithdrawFee { get; init; }
    public decimal? WithdrawMin { get; init; }
    /// <summary>Decimals the exchange accepts for a withdrawal amount.</summary>
    public int? WithdrawPrecision { get; init; }
    /// <summary>True when a deposit needs a memo or tag besides the address.</summary>
    public bool? MemoRequired { get; init; }
    public string? ContractAddress { get; init; }
}

/// <summary>A deposit address of the account for one asset on one network.</summary>
public sealed record DepositAddress
{
    public required string Asset { get; init; }
    /// <summary>The exchange's own network code.</summary>
    public required string Chain { get; init; }
    public required string NetworkId { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
}

/// <summary>One deposit as the exchange reports it.</summary>
public sealed record DepositRecord
{
    /// <summary>Stable id of the deposit within the account. Must not change while the deposit's status changes.</summary>
    public required string DepositId { get; init; }
    /// <summary>Canonical asset code in upper case.</summary>
    public required string Asset { get; init; }
    /// <summary>The exchange's own network code. Null when the exchange does not say (most internal transfers).</summary>
    public string? Chain { get; init; }
    /// <summary>Canonical network id. Null when <see cref="Chain"/> is null.</summary>
    public string? NetworkId { get; init; }
    /// <summary>Amount credited to the account.</summary>
    public required decimal Amount { get; init; }
    /// <summary>Fee the exchange took from this deposit, when reported.</summary>
    public decimal? Fee { get; init; }
    public required DepositState State { get; init; }
    /// <summary>The exchange's raw status, kept for logs and the payment details page.</summary>
    public required string RawStatus { get; init; }
    /// <summary>True for a transfer between two accounts of the same exchange (no blockchain transaction).</summary>
    public bool IsInternal { get; init; }
    public string? TxId { get; init; }
    /// <summary>The address of the account that received the deposit, when the exchange gives it.</summary>
    public string? Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>Sender information when the exchange gives it (address, UID, email...). Informational only.</summary>
    public string? From { get; init; }
    /// <summary>The earliest time the exchange reports for this deposit.</summary>
    public required DateTimeOffset Timestamp { get; init; }
}

/// <summary>Which deposits to read.</summary>
public sealed record DepositQuery
{
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    /// <summary>
    /// Canonical asset codes the caller is interested in. A client may ignore it and return every asset;
    /// a client whose exchange can only be asked per asset uses it to decide what to ask.
    /// </summary>
    public IReadOnlyCollection<string>? Assets { get; init; }
}

/// <summary>What an API key may do, as reported by the exchange. Null means the exchange did not say.</summary>
public sealed record KeyPermissionReport
{
    public bool? CanRead { get; init; }
    public bool? CanTrade { get; init; }
    public bool? CanWithdraw { get; init; }
    public bool? IpRestricted { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>Identity of the exchange account behind an API key.</summary>
public sealed record AccountInfo
{
    /// <summary>
    /// The exchange's id of the account (UID). Two API keys of the same account give the same value.
    /// Null when the exchange has no call that tells it.
    /// </summary>
    public string? AccountId { get; init; }
    public required KeyPermissionReport Permissions { get; init; }
}

public sealed record AssetBalance(string Asset, decimal Available);

/// <summary>An on-chain withdrawal to a fixed address.</summary>
public sealed record WithdrawalRequest
{
    public required string Asset { get; init; }
    /// <summary>The exchange's own network code, as in <see cref="AssetNetwork.Chain"/>.</summary>
    public required string Chain { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
    public required decimal Amount { get; init; }
    /// <summary>Client side id, letters and digits only, at most 32 characters. Lets the exchange reject a repeated request.</summary>
    public required string ClientId { get; init; }
}

public sealed record WithdrawalResult(string WithdrawalId);

public enum WithdrawalState
{
    /// <summary>Accepted by the exchange, not sent or not confirmed yet.</summary>
    Pending,
    /// <summary>Sent and final.</summary>
    Completed,
    /// <summary>Rejected, cancelled or returned. The funds are back on the account.</summary>
    Failed,
    /// <summary>The exchange gave an answer that can't be read as one of the above.</summary>
    Unknown
}

/// <summary>Where a withdrawal stands.</summary>
public sealed record WithdrawalStatus
{
    public required string WithdrawalId { get; init; }
    public required WithdrawalState State { get; init; }
    /// <summary>Blockchain transaction id, once the exchange reports one.</summary>
    public string? TxId { get; init; }
    /// <summary>Fee the exchange charged, in units of the asset, when reported.</summary>
    public decimal? Fee { get; init; }
    /// <summary>Amount the exchange reports for the withdrawal, when reported.</summary>
    public decimal? Amount { get; init; }
    public string? RawStatus { get; init; }
}

/// <summary>The two wallets some exchanges keep apart.</summary>
public enum WalletKind
{
    /// <summary>Where deposits are credited and withdrawals are taken from.</summary>
    Funding,
    /// <summary>Where spot orders trade.</summary>
    Trading
}

/// <summary>One spot market of an exchange, with the limits an order has to respect.</summary>
public sealed record SpotMarket
{
    /// <summary>The exchange's own name of the market, exactly as its order calls expect it.</summary>
    public required string Symbol { get; init; }
    /// <summary>Canonical code of the asset that is sold.</summary>
    public required string Base { get; init; }
    /// <summary>Canonical code of the asset that is received.</summary>
    public required string Quote { get; init; }
    /// <summary>False when the exchange lists the market but has trading switched off.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Smallest order size in units of the base asset.</summary>
    public decimal? MinAmount { get; init; }
    /// <summary>Smallest order value in units of the quote asset.</summary>
    public decimal? MinValue { get; init; }
    /// <summary>An order size must be a multiple of this. Null when only <see cref="AmountDecimals"/> is known.</summary>
    public decimal? AmountStep { get; init; }
    /// <summary>Decimals an order size may have. Null when only <see cref="AmountStep"/> is known.</summary>
    public int? AmountDecimals { get; init; }
    /// <summary>Largest size of one market order in units of the base asset, when the exchange publishes one.</summary>
    public decimal? MaxAmount { get; init; }
    /// <summary>Largest value of one market order in units of the quote asset, when the exchange publishes one.</summary>
    public decimal? MaxValue { get; init; }

    /// <summary>
    /// Cuts an amount down to the market's step or decimals. Never rounds up: more than the balance can't be
    /// sold. Returns zero for an amount that is not positive.
    /// </summary>
    public decimal CutToStep(decimal amount)
    {
        if (amount <= 0m)
            return 0m;
        if (AmountStep is > 0m and var step)
            return decimal.Floor(amount / step) * step;
        if (AmountDecimals is >= 0 and var decimals)
            return decimal.Round(amount, Math.Min(decimals, 28), MidpointRounding.ToZero);
        return amount;
    }
}

/// <summary>Sell an exact amount of the base asset at the market price.</summary>
public sealed record SpotSellRequest
{
    public required SpotMarket Market { get; init; }
    /// <summary>Amount of the base asset, already cut to the market's step.</summary>
    public required decimal Amount { get; init; }
    /// <summary>Client side id, letters and digits only, at most 32 characters.</summary>
    public required string ClientId { get; init; }
}

public enum SpotOrderState
{
    /// <summary>Accepted and still working, or the exchange has not said how it ended yet.</summary>
    Pending,
    /// <summary>Ended with something sold. <see cref="SpotOrderResult.Sold"/> may be less than what was asked.</summary>
    Done,
    /// <summary>Ended with nothing sold.</summary>
    Failed
}

public sealed record SpotOrderResult
{
    public required string OrderId { get; init; }
    public required SpotOrderState State { get; init; }
    /// <summary>Amount of the base asset sold so far.</summary>
    public decimal Sold { get; init; }
    /// <summary>Amount of the quote asset the sale brought in, before the fee when the fee is taken in the quote asset.</summary>
    public decimal Received { get; init; }
    public decimal? Fee { get; init; }
    public string? FeeAsset { get; init; }
    public string? RawStatus { get; init; }
}

/// <summary>Move an asset between the two wallets of one account.</summary>
public sealed record WalletTransferRequest
{
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    public required WalletKind From { get; init; }
    public required WalletKind To { get; init; }
    /// <summary>Client side id, letters and digits only, at most 32 characters.</summary>
    public required string ClientId { get; init; }
}

public enum WalletTransferState
{
    Pending,
    Done,
    Failed,
    /// <summary>The exchange offers no way to tell. The caller must check balances and must not send the transfer again by itself.</summary>
    Unknown
}

public sealed record WalletTransferResult(string? TransferId, WalletTransferState State);

public sealed record ExchangeCredentials(string ApiKey, string ApiSecret, string? Passphrase = null)
{
    public override string ToString() => $"ExchangeCredentials {{ ApiKey = {Mask(ApiKey)} }}";

    internal static string Mask(string value) =>
        value.Length <= 6 ? "***" : string.Concat(value.AsSpan(0, 4), "***");

    /// <summary>
    /// The text with the key, the secret and the passphrase taken out. For anything an exchange sent back that
    /// is about to be stored, logged or shown: an error text can repeat what the request carried.
    /// </summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var value in (string?[])[ApiSecret, Passphrase, ApiKey])
        {
            // Shorter than this it is no real key, and replacing it would only garble the text.
            if (value is { Length: >= 4 })
                text = text.Replace(value, "***", StringComparison.Ordinal);
        }
        return text;
    }
}

/// <summary>Everything a client needs to talk to one account.</summary>
public sealed record ExchangeConnectionOptions
{
    public required ExchangeKind Exchange { get; init; }
    public required ExchangeCredentials Credentials { get; init; }
    /// <summary>Region id, see <see cref="Exchanges.ExchangeDescriptor.Regions"/>. Null or empty picks the first region.</summary>
    public string? Region { get; init; }
    /// <summary>Optional custom REST base address (https only). Overrides the region.</summary>
    public Uri? BaseUri { get; init; }
    /// <summary>Optional custom WebSocket base address (wss only). Overrides the region.</summary>
    public Uri? WebSocketUri { get; init; }
    /// <summary>
    /// Canonical asset codes the caller works with. Clients of exchanges that can only describe assets one
    /// by one use it to decide which assets to describe, and clients of exchanges that tell a part of the
    /// catalogue one asset per call use it to decide which assets to ask about; the others ignore it.
    /// </summary>
    public IReadOnlyCollection<string>? Assets { get; init; }
    /// <summary>
    /// True when nobody waits for the catalogue, as with a refresh a server makes by itself. A client whose
    /// catalogue takes many calls then spaces all of them out, so that the reads a payment waits on keep
    /// their share of the exchange's rate limit. The others ignore it.
    /// </summary>
    public bool UnhurriedCatalogue { get; init; }
    /// <summary>
    /// Country of the account holder as an ISO 3166-1 alpha-2 code, when the merchant gave one. Only used where
    /// an exchange offers different markets by country (for example no USDT markets for EEA accounts).
    /// </summary>
    public string? Country { get; init; }
}
