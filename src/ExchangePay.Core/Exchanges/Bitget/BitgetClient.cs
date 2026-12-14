using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Bitget;

/// <summary>
/// Bitget classic account, V2 REST API. An account that was moved to the unified trading account (UTA)
/// has its own V3 API and is not covered. Transfers from other Bitget users are in the same deposit list
/// as blockchain deposits, marked <c>dest = internal_transfer</c>. Spot orders trade from the spot
/// account, the one deposits are credited to and withdrawals are taken from, so a sale needs no transfer.
/// </summary>
public sealed class BitgetClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(BitgetExchange.Descriptor, http, options, time)
{
    // The documented maximum is 90 days (error 40705). 30 days costs a few more requests on a long range
    // and stays inside the shorter limit reported for unified accounts as well.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    internal const int PageSize = 100;
    internal const string InternalTransfer = "internal_transfer";
    // How far back a withdrawal is looked for. The list has to be given a time range.
    internal static readonly TimeSpan WithdrawalLookback = TimeSpan.FromDays(90);
    // The most pages a withdrawal lookup reads of one window, when Bitget lists the window instead of the
    // one withdrawal that was asked for. Past that the lookup says that it cannot tell.
    internal const int MaxLookupPages = 50;
    /// <summary>The raw status of a request Bitget gave an id to and does not list.</summary>
    internal const string NotListed = ExchangeLookup.NotListed;
    private const string SuccessCode = "00000";
    // "The order does not exist" in Bitget's error list, where it stands with the other order errors
    // (43002 "Pending order failed", 43004 "There is no order to cancel"). 31007 has nearly the same words
    // but stands with the copy-trading errors, so it is not read as an answer of the spot order lookup.
    private const string NoSuchOrder = "43001";

    // Read-and-write codes that place orders or open positions.
    private static readonly string[] TradeAuthorities = ["stow", "smow", "coow", "cpow", "ttow", "p2p"];

