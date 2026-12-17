using System.Text.Encodings.Web;
using System.Text.Json;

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
    /// <summary>
    /// The exchange's own display name of the asset ("TetherUS"), when its list gives one. Every network of
    /// an asset carries the same name.
    /// </summary>
    public string? AssetName { get; init; }
    public bool DepositEnabled { get; init; } = true;
    public bool WithdrawEnabled { get; init; } = true;
    /// <summary>Deposits below this amount are not credited by the exchange.</summary>
    public decimal? MinDeposit { get; init; }
    /// <summary>Confirmations the exchange waits for before it credits a deposit.</summary>
    public int? Confirmations { get; init; }
    /// <summary>Flat withdrawal fee in units of the asset.</summary>
    public decimal? WithdrawFee { get; init; }
    public decimal? WithdrawMin { get; init; }
    /// <summary>The most the exchange sends in one withdrawal, when it names a limit. Null: it names none.</summary>
    public decimal? WithdrawMax { get; init; }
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

/// <summary>The amount of a request that moves money, as it is written into the request.</summary>
public static class RequestAmount
{
    /// <summary>
    /// The amount without trailing zeros. 13.0 and 13 are one amount, but a decimal remembers how it was
    /// written, and an adapter writes it into the request the way it is remembered: "13.0", or "25.000000"
    /// for an amount that came out of a database column. An exchange that counts the decimal places of the
    /// text would turn such an amount down on a network that takes fewer. So the amount of a request never
    /// carries a zero it does not need, whatever it was made from.
    /// </summary>
    public static decimal Plain(decimal amount) => amount / 1.000000000000000000000000000000m;
}

/// <summary>An on-chain withdrawal to a fixed address.</summary>
public sealed record WithdrawalRequest
{
    public required string Asset { get; init; }
    /// <summary>The exchange's own network code, as in <see cref="AssetNetwork.Chain"/>.</summary>
    public required string Chain { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>Kept without trailing zeros, see <see cref="RequestAmount.Plain"/>.</summary>
    public required decimal Amount { get; init => field = RequestAmount.Plain(value); }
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
    /// <summary>The asset the exchange lists for the withdrawal, in the plugin's naming, when the entry says one.</summary>
    public string? Asset { get; init; }
    /// <summary>The address the exchange lists as where the withdrawal goes, as written in the entry, when it says one.</summary>
    public string? Address { get; init; }
    /// <summary>The memo or tag the exchange lists beside the address, when the entry says one.</summary>
    public string? Memo { get; init; }
    /// <summary>The client id of the request that made the withdrawal, when the entry says one.</summary>
    public string? ClientId { get; init; }
}

/// <summary>What of a withdrawal an exchange lists says that it was made by another request.</summary>
public enum WithdrawalMismatch
{
    /// <summary>The entry carries the client id of another request.</summary>
    ClientId,
    /// <summary>The entry is for another asset.</summary>
    Asset,
    /// <summary>The entry goes to another address.</summary>
    Address,
    /// <summary>The entry goes to the same address under another memo, which is another recipient.</summary>
    Memo
}

/// <summary>
/// Holds a withdrawal an exchange lists against the request it is said to belong to. An id alone proves
/// little: a person can give the id of a similar withdrawal, and then a payment that was never made
/// would be booked as made. Only what the entry says counts, and only where it contradicts the request:
/// an entry that names no asset, address, memo or client id contradicts nothing.
/// </summary>
public static class ListedWithdrawal
{
    /// <summary>The first thing the entry says that the request does not, or null.</summary>
    public static WithdrawalMismatch? Contradicts(WithdrawalStatus listed, string asset, string? address, string? memo, string clientId)
    {
        ArgumentNullException.ThrowIfNull(listed);
        // The exchange's own word on which request made the withdrawal settles it, either way: under the
        // id of this request it is this request's withdrawal however the rest of the entry is written.
        if (Said(listed.ClientId) is { } listedClientId)
            return string.Equals(listedClientId, clientId, StringComparison.Ordinal) ? null : WithdrawalMismatch.ClientId;
        if (Said(listed.Asset) is { } listedAsset && !string.Equals(listedAsset, asset?.Trim(), StringComparison.OrdinalIgnoreCase))
            return WithdrawalMismatch.Asset;

        var wanted = Said(address);
        string? behind = null;
        if (Said(listed.Address) is { } listedAddress && wanted is not null && !Matches(listedAddress, wanted, out behind))
            return WithdrawalMismatch.Address;

        var wantedMemo = Said(memo);
        if (Said(listed.Memo) is { } listedMemo)
        {
            // The same address under another memo, or under a memo where the request has none, is another
            // recipient: on a chain with memos one address serves many.
            return string.Equals(listedMemo, wantedMemo, StringComparison.Ordinal) ? null : WithdrawalMismatch.Memo;
        }
        // An entry without a memo of its own can carry one behind the address.
        if (!string.IsNullOrEmpty(behind) && (wantedMemo is null || !HasWord(behind, wantedMemo)))
            return WithdrawalMismatch.Memo;
        return null;
    }

