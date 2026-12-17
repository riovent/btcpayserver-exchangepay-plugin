using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Okx;

/// <summary>
/// OKX v5 funding API. The EEA, US and TR sites are the same API on their own hosts, and a key only works
/// on the host of the site it was created on. Deposits land in the funding account.
/// </summary>
public sealed class OkxClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(OkxExchange.Descriptor, http, options, time)
{
    // The deposit-history docs name no range limit. Windows keep every query bounded in case there is one.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    internal const int PageSize = 100;
    // The balance call takes at most 20 currencies in one request.
    private const int MaxBalanceFilter = 20;

    // OKX Europe takes no API withdrawal to a private wallet and wants the recipient's details for any other
    // address. A sweep request carries neither, so sweeping is not offered on that site.
    private const string EuropeHost = "eea.okx.com";

    public override bool SupportsWithdrawal => !string.Equals(BaseUri.Host, EuropeHost, StringComparison.OrdinalIgnoreCase);

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/account/config", [], null, cancellationToken).ConfigureAwait(false);
        var config = data.Items().FirstOrDefault();
        // uid is the account the key lives in: a sub-account has its own, different from mainUid.
        return new AccountInfo { AccountId = NullIfEmpty(config.Str("uid")), Permissions = ParsePermissions(config) };
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement config)
    {
        // perm: comma separated read_only, trade, withdraw. ip: the bound addresses, "" when there are none.
        var perm = config.Str("perm");
        var perms = perm?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var ip = config.Str("ip");
        bool? canTrade = perm is null ? null : perms.Contains("trade");
        bool? canWithdraw = perm is null ? null : perms.Contains("withdraw");
        bool? ipRestricted = ip is null ? null : ip.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length > 0;

        var notes = new List<string>();
        if (ipRestricted == false && (canTrade == true || canWithdraw == true))
            notes.Add("OKX disables a key with trade or withdraw permission and no bound IP address after 14 days without use.");
        var type = NullIfEmpty(config.Str("type"));
        var uid = NullIfEmpty(config.Str("uid"));
        var mainUid = NullIfEmpty(config.Str("mainUid"));
        if ((type is not null && type != "0") || (uid is not null && mainUid is not null && uid != mainUid))
            notes.Add("This key belongs to a sub-account. OKX sub-accounts can't withdraw, and they only receive deposits when the main account allows it.");

        return new KeyPermissionReport
        {
            // The call itself needs the Read permission, so an answer means the key can read.
            CanRead = perm is null ? null : true,
            CanTrade = canTrade,
            CanWithdraw = canWithdraw,
            IpRestricted = ipRestricted,
            Notes = notes
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // Signed on purpose: the list depends on the legal entity the account belongs to.
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/asset/currencies", [], null, cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(data, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement data, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        // One row per currency and chain.
        foreach (var row in data.Items())
        {
            var asset = row.Str("ccy")?.ToUpperInvariant();
            var chain = row.Str("chain");
            if (string.IsNullOrEmpty(asset) || string.IsNullOrWhiteSpace(chain))
                continue;
            var networkId = chains.Resolve(asset, chain);
            // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
            if (networkId == "lightning")
                continue;
            result.Add(new AssetNetwork
            {
                Asset = asset,
                Chain = chain,
                NetworkId = networkId,
                ChainName = DisplayText(OkxChains.Label(asset, chain)),
                AssetName = DisplayText(row.Str("name")),
                DepositEnabled = row.Bool("canDep") ?? false,
                WithdrawEnabled = row.Bool("canWd") ?? false,
                MinDeposit = Positive(row.Dec("minDep")),
                // Confirmations until the deposit is credited; withdrawing it takes minWdUnlockConfirm.
                Confirmations = (int?)row.Long("minDepArrivalConfirm"),
                WithdrawFee = row.Dec("fee"),
                WithdrawMin = row.Dec("minWd"),
                WithdrawMax = Positive(row.Dec("maxWd")),
                WithdrawPrecision = (int?)row.Long("wdTickSz"),
                MemoRequired = row.Bool("needTag"),
                ContractAddress = NullIfEmpty(row.Str("ctAddr"))
            });
        }
        return KeepFirstPerNetwork(result);
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        // Returns every address of the currency on every chain, previously used ones included.
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/asset/deposit-address",
            [new("ccy", asset.ToUpperInvariant())], null, cancellationToken).ConfigureAwait(false);
        var row = PickAddress(data, chain);
        // OKX has no call that creates an address: it has to be generated once on its deposit page.
        if (row is not { } found)
            throw new ExchangeApiException(Exchange, null, null,
                $"OKX has no deposit address for {asset} on {chain} yet. Generate it once on the OKX deposit page.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            Chain = found.Str("chain") ?? chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = found.RequiredStr("addr"),
            Memo = ReadMemo(found)
        };
    }

    /// <summary>The address of the chain that OKX's own deposit page shows, otherwise the first one listed.</summary>
    internal static JsonElement? PickAddress(JsonElement data, string chain)
    {
        JsonElement? first = null;
        foreach (var row in data.Items())
        {
            if (!string.Equals(row.Str("chain"), chain, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(row.Str("addr")))
                continue;
            if (row.Bool("selected") == true)
                return row;
            first ??= row;
        }
        return first;
    }

    // The tag goes by a different name per network, and some networks put it in addrEx: {"comment":"123456"}.
    private static string? ReadMemo(JsonElement row)
    {
        var memo = NullIfEmpty(row.Str("tag")) ?? NullIfEmpty(row.Str("memo")) ?? NullIfEmpty(row.Str("pmtId"));
        if (memo is not null || row.Obj("addrEx") is not { ValueKind: JsonValueKind.Object } extra)
            return memo;
        return extra.EnumerateObject().Select(p => NullIfEmpty(extra.Str(p.Name))).FirstOrDefault(v => v is not null);
    }

    /// <summary>
    /// deposit-history lists on-chain deposits and transfers from other OKX users together, newest first and
    /// for every currency when none is named. <c>after</c> asks for records older than a time and
    /// <c>before</c> for newer ones, both exclusive.
    /// </summary>
    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var result = new Dictionary<string, DepositRecord>();
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            var startMs = start.ToUnixTimeMilliseconds();
            var endMs = end.ToUnixTimeMilliseconds();
            var after = endMs + 1;
            var pages = Pages(PageSize);
            while (true)
            {
                pages.Next();
                var page = await SignedAsync(HttpMethod.Get, "/api/v5/asset/deposit-history",
                [
                    new("after", after.Inv()),
                    new("before", (startMs - 1).Inv()),
                    new("limit", PageSize.Inv())
                ], null, cancellationToken).ConfigureAwait(false);
                var count = 0;
                var added = 0;
                var oldest = long.MaxValue;
                foreach (var item in page.Items())
                {
                    count++;
                    var record = ParseDeposit(item, Chains);
                    var ts = record.Timestamp.ToUnixTimeMilliseconds();
                    oldest = Math.Min(oldest, ts);
                    if (ts < startMs || ts > endMs)
                        continue;
                    if (!result.ContainsKey(record.DepositId))
                        added++;
                    result[record.DepositId] = record;
                }
                if (count < PageSize || oldest < startMs)
                    break;
                // Continue from the oldest row's millisecond, so rows sharing it with the end of this page are
                // not skipped. When a page brought nothing new, step past that millisecond so paging always ends.
                var next = added > 0 ? oldest + 1 : oldest;
                if (next > after || (next == after && added == 0))
                    break; // no progress: the cursor was not applied
                after = next;
            }
        }
        await AddTravelRuleLockedAsync(query, result, cancellationToken).ConfigureAwait(false);
        return result.Values.ToArray();
    }

    /// <summary>
    /// Deposits that OKX holds until the account owner sends travel-rule information have a list of their
    /// own. Whether the history shows them too is not documented, so the list only adds what the history
    /// did not return. Not every OKX site has the call; without it the history stands alone.
    /// </summary>
    private async Task AddTravelRuleLockedAsync(DepositQuery query, Dictionary<string, DepositRecord> result, CancellationToken cancellationToken)
    {
        if (_noLockedList)
            return;
        JsonElement locked;
        try
        {
            locked = await SignedAsync(HttpMethod.Get, "/api/v5/asset/travel-rule/get-locked", [], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            // A refusal will be the same on the next read, so the list is not asked for again. A rate limit
            // or a fault on OKX's side passes, also when OKX reports the fault with HTTP 200.
            _noLockedList = !ex.IsRateLimited && !ex.OutcomeUnknown && (int?)ex.HttpStatus < 500;
            return;
        }
        catch (HttpRequestException)
        {
            return;
        }
        foreach (var item in locked.Items())
        {
            if (ParseLockedDeposit(item, Chains) is not { } record || record.Timestamp < query.From || record.Timestamp > query.To)
                continue;
            result.TryAdd(record.DepositId, record);
        }
    }

    private bool _noLockedList;

    internal static DepositRecord? ParseLockedDeposit(JsonElement item, ChainMap chains)
    {
        var id = NullIfEmpty(item.Str("depId"));
        var asset = (item.Str("ccy") ?? "").ToUpperInvariant();
        if (id is null || asset.Length == 0)
            return null;
        // This list names the network without the currency in front ("ERC20").
        var chain = NullIfEmpty(item.Str("chain"));
        return new DepositRecord
        {
            DepositId = id,
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amt") ?? 0m,
            State = DepositState.Held,
            RawStatus = LockedStatus,
            TxId = NullIfEmpty(item.Str("txId")),
            Address = NullIfEmpty(item.Str("addr")),
            Timestamp = Json.FromMs(item.Long("ts") ?? 0)
        };
    }

    /// <summary>Raw status given to deposits that only the travel-rule list returned; that list has no state field.</summary>
    internal const string LockedStatus = "travel-rule-locked";

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains)
    {
        var state = item.Str("state") ?? "";
        var asset = (item.Str("ccy") ?? "").ToUpperInvariant();
        var chain = NullIfEmpty(item.Str("chain"));
        var txId = NullIfEmpty(item.Str("txId"));
        var to = NullIfEmpty(item.Str("to"));
        var from = NullIfEmpty(item.Str("from"));
        var fromWdId = NullIfEmpty(item.Str("fromWdId"));
        // The type filter (3 internal, 4 on-chain) is not documented as a response field; use it when it is
        // there. Otherwise: only transfers from another OKX user carry the sender's account (from) or
        // withdrawal id (fromWdId), and only on-chain deposits carry the receiving address (to).
        var isInternal = item.Str("type") switch
        {
            "3" => true,
            "4" => false,
            _ => fromWdId is not null || from is not null || to is null
        };
        var areaCode = NullIfEmpty(item.Str("areaCodeFrom"))?.TrimStart('+');
        return new DepositRecord
        {
            DepositId = item.RequiredStr("depId"),
            Asset = asset,
            // Not documented for transfers between users: passed on when OKX names it, never filled in.
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amt") ?? 0m,
            State = MapState(state),
            RawStatus = state,
            IsInternal = isInternal,
            TxId = txId,
            Address = isInternal ? null : to,
            // The record has no tag or memo field.
            Memo = null,
            From = from is null ? null : areaCode is null ? from : $"+{areaCode} {from}",
            Timestamp = Json.FromMs(item.Long("ts") ?? 0)
        };
    }

    // 0 waiting for confirmation, 1 credited (cannot be withdrawn yet), 2 successful,
    // 8 deposits of the currency are suspended for now, 11 address blacklist, 12 account or deposit frozen,
    // 13 sub-account deposit interception, 14 KYC limit, 17 waiting for the travel-rule vendor.
    internal static DepositState MapState(string? state) => state switch
    {
        "2" => DepositState.Settled,
        "1" => DepositState.Processing,
        "0" => DepositState.Pending,
        // Nothing for the account owner to do: OKX credits these once it takes deposits of the currency again.
        "8" => DepositState.Pending,
        "11" or "12" or "13" or "14" or "17" => DepositState.Held,
        _ => DepositState.Pending
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // Funding account: deposits arrive there and withdrawals leave from there.
        var filter = assets is { Count: > 0 and <= MaxBalanceFilter }
            ? string.Join(',', assets.Select(a => a.ToUpperInvariant()))
            : null;
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/asset/balances", [new("ccy", filter)], null, cancellationToken).ConfigureAwait(false);
        return data.Items()
            .Select(b => new AssetBalance((b.Str("ccy") ?? "").ToUpperInvariant(), b.Dec("availBal") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsWithdrawal)
            throw new NotSupportedException("OKX Europe only takes API withdrawals that name the recipient, which a sweep does not.");
        // The client id is what finds the withdrawal again when the answer to this request is lost.
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var data = await SignedAsync(HttpMethod.Post, "/api/v5/asset/withdrawal", [], WithdrawBody(request), cancellationToken).ConfigureAwait(false);
        // OKX accepted the request at this point. An answer without the withdrawal's id does not say what
        // became of it, and it is no refusal either: the client id finds the withdrawal.
        return new WithdrawalResult(NullIfEmpty(data.Items().FirstOrDefault().Str("wdId"))
            ?? throw UnknownOutcome("OKX accepted the withdrawal request without naming the withdrawal. Look it up by its client id before sending again."));
    }

    public const string DividedDestinationText =
        "OKX takes the address and the memo of a withdrawal as one text with a colon between them. " +
        "With a colon inside the address or the memo OKX could divide the two at another place, so this withdrawal is not asked of OKX.";

    /// <summary>
    /// OKX takes address and memo as one text, "address:memo". Without a memo the address goes as it is,
    /// whatever it holds. With a memo, a colon inside the address or inside the memo would leave more than
    /// one place to divide the text at, and a memo read wrongly is money that does not arrive: such a pair
    /// is not sent.
    /// </summary>
    public static string? DestinationProblem(string address, string? memo) =>
        !string.IsNullOrEmpty(memo) && (address.Contains(':') || memo.Contains(':')) ? DividedDestinationText : null;

    internal static string WithdrawBody(WithdrawalRequest request)
    {
        if (DestinationProblem(request.Address, request.Memo) is { } problem)
            throw new ArgumentException(problem, nameof(request));
        // OKX writes addresses of tag coins as "address:tag".
        var toAddr = string.IsNullOrEmpty(request.Memo) ? request.Address : $"{request.Address}:{request.Memo}";
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("ccy", request.Asset.ToUpperInvariant());
            // The fee is not part of the amount: OKX takes the chain's fixed fee on top of it.
            w.WriteString("amt", request.Amount.Inv());
            w.WriteString("dest", "4"); // 4 = on-chain
            w.WriteString("toAddr", toAddr);
            w.WriteString("chain", request.Chain);
            w.WriteString("clientId", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads one withdrawal from the withdrawal history, by OKX's id or by the client id of the request.
    /// Null only when OKX was asked for exactly this client id and listed nothing.
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        var byId = !string.IsNullOrWhiteSpace(withdrawalId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        // No currency filter and no time range: the id alone decides, so nothing else can make the lookup miss.
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/asset/withdrawal-history",
            [byId ? new("wdId", withdrawalId) : new("clientId", clientId)], null, cancellationToken).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array)
            throw UnknownOutcome("OKX answered a withdrawal lookup with something else than a list.");
        var (rows, empty) = RowsFor(data, byId ? "wdId" : "clientId", byId ? withdrawalId! : clientId);
        if (rows.Count > 0)
        {
            // The client id is a lookup key, not a guard: OKX does not say that it turns a second withdrawal
            // under the same id down. Two of them can't be told apart here.
            if (DistinctIds(rows, "wdId") > 1)
                throw UnknownOutcome("More than one OKX withdrawal carries this client id.");
            return ReadListed(() => ParseWithdrawal(rows[0]), "withdrawal");
        }
        // Rows of other withdrawals mean the filter did not work and say nothing about the one asked for.
        if (!empty)
            throw UnknownOutcome("OKX answered a withdrawal lookup with other withdrawals only, so it cannot be told whether the withdrawal exists.");
        // OKX gave this id out itself, so the withdrawal exists even when the history does not list it.
        if (byId)
            return new WithdrawalStatus { WithdrawalId = withdrawalId!, State = WithdrawalState.Unknown, RawStatus = NotListed };
        // "Not known" lets the caller send the withdrawal again, so it is only said here: asked for exactly
        // this client id, OKX listed nothing. How soon OKX lists a withdrawal it has taken is not verified live.
        return null;
    }

    /// <summary>Raw status of a request that OKX named itself and that its answer to a lookup does not hold.</summary>
    internal const string NotListed = ExchangeLookup.NotListed;

    internal static WithdrawalStatus ParseWithdrawal(JsonElement row)
    {
        var state = row.Str("state") ?? "";
        var asset = row.Str("ccy");
        var feeAsset = NullIfEmpty(row.Str("feeCcy"));
        return new WithdrawalStatus
        {
            WithdrawalId = row.RequiredStr("wdId"),
            State = MapWithdrawalState(state),
            TxId = NullIfEmpty(row.Str("txId")),
            // Only a fee in the withdrawn currency can be given in units of the asset.
            Fee = feeAsset is null || string.Equals(feeAsset, asset, StringComparison.OrdinalIgnoreCase) ? row.Dec("fee") : null,
            // Without the fee: OKX takes it on top.
            Amount = row.Dec("amt"),
            RawStatus = state,
            Asset = NullIfEmpty(asset)?.ToUpperInvariant(),
            Address = NullIfEmpty(row.Str("to")),
            // One of the three, by the currency; a currency without one lists none.
            Memo = NullIfEmpty(row.Str("tag")) ?? NullIfEmpty(row.Str("pmtId")) ?? NullIfEmpty(row.Str("memo")),
            ClientId = NullIfEmpty(row.Str("clientId"))
        };
    }

    // Ends: 2 success, -1 failed, -2 canceled. On its way: 0 waiting withdrawal, 1 broadcasting,
    // 4, 5, 6, 8, 9 and 12 waiting manual review, 7 approved, 10 waiting transfer, 15 pending transaction
    // validation, 16 delayed by local law, 17 waiting for the travel-rule vendor, 19 not enough in the hot
    // wallet, -3 canceling (not canceled yet, so it may still go out).
    internal static WithdrawalState MapWithdrawalState(string? state) => state switch
    {
        "2" => WithdrawalState.Completed,
        "-1" or "-2" => WithdrawalState.Failed,
        "0" or "1" or "4" or "5" or "6" or "7" or "8" or "9" or "10" or "12" or "15" or "16" or "17" or "19" or "-3" => WithdrawalState.Pending,
        _ => WithdrawalState.Unknown
    };

    // Deposits arrive in the funding account and withdrawals leave from it, spot orders trade from the trading
    // account. A sale therefore needs a transfer before it and one after it.
    public override bool SupportsTrading => true;
    public override bool HasSeparateTradingWallet => true;

    private const string FundingAccount = "6";
    private const string TradingAccount = "18";
    private const string InstrumentsPath = "/api/v5/account/instruments";
    // "Order does not exist": what the order lookup answers for an order OKX does not know. Not verified live.
    private const string NoSuchOrder = "51603";

    /// <summary>
    /// How long an order request stays good. OKX takes a request whose timestamp is up to 30 seconds old, and
    /// a client order id only keeps a second order out while the first is still open. The order therefore
    /// carries a deadline of its own (the <c>expTime</c> header), after which OKX is to turn it down instead of
    /// placing it late. Only after this time does "no such order" from <see cref="GetOrderAsync"/> prove that
    /// the order was never placed. Not verified live.
    /// </summary>
    internal static readonly TimeSpan OrderDeadline = TimeSpan.FromSeconds(5);

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var wantedBase = baseAsset.Trim().ToUpperInvariant();
        var wantedQuote = quoteAsset.Trim().ToUpperInvariant();

        // The account's own instrument list, not the public one: it leaves out what the account's site does
        // not offer (OKX Europe has no USDT markets). Spot instruments are named BASE-QUOTE.
        JsonElement data;
        try
        {
            data = await SignedAsync(HttpMethod.Get, InstrumentsPath,
                [new("instType", "SPOT"), new("instId", $"{wantedBase}-{wantedQuote}")], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (TurnedDown(ex))
        {
            // How OKX answers for an instrument the account does not have is not documented. The whole list
            // is, and it tells a missing market from a request that went wrong.
            data = await SignedAsync(HttpMethod.Get, InstrumentsPath, [new("instType", "SPOT")], null, cancellationToken).ConfigureAwait(false);
        }
        var row = data.Items().FirstOrDefault(i =>
            string.Equals(i.Str("baseCcy"), wantedBase, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.Str("quoteCcy"), wantedQuote, StringComparison.OrdinalIgnoreCase));
        if (row.ValueKind != JsonValueKind.Object || ParseMarket(row) is not { } market)
            return null;

        var config = await SignedAsync(HttpMethod.Get, "/api/v5/account/config", [], null, cancellationToken).ConfigureAwait(false);
        return MaySellInCash(config.Items().FirstOrDefault()) ? market : null;
    }

    /// <summary>
    /// Whether a plain spot sale is safe on the account. Orders are placed in cash mode, which is what spot
    /// uses in Spot mode (acctLv 1) and Futures mode (2). In the two margin modes (3 multi-currency, 4
    /// portfolio) spot is traded in cross mode, which can borrow. Every other answer, a missing one included,
    /// is not sold for either: an account mode this code does not know is not traded on a guess.
    /// </summary>
    internal static bool MaySellInCash(JsonElement config)
    {
        if (config.Str("acctLv") is not ("1" or "2"))
            return false;
        // Spot mode can be allowed to borrow (enableSpotBorrow). A sale must never open a loan, so an account
        // with borrowing switched on is not sold for, and neither is one whose answer here can't be read. An
        // account that does not report the field at all is taken as not borrowing. Not verified live.
        return config.Str("enableSpotBorrow") is null || config.Bool("enableSpotBorrow") == false;
    }

    /// <summary>Reads one row of the instrument list. Null when the instrument is not open for trading.</summary>
    internal static SpotMarket? ParseMarket(JsonElement row)
    {
        // Everything but live (suspend, preopen, post_only, test...) takes no market order.
        if (!string.Equals(row.Str("state"), "live", StringComparison.Ordinal))
            return null;
        if (row.Str("instType") is { Length: > 0 } type && type != "SPOT")
            return null;
        var quote = row.RequiredStr("quoteCcy").ToUpperInvariant();
        return new SpotMarket
        {
            Symbol = row.RequiredStr("instId"),
            Base = row.RequiredStr("baseCcy").ToUpperInvariant(),
            Quote = quote,
            MinAmount = Positive(row.Dec("minSz")),
            // OKX has no minimum order value, only the minimum size.
            MinValue = null,
            AmountStep = Positive(row.Dec("lotSz")),
            // OKX publishes no limit in units of the base asset for a spot market order.
            MaxAmount = null,
            MaxValue = MaxMarketValue(row, quote)
        };
    }

    /// <summary>
    /// The largest value of one market order. OKX gives it twice: maxMktSz ("the quantity in USDT" for spot)
    /// and maxMktAmt ("Max USD amount for a single market order"); the sample in its documentation fills only
    /// the second. Both are dollar figures whatever the quote asset of the market is, so they are passed on
    /// only for a quote of USDT or USD, where one dollar is taken as one unit of the quote. For any other
    /// quote the limit can't be given in the quote asset; OKX still refuses an order above it.
    /// </summary>
    private static decimal? MaxMarketValue(JsonElement row, string quote)
    {
        if (quote is not ("USDT" or "USD"))
            return null;
        var size = Positive(row.Dec("maxMktSz"));
        var amount = Positive(row.Dec("maxMktAmt"));
        return size is null ? amount : amount is null ? size : Math.Min(size.Value, amount.Value);
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        var filter = assets is { Count: > 0 and <= MaxBalanceFilter }
            ? string.Join(',', assets.Select(a => a.ToUpperInvariant()))
            : null;
        var data = await SignedAsync(HttpMethod.Get, "/api/v5/account/balance", [new("ccy", filter)], null, cancellationToken).ConfigureAwait(false);
        // One row for the account, with one entry per currency in details.
        return data.Items()
            .SelectMany(account => account.Arr("details"))
            .Select(b => new AssetBalance((b.Str("ccy") ?? "").ToUpperInvariant(), b.Dec("availBal") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    public override async Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        if (request.From == request.To)
            throw new ArgumentException("A transfer needs two different wallets.", nameof(request));
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to transfer must be positive.");
        JsonElement data;
        try
        {
            data = await SignedAsync(HttpMethod.Post, "/api/v5/asset/transfer", [], TransferBody(request), cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (TurnedDown(ex))
        {
            // OKX on this call: "The success or failure of the request does not necessarily reflect the actual
            // transfer result." A failure answer is therefore no proof that nothing moved. Only an answer that
            // shows OKX never took the request up (the key, the signature, the rate limit) is a refusal.
            throw ex.WithMessage(ex.ExchangeMessage, outcomeUnknown: true);
        }
        // For the same reason an accepted transfer is never reported as done here: the state call says how it
        // ended. An answer that does not name the transfer says even less, and it is no refusal either.
        var transferId = NullIfEmpty(data.Items().FirstOrDefault().Str("transId"))
            ?? throw UnknownOutcome("OKX accepted the transfer request without naming the transfer. Look it up by its client id before moving the funds again.");
        return new WalletTransferResult(transferId, WalletTransferState.Pending);
    }

    internal static string TransferBody(WalletTransferRequest request)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("type", "0"); // 0 = within this account
            w.WriteString("ccy", request.Asset.ToUpperInvariant());
            w.WriteString("amt", Digits.Plain(request.Amount));
            w.WriteString("from", AccountCode(request.From));
            w.WriteString("to", AccountCode(request.To));
            w.WriteString("clientId", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string AccountCode(WalletKind wallet) => wallet switch
    {
        WalletKind.Funding => FundingAccount,
        WalletKind.Trading => TradingAccount,
        _ => throw new ArgumentOutOfRangeException(nameof(wallet))
    };

    /// <summary>
    /// Reads the state of a transfer. OKX keeps it for two weeks. Never null: OKX documents no answer that
    /// means "there is no such transfer", and says of the transfer call that its answer need not reflect what
    /// happened. An answer without the transfer is <see cref="WalletTransferState.Unknown"/>, and the caller
    /// looks at the balances. A lookup that failed for another reason (the key, a rate limit, a fault at OKX)
    /// is an error and can be asked again.
    /// </summary>
    public override async Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        var byId = !string.IsNullOrWhiteSpace(transferId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var cannotTell = new WalletTransferResult(byId ? transferId : null, WalletTransferState.Unknown);
        JsonElement data;
        try
        {
            data = await SignedAsync(HttpMethod.Get, "/api/v5/asset/transfer-state",
                [byId ? new("transId", transferId) : new("clientId", clientId), new("type", "0")], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (MayMeanUnknownToOkx(ex))
        {
            // The code OKX uses for a transfer it does not know is not documented, so this may be it, and it
            // may as well be something else. Neither "no such transfer" nor a state can be read from it.
            return cannotTell;
        }
        var (rows, _) = RowsFor(data, byId ? "transId" : "clientId", byId ? transferId! : clientId);
        // Nothing listed, only other transfers, or two transfers under one client id (OKX does not say that it
        // turns a repeated client id down): none of these tells where the transfer stands. An empty list is
        // no proof of absence either, since a transfer may be listed only after OKX has worked on it.
        if (rows.Count == 0 || DistinctIds(rows, "transId") > 1)
            return cannotTell;
        return new WalletTransferResult(NullIfEmpty(rows[0].Str("transId")) ?? transferId, MapTransferState(rows[0].Str("state")));
    }

    // The documentation shows "success"; "pending" and "failed" are the other two values it is known to
    // return. Anything else can't be placed.
    internal static WalletTransferState MapTransferState(string? state) => state switch
    {
        "success" => WalletTransferState.Done,
        "pending" => WalletTransferState.Pending,
        "failed" => WalletTransferState.Failed,
        _ => WalletTransferState.Unknown
    };

    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to sell must be positive.");
        var data = await SignedAsync(HttpMethod.Post, "/api/v5/trade/order", [], SellBody(request), cancellationToken, OrderDeadline).ConfigureAwait(false);
        // The answer only says that the order was taken; what it sold is read with GetOrderAsync. An answer
        // without the order's id does not say what became of the order, and it is no refusal either: the
        // client id finds the order.
        var orderId = NullIfEmpty(data.Items().FirstOrDefault().Str("ordId"))
            ?? throw UnknownOutcome("OKX accepted the order without naming it. Look the order up by its client id before selling again.");
        return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending };
    }

    internal static string SellBody(SpotSellRequest request)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("instId", request.Market.Symbol);
            w.WriteString("tdMode", "cash"); // plain spot: nothing is borrowed
            w.WriteString("side", "sell");
            w.WriteString("ordType", "market");
            w.WriteString("sz", Digits.Plain(request.Amount));
            w.WriteString("tgtCcy", "base_ccy"); // sz is an amount of the base asset
            // Without this OKX sells less when the balance is short. Refusing keeps "sell exactly this much".
            w.WriteBoolean("banAmend", true);
            w.WriteString("clOrdId", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads one order, by OKX's id or by the client id of the request. Null only when OKX was asked for
    /// exactly this client id and answered that the order does not exist; before
    /// <see cref="OrderDeadline"/> has passed since the order was sent, that answer is not final.
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        var byId = !string.IsNullOrWhiteSpace(orderId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        // An id OKX gave out itself belongs to an order that exists, also when the lookup does not hold it
        // (not yet, or not any more). It is never "missing": the caller keeps asking.
        var notListed = byId ? new SpotOrderResult { OrderId = orderId!, State = SpotOrderState.Pending, RawStatus = NotListed } : null;
        JsonElement data;
        try
        {
            data = await SignedAsync(HttpMethod.Get, "/api/v5/trade/order",
                [new("instId", market.Symbol), byId ? new("ordId", orderId) : new("clOrdId", clientId)], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.Code == NoSuchOrder)
        {
            // Asked by the client id, this is the one answer that says there is no such order: null.
            return notListed;
        }
        if (data.ValueKind != JsonValueKind.Array)
            throw UnknownOutcome("OKX answered an order lookup with something else than a list.");
        var (rows, empty) = RowsFor(data, byId ? "ordId" : "clOrdId", byId ? orderId! : clientId);
        if (rows.Count == 0)
        {
            if (empty && byId)
                return notListed;
            // An empty list is not how OKX says "order does not exist", and rows of other orders mean the
            // filter did not work. "Not known" lets the caller sell again, so it is not read into either.
            throw UnknownOutcome(empty
                ? "OKX answered an order lookup with neither the order nor the answer for an order it does not know."
                : "OKX answered an order lookup with other orders only, so it cannot be told whether the order exists.");
        }
        // A client order id is free again once its order has ended, and OKX says that the lookup then shows
        // the latest order only. Should it ever show two, they can't be told apart here.
        if (DistinctIds(rows, "ordId") > 1)
            throw UnknownOutcome("More than one OKX order carries this client order id.");
        var row = rows[0];
        if (byId && !string.IsNullOrWhiteSpace(clientId) && row.Str("clOrdId") is { Length: > 0 } listed
            && !string.Equals(listed, clientId, StringComparison.Ordinal))
            throw UnknownOutcome($"OKX order {orderId} does not carry the client order id it was asked about.");
        return ReadListed(() => ParseOrder(row), "order");
    }

    internal static SpotOrderResult ParseOrder(JsonElement row)
    {
        var state = row.Str("state");
        var sold = row.Dec("accFillSz");
        // "" while nothing is filled.
        var price = row.Dec("avgPx");
        var fee = row.Dec("fee");
        var mapped = MapOrderState(state, sold);
        // An order that sold something has a price. Without one the proceeds are not known, and a sale is
        // never reported as done with nothing received: it stays pending and the caller keeps asking.
        if (mapped == SpotOrderState.Done && price is not > 0m)
            mapped = SpotOrderState.Pending;
        return new SpotOrderResult
        {
            OrderId = row.RequiredStr("ordId"),
            State = mapped,
            Sold = sold ?? 0m,
            // OKX reports no total in the quote asset, only the average price of the fills. Filled size
            // times that average is therefore an approximation of what was received, as exact as the
            // average OKX gives.
            Received = (sold ?? 0m) * (price ?? 0m),
            // OKX writes a fee it charged as a negative number and a rebate as a positive one.
            Fee = fee is { } signed ? 0m - signed : null,
            FeeAsset = fee is null ? null : NullIfEmpty(row.Str("feeCcy"))?.ToUpperInvariant(),
            RawStatus = state
        };
    }

    // live and partially_filled are still working. filled, canceled and mmp_canceled are ends: a market order
    // the book could only fill in part ends canceled, with what it sold in accFillSz. "Nothing sold" is only
    // said when OKX reports a zero, never for a missing figure, because it lets the caller sell again.
    internal static SpotOrderState MapOrderState(string? state, decimal? sold) => state switch
    {
        "filled" or "canceled" or "mmp_canceled" when sold is > 0m => SpotOrderState.Done,
        "canceled" or "mmp_canceled" when sold is 0m => SpotOrderState.Failed,
        _ => SpotOrderState.Pending
    };

    /// <summary>
    /// The rows of a lookup answer that carry the id that was asked for. <c>Empty</c> is true only for a list
    /// without any row; an answer that is no list has neither.
    /// </summary>
    private static (IReadOnlyList<JsonElement> Rows, bool Empty) RowsFor(JsonElement data, string field, string wanted)
    {
        if (data.ValueKind != JsonValueKind.Array)
            return ([], false);
        var all = data.EnumerateArray().ToArray();
        return (all.Where(row => string.Equals(row.Str(field), wanted, StringComparison.Ordinal)).ToArray(), all.Length == 0);
    }

    /// <summary>How many different requests the rows stand for, going by OKX's own id of each.</summary>
    private static int DistinctIds(IReadOnlyList<JsonElement> rows, string idField) =>
        rows.Select(row => row.Str(idField) ?? "").Distinct(StringComparer.Ordinal).Count();

    /// <summary>
    /// True when OKX turned a request down for what was asked, as opposed to a rate limit, a problem with the
    /// key, a fault on its side or an answer that could not be read.
    /// </summary>
    private static bool TurnedDown(ExchangeApiException ex) =>
        !ex.OutcomeUnknown && !ex.IsRateLimited && !ex.IsAuthenticationError;

    /// <summary>
    /// True when a failed lookup may be OKX's way of saying that it does not know what was asked for: OKX
    /// turned the request down with a code that is about the thing asked for. The codes 50000 to 50999 are
    /// its general and API classes (the request itself, the key, the system); they say nothing about that
    /// thing, so such a lookup simply failed.
    /// </summary>
    private static bool MayMeanUnknownToOkx(ExchangeApiException ex) =>
        TurnedDown(ex) && ex.Code is { Length: > 0 } code && !(code.Length == 5 && code.StartsWith("50", StringComparison.Ordinal));

    /// <summary>
    /// Sends a signed request and returns the answer's <c>data</c>. The signature covers
    /// timestamp + METHOD + path with query + body.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> query, string? body,
        CancellationToken cancellationToken, TimeSpan? goodFor = null)
    {
        RequireKeyThatCanBeSent();
        RequirePassphraseThatCanBeSent();
        var queryString = RequestSigner.BuildQuery(query);
        var requestPath = queryString.Length == 0 ? path : $"{path}?{queryString}";
        var now = Time.GetUtcNow();
        var timestamp = RequestSigner.OkxTimestamp(now);
        var signature = RequestSigner.Okx(Credentials.ApiSecret, timestamp, method.Method, requestPath, body ?? "");
        using var request = new HttpRequestMessage(method, MakeUri(requestPath));
        // Without validation, so a malformed value can never end up in an exception message.
        request.Headers.TryAddWithoutValidation("OK-ACCESS-KEY", Credentials.ApiKey);
        request.Headers.TryAddWithoutValidation("OK-ACCESS-SIGN", signature);
        request.Headers.TryAddWithoutValidation("OK-ACCESS-TIMESTAMP", timestamp);
        request.Headers.TryAddWithoutValidation("OK-ACCESS-PASSPHRASE", Credentials.Passphrase);
        // The deadline of an order request, in Unix milliseconds. It is not part of the signature. OKX reads
        // it on the calls that place or amend orders only.
        if (goodFor is { } span)
            request.Headers.TryAddWithoutValidation("expTime", now.Add(span).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        if (body is not null)
            request.Content = JsonBody(body);
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("data") ?? default;
    }

    protected override (string? Code, string Message) ReadError(JsonElement root)
    {
        var failed = FailedRow(root);
        var message = NullIfEmpty(failed.Str("sMsg")) ?? NullIfEmpty(root.Str("msg"));
        // Batch-style answers put the reason in data[].sMsg.
        message ??= (root.Obj("data") ?? default).Items().Select(d => NullIfEmpty(d.Str("sMsg"))).FirstOrDefault(m => m is not null);
        // An error text is shown to people and logged; it must never carry any part of the key.
        return (NullIfEmpty(failed.Str("sCode")) ?? root.Str("code"), Credentials.Redact(message ?? ExchangeWords.NoMessage));
    }

    /// <summary>OKX answers HTTP 200 with a non-zero <c>code</c> when a request fails.</summary>
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        var code = NullIfEmpty(FailedRow(root).Str("sCode")) ?? root.Str("code");
        if (code is null || code == "0")
            return null;
        var (_, message) = ReadError(root);
        return (code, message, StatusFor(code));
    }

    // Order calls answer per order: the top level only says that something failed, the row says what in
    // sCode and sMsg. A row's sCode of 0 means that order went through.
    private static JsonElement FailedRow(JsonElement root) =>
        (root.Obj("data") ?? default).Items().FirstOrDefault(d => d.Str("sCode") is { Length: > 0 } code && code != "0");

    // A few well-known codes, so callers can tell rate limits and key problems apart.
    private static HttpStatusCode? StatusFor(string code) => code switch
    {
        "50011" or "50061" => HttpStatusCode.TooManyRequests,
        "50100" or "50101" or "50103" or "50104" or "50105" or "50111" or "50113" => HttpStatusCode.Unauthorized,
        "50110" => HttpStatusCode.Forbidden,
        _ => null
    };

    /// <summary>
    /// OKX's own words for "nobody knows what became of the request": 50004, "Endpoint request timeout (does
    /// not indicate success or failure of order, please check order status)". 50001 (service temporarily
    /// unavailable), 50005 (API offline or unavailable), 50013 (system busy) and 50026 (system error) do not
    /// say that the request was turned down either, so they are not read as refusals. Not verified live: the
    /// codes and their texts are those of OKX's error list as open-source clients quote it.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code) || code is "50001" or "50004" or "50005" or "50013" or "50026";
}