    public override bool SupportsWithdrawal => true;
    public override bool SupportsTrading => true;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // One call tells both: whose key it is and what it may do.
        var r = await SignedAsync(HttpMethod.Get, "/api/v2/spot/account/info", [], null, cancellationToken).ConfigureAwait(false);
        var data = r.Obj("data") ?? default;
        return new AccountInfo { AccountId = NullIfEmpty(data.Str("userId")), Permissions = ParsePermissions(data) };
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement data)
    {
        var known = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("authorities", out var list) &&
                    list.ValueKind == JsonValueKind.Array;
        var authorities = data.Arr("authorities")
            .Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        if (authorities.Contains("wtow"))
            notes.Add("The key may move funds between accounts.");
        if (authorities.Contains("chow"))
            notes.Add("The key may manage sub-accounts.");
        if (authorities.Contains("pllw"))
            notes.Add("The key may take pledge loans.");
        var userId = data.Str("userId");
        var parentId = data.Str("parentId");
        if (!string.IsNullOrEmpty(parentId) && parentId != "0" && !string.IsNullOrEmpty(userId) && parentId != userId)
            notes.Add("This key belongs to a sub-account. Bitget only accepts withdrawals from the main account.");

        // "ips" is the key's IP whitelist as one string; empty when the key is not bound.
        bool? ipRestricted = null;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ips", out var ips))
        {
            ipRestricted = ips.ValueKind switch
            {
                JsonValueKind.String => !string.IsNullOrWhiteSpace(ips.GetString()),
                JsonValueKind.Array => ips.GetArrayLength() > 0,
                _ => false
            };
        }

        return new KeyPermissionReport
        {
            // The call itself needs read access.
            CanRead = data.ValueKind == JsonValueKind.Object ? true : null,
            CanTrade = known ? TradeAuthorities.Any(authorities.Contains) : null,
            CanWithdraw = known ? authorities.Contains("wwow") : null,
            IpRestricted = ipRestricted,
            Notes = notes
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // The coin list is public; no key is sent.
        var coins = await PublicAsync("/api/v2/spot/public/coins", [], cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(coins, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement root, ChainMap chains)
    {
        var list = new List<AssetNetwork>();
        foreach (var coin in root.Arr("data"))
        {
            var asset = coin.Str("coin")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(asset))
                continue;
            foreach (var c in coin.Arr("chains"))
            {
                // Kept exactly as listed: the same network is spelled differently from coin to coin
                // ("Polygon" for USDT, "POLYGON" for USDC).
                var chain = c.Str("chain");
                if (string.IsNullOrEmpty(chain))
                    continue;
                var networkId = chains.Resolve(asset, chain);
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                if (networkId == "lightning")
                    continue;
                var extraFee = c.Dec("extraWithdrawFee") ?? 0m;
                list.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = chain,
                    NetworkId = networkId,
                    DepositEnabled = c.Bool("rechargeable") ?? false,
                    WithdrawEnabled = c.Bool("withdrawable") ?? false,
                    MinDeposit = Positive(c.Dec("minDepositAmount")),
                    Confirmations = (int?)c.Long("depositConfirm"),
                    // The extra fee is a share of the amount (0.1 means 10%). With one, the flat figure is
                    // not the whole cost; the fee is then left unknown, so nothing is swept over this chain
                    // without knowing what it costs.
                    WithdrawFee = extraFee > 0 ? null : c.Dec("withdrawFee"),
                    WithdrawMin = c.Dec("minWithdrawAmount"),
                    WithdrawPrecision = (int?)c.Long("withdrawMinScale"),
                    MemoRequired = c.Bool("needTag"),
                    ContractAddress = NullIfEmpty(c.Str("contractAddress"))
                });
            }
        }
        return KeepFirstPerNetwork(list);
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        // The same call generates the address when the account has none yet for this coin and chain.
        var r = await SignedAsync(HttpMethod.Get, "/api/v2/spot/wallet/deposit-address",
            [new("coin", asset.ToUpperInvariant()), new("chain", chain)], null, cancellationToken).ConfigureAwait(false);
        var data = r.Obj("data") ?? default;
        var address = data.Str("address");
        if (string.IsNullOrWhiteSpace(address))
            throw new ExchangeApiException(Exchange, null, null, $"Bitget returned no deposit address for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            // The answer names the chain in a format of its own ("BTC-Bitcoin"). The code that was asked
            // for is the one the coin list and the deposit list use.
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = address,
            Memo = NullIfEmpty(data.Str("tag"))
        };
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Time.GetUtcNow();
        // Without a coin filter one request returns every asset.
        var result = new Dictionary<string, DepositRecord>();
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            string? cursor = null;
            while (true)
            {
                var page = await SignedAsync(HttpMethod.Get, "/api/v2/spot/wallet/deposit-records",
                [
                    new("startTime", start.ToUnixTimeMilliseconds().Inv()),
                    new("endTime", end.ToUnixTimeMilliseconds().Inv()),
                    new("idLessThan", cursor),
                    new("limit", PageSize.Inv())
                ], null, cancellationToken).ConfigureAwait(false);
                var count = 0;
                string? oldest = null;
                foreach (var item in page.Arr("data"))
                {
                    count++;
                    var record = ParseDeposit(item, Chains, now);
                    result[record.DepositId] = record;
                    if (oldest is null || CompareIds(record.DepositId, oldest) < 0)
                        oldest = record.DepositId;
                }
                // idLessThan asks for records older than the given id.
                if (count < PageSize || oldest is null || oldest == cursor)
                    break;
                cursor = oldest;
            }
        }
        return result.Values.ToArray();
    }

    /// <summary>Record ids are numbers sent as strings; compares them as numbers.</summary>
    internal static int CompareIds(string a, string b)
    {
        if (decimal.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var x) &&
            decimal.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var y))
            return x.CompareTo(y);
        var byLength = a.Length.CompareTo(b.Length);
        return byLength != 0 ? byLength : string.CompareOrdinal(a, b);
    }

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains, DateTimeOffset now)
    {
        var status = item.Str("status") ?? "";
        var asset = (item.Str("coin") ?? "").ToUpperInvariant();
        var isInternal = string.Equals(item.Str("dest"), InternalTransfer, StringComparison.OrdinalIgnoreCase);
        // The chain of an internal transfer means nothing; the docs say to ignore it.
        var chain = isInternal ? null : NullIfEmpty(item.Str("chain"));
        var time = item.Long("cTime") ?? item.Long("uTime");
        return new DepositRecord
        {
            DepositId = item.RequiredStr("orderId"),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("size") ?? 0m,
            State = MapStatus(status),
            RawStatus = status,
            IsInternal = isInternal,
            // On the blockchain: the transaction hash. Internal: Bitget's own id of the transfer.
            TxId = NullIfEmpty(item.Str("tradeId")),
            // For an internal transfer the two address fields hold a UID, e-mail address or phone number.
            Address = isInternal ? null : NullIfEmpty(item.Str("toAddress")),
            Memo = NullIfEmpty(item.Str("tag")),
            From = NullIfEmpty(item.Str("fromAddress")),
            Timestamp = time is > 0 ? Json.FromMs(time.Value) : now
        };
    }

    // Bitget documents three values only. A deposit it holds back for any reason stays "pending".
    internal static DepositState MapStatus(string status) => status.ToLowerInvariant() switch
    {
        "success" => DepositState.Settled,
        "fail" or "failed" => DepositState.Failed,
        _ => DepositState.Pending
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // Spot account: where a classic account receives deposits unless its owner changed that, and
        // where the withdrawal call takes the funds from. Without a filter only coins that are held come back.
        var r = await SignedAsync(HttpMethod.Get, "/api/v2/spot/account/assets",
            assets is { Count: 1 } ? [new("coin", assets.First().ToUpperInvariant())] : [], null, cancellationToken).ConfigureAwait(false);
        return r.Arr("data")
            .Select(a => new AssetBalance((a.Str("coin") ?? "").ToUpperInvariant(), a.Dec("available") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    /// <summary>
    /// Asks for a withdrawal over the blockchain. The request is sent once. Bitget takes a signed request
    /// for 30 seconds after it was signed, so a request whose answer was lost may still be taken that long
    /// after it went out: until then a lookup by the client id that finds nothing is not final.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The client id is what finds the withdrawal again when the answer to this request is lost.
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var r = await SignedAsync(HttpMethod.Post, "/api/v2/spot/wallet/withdrawal", [], WithdrawBody(request), cancellationToken).ConfigureAwait(false);
        // Bitget accepted the request at this point. An answer without the withdrawal's id does not say what
        // became of it, and it is no refusal either: the client id finds the withdrawal.
        return new WithdrawalResult(NullIfEmpty((r.Obj("data") ?? default).Str("orderId"))
            ?? throw UnknownOutcome("Bitget accepted the withdrawal request without naming the withdrawal. Look it up by its client id before sending again."));
    }

    internal static string WithdrawBody(WithdrawalRequest request)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("coin", request.Asset.ToUpperInvariant());
            // Always over the blockchain; a transfer to another Bitget user is a different request.
            w.WriteString("transferType", "on_chain");
            w.WriteString("address", request.Address);
            w.WriteString("chain", request.Chain);
            if (!string.IsNullOrEmpty(request.Memo))
                w.WriteString("tag", request.Memo);
            w.WriteString("size", request.Amount.Inv());
            w.WriteString("clientOid", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Where a withdrawal stands, read from the withdrawal list: by Bitget's id when it is known, by the
    /// client id of the request otherwise.
    /// <para>
    /// Bitget documents that a request that names one of the two ids "queries this order directly and
    /// ignores other parameters". The time range has to be sent all the same, so the last 90 days are asked
    /// in three windows, the latest first. That the id alone decides is not verified live, and nothing here
    /// relies on it: an answer that lists other withdrawals shows that Bitget listed the window instead, and
    /// the window is then read page by page until a page comes back empty.
    /// </para>
    /// <para>
    /// By Bitget's own id a withdrawal that is not listed is <see cref="WithdrawalState.Unknown"/>: Bitget
    /// gave the id out when it took the request, so "never accepted" cannot be the reason. By the client id
    /// the answer is null only when every window was read to its end and none holds the id. Whatever leaves
    /// that open is "cannot tell": an answer that is no list, rows that do not show their client id, a list
    /// that does not move on, more pages than <see cref="MaxLookupPages"/>, two withdrawals under one id.
    /// A null is not final before 30 seconds have passed since the request was sent, see
    /// <see cref="WithdrawAsync"/>. How soon a withdrawal Bitget took shows in the list is not documented
    /// (not verified live).
    /// </para>
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        var byOrderId = !string.IsNullOrWhiteSpace(withdrawalId);
        if (!byOrderId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var (field, value) = byOrderId ? ("orderId", withdrawalId!) : ("clientOid", clientId);
        // The list only answers for a time range, so it is walked back from now, the latest days first. A
        // minute is added because the two clocks may differ by a few seconds.
        var end = Time.GetUtcNow().AddMinutes(1);
        foreach (var (from, to) in TimeWindows.Split(end - WithdrawalLookback, end, MaxWindow).Reverse())
        {
            if (await FindWithdrawalAsync(field, value, from, to, cancellationToken).ConfigureAwait(false) is { } row)
                return ReadListed(() => ParseWithdrawal(row), "withdrawal");
        }
        // Bitget gave the order id out itself, so "never accepted" cannot be the reason it is not listed:
        // the withdrawal may be older than the list goes back.
        if (byOrderId)
            return new WithdrawalStatus { WithdrawalId = withdrawalId!, State = WithdrawalState.Unknown, RawStatus = NotListed };
        // "Not known" lets the caller send the withdrawal again, so it is only said here: every window of
        // the last 90 days was read to its end, and none holds this client id.
        return null;
    }

    /// <summary>
    /// The row of one withdrawal in one window of the list. Null when the window was read to its end and
    /// does not hold it; an exception that leaves the outcome open when that cannot be told.
    /// </summary>
    private async Task<JsonElement?> FindWithdrawalAsync(string field, string value, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        string? cursor = null;
        for (var page = 0; page < MaxLookupPages; page++)
        {
            var r = await SignedAsync(HttpMethod.Get, "/api/v2/spot/wallet/withdrawal-records",
            [
                new(field, value),
                new("startTime", from.ToUnixTimeMilliseconds().Inv()),
                new("endTime", to.ToUnixTimeMilliseconds().Inv()),
                new("idLessThan", cursor),
                new("limit", PageSize.Inv())
            ], null, cancellationToken).ConfigureAwait(false);
            var rows = ListedRows(r) ?? throw UnknownOutcome("Bitget answered a withdrawal lookup with something else than a list.");
            // Only a row that carries the id that was asked for is used, never a row the list happens to hold.
            var found = rows.Where(row => row.Str(field) == value).ToArray();
            if (found.Length > 0)
            {
                // One withdrawal listed twice is told by its id. Two withdrawals under one client id are two
                // withdrawals, and which of them was asked about cannot be told.
                if (DistinctOrderIds(found) > 1)
                    throw UnknownOutcome("More than one Bitget withdrawal carries this client id.");
                return found[0];
            }
            // Nothing under this id, or the end of a window that was listed page by page.
            if (rows.Count == 0)
                return null;
            // Other withdrawals only: Bitget listed the window instead of the one withdrawal. The one that
            // was asked for may be further down, so the list is read on. A short page is not taken for the
            // last one; only an empty page ends the window.
            if (field == "clientOid" && rows.Any(row => row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(field, out _)))
                throw UnknownOutcome("Bitget listed withdrawals without their client ids, so it cannot be told whether the withdrawal is among them.");
            string? oldest = null;
            foreach (var row in rows)
            {
                if (row.Str("orderId") is { Length: > 0 } id && (oldest is null || CompareIds(id, oldest) < 0))
                    oldest = id;
            }
            // idLessThan asks for the entries older than the given id. A page that is not older than the
            // one before means the list cannot be read to its end this way.
            if (oldest is null || (cursor is not null && CompareIds(oldest, cursor) >= 0))
                throw UnknownOutcome("Bitget's withdrawal list did not move on to older entries, so it could not be read to its end.");
            cursor = oldest;
        }
        throw UnknownOutcome($"Bitget's withdrawal list has more than {MaxLookupPages} pages for {MaxWindow.Days} days, more than a lookup reads.");
    }

    /// <summary>
    /// Reads the entry a lookup found. An entry that cannot be read does not tell where the request stands.
    /// That is "cannot tell" as well: the request exists, so it must not pass for missing or refused.
    /// </summary>
    private T ReadListed<T>(Func<T> read, string what)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw UnknownOutcome($"The {what} is listed, but its entry could not be read.");
        }
    }

    /// <summary>How many different requests the rows stand for, going by Bitget's own id of each.</summary>
    private static int DistinctOrderIds(IReadOnlyList<JsonElement> rows) =>
        rows.Select(row => row.Str("orderId") ?? "").Distinct(StringComparer.Ordinal).Count();

    internal static WithdrawalStatus ParseWithdrawal(JsonElement row)
    {
        var status = row.Str("status") ?? "";
        var isInternal = string.Equals(row.Str("dest"), InternalTransfer, StringComparison.OrdinalIgnoreCase);
        return new WithdrawalStatus
        {
            WithdrawalId = row.RequiredStr("orderId"),
            State = MapWithdrawalStatus(status),
            // The transaction hash. For a transfer inside Bitget the field holds an id of Bitget's own instead.
            TxId = isInternal ? null : NullIfEmpty(row.Str("tradeId")),
            // Listed as a negative amount.
            Fee = row.Dec("fee") is { } fee ? Math.Abs(fee) : null,
            Amount = row.Dec("size"),
            RawStatus = status
        };
    }

    // Bitget documents three values: pending (still under review), fail and success.
    internal static WithdrawalState MapWithdrawalStatus(string status) => status.ToLowerInvariant() switch
    {
        "success" => WithdrawalState.Completed,
        "fail" or "failed" => WithdrawalState.Failed,
        "pending" => WithdrawalState.Pending,
        _ => WithdrawalState.Unknown
    };

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var baseCoin = baseAsset.ToUpperInvariant();
        var quoteCoin = quoteAsset.ToUpperInvariant();
        JsonElement root;
        try
        {
            // The symbol list is public; no key is sent.
            root = await PublicAsync("/api/v2/spot/public/symbols", [new("symbol", baseCoin + quoteCoin)], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException e) when (e.Code is "40034" or "40102" or "42016")
        {
            // The docs do not say how a symbol that does not exist is answered: with an empty list, or with
            // one of the errors that say the parameter or symbol does not exist. Either way there is no such market.
            return null;
        }
        return ParseSpotMarket(root, baseCoin, quoteCoin);
    }

    internal static SpotMarket? ParseSpotMarket(JsonElement root, string baseAsset, string quoteAsset)
    {
        foreach (var item in Rows(root))
        {
            // Told by its two coins, so a symbol that merely reads like the pair is never taken for it.
            if (!string.Equals(item.Str("baseCoin"), baseAsset, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Str("quoteCoin"), quoteAsset, StringComparison.OrdinalIgnoreCase))
                continue;
            var symbol = item.Str("symbol");
            // "online" is the normal state. "halt" and "offline" do not trade, and "gray" is a market that is
            // only open to a part of the accounts.
            if (string.IsNullOrEmpty(symbol) || !string.Equals(item.Str("status"), "online", StringComparison.OrdinalIgnoreCase))
                return null;
            return new SpotMarket
            {
                Symbol = symbol,
                Base = baseAsset,
                Quote = quoteAsset,
                // minTradeAmount is still listed, but Bitget has retired it in favour of the minimum value.
                MinAmount = null,
                // Published in USDT whatever the market is quoted in, so it is only known for USDT markets.
                MinValue = quoteAsset == "USDT" ? Positive(item.Dec("minTradeUSDT")) : null,
                // maxTradeAmount is retired too ("generally unlimited").
                MaxAmount = null,
                // The most one market order may be worth. Published in USDT like the minimum.
                MaxValue = quoteAsset == "USDT" ? Positive(item.Dec("maxMarketOrderValue")) : null,
                AmountDecimals = item.Long("quantityPrecision") is >= 0 and <= 28 and var decimals ? (int)decimals : null
            };
        }
        return null;
    }

    /// <summary>
    /// Sells at the market price. The order is sent once. Bitget takes a signed request for 30 seconds
    /// after it was signed, so an order whose answer was lost may still be taken that long after it went
    /// out: until then <see cref="GetOrderAsync"/> by the client id may find nothing and be wrong about it.
    /// The order form has a shorter validity of its own (<c>requestTime</c> with <c>receiveWindow</c>); it
    /// is not sent, because its unit is not documented clearly and a wrong guess would refuse every order.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var r = await SignedAsync(HttpMethod.Post, "/api/v2/spot/trade/place-order", [], SellBody(request), cancellationToken).ConfigureAwait(false);
        // Bitget only confirms that it took the order. How the order ended is read from the order itself.
        // An answer without the order's id does not say what became of the order, and it is no refusal
        // either: the client id finds the order.
        var orderId = NullIfEmpty((r.Obj("data") ?? default).Str("orderId"))
            ?? throw UnknownOutcome("Bitget accepted the order without naming it. Look the order up by its client id before selling again.");
        return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending };
    }

    internal static string SellBody(SpotSellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to sell must be positive.");
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("symbol", request.Market.Symbol);
            w.WriteString("side", "sell");
            w.WriteString("orderType", "market");
            // Required by the API, though it means nothing for a market order.
            w.WriteString("force", "gtc");
            // For a market sell the size is the amount of the coin that is sold.
            w.WriteString("size", Plain(request.Amount));
            // The id the order is found by when the answer to this request is lost. What Bitget does with
            // a second order under the same id is not documented: its error list has "clientOid duplicate"
            // (45034) and "clientOrderId duplicate" (43118) without saying which request they answer. So
            // nothing here counts on a repeat being refused, and an order is never sent a second time.
            w.WriteString("clientOid", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads one order, by Bitget's id or by the client id of the request.
    /// <para>
    /// Null only when Bitget was asked for exactly this client id and answered with an empty list or with
    /// its error "The order does not exist" (43001). Bitget does not document which of the two it gives
    /// for an order it does not know, and neither is verified live. The answer is not final before 30
    /// seconds have passed since the order was sent, see <see cref="SellMarketAsync"/>.
    /// </para>
    /// <para>
    /// An id Bitget gave out itself belongs to an order that exists, so by that id the same answers give
    /// a pending order with the raw status <see cref="NotListed"/>, never null. Anything else that does
    /// not show the order (no list, other orders only, two orders under one client id) is "cannot tell".
    /// </para>
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        var byOrderId = !string.IsNullOrWhiteSpace(orderId);
        if (!byOrderId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var (field, value) = byOrderId ? ("orderId", orderId!) : ("clientOid", clientId);
        // An order whose id Bitget gave out is never reported as missing: should it not be listed (not yet,
        // or not any more), Bitget has just not said how it ended, and the caller keeps asking.
        var notListed = byOrderId ? new SpotOrderResult { OrderId = orderId!, State = SpotOrderState.Pending, RawStatus = NotListed } : null;
        JsonElement r;
        try
        {
            r = await SignedAsync(HttpMethod.Get, "/api/v2/spot/trade/orderInfo", [new(field, value)], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException e) when (e.Code == NoSuchOrder && !e.OutcomeUnknown)
        {
            // Asked by the client id, this says in words that there is no such order: null.
            return notListed;
        }
        var rows = ListedRows(r) ?? throw UnknownOutcome("Bitget answered an order lookup with something else than a list.");
        // Only a row that carries the id that was asked for is used, never a row the list happens to hold.
        var found = rows.Where(row => row.Str(field) == value).ToArray();
        if (found.Length == 0)
        {
            // An empty list for exactly this id: nothing is known under it.
            if (rows.Count == 0)
                return notListed;
            // Rows of other orders mean the question was not answered. "Not known" lets the caller sell
            // again, so it is not read into that.
            throw UnknownOutcome("Bitget answered an order lookup with other orders only, so it cannot be told whether the order exists.");
        }
        // Two orders under one client id cannot be told apart here.
        if (DistinctOrderIds(found) > 1)
            throw UnknownOutcome("More than one Bitget order carries this client order id.");
        var listed = found[0];
        if (byOrderId && !string.IsNullOrWhiteSpace(clientId) && listed.Str("clientOid") is { Length: > 0 } itsClientId
            && !string.Equals(itsClientId, clientId, StringComparison.Ordinal))
            throw UnknownOutcome($"Bitget order {orderId} does not carry the client order id it was asked about.");
        return ReadListed(() => ParseOrder(listed, market), "order");
    }

    internal static SpotOrderResult ParseOrder(JsonElement row, SpotMarket market)
    {
        var status = row.Str("status") ?? "";
        var sold = row.Dec("baseVolume") ?? 0m;
        // The value of the fills in the quote coin, before the fee.
        var received = row.Dec("quoteVolume") ?? 0m;
        var cancelReason = NullIfEmpty(row.Str("cancelReason"));
        var (fee, feeAsset) = ReadFee(row, market.Quote);
        var state = MapOrderStatus(status, sold);
        // A sale that is done has brought something in. A row that names what was sold and not what it
        // brought is not complete yet; passing it on as done would book the sale as worth nothing.
        if (state == SpotOrderState.Done && received <= 0)
            state = SpotOrderState.Pending;
        return new SpotOrderResult
        {
            OrderId = row.RequiredStr("orderId"),
            State = state,
            Sold = sold,
            Received = received,
            Fee = fee,
            FeeAsset = feeAsset,
            RawStatus = cancelReason is null ? status : $"{status} (cancelReason {cancelReason})"
        };
    }

    /// <summary>
    /// Documented: live (waiting), partially_filled, filled, cancelled. An order that ended counts as done
    /// when anything was sold, and as failed when nothing was. A partly filled order is documented as still
    /// open, so it waits until Bitget calls it filled or cancelled.
    /// </summary>
    internal static SpotOrderState MapOrderStatus(string status, decimal sold) => status.ToLowerInvariant() switch
    {
        // A filled order without a filled quantity contradicts itself; wait for an answer that adds up.
        "filled" => sold > 0 ? SpotOrderState.Done : SpotOrderState.Pending,
        "cancelled" or "canceled" => sold > 0 ? SpotOrderState.Done : SpotOrderState.Failed,
        _ => SpotOrderState.Pending
    };

    /// <summary>
    /// The fee of a sale. <c>feeDetail</c> is a text that holds JSON; under <c>newFees</c> it gives, as
    /// negative amounts, <c>r</c>: the part taken from the coin the sale brought in, and <c>d</c>: the part
    /// settled in BGB when the account pays its fees in BGB. One fee can be passed on; the part taken from
    /// the proceeds goes first, because it lowers what the sale brought in.
    /// </summary>
    private static (decimal? Fee, string? Asset) ReadFee(JsonElement row, string quoteAsset)
    {
        var detail = row.Obj("feeDetail");
        if (detail is { ValueKind: JsonValueKind.String } text)
        {
            try
            {
                using var doc = JsonDocument.Parse(text.GetString() ?? "");
                detail = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return (null, null);
            }
        }
        // Old orders carry no "newFees", only an entry per coin that Bitget says to ignore.
        if (detail?.Obj("newFees") is not { ValueKind: JsonValueKind.Object } fees)
            return (null, null);
        var fromProceeds = Amount(fees, "r");
        var inBgb = Amount(fees, "d");
        if (fromProceeds is > 0)
            return (fromProceeds, quoteAsset);
        if (inBgb is > 0)
            return (inBgb, "BGB");
        return fromProceeds is null ? (null, null) : (0m, quoteAsset);

        static decimal? Amount(JsonElement fees, string name) =>
            decimal.TryParse(fees.Str(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? Math.Abs(value) : null;
    }

    /// <summary>The rows of an answer. Lists are what is documented; a single object is read as a list of one.</summary>
    private static IEnumerable<JsonElement> Rows(JsonElement root) =>
        root.Obj("data") is { ValueKind: JsonValueKind.Object } single ? [single] : root.Arr("data");

    /// <summary>
    /// The rows of a lookup answer, or null when the answer holds no list at all. A lookup has to tell the
    /// two apart: an empty list says "nothing under this id", an answer without a list says nothing.
    /// </summary>
    private static IReadOnlyList<JsonElement>? ListedRows(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            return null;
        return data.ValueKind switch
        {
            JsonValueKind.Array => data.EnumerateArray().ToArray(),
            // Lists are what is documented; a single object is read as a list of one.
            JsonValueKind.Object => [data],
            _ => null
        };
    }

    /// <summary>An amount without trailing zeros, so a strict count of its decimals cannot trip over them.</summary>
    private static string Plain(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>
    /// Sends a signed request: base64 HMAC-SHA256 of timestamp + METHOD + path + ?query + body, the query
    /// signed exactly as it is sent.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> parameters, string? body, CancellationToken cancellationToken)
    {
        var query = RequestSigner.BuildQuery(parameters);
        var timestamp = NowMs();
        using var request = NewRequest(method, path, query, body);
        // Without validation, so a malformed value can never end up in an exception message.
        request.Headers.TryAddWithoutValidation("ACCESS-KEY", Credentials.ApiKey);
        request.Headers.TryAddWithoutValidation("ACCESS-SIGN", RequestSigner.Bitget(Credentials.ApiSecret, timestamp, method.Method, path, query, body ?? ""));
        request.Headers.TryAddWithoutValidation("ACCESS-TIMESTAMP", timestamp.Inv());
        request.Headers.TryAddWithoutValidation("ACCESS-PASSPHRASE", Credentials.Passphrase ?? "");
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> PublicAsync(string path, IEnumerable<KeyValuePair<string, string?>> parameters, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Get, path, RequestSigner.BuildQuery(parameters), null);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path, string query, string? body)
    {
        var request = new HttpRequestMessage(method, MakeUri(query.Length == 0 ? path : $"{path}?{query}"));
        // Error messages in English, whatever language the account is set to.
        request.Headers.TryAddWithoutValidation("locale", "en-US");
        if (body is not null)
        {
            request.Content = JsonBody(body);
        }
        else
        {
            // Bitget asks for the JSON content type on every request. It is a content header in .NET, so a
            // request without a body gets an empty one.
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        return request;
    }

    // No known message repeats the key, the secret or the passphrase; the redaction makes sure none ever
    // passes one of them on.
    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("code"), Credentials.Redact(NullIfEmpty(root.Str("msg")) ?? NullIfEmpty(root.Str("message")) ?? "Request failed"));

    /// <summary>
    /// Bitget can answer HTTP 200 with an error code in the body; "00000" is the only success. Every answer
    /// Bitget documents carries a code, so one without it is not taken for a success: a read fails instead
    /// of handing on an empty list, and a request that moves money is left open (see <see cref="IsOutcomeUnknown"/>).
    /// </summary>
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        var code = NullIfEmpty(root.Str("code"));
        if (code == SuccessCode)
            return null;
        if (code is null)
            return (null, "Bitget's answer carries no result code, so it does not say whether the request was carried out.", null);
        var (_, message) = ReadError(root);
        return (code, message, StatusFor(code));
    }

    /// <summary>
    /// Codes of Bitget's error list that report a fault or a timeout on Bitget's side: "Request timed out"
    /// (40010), "System is abnormal, please try again later" (40015), "Server upgrade, please try again
    /// later" (40200), "service return an error" (40725), "Operation timed out" (40910), "Request failed,
    /// please try again" (43059) and "Unknown error" (45001). None of them says that the request was turned
    /// down, so after a request that moves money they are not read as refusals. Not verified live: the list
    /// does not say which request answers with which code. A success status without any code says as
    /// little: it is no refusal either.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code)
        || (code is null && status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices)
        || code is "40010" or "40015" or "40200" or "40725" or "40910" or "43059" or "45001";

    // A few well-known codes, so callers can tell rate limits and key problems apart.
    private static HttpStatusCode? StatusFor(string code) => code switch
    {
        "429" => HttpStatusCode.TooManyRequests,
        "40006" or "40009" or "40011" or "40012" or "40037" => HttpStatusCode.Unauthorized,
        "40014" or "40018" or "40038" => HttpStatusCode.Forbidden,
        _ => null
    };

    private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
}