    /// <summary>
    /// Whether an address as an exchange lists it is the address of the request. Exchanges write one address
    /// in more than one way: in another case (a hex address), without the name of its chain in front
    /// ("bitcoincash:q..."), or with the memo behind it ("address:memo", "address?memo=...", "address memo").
    /// None of these makes it another address, and a difference in writing must not stop a person from
    /// saying what happened. Text behind the address counts as a memo only after a character that is neither
    /// a letter nor a digit, so a longer address that merely begins like the requested one is another address.
    /// </summary>
    public static bool SameAddress(string listed, string requested)
    {
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(requested);
        return Matches(listed, requested, out _);
    }

    /// <summary>The same, and what the entry writes behind the address: empty when it writes nothing there.</summary>
    private static bool Matches(string listed, string requested, out string behind)
    {
        foreach (var have in Forms(listed))
        {
            foreach (var want in Forms(requested))
            {
                if (have.StartsWith(want, StringComparison.OrdinalIgnoreCase) &&
                    (have.Length == want.Length || !char.IsLetterOrDigit(have[want.Length])))
                {
                    behind = have[want.Length..].Trim();
                    return true;
                }
            }
        }
        behind = "";
        return false;
    }

    /// <summary>The address as written, and without the name of a chain in front of it: letters only, then a colon.</summary>
    private static IEnumerable<string> Forms(string address)
    {
        address = address.Trim();
        if (address.Length == 0)
            yield break;
        yield return address;
        var colon = address.IndexOf(':');
        if (colon > 0 && colon < address.Length - 1 && address[..colon].All(char.IsAsciiLetter))
            yield return address[(colon + 1)..];
    }

    /// <summary>Whether the text holds the word whole: "?memo=123" holds 123, and does not hold 12.</summary>
    private static bool HasWord(string text, string word)
    {
        for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
        {
            var after = at + word.Length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (after == text.Length || !char.IsLetterOrDigit(text[after])))
                return true;
        }
        return false;
    }

