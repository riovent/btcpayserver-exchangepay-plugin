using System.Net;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.CryptoCom;

/// <summary>
/// Crypto.com Exchange API v1. The Crypto.com App is a different product without a deposit API and is
/// not covered. Every private call is a POST with a signed JSON body.
/// </summary>
public sealed class CryptoComClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(CryptoComExchange.Descriptor, http, options, time)
{
    // The docs name no longest range. 90 days is the default window of the call, so it is surely accepted.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(90);
    internal const int PageSize = 200;
    // Pages of the withdrawal history read to find one withdrawal: the newest 10,000 of one asset.
    internal const int MaxWithdrawalPages = 50;
    // The instrument list is documented as one answer that may name a cursor for more. The cap only
    // guards against a cursor that never ends.
    internal const int MaxInstrumentPages = 20;
    /// <summary>The raw status of an order or withdrawal that Crypto.com's own id does not find (yet).</summary>
    internal const string NotListed = ExchangeLookup.NotListed;

    /// <summary>
    /// How long Crypto.com takes a signed request: its nonce may differ from the exchange's clock by 60
    /// seconds ("INVALID_NONCE: Nonce value differs by more than 60 seconds"). A withdrawal whose answer was
    /// lost can still be accepted that long after it was sent, so a history that does not hold it proves
    /// that there is none only after this time. A clock of this server that runs ahead adds its lead.
    /// </summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(60);

