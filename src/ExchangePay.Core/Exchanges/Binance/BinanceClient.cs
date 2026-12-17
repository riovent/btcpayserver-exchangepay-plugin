using System.Globalization;
using System.Net;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Binance;

/// <summary>
/// binance.com Wallet API (/sapi) and, for selling, the spot order calls (/api/v3). Binance TR and Binance.US
/// are different exchanges with different APIs and are not covered. An order and a withdrawal are sent once
/// and never again by this class; what an answer leaves open is reported as an open outcome, never as a refusal.
/// </summary>
public sealed class BinanceClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(BinanceExchange.Descriptor, http, options, time)
{
    // The API rejects ranges of 90 days or more.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(89);
    internal const int PageSize = 1000;
    private const int RecvWindow = 10_000;

    /// <summary>
    /// How long a request that moves money stays valid, in milliseconds. Binance does not refuse a client id
    /// it has seen before, so a request that is still on its way when its answer is given up on could take
    /// effect after a lookup has already said "no such order". The short window closes that gap: Binance
    /// turns a request down that reaches it, or its matching engine, later than this. It is also the window
    /// Binance recommends ("5000 or less").
    /// </summary>
    internal const int MoneyRecvWindow = 5_000;

    public override bool SupportsWithdrawal => true;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        var restrictions = await SignedAsync(HttpMethod.Get, "/sapi/v1/account/apiRestrictions", [], cancellationToken).ConfigureAwait(false);
        string? uid = null;
        try
        {
            var account = await SignedAsync(HttpMethod.Get, "/api/v3/account", [new("omitZeroBalances", "true")], cancellationToken).ConfigureAwait(false);
            uid = NullIfEmpty(account.Str("uid"));
        }
        catch (ExchangeApiException)
        {
            // A key without spot access still works for deposits; the account is then told apart by its key.
        }
        return new AccountInfo { AccountId = uid, Permissions = ParsePermissions(restrictions) };
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement r)
    {
        var trade = new[]
        {
            "enableSpotAndMarginTrading", "enableMargin", "enableFutures", "enableVanillaOptions",
            "enablePortfolioMarginTrading", "enableFixApiTrade"
        }.Any(f => r.Bool(f) == true);
        var notes = new List<string>();
        if (r.Bool("enableInternalTransfer") == true || r.Bool("permitsUniversalTransfer") == true)
            notes.Add("The key may move funds between accounts.");
        return new KeyPermissionReport
        {
            CanRead = r.Bool("enableReading"),
            CanTrade = trade,
            CanWithdraw = r.Bool("enableWithdrawals"),
            IpRestricted = r.Bool("ipRestrict"),
            Notes = notes
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        var config = await SignedAsync(HttpMethod.Get, "/sapi/v1/capital/config/getall", [], cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(config, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement config, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        foreach (var coin in config.Items())
        {
            var asset = coin.Str("coin")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(asset) || coin.Bool("isLegalMoney") == true)
                continue;
            var assetName = DisplayText(coin.Str("name"));
            // The default network first, so it wins when two codes mean the same network (BTC and SEGWITBTC).
            foreach (var n in coin.Arr("networkList").OrderByDescending(n => n.Bool("isDefault") == true))
            {
                var chain = n.Str("network");
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                if (string.IsNullOrEmpty(chain) || chain.Equals("LIGHTNING", StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = chain,
                    NetworkId = chains.Resolve(asset, chain),
                    ChainName = DisplayText(n.Str("name")),
                    AssetName = assetName,
                    DepositEnabled = n.Bool("depositEnable") ?? false,
                    WithdrawEnabled = n.Bool("withdrawEnable") ?? false,
                    MinDeposit = Positive(n.Dec("depositDust")),
                    Confirmations = (int?)n.Long("minConfirm"),
                    WithdrawFee = n.Dec("withdrawFee"),
                    WithdrawMin = n.Dec("withdrawMin"),
                    WithdrawMax = Positive(n.Dec("withdrawMax")),
                    WithdrawPrecision = Decimals(n.Dec("withdrawIntegerMultiple")),
                    MemoRequired = n.Bool("withdrawTag") ?? n.Bool("sameAddress"),
                    ContractAddress = NullIfEmpty(n.Str("contractAddress"))
                });
            }
        }
        return KeepFirstPerNetwork(result);
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var r = await SignedAsync(HttpMethod.Get, "/sapi/v1/capital/deposit/address",
            [new("coin", asset), new("network", chain)], cancellationToken).ConfigureAwait(false);
        var address = r.Str("address");
        if (string.IsNullOrWhiteSpace(address))
            throw new ExchangeApiException(Exchange, null, null, $"Binance returned no deposit address for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = address,
            Memo = NullIfEmpty(r.Str("tag"))
        };
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Without a coin filter one request returns every asset.
        var result = new Dictionary<string, DepositRecord>();
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            var pages = Pages(PageSize);
            for (var offset = 0; ; offset += PageSize)
            {
                pages.Next();
                var page = await SignedAsync(HttpMethod.Get, "/sapi/v1/capital/deposit/hisrec",
                [
                    new("startTime", start.ToUnixTimeMilliseconds().Inv()),
                    new("endTime", end.ToUnixTimeMilliseconds().Inv()),
                    new("offset", offset.Inv()),
                    new("limit", PageSize.Inv())
                ], cancellationToken).ConfigureAwait(false);
                var count = 0;
                foreach (var item in page.Items())
                {
                    count++;
                    var record = ParseDeposit(item, Chains);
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
        var status = item.Long("status") ?? -1;
        var txId = NullIfEmpty(item.Str("txId"));
        var asset = (item.Str("coin") ?? "").ToUpperInvariant();
        var chain = NullIfEmpty(item.Str("network"));
        var isInternal = item.Long("transferType") == 1 ||
                         (txId?.StartsWith("Off-chain transfer", StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (txId?.StartsWith("Internal transfer", StringComparison.OrdinalIgnoreCase) ?? false);
        var state = MapStatus(status);
        // Deposits waiting for travel-rule information are credited only after the account owner answers.
        if (item.Long("travelRuleStatus") == 1 && state != DepositState.Settled && state != DepositState.Failed)
            state = DepositState.Held;
        return new DepositRecord
        {
            DepositId = item.RequiredStr("id"),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amount") ?? 0m,
            State = state,
            RawStatus = status.Inv(),
            IsInternal = isInternal,
            TxId = txId,
            Address = NullIfEmpty(item.Str("address")),
            Memo = NullIfEmpty(item.Str("addressTag")),
            From = NullIfEmpty(item.Str("sourceAddress")),
            Timestamp = Json.FromMs(item.Long("insertTime") ?? 0)
        };
    }

    // 0 pending, 1 success, 2 rejected, 6 credited but cannot withdraw, 7 wrong deposit, 8 waiting user confirm.
    internal static DepositState MapStatus(long status) => status switch
    {
        1 => DepositState.Settled,
        6 => DepositState.Processing,
        0 => DepositState.Pending,
        2 => DepositState.Failed,
        7 or 8 => DepositState.Held,
        _ => DepositState.Pending
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // Spot wallet: Binance credits deposits there unless the account changed its default wallet.
        var r = await SignedAsync(HttpMethod.Post, "/sapi/v3/asset/getUserAsset",
            assets is { Count: 1 } ? [new("asset", assets.First())] : [], cancellationToken).ConfigureAwait(false);
        return r.Items()
            .Select(a => new AssetBalance((a.Str("asset") ?? "").ToUpperInvariant(), a.Dec("free") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    /// <summary>
    /// Asks Binance to send funds from the Spot wallet. The request goes out once. Binance does not refuse a
    /// client id it has seen before (it is a key to look the withdrawal up by, nothing more), so a request
    /// whose answer was lost is looked up with <see cref="GetWithdrawalAsync"/> and never sent again on the
    /// strength of that id.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var r = await SignedAsync(HttpMethod.Post, "/sapi/v1/capital/withdraw/apply",
        [
            new("coin", request.Asset),
            new("withdrawOrderId", request.ClientId),
            new("network", request.Chain),
            new("address", request.Address),
            new("addressTag", string.IsNullOrEmpty(request.Memo) ? null : request.Memo),
            new("amount", request.Amount.Inv()),
            new("walletType", "0")
        ], cancellationToken, MoneyRecvWindow).ConfigureAwait(false);
        // Binance took the request. An answer that does not name the withdrawal is no refusal.
        return new WithdrawalResult(NullIfEmpty(r.Str("id"))
            ?? throw UnknownOutcome("Binance accepted the withdrawal request without naming the withdrawal. Look it up by its client id before sending again."));
    }

    /// <summary>
    /// Where a withdrawal stands, read from the withdrawal history.
    /// <para>
    /// By Binance's own id: the id was given out by Binance when it took the request, so a history that
    /// does not show it is never read as "no such withdrawal". The answer is then
    /// <see cref="WithdrawalState.Unknown"/>.
    /// </para>
    /// <para>
    /// By the client id: the history is asked for that id without a time range, which Binance documents as
    /// the last seven days. That covers <see cref="ExchangeLookup.ClientIdWindow"/> and has no clock of this
    /// machine in it. An empty answer is the whole answer, and only that is returned as null. Rows of other
    /// withdrawals mean the question was not answered, and two withdrawals under one client id cannot be told
    /// apart: both are "cannot tell". How soon an accepted withdrawal shows in the history is not documented
    /// (not verified live).
    /// </para>
    /// <para>
    /// The history is expensive: every call costs 18000 of the 180000 request weight a minute that Binance
    /// allows one account (UID) on the Wallet API, which the deposit polling draws on too. This class does
    /// not throttle. The caller has to space its lookups out, a few a minute at most.
    /// </para>
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        var byId = !string.IsNullOrWhiteSpace(withdrawalId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var id = byId ? withdrawalId!.Trim() : null;
        // No coin and no time filter: the id alone decides, so nothing else can make the lookup miss.
        var rows = await SignedAsync(HttpMethod.Get, "/sapi/v1/capital/withdraw/history",
            [byId ? new("idList", id) : new("withdrawOrderId", clientId)], cancellationToken).ConfigureAwait(false);
        if (rows.ValueKind != JsonValueKind.Array)
            throw UnknownOutcome("Binance answered a withdrawal lookup with something else than a list.");

        // Only a row that carries the id that was asked for is used, never a row the list happens to hold.
        JsonElement? found = null;
        var others = false;
        foreach (var row in rows.EnumerateArray())
        {
            var match = byId
                ? string.Equals(row.Str("id"), id, StringComparison.OrdinalIgnoreCase)
                : string.Equals(row.Str("withdrawOrderId"), clientId, StringComparison.Ordinal);
            if (!match)
            {
                others = true;
                continue;
            }
            // One withdrawal listed twice is told by its id. Two withdrawals under one client id are two
            // withdrawals, and which of them was asked about cannot be told.
            if (found is { } first && !string.Equals(first.Str("id"), row.Str("id"), StringComparison.OrdinalIgnoreCase))
                throw UnknownOutcome("More than one Binance withdrawal carries this client id.");
            found ??= row;
        }
        if (found is { } listed)
            return ReadListed(() => ParseWithdrawal(listed), "withdrawal");
        // Rows of other withdrawals mean the filter did not work and say nothing about the one asked for.
        if (others)
            throw UnknownOutcome("Binance answered a withdrawal lookup with other withdrawals only, so it cannot be told whether the withdrawal exists.");
        // An empty list. Asked by Binance's own id that is no proof of anything: the withdrawal exists.
        if (byId)
            return new WithdrawalStatus { WithdrawalId = id!, State = WithdrawalState.Unknown, RawStatus = ExchangeLookup.NotListed };
        // "Not known" lets the caller send the withdrawal again, so it is only said here: asked for exactly
        // this client id, Binance listed nothing.
        return null;
    }

    internal static WithdrawalStatus ParseWithdrawal(JsonElement row)
    {
        var status = row.Str("status");
        return new WithdrawalStatus
        {
            WithdrawalId = row.RequiredStr("id"),
            State = MapWithdrawalStatus(status),
            // "Off-chain transfer ..." when the address belongs to another Binance user.
            TxId = NullIfEmpty(row.Str("txId")),
            Fee = row.Dec("transactionFee"),
            Amount = row.Dec("amount"),
            RawStatus = status,
            Asset = NullIfEmpty(row.Str("coin"))?.ToUpperInvariant(),
            Address = NullIfEmpty(row.Str("address")),
            Memo = NullIfEmpty(row.Str("addressTag")),
            ClientId = NullIfEmpty(row.Str("withdrawOrderId"))
        };
    }

    // 0 email sent, 2 awaiting approval, 3 rejected, 4 processing, 6 completed. Older lists also had
    // 1 cancelled and 5 failure; today's documentation does not, and a wrong "failed" would send the funds a
    // second time, so they are not read as an end.
    internal static WithdrawalState MapWithdrawalStatus(string? status) => status switch
    {
        "6" => WithdrawalState.Completed,
        "3" => WithdrawalState.Failed,
        "0" or "2" or "4" => WithdrawalState.Pending,
        _ => WithdrawalState.Unknown
    };

    // What the gift card calls answer with for a request that was carried out, in "code".
    private const string GiftCardCarriedOut = "000000";

    /// <summary>
    /// What a gift card holds, by its Gift Card Number ("referenceNo"). The number is not the code that
    /// redeems the card, and the read takes nothing from it. Binance does not document what it answers for
    /// a card that was redeemed, has expired or never existed; anything but a card it calls valid is
    /// passed on as not valid, or as the refusal Binance gave.
    /// </summary>
    public override async Task<GiftCardCheck> CheckGiftCardAsync(string number, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(number);
        var root = await SignedAsync(HttpMethod.Get, "/sapi/v1/giftcard/verify", [new("referenceNo", number.Trim())], cancellationToken).ConfigureAwait(false);
        if (GiftCardData(root) is not { } data || data.Bool("valid") is not { } valid)
            throw new ExchangeApiException(Exchange, null, null, "Binance's answer about the gift card does not say whether the card is valid.");
        if (!valid)
            return new GiftCardCheck { Valid = false };
        var asset = NullIfEmpty(data.Str("token"))?.ToUpperInvariant();
        if (asset is null || data.Number("amount") is not { } amount || amount <= 0)
            throw new ExchangeApiException(Exchange, null, null, "Binance's answer about the gift card does not say what the card holds.");
        return new GiftCardCheck { Valid = true, Asset = asset, Amount = amount };
    }

    /// <summary>
    /// Redeems a gift card by its code. The request is sent once and has no id of its own: Binance has no
    /// call that lists what an account redeemed, so an answer that was lost stays open, and all that can be
    /// asked afterwards is whether the card's number is still valid. The code travels where every parameter
    /// of a signed request travels, in the address of the request; this library writes no address down, and
    /// no error repeats the code.
    /// </summary>
    public override async Task<GiftCardRedemption> RedeemGiftCardAsync(GiftCardRedemptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Code);
        var code = request.Code.Trim();
        return await WithoutRepeatingAsync(async () =>
        {
            var root = await SignedAsync(HttpMethod.Post, "/sapi/v1/giftcard/redeemCode",
            [
                new("code", code),
                // Binance counts wrong entries for each end user of a platform when it is told who they are.
                new("externalUid", NullIfEmpty(request.PayerReference))
            ], cancellationToken, MoneyRecvWindow).ConfigureAwait(false);
            var data = GiftCardData(root);
            var asset = NullIfEmpty(data?.Str("token"))?.ToUpperInvariant();
            // A success that does not say what was credited is no refusal: the card may be spent.
            if (asset is null || data?.Number("amount") is not { } amount || amount <= 0)
                throw UnknownOutcome("Binance answered the redemption without saying what was credited.");
            return new GiftCardRedemption { Asset = asset, Amount = amount, Reference = NullIfEmpty(data?.Str("referenceNo")) };
        }, code).ConfigureAwait(false);
    }

    /// <summary>
    /// The "data" of a gift card answer. These calls answer in an envelope of their own: "success" and the
    /// code "000000" for a request that was carried out, and otherwise the reason in "message". An envelope
    /// that says no is read like an error status with the same code: a refusal, unless the code is one of
    /// Binance's own for "nobody knows what became of the request".
    /// </summary>
    private JsonElement? GiftCardData(JsonElement root)
    {
        var code = root.Str("code");
        var data = root.Obj("data");
        if (root.Bool("success") != false && (data is not null || code is null or GiftCardCarriedOut))
            return data;
        var status = code switch
        {
            "-2014" or "-2015" or "-1002" => HttpStatusCode.Unauthorized,
            "-1003" or "-1015" => HttpStatusCode.TooManyRequests,
            _ => HttpStatusCode.BadRequest
        };
        var words = NullIfEmpty(root.Str("message")) ?? NullIfEmpty(root.Str("msg")) ?? ExchangeWords.NoMessage;
        throw new ExchangeApiException(Exchange, status, code, Credentials.Redact(words), IsOutcomeUnknown(status, code), answeredWith: HttpStatusCode.OK);
    }

    /// <summary>
    /// Binance documents four codes of its own for gift cards and none for a wrong, a redeemed or an
    /// expired code, so those come back as <see cref="GiftCardRefusal.Other"/>: a caller that counts wrong
    /// entries has to count them as well.
    /// </summary>
    public override GiftCardRefusal ReadGiftCardRefusal(ExchangeApiException refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return refusal.Code switch
        {
            // Too many wrong codes within 24 hours, and too many wrong numbers within an hour.
            "-18004" or "-18005" => GiftCardRefusal.LockedOut,
            // The amount is too small, and the card's token is not supported.
            "-18006" or "-18007" => GiftCardRefusal.NotAccepted,
            // The key, the address it came from or what it may do.
            "-2014" or "-2015" or "-1002" => GiftCardRefusal.KeyCannot,
            _ => base.ReadGiftCardRefusal(refusal)
        };
    }

    // Deposits are credited to the Spot wallet, spot orders trade from it and withdrawals are taken from it
    // (walletType 0), so nothing has to be moved: HasSeparateTradingWallet stays false.
    public override bool SupportsTrading => true;

    /// <summary>
    /// What can be sold right now: the free balances of the spot account, read from the spot API itself.
    /// The wallet call <see cref="GetBalancesAsync"/> uses may count other wallets in, and an order can only
    /// spend what the spot account holds.
    /// </summary>
    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        var account = await SignedAsync(HttpMethod.Get, "/api/v3/account", [new("omitZeroBalances", "true")], cancellationToken).ConfigureAwait(false);
        // No list is not an empty list: "nothing to sell" is only said when Binance listed the balances.
        if (account.Obj("balances") is not { ValueKind: JsonValueKind.Array } balances)
            throw new ExchangeApiException(Exchange, null, null, "Binance's account answer holds no list of balances.");
        return balances.EnumerateArray()
            .Select(b => new AssetBalance((b.Str("asset") ?? "").ToUpperInvariant(), b.Dec("free") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    private const string InvalidSymbol = "-1121";
    private const string NoSuchOrder = "-2013";

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var wantedBase = baseAsset.Trim().ToUpperInvariant();
        var wantedQuote = quoteAsset.Trim().ToUpperInvariant();

        JsonElement info;
        try
        {
            // Symbols are named base + quote without a separator.
            info = await PublicAsync("/api/v3/exchangeInfo", [new("symbol", wantedBase + wantedQuote)], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.Code == InvalidSymbol)
        {
            return null;
        }
        // Compared by its two assets, because two different pairs can spell the same symbol.
        var symbol = info.Arr("symbols").FirstOrDefault(s =>
            string.Equals(s.Str("baseAsset"), wantedBase, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Str("quoteAsset"), wantedQuote, StringComparison.OrdinalIgnoreCase));
        if (symbol.ValueKind != JsonValueKind.Object || ParseMarket(symbol) is not { } market)
            return null;

        // The symbol list is the same for everybody. Whether this account may trade the symbol is decided by
        // the account's permissions, and an account that may not gets every order refused.
        var account = await SignedAsync(HttpMethod.Get, "/api/v3/account", [new("omitZeroBalances", "true")], cancellationToken).ConfigureAwait(false);
        return AccountMayTrade(account, symbol) ? market : null;
    }

    /// <summary>Reads one symbol of exchangeInfo. Null when it is not trading or takes no market orders.</summary>
    internal static SpotMarket? ParseMarket(JsonElement symbol)
    {
        if (!string.Equals(symbol.Str("status"), "TRADING", StringComparison.Ordinal) || symbol.Bool("isSpotTradingAllowed") == false)
            return null;
        var orderTypes = Strings(symbol.Obj("orderTypes"));
        if (orderTypes.Length > 0 && !orderTypes.Contains("MARKET"))
            return null;

        decimal? minAmount = null, maxAmount = null, step = null, minValue = null, maxValue = null;
        foreach (var filter in symbol.Arr("filters"))
        {
            switch (filter.Str("filterType"))
            {
                // A market order has to pass both lot filters: the larger minimum and the smaller maximum
                // count. The market one is often zeros in part: a zero is a limit that is not set.
                case "LOT_SIZE" or "MARKET_LOT_SIZE":
                    minAmount = Larger(minAmount, Positive(filter.Dec("minQty")));
                    maxAmount = Smaller(maxAmount, Positive(filter.Dec("maxQty")));
                    step = CommonStep(step, Positive(filter.Dec("stepSize")));
                    break;
                // The limits of the value only count for a market order when the filter says so. Binance
                // measures the value with an average price, not with the price the order gets.
                case "NOTIONAL":
                    if (filter.Bool("applyMinToMarket") != false)
                        minValue = Larger(minValue, Positive(filter.Dec("minNotional")));
                    if (filter.Bool("applyMaxToMarket") != false)
                        maxValue = Smaller(maxValue, Positive(filter.Dec("maxNotional")));
                    break;
                case "MIN_NOTIONAL" when filter.Bool("applyToMarket") != false:
                    minValue = Larger(minValue, Positive(filter.Dec("minNotional")));
                    break;
            }
        }
        return new SpotMarket
        {
            Symbol = symbol.RequiredStr("symbol"),
            Base = symbol.RequiredStr("baseAsset").ToUpperInvariant(),
            Quote = symbol.RequiredStr("quoteAsset").ToUpperInvariant(),
            MinAmount = minAmount,
            MinValue = minValue,
            MaxAmount = maxAmount,
            MaxValue = maxValue,
            AmountStep = step,
            AmountDecimals = step is null ? (int?)symbol.Long("baseAssetPrecision") : null
        };
    }

    /// <summary>
    /// A symbol lists the permissions that may trade it in <c>permissionSets</c>: an account needs one
    /// permission of every inner list. An account in another trading group does not have them, and an
    /// account that reports an empty list holds none. Only an answer without the list says nothing: the
    /// order call then tells.
    /// </summary>
    internal static bool AccountMayTrade(JsonElement account, JsonElement symbol)
    {
        if (account.Bool("canTrade") == false)
            return false;
        // Not reported at all: the order call will tell.
        if (account.Obj("permissions") is not { ValueKind: JsonValueKind.Array } reported)
            return true;
        var held = Strings(reported).ToHashSet(StringComparer.Ordinal);
        var sets = symbol.Arr("permissionSets").Select(set => Strings(set)).Where(set => set.Length > 0).ToList();
        // The older, flat form of the same list.
        if (sets.Count == 0 && Strings(symbol.Obj("permissions")) is { Length: > 0 } flat)
            sets.Add(flat);
        return sets.All(set => set.Any(held.Contains));
    }

    /// <summary>
    /// A market order that sells an exact amount of the base asset. The request goes out once, and it is
    /// only valid for <see cref="MoneyRecvWindow"/>. Binance takes the same client order id again once the
    /// first order has ended, and a market order ends at once: the id is a key to look the order up by, not a
    /// guard against a second sale. A request whose answer was lost is looked up with
    /// <see cref="GetOrderAsync"/> and never sent again on the strength of that id.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to sell must be positive.");
        var order = await SignedAsync(HttpMethod.Post, "/api/v3/order",
        [
            new("symbol", request.Market.Symbol),
            new("side", "SELL"),
            new("type", "MARKET"),
            // The amount of the base asset. (quoteOrderQty would sell whatever it takes to receive an amount.)
            new("quantity", Digits.Plain(request.Amount)),
            new("newClientOrderId", request.ClientId),
            // The full answer lists the fills, and only they say what the sale cost.
            new("newOrderRespType", "FULL")
        ], cancellationToken, MoneyRecvWindow).ConfigureAwait(false);
        // Binance took the order at this point. Whatever its answer lacks or holds that cannot be read, that
        // is no refusal: the order is looked up by its client id, and nothing is sold a second time.
        try
        {
            return ParseOrder(order, order.Arr("fills"), request.Market);
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw UnknownOutcome("Binance accepted the order, but its answer could not be read. Look the order up by its client id before selling again.");
        }
    }

    /// <summary>
    /// Where an order stands. By the client id, null is returned for Binance's "Order does not exist"
    /// (-2013) and for nothing else. That answer is only proof once the request can no longer arrive: the
    /// caller asks after <see cref="MoneyRecvWindow"/> has passed since it sent the order. Whether Binance
    /// can still give that answer for an order its matching engine has just taken is not verified live (the
    /// lookup reads from memory, then from the database). By Binance's own order id the same answer is
    /// never "no such order": Binance gave the id out, so the order exists and is reported as pending.
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        var byId = !string.IsNullOrWhiteSpace(orderId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var id = byId ? orderId!.Trim() : null;
        JsonElement order;
        try
        {
            order = await SignedAsync(HttpMethod.Get, "/api/v3/order",
                [new("symbol", market.Symbol), byId ? new("orderId", id) : new("origClientOrderId", clientId)],
                cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.Code == NoSuchOrder)
        {
            return byId ? new SpotOrderResult { OrderId = id!, State = SpotOrderState.Pending, RawStatus = ExchangeLookup.NotListed } : null;
        }

        // The answer has to be about the order that was asked for: under its order id when that was the
        // question, and under the client id whenever one is known. Another order's fills are not this sale.
        var answeredId = NullIfEmpty(order.Str("orderId"))
            ?? throw UnknownOutcome("Binance answered an order lookup without an order id.");
        if (byId && !string.Equals(answeredId, id, StringComparison.Ordinal))
            throw UnknownOutcome("Binance answered an order lookup with another order than the one asked for.");
        var answeredClientId = NullIfEmpty(order.Str("clientOrderId"));
        if (byId ? !string.IsNullOrWhiteSpace(clientId) && answeredClientId is not null && !string.Equals(answeredClientId, clientId, StringComparison.Ordinal)
                 : !string.Equals(answeredClientId, clientId, StringComparison.Ordinal))
            throw UnknownOutcome($"Binance order {answeredId} does not carry the client order id it was asked about.");

        // The order itself does not say what it cost; its trades do. They are read once it ended with
        // something sold.
        var ended = ReadListed(() => MapOrderStatus(order.Str("status"), order.Dec("executedQty")) == SpotOrderState.Done, "order");
        if (!ended)
            return ReadListed(() => ParseOrder(order, [], market), "order");
        var trades = await SignedAsync(HttpMethod.Get, "/api/v3/myTrades",
            [new("symbol", market.Symbol), new("orderId", answeredId)], cancellationToken).ConfigureAwait(false);
        return ReadListed(() => ParseOrder(order, trades.Items(), market), "order");
    }

    /// <summary>
    /// Reads an order as the order calls return it. <paramref name="fills"/> are its trades (the
    /// <c>fills</c> of a new order or the rows of myTrades); they are only used when they add up to what the
    /// order says was sold. An order that ended with something sold is only reported as done together with
    /// what the sale brought in: the order's own total, or the value of its trades when Binance no longer
    /// has the total. While neither is known the order stays pending, so that a sale is never booked with
    /// proceeds of zero. Throws <see cref="FormatException"/> when the order names no id.
    /// </summary>
    internal static SpotOrderResult ParseOrder(JsonElement order, IEnumerable<JsonElement> fills, SpotMarket market)
    {
        var orderId = order.RequiredStr("orderId");
        var status = order.Str("status");
        var sold = order.Dec("executedQty");
        var received = order.Dec("cummulativeQuoteQty");

        var commission = new Dictionary<string, decimal>(StringComparer.Ordinal);
        decimal filledAmount = 0m, filledValue = 0m;
        foreach (var fill in fills)
        {
            var amount = fill.Dec("qty") ?? 0m;
            filledAmount += amount;
            filledValue += fill.Dec("quoteQty") ?? amount * (fill.Dec("price") ?? 0m);
            if (NullIfEmpty(fill.Str("commissionAsset"))?.ToUpperInvariant() is { } paidIn)
                commission[paidIn] = commission.GetValueOrDefault(paidIn) + (fill.Dec("commission") ?? 0m);
        }
        var complete = sold is > 0m && filledAmount == sold;
        // Binance reports a negative total for some old orders whose figure it no longer has. The trades
        // stand in for a total that is negative or missing, when they are all there.
        if (received is null or < 0m)
            received = complete ? filledValue : null;

        decimal? fee = null;
        string? feeAsset = null;
        if (complete && commission.Count == 1)
            (feeAsset, fee) = (commission.Keys.Single(), commission.Values.Single());
        // Paid partly with BNB and partly from the proceeds: only the second part lowers what was received,
        // and one figure can't hold both.
        else if (complete && commission.TryGetValue(market.Quote, out var fromProceeds))
            (feeAsset, fee) = (market.Quote, fromProceeds);

        var state = MapOrderStatus(status, sold);
        // Sold, and nothing known about what came in: not an end anybody could book.
        if (state == SpotOrderState.Done && received is not > 0m)
            state = SpotOrderState.Pending;

        return new SpotOrderResult
        {
            OrderId = orderId,
            State = state,
            Sold = sold ?? 0m,
            Received = received ?? 0m,
            Fee = fee,
            FeeAsset = feeAsset,
            RawStatus = status
        };
    }

    // NEW, PENDING_NEW and PARTIALLY_FILLED are still working, PENDING_CANCEL is unused. The others are
    // ends: a market order that the book could only fill in part ends EXPIRED. "Nothing sold" is only said
    // when Binance reports a zero, never for a missing figure, because it lets the caller sell again.
    internal static SpotOrderState MapOrderStatus(string? status, decimal? sold) => status switch
    {
        "FILLED" or "CANCELED" or "EXPIRED" or "EXPIRED_IN_MATCH" or "REJECTED" when sold is > 0m => SpotOrderState.Done,
        "CANCELED" or "EXPIRED" or "EXPIRED_IN_MATCH" or "REJECTED" when sold is 0m => SpotOrderState.Failed,
        _ => SpotOrderState.Pending
    };

    /// <summary>Sends a market-data request. These take no key and no signature.</summary>
    private async Task<JsonElement> PublicAsync(string path, IEnumerable<KeyValuePair<string, string?>> parameters, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"{path}?{RequestSigner.BuildQuery(parameters)}"));
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a USER_DATA request. Parameters go in the query string, percent-encoded before signing.
    /// <paramref name="recvWindow"/> is how long Binance may take the request for valid, in milliseconds.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken, int recvWindow = RecvWindow)
    {
        // A key that cannot travel in a header is turned down before anything is built from it, in words
        // that do not repeat it. Nothing was sent, so this is a refusal.
        RequireKeyThatCanBeSent();
        var query = RequestSigner.BuildQuery(parameters.Concat(
        [
            new("recvWindow", recvWindow.Inv()),
            new("timestamp", NowMs().Inv())
        ]));
        var signature = RequestSigner.Binance(Credentials.ApiSecret, query);
        using var request = new HttpRequestMessage(method, MakeUri($"{path}?{query}&signature={signature}"));
        if (!request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", Credentials.ApiKey))
            throw CannotBeSent("API key");
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("code"), NullIfEmpty(root.Str("msg")) ?? ExchangeWords.NoMessage);

    /// <summary>
    /// Binance's own words for "nobody knows what became of the request": -1006 ("Execution status
    /// unknown") and -1007 ("Send status unknown; execution status unknown"). -1000 (an unknown error while
    /// processing) and -1001 (an internal error) do not say that the request was turned down either, so
    /// they are not read as refusals. Every 5xx leaves the outcome open as well: Binance says of them that
    /// the request "could have been a success".
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code) || code is "-1000" or "-1001" or "-1006" or "-1007";

    private static decimal? Larger(decimal? a, decimal? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>The smallest step that is a multiple of both steps, so an amount cut to it passes both.</summary>
    private static decimal? CommonStep(decimal? a, decimal? b)
    {
        if (a is null || b is null)
            return a ?? b;
        var (divisor, rest) = (a.Value, b.Value);
        while (rest != 0)
            (divisor, rest) = (rest, divisor % rest);
        return a.Value / divisor * b.Value;
    }

    /// <summary>The text entries of a JSON list. Empty when it is missing.</summary>
    private static string[] Strings(JsonElement? list) =>
        list is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
            : [];

    /// <summary>Number of decimals of a step such as 0.001. Null when the step is missing or zero.</summary>
    private static int? Decimals(decimal? step)
    {
        if (step is not > 0)
            return null;
        var text = step.Value.ToString(CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.');
        return dot < 0 ? 0 : text.TrimEnd('0').Length - dot - 1 is var d and >= 0 ? d : 0;
    }
}