    private static string? Said(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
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
    /// <summary>Amount of the base asset, already cut to the market's step. Kept without trailing zeros, see <see cref="RequestAmount.Plain"/>.</summary>
    public required decimal Amount { get; init => field = RequestAmount.Plain(value); }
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
    /// <summary>Kept without trailing zeros, see <see cref="RequestAmount.Plain"/>.</summary>
    public required decimal Amount { get; init => field = RequestAmount.Plain(value); }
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

/// <summary>What a gift card holds, read by its number without redeeming it.</summary>
public sealed record GiftCardCheck
{
    /// <summary>False when the exchange says that the number names no card that can be redeemed now.</summary>
    public required bool Valid { get; init; }
    /// <summary>Canonical asset code. Null when the card is not valid.</summary>
    public string? Asset { get; init; }
    /// <summary>Null when the card is not valid.</summary>
    public decimal? Amount { get; init; }
}

/// <summary>Redeem one code into the account of the key.</summary>
public sealed record GiftCardRedemptionRequest
{
    /// <summary>The secret that redeems. It goes into no log and no error text.</summary>
    public required string Code { get; init; }
    /// <summary>The passphrase the maker of the code put on it, where the exchange has such a thing.</summary>
    public string? Passphrase { get; init; }
    /// <summary>
    /// A name for whoever hands the code in that says nothing about them, the same for every code they
    /// hand in. An exchange that counts wrong entries for each person behind one account is given it.
    /// </summary>
    public string? PayerReference { get; init; }

    // A record prints its members. The code and the passphrase are for the exchange and for nobody's log.
    public override string ToString() => $"{nameof(GiftCardRedemptionRequest)} {{ PayerReference = {PayerReference} }}";
}

/// <summary>What a redeemed code credited to the account.</summary>
public sealed record GiftCardRedemption
{
    /// <summary>Canonical asset code.</summary>
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    /// <summary>The exchange's own name for the redemption or for the card, when it gave one. It is no secret.</summary>
    public string? Reference { get; init; }
    /// <summary>When the exchange says the code was redeemed. Null when it did not say.</summary>
    public DateTimeOffset? RedeemedAt { get; init; }
}

/// <summary>Why an exchange turned a gift card down, in terms every exchange can be mapped to.</summary>
public enum GiftCardRefusal
{
    /// <summary>The exchange did not say why in a way this library knows. The entry itself may have been wrong.</summary>
    Other = 0,
    /// <summary>The code, its passphrase or the number is wrong, expired or unknown to the exchange.</summary>
    WrongEntry,
    /// <summary>The code was redeemed before, by this account or by another: the answer does not say by whom.</summary>
    AlreadyRedeemed,
    /// <summary>The exchange takes no more entries from the account for a while, after too many wrong ones.</summary>
    LockedOut,
    /// <summary>The card itself is not one the exchange redeems here: its asset or its amount.</summary>
    NotAccepted,
    /// <summary>The account may not redeem this code: its own code, an identity check that is missing, a region.</summary>
    AccountCannot,
    /// <summary>The key was turned away: a permission it lacks, an address it is not allowed from.</summary>
    KeyCannot
}

public sealed record ExchangeCredentials(string ApiKey, string ApiSecret, string? Passphrase = null)
{
    public override string ToString() => $"ExchangeCredentials {{ ApiKey = {Mask(ApiKey)} }}";

    internal static string Mask(string value) =>
        value.Length <= 6 ? "***" : string.Concat(value.AsSpan(0, 4), "***");

    // Shorter than this it is no real key, and replacing it would only garble the text.
    private const int MinSecretLength = 4;
    private const string Blank = "***";

    /// <summary>
    /// The text with the key, the secret and the passphrase taken out. For anything an exchange sent back that
    /// is about to be stored, logged or shown: an error text can repeat what the request carried.
    /// </summary>
    public string Redact(string text) => Redact(text, []);

    /// <summary>
    /// The same, with <paramref name="more"/> taken out as well: what else is secret about one connection.
    /// An exchange can repeat what was sent to it as it was or as it stood in the request, so each value is
    /// also taken out the way JSON and an address write it, in any letter case.
    /// </summary>
    public string Redact(string text, IEnumerable<string?> more)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(more);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in (string?[])[ApiKey, ApiSecret, Passphrase, .. more])
        {
            if (secret is not { Length: >= MinSecretLength })
                continue;
            forms.Add(secret);
            Add(forms, secret, Uri.EscapeDataString);
            Add(forms, secret, value => JsonEncodedText.Encode(value).ToString());
            Add(forms, secret, value => JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
        }
        // The longest first: a value that is part of a longer one must not leave the rest of the longer one standing.
        foreach (var form in forms.OrderByDescending(f => f.Length))
            text = text.Replace(form, Blank, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static void Add(HashSet<string> forms, string secret, Func<string, string> write)
    {
        try
        {
            forms.Add(write(secret));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // A value that cannot be written that way cannot stand that way in a text either.
        }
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