    // The balance list carries the fiat wallets too; they cannot be paid to or swept on a blockchain.
    private static readonly HashSet<string> Fiat = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "AUD", "CAD", "SGD", "CHF", "JPY", "HKD", "NZD", "BRL", "TRY", "KRW", "MXN", "AED"
    };

    public override bool SupportsWithdrawal => true;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // No call reports what a key may do. Reading the deposit history is what receiving needs, and
        // Crypto.com does not offer it to every account, so it doubles as the key check.
        await PrivateAsync("private/get-deposit-history", [new("page_size", "1"), new("page", "0")], cancellationToken).ConfigureAwait(false);
        string? accountId = null;
        var notes = new List<string>();
        try
        {
            var accounts = await PrivateAsync("private/get-accounts", [], cancellationToken).ConfigureAwait(false);
            (accountId, var isSubAccount) = ParseAccountId(accounts);
            if (isSubAccount)
                notes.Add("This key belongs to a sub-account. Crypto.com sub-accounts cannot receive deposits; use a key of the master account.");
        }
        catch (ExchangeApiException)
        {
            // The key still reads deposits; the account is then told apart by its key.
        }
        return new AccountInfo
        {
            AccountId = accountId,
            Permissions = new KeyPermissionReport { CanRead = true, Notes = notes }
        };
    }

    /// <summary>
    /// The id of the account behind the key. For a master key that is the master account's UUID, which
    /// every key of the account reports; a sub-account key reports the sub-account's own UUID.
    /// </summary>
    internal static (string? AccountId, bool IsSubAccount) ParseAccountId(JsonElement result)
    {
        var own = result.Obj("this_account");
        var isSubAccount = string.Equals(own?.Str("hierarchy"), "SUB_ACCOUNT", StringComparison.OrdinalIgnoreCase);
        var id = isSubAccount
            ? NullIfEmpty(own?.Str("uuid"))
            : NullIfEmpty(result.Obj("master_account")?.Str("uuid")) ?? NullIfEmpty(own?.Str("uuid"));
        return (id, isSubAccount);
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        var result = await PrivateAsync("private/get-currency-networks", [], cancellationToken).ConfigureAwait(false);
        // An answer without the map is not a catalogue with nothing in it.
        if (result.Obj("currency_map") is not { ValueKind: JsonValueKind.Object })
            throw new ExchangeApiException(Exchange, null, null, "Crypto.com's answer holds no list of currencies.");
        return ParseAssetNetworks(result, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement result, ChainMap chains)
    {
        var list = new List<AssetNetwork>();
        if (result.Obj("currency_map") is not { ValueKind: JsonValueKind.Object } map)
            return list;
        foreach (var currency in map.EnumerateObject())
        {
            var asset = currency.Name.Trim().ToUpperInvariant();
            if (asset.Length == 0 || Fiat.Contains(asset))
                continue;
            var defaultNetwork = currency.Value.Str("default_network");
            var assetName = DisplayText(currency.Value.Str("full_name"));
            // The default network first, so it wins should two codes ever mean the same network.
            foreach (var n in currency.Value.Arr("network_list")
                         .OrderByDescending(n => string.Equals(n.Str("network_id"), defaultNetwork, StringComparison.OrdinalIgnoreCase)))
            {
                var chain = n.Str("network_id");
                if (string.IsNullOrWhiteSpace(chain))
                    continue;
                var networkId = chains.Resolve(asset, chain);
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                if (networkId == "lightning")
                    continue;
                list.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = chain,
                    NetworkId = networkId,
                    AssetName = assetName,
                    // Older answers did not carry the two switches; a listed network then counts as open.
                    DepositEnabled = n.Bool("deposit_enabled") ?? true,
                    WithdrawEnabled = n.Bool("withdraw_enabled") ?? true,
                    Confirmations = (int?)n.Dec("confirmation_required"),
                    WithdrawFee = n.Dec("withdrawal_fee"),
                    WithdrawMin = n.Dec("min_withdrawal_amount")
                });
            }
        }
        return KeepFirstPerNetwork(list);
    }

    /// <summary>
    /// Reads the address. Crypto.com has no call that creates one: addresses are made on the Exchange's
    /// wallet page, and reading them needs a key with the Withdrawal setting.
    /// </summary>
    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var currency = asset.Trim().ToUpperInvariant();
        var result = await PrivateAsync("private/get-deposit-address", [new("currency", currency)], cancellationToken).ConfigureAwait(false);
        var (address, memo) = SplitAddress(PickAddress(result, currency, chain));
        if (address is null)
            throw new ExchangeApiException(Exchange, null, null,
                $"Crypto.com returned no deposit address for {currency} on {chain}. Create one on the Exchange's wallet page; the API cannot.");
        return new DepositAddress
        {
            Asset = currency,
            Chain = chain,
            NetworkId = Chains.Resolve(currency, chain),
            Address = address,
            Memo = memo
        };
    }

    /// <summary>
    /// The active address on the asked network. An account can hold up to 20 addresses per network, made
    /// by hand; the oldest one is returned so the answer stays the same when more are added.
    /// </summary>
    internal static string? PickAddress(JsonElement result, string currency, string chain) =>
        result.Arr("deposit_address_list")
            .Where(a => string.Equals(a.Str("network"), chain, StringComparison.OrdinalIgnoreCase)
                        && (a.Str("currency") is not { Length: > 0 } c || string.Equals(c, currency, StringComparison.OrdinalIgnoreCase))
                        && a.Str("status") != "0"
                        && !string.IsNullOrWhiteSpace(a.Str("address")))
            .OrderBy(a => a.Long("create_time") ?? long.MaxValue)
            .Select(a => a.Str("address"))
            .FirstOrDefault();

    /// <summary>
    /// Crypto.com returns "address with address tag (if any)" as one text, the tag after a question mark
    /// (seen as "?memo=123"). Splits it into address and tag.
    /// </summary>
    internal static (string? Address, string? Memo) SplitAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);
        raw = raw.Trim();
        var mark = raw.IndexOf('?');
        if (mark < 0)
            return (raw, null);
        var tag = raw[(mark + 1)..];
        var amp = tag.IndexOf('&');
        if (amp >= 0)
            tag = tag[..amp];
        var equals = tag.IndexOf('=');
        if (equals >= 0)
            tag = tag[(equals + 1)..];
        return (NullIfEmpty(raw[..mark]), NullIfEmpty(tag));
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Without a currency filter one request returns every asset.
        var result = new Dictionary<string, DepositRecord>();
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            var pages = Pages(PageSize);
            for (var page = 0; ; page++)
            {
                pages.Next();
                var answer = await PrivateAsync("private/get-deposit-history",
                [
                    new("start_ts", start.ToUnixTimeMilliseconds().Inv()),
                    new("end_ts", end.ToUnixTimeMilliseconds().Inv()),
                    new("page_size", PageSize.Inv()),
                    new("page", page.Inv())
                ], cancellationToken).ConfigureAwait(false);
                // "No deposits" is what a missed payment looks like, so only a list may say it. An answer
                // without the list, or with an entry that is no deposit, is an error.
                if (answer.Obj("deposit_list") is not { ValueKind: JsonValueKind.Array } list)
                    throw new ExchangeApiException(Exchange, null, null, "Crypto.com's deposit history answer carries no list of deposits.");
                var count = 0;
                foreach (var item in list.EnumerateArray())
                {
                    count++;
                    if (item.ValueKind != JsonValueKind.Object || NullIfEmpty(item.Str("id")) is null)
                        throw new ExchangeApiException(Exchange, null, null, "Crypto.com's deposit history holds a deposit that cannot be read.");
                    DepositRecord record;
                    try
                    {
                        record = ParseDeposit(item, Chains);
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException)
                    {
                        throw new ExchangeApiException(Exchange, null, null, "Crypto.com's deposit history holds a deposit that cannot be read.");
                    }
                    result[record.DepositId] = record;
                }
                if (count < PageSize)
                    break;
            }
        }
        return result.Values.ToArray();
    }

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains)
    {
        var asset = (item.Str("currency") ?? "").ToUpperInvariant();
        var status = item.Str("status") ?? "";
        // The documented record names no network. Should the exchange send one it is used; it is never
        // worked out from the address, because one address serves several networks.
        var chain = NullIfEmpty(item.Str("network_id")) ?? NullIfEmpty(item.Str("network"));
        var (address, memo) = SplitAddress(item.Str("address"));
        var created = item.Long("create_time");
        var updated = item.Long("update_time");
        return new DepositRecord
        {
            DepositId = item.RequiredStr("id"),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amount") ?? 0m,
            Fee = item.Dec("fee"),
            State = MapStatus(status),
            RawStatus = status,
            TxId = CleanTxId(item.Str("txid")),
            Address = address,
            Memo = memo,
            Timestamp = Json.FromMs(created ?? updated ?? 0)
        };
    }

    // 0 not arrived, 1 arrived, 2 failed, 3 pending.
    internal static DepositState MapStatus(string status) => status switch
    {
        "1" => DepositState.Settled,
        "2" => DepositState.Failed,
        _ => DepositState.Pending
    };

    /// <summary>
    /// The transaction id is not part of the documented record but has been seen in answers, for Bitcoin
    /// with the output number after a slash. The number is dropped so the id is the transaction's own.
    /// </summary>
    internal static string? CleanTxId(string? txId)
    {
        txId = NullIfEmpty(txId?.Trim());
        const int hashLength = 64;
        var isHashWithOutput = txId is { Length: > hashLength + 1 }
                               && txId[hashLength] == '/'
                               && txId.AsSpan(0, hashLength).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
                               && txId.AsSpan(hashLength + 1).IndexOfAnyExceptInRange('0', '9') < 0;
        return isHashWithOutput ? txId![..hashLength] : txId;
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // The Exchange has one wallet per account: deposits are credited to it and withdrawals leave from it.
        var result = await PrivateAsync("private/user-balance", [], cancellationToken).ConfigureAwait(false);
        // An answer without the list of accounts is not an account that holds nothing.
        if (result.Obj("data") is not { ValueKind: JsonValueKind.Array } accounts || accounts.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.Object))
            throw new ExchangeApiException(Exchange, null, null, "Crypto.com's answer holds no balances.");
        return ParseBalances(result)
            .Where(b => Wanted(assets, b.Asset))
            .ToArray();
    }

    internal static IReadOnlyList<AssetBalance> ParseBalances(JsonElement result) =>
        result.Arr("data")
            .SelectMany(account => account.Arr("position_balances"))
            .Select(b => new AssetBalance(
                (b.Str("instrument_name") ?? "").ToUpperInvariant(),
                // What can leave the account right now; funds tied up as collateral are not part of it.
                b.Dec("max_withdrawal_balance") ?? (b.Dec("quantity") ?? 0m) - (b.Dec("reserved_qty") ?? 0m)))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && !Fiat.Contains(b.Asset))
            .GroupBy(b => b.Asset)
            .Select(g => new AssetBalance(g.Key, g.Sum(b => b.Available)))
            .ToArray();

    /// <summary>
    /// Needs a key with the Withdrawal setting, and the address must be on the account's withdrawal
    /// whitelist for that network, which is kept on the Exchange's website. The request is sent once.
    /// Crypto.com does not say what it does with a client id it has seen before, so the client id is a key
    /// for the lookup and no guard against a second withdrawal.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Without a client id a withdrawal whose answer is lost could never be found again.
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var currency = request.Asset.Trim().ToUpperInvariant();
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("client_wid", request.ClientId),
            new("currency", currency),
            new("amount", request.Amount.Inv()),
            new("address", request.Address),
            new("network_id", request.Chain)
        };
        if (!string.IsNullOrEmpty(request.Memo))
            parameters.Add(new("address_tag", request.Memo));
        JsonElement result;
        try
        {
            result = await PrivateAsync("private/create-withdrawal", parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnreadableSuccess(ex))
        {
            throw UnknownOutcome("Crypto.com answered the withdrawal with success, but the answer could not be read. Look the withdrawal up by its client id; do not send it again.");
        }
        catch (ExchangeApiException ex) when (SaysMadeBefore(ex))
        {
            // "Duplicate" says that the request was seen before: the first one may have gone through.
            WithdrawalStatus? first;
            try
            {
                first = await GetWithdrawalAsync(null, request.ClientId, currency, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException)
            {
                first = null;
            }
            if (first is not null)
                return new WithdrawalResult(first.WithdrawalId);
            throw UnknownOutcome($"Crypto.com refused the withdrawal as made before ({ex.ExchangeMessage}), and no withdrawal with this client id could be found. Do not send it again.", ex.Code);
        }
        var id = NullIfEmpty(result.Str("id"))
                 ?? throw UnknownOutcome("Crypto.com accepted the withdrawal but its answer names no id. Look the withdrawal up by its client id; do not send it again.");
        // The answer repeats the client id of the request. Another one is the answer to another request.
        if (NullIfEmpty(result.Str("client_wid")) is { } answered && !string.Equals(answered, request.ClientId, StringComparison.Ordinal))
            throw UnknownOutcome("Crypto.com's answer describes another withdrawal than the one that was sent. Look the withdrawal up by its client id; do not send it again.");
        return new WithdrawalResult(id);
    }

    /// <summary>
    /// Where a withdrawal stands. The history cannot be asked for one withdrawal, so the asset's
    /// withdrawals are read a page at a time until the one with the id, or with the client id, turns up.
    /// By client id, null means that the history of the last 90 days was read to its end and holds no such
    /// withdrawal; that is proof only once <see cref="RequestLifetime"/> has passed since the request was
    /// sent. A withdrawal asked for by Crypto.com's own id is never missing: when the history does not
    /// list it, it comes back as <see cref="WithdrawalState.Unknown"/> with the raw status "not listed".
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        var id = NullIfEmpty(withdrawalId?.Trim());
        if (id is null)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var currency = asset.Trim().ToUpperInvariant();
        JsonElement? found = null;
        for (var page = 0; page < MaxWithdrawalPages; page++)
        {
            // No time range is sent, so the exchange's own applies: the last 90 days. An end time taken
            // from this server's clock could cut off a withdrawal made a moment ago.
            var answer = await PrivateAsync("private/get-withdrawal-history",
            [
                new("currency", currency),
                new("page_size", PageSize.Inv()),
                new("page", page.Inv())
            ], cancellationToken).ConfigureAwait(false);
            // "No such withdrawal" lets the caller send it again, so only a list read to its end may say
            // it. An answer without the list does not say it.
            if (answer.Obj("withdrawal_list") is not { ValueKind: JsonValueKind.Array } list)
                throw UnknownOutcome("Crypto.com's withdrawal history answer carries no list of withdrawals. Whether the withdrawal exists cannot be told.");
            var count = 0;
            foreach (var item in list.EnumerateArray())
            {
                count++;
                if (item.ValueKind != JsonValueKind.Object || NullIfEmpty(item.Str("id")) is not { } itemId)
                {
                    // An entry that cannot be read may be the one asked for. By the id that only means
                    // "not listed" in the end, which is never a "no"; by client id it would be one.
                    if (id is not null)
                        continue;
                    throw UnknownOutcome("Crypto.com's withdrawal history holds a withdrawal that cannot be read. Whether the withdrawal exists cannot be told.");
                }
                // "Client withdrawal ID from the request, if provided": an entry without one was made without one.
                var itemClientId = NullIfEmpty(item.Str("client_wid"));
                if (id is not null
                        ? !string.Equals(itemId, id, StringComparison.Ordinal)
                        : !string.Equals(itemClientId, clientId, StringComparison.Ordinal))
                    continue;
                if (id is null && found is { } other && !string.Equals(other.Str("id"), itemId, StringComparison.Ordinal))
                    throw UnknownOutcome("Crypto.com lists more than one withdrawal with this client id. Which one answers the request cannot be told.");
                // By the id, a withdrawal that carries another client id than the caller's is not the caller's.
                if (id is not null && itemClientId is not null && !string.IsNullOrWhiteSpace(clientId) && !string.Equals(itemClientId, clientId, StringComparison.Ordinal))
                    throw UnknownOutcome("Crypto.com's withdrawal with this id carries another client id than the one that was asked for.");
                if (NullIfEmpty(item.Str("currency")) is { } itemCurrency && !string.Equals(itemCurrency, currency, StringComparison.OrdinalIgnoreCase))
                    throw UnknownOutcome("Crypto.com's withdrawal is in another asset than the one that was asked for.");
                found = item;
                if (id is not null)
                    return ReadWithdrawal(item);
            }
            // The page that holds the withdrawal is read to its end, for a second one under the same client
            // id next to it; the pages after it are not.
            if (found is { } match)
                return ReadWithdrawal(match);
            if (count < PageSize)
            {
                // Crypto.com gave this id itself, so a history without it is a history that lags.
                return id is null ? null : new WithdrawalStatus { WithdrawalId = id, State = WithdrawalState.Unknown, RawStatus = NotListed };
            }
        }
        throw UnknownOutcome(
            $"The withdrawal history of {currency} is longer than the newest {(MaxWithdrawalPages * PageSize).Inv()} withdrawals that are read. Whether the withdrawal exists cannot be told.");
    }

    private WithdrawalStatus ReadWithdrawal(JsonElement item)
    {
        try
        {
            return ParseWithdrawal(item);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw UnknownOutcome("Crypto.com's withdrawal history holds a withdrawal that cannot be read. Where the withdrawal stands cannot be told.");
        }
    }

    internal static WithdrawalStatus ParseWithdrawal(JsonElement item)
    {
        var status = item.Str("status") ?? "";
        return new WithdrawalStatus
        {
            WithdrawalId = item.RequiredStr("id"),
            State = MapWithdrawalStatus(status),
            // Reported once the payment is on its way.
            TxId = CleanTxId(item.Str("txid")),
            Fee = item.Dec("fee"),
            Amount = item.Dec("amount"),
            RawStatus = NullIfEmpty(status),
            Asset = NullIfEmpty(item.Str("currency"))?.ToUpperInvariant(),
            // A memo is written behind the address, after a question mark.
            Address = NullIfEmpty(item.Str("address")),
            ClientId = NullIfEmpty(item.Str("client_wid"))
        };
    }

    // 0 pending, 1 processing, 2 rejected, 3 payment in progress, 4 payment failed, 5 completed, 6 cancelled.
    // That a failed payment (4) has ended and returned the funds is inferred from its name; not verified live.
    internal static WithdrawalState MapWithdrawalStatus(string status) => status switch
    {
        "5" => WithdrawalState.Completed,
        "2" or "4" or "6" => WithdrawalState.Failed,
        "0" or "1" or "3" => WithdrawalState.Pending,
        _ => WithdrawalState.Unknown
    };

    // The Exchange keeps one wallet, so spot orders trade the balance deposits were credited to and there
    // is nothing to transfer.
    public override bool SupportsTrading => true;

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var baseCode = baseAsset.Trim().ToUpperInvariant();
        var quoteCode = quoteAsset.Trim().ToUpperInvariant();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var method = "public/get-instruments";
        for (var page = 0; page < MaxInstrumentPages; page++)
        {
            // Public: no key and no signature.
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(BaseUri, method));
            var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var result = root.Obj("result") ?? default;
            // An answer without the list is not a list without the pair.
            if (result.Obj("data") is not { ValueKind: JsonValueKind.Array })
                throw new ExchangeApiException(Exchange, null, null, "Crypto.com's answer holds no list of instruments.");
            var (listed, market) = FindSpotMarket(result, baseCode, quoteCode);
            if (listed)
                return market;
            // The answer may name a cursor for the rest of the list. A cursor seen before means the
            // exchange did not move on, and asking again would never end.
            var cursor = NullIfEmpty(result.Str("next_cursor"));
            if (cursor is null || !cursors.Add(cursor))
                break;
            method = "public/get-instruments?cursor=" + Uri.EscapeDataString(cursor);
        }
        return null;
    }

    /// <summary>
    /// The spot pair of two assets in an instrument list. <c>Listed</c> is false when the list has no such
    /// pair; a pair that is listed but not open for trading comes back as listed without a market.
    /// </summary>
    internal static (bool Listed, SpotMarket? Market) FindSpotMarket(JsonElement result, string baseAsset, string quoteAsset)
    {
        foreach (var i in result.Arr("data"))
        {
            // The list mixes spot pairs with perpetuals and futures on the same two assets (BTCUSD-PERP).
            // Only an instrument that says it is a spot pair and is named after both assets is taken:
            // a sell order on anything else would open a position instead of selling coins.
            if (!string.Equals(i.Str("inst_type"), "CCY_PAIR", StringComparison.OrdinalIgnoreCase))
                continue;
            var baseCcy = i.Str("base_ccy");
            var quoteCcy = i.Str("quote_ccy");
            var symbol = i.Str("symbol");
            if (!string.Equals(baseCcy, baseAsset, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(quoteCcy, quoteAsset, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(symbol, $"{baseCcy}_{quoteCcy}", StringComparison.Ordinal))
                continue;
            if (i.Bool("tradable") != true)
                return (true, null);
            var step = i.Dec("qty_tick_size") is > 0 and var s ? s : (decimal?)null;
            return (true, new SpotMarket
            {
                Symbol = symbol!,
                Base = baseAsset,
                Quote = quoteAsset,
                // Documented as "minimum trading quantity / tick size": one value for both. The exchange can
                // still refuse a larger order as too small (error 415); it publishes no other minimum,
                // and none for the order's value. No largest order is published either (error 314 says
                // that there is one), so MaxAmount and MaxValue stay empty.
                MinAmount = step,
                AmountStep = step,
                AmountDecimals = (int?)i.Long("quantity_decimals")
            });
        }
        return (false, null);
    }

    /// <summary>
    /// Sells at market. Needs a key with "Enable Trading". The request is sent once. The answer only says
    /// that the request arrived: the matching engine can still refuse the order, which
    /// <see cref="GetOrderAsync"/> then reports. The parameters were read from the page of the same call
    /// for direct market access, the only one that could be read; they are not verified live.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        JsonElement result;
        try
        {
            result = await PrivateAsync("private/create-order",
            [
                new("instrument_name", request.Market.Symbol),
                new("side", "SELL"),
                new("type", "MARKET"),
                // For a market sale the quantity is in the asset sold. Sent as given: the caller has cut it to the step.
                new("quantity", request.Amount.Inv()),
                new("client_oid", request.ClientId),
                // Said outright, so the order can never borrow: the other value of this field is MARGIN.
                new("spot_margin", "SPOT")
            ], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnreadableSuccess(ex))
        {
            throw UnknownOutcome("Crypto.com answered the order with success, but the answer could not be read. Look the order up by its client id; do not send it again.");
        }
        catch (ExchangeApiException ex) when (SaysMadeBefore(ex))
        {
            // "Duplicate" says that an order with this client id was seen before: the first one may have
            // been taken although its answer never arrived. That order is the answer to this sale.
            SpotOrderResult? first;
            try
            {
                first = await GetOrderAsync(request.Market, null, request.ClientId, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException)
            {
                first = null;
            }
            return first
                   ?? throw UnknownOutcome($"Crypto.com refused the order as made before ({ex.ExchangeMessage}), and no order with this client id could be read. Do not send it again.", ex.Code);
        }
        var orderId = NullIfEmpty(result.Str("order_id"))
                      ?? throw UnknownOutcome("Crypto.com accepted the order but its answer names no order id. Look the order up by its client id; do not send it again.");
        // The answer repeats the client id of the request. Another one is the answer to another request.
        if (NullIfEmpty(result.Str("client_oid")) is { } answered && !string.Equals(answered, request.ClientId, StringComparison.Ordinal))
            throw UnknownOutcome("Crypto.com's answer describes another order than the one that was sent. Look the order up by its client id; do not send it again.");
        return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending };
    }

    /// <summary>
    /// Where an order stands. Crypto.com does not say how it answers for an order it does not know, so this
    /// lookup never returns null: by client id an answer that may mean "no such order" is an error that
    /// leaves the outcome open, and an order asked for by Crypto.com's own id comes back as
    /// <see cref="SpotOrderState.Pending"/> with the raw status "not listed", because the id only says that
    /// the request arrived and the order may not be readable yet.
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        var id = NullIfEmpty(orderId?.Trim());
        if (id is null)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        JsonElement result;
        try
        {
            result = await PrivateAsync("private/get-order-detail",
                [id is not null ? new("order_id", id) : new("client_oid", clientId)], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.Code is "40401" or "212")
        {
            // NOT_FOUND and INVALID_ORDERID are the two codes of Crypto.com's list that fit an order it
            // does not know. No page says that this call answers with them, so they are no proof.
            return NotFound(id, $"code {ex.Code}", ex.Code);
        }
        // Older answers wrapped the order in "order_info".
        var order = result.Obj("order_info") ?? result;
        if (order.ValueKind != JsonValueKind.Object || !order.EnumerateObject().Any())
            return NotFound(id, "an answer without an order", null);
        // An answer about another order, or one without an id, is not an answer about this order.
        var answeredId = NullIfEmpty(order.Str("order_id"));
        var answeredClientId = NullIfEmpty(order.Str("client_oid"));
        if (answeredId is null ||
            (id is not null && answeredId != id) ||
            (id is null && answeredClientId != clientId) ||
            (id is not null && answeredClientId is not null && !string.IsNullOrWhiteSpace(clientId) && answeredClientId != clientId))
            throw UnknownOutcome("Crypto.com's answer does not describe the order that was asked for.");
        // The same client id on another market, or on a purchase, is not the sale that was asked for.
        if (NullIfEmpty(order.Str("instrument_name")) is { } instrument && !string.Equals(instrument, market.Symbol, StringComparison.Ordinal))
            throw UnknownOutcome("Crypto.com's order with this id is on another market than the one that was asked for.");
        if (NullIfEmpty(order.Str("side")) is { } side && !string.Equals(side, "SELL", StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("Crypto.com's order with this id is not a sale.");
        try
        {
            return ParseOrder(order, answeredId);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw UnknownOutcome("Crypto.com's order holds figures that cannot be read. Where the order stands cannot be told.");
        }
    }

    private SpotOrderResult NotFound(string? orderId, string answer, string? code) =>
        orderId is not null
            ? new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending, RawStatus = NotListed }
            : throw UnknownOutcome(
                $"Crypto.com answered the lookup by client id with {answer}. It does not say how it answers for an order it does not know, so this is no proof that there is none.", code);

    internal static SpotOrderResult ParseOrder(JsonElement order, string orderId)
    {
        var status = NullIfEmpty(order.Str("status")?.Trim());
        var sold = order.Dec("cumulative_quantity");
        var received = order.Dec("cumulative_value");
        // What was sold counts as done only with what it brought in: a sale that ended without readable
        // proceeds is not handed on as finished with nothing received.
        var soldForSomething = sold > 0 && received > 0;
        var state = status?.ToUpperInvariant() switch
        {
            "FILLED" => soldForSomething ? SpotOrderState.Done : SpotOrderState.Pending,
            // Refused by the matching engine after the request was accepted. Such an order never traded.
            "REJECTED" => sold > 0 ? (soldForSomething ? SpotOrderState.Done : SpotOrderState.Pending) : SpotOrderState.Failed,
            // Ended early; what was sold until then stays sold. Without the sold amount in the answer
            // it is not called a failure.
            "CANCELED" or "CANCELLED" or "EXPIRED" => sold switch
            {
                > 0 => soldForSomething ? SpotOrderState.Done : SpotOrderState.Pending,
                null => SpotOrderState.Pending,
                _ => SpotOrderState.Failed
            },
            // PENDING, NEW and ACTIVE are still working. A status this client does not know is not an end.
            _ => SpotOrderState.Pending
        };
        return new SpotOrderResult
        {
            OrderId = orderId,
            State = state,
            Sold = sold ?? 0m,
            Received = received ?? 0m,
            // The sign is not documented for an order; the trade list reports a charged fee as negative.
            Fee = order.Dec("cumulative_fee") is { } fee ? Math.Abs(fee) : null,
            FeeAsset = NullIfEmpty(order.Str("fee_instrument_name")),
            RawStatus = status
        };
    }

    /// <summary>
    /// Refusals that say the request, or one with its client id, was seen before: DUPLICATE_CLORDID,
    /// DUPLICATE_ORDERID and DUPLICATE_REQUEST. The first request may have been carried out.
    /// </summary>
    private static bool SaysMadeBefore(ExchangeApiException ex) => ex.Code is "204" or "205" or "40006";

    /// <summary>Sends a private method and returns its "result". The time in milliseconds is nonce and request id.</summary>
    internal async Task<JsonElement> PrivateAsync(string method, IReadOnlyList<KeyValuePair<string, string>> parameters, CancellationToken cancellationToken)
    {
        var nonce = NowMs();
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(BaseUri, method))
        {
            Content = JsonBody(BuildRequest(Credentials, method, nonce, nonce, parameters))
        };
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("result") ?? default;
    }

    /// <summary>
    /// The signed request body. Every parameter is sent as text: the exchange wants numbers in quotes,
    /// and the signature is computed over exactly these texts.
    /// </summary>
    internal static string BuildRequest(ExchangeCredentials credentials, string method, long id, long nonce,
        IReadOnlyList<KeyValuePair<string, string>> parameters)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WriteString("api_key", credentials.ApiKey);
            writer.WriteStartObject("params");
            foreach (var p in parameters)
                writer.WriteString(p.Key, p.Value);
            writer.WriteEndObject();
            writer.WriteNumber("nonce", nonce);
            writer.WriteString("sig", CryptoComSigner.Sign(credentials.ApiSecret, method, id, credentials.ApiKey, parameters, nonce));
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The address of a method. The method name is the last part of the path, after the API root.</summary>
    internal static Uri Endpoint(Uri baseUri, string method) =>
        new(baseUri.AbsoluteUri.TrimEnd('/') + "/" + method);

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("code"), Words(root));

    /// <summary>
    /// What a failed call says: "message", and where the answer goes into detail, "detail_message" with its
    /// "detail_code". The code the adapter's rules go by stays the answer's "code".
    /// </summary>
    internal static string Words(JsonElement root)
    {
        var detailCode = NullIfEmpty(root.Str("detail_code"));
        return ExchangeWords.WithDetail(root.Str("message"), root.Str("detail_message"), detailCode is null ? null : $"detail code {detailCode}")
               ?? ExchangeWords.NoMessage;
    }

    /// <summary>
    /// Crypto.com's list of reason codes gives every code an HTTP status of its own, and for some of them
    /// the status alone would mislead. "Internal error" (50001) is listed with 400 and says nothing about
    /// what became of the request, like "request has timed out" (40801): both leave the outcome open with
    /// any status. "Insufficient available balance" (306) and "below min. order size" (415) are listed
    /// with 500 and are plain refusals, like "exceeds max order size" (314): the exchange has looked at
    /// the request and turned it down. Not verified live. Every other answer with a 5xx status leaves the
    /// outcome open.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) => code switch
    {
        "50001" or "40801" => true,
        "306" or "314" or "415" => false,
        _ => base.IsOutcomeUnknown(status, code)
    };

    // A failed call carries a code other than 0; a few of them come with HTTP 200.
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        var code = root.Str("code");
        if (code is null or "0")
            return null;
        HttpStatusCode? status = code switch
        {
            "40101" or "40103" or "40104" => HttpStatusCode.Unauthorized,
            "42901" => HttpStatusCode.TooManyRequests,
            _ => null
        };
        return (code, Words(root), status);
    }
}
