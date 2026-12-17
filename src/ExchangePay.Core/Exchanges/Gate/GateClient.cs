using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Gate;

/// <summary>
/// Gate API v4. Deposits are credited to the spot account, which is also the account withdrawals are taken
/// from. On-chain deposits come from /wallet/deposits; a transfer another Gate user sends to the account's
/// UID is only in the UID transfer log (/wallet/push) and names no network. Spot orders trade from the same
/// spot account, so a sale needs no transfer between wallets.
/// <para>
/// All of this is the classic account. Where a deposit lands and what an order with "account": "spot" does
/// for a key in unified mode is not documented, so no market is offered to a key that reports another mode
/// than classic (see <see cref="GetSpotMarketAsync"/>).
/// </para>
/// </summary>
public sealed class GateClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(GateExchange.Descriptor, http, options, time)
{
    // /wallet/deposits: "Record query time range cannot exceed 30 days". /wallet/push states no maximum and
    // is split the same way. A day of margin keeps every window inside the limit.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(29);
    internal const int DepositPageSize = 500;
    // /wallet/push documents a default of 100 and no maximum.
    internal const int PushPageSize = 100;
    internal const string InternalIdPrefix = "int:";
    // /wallet/withdrawals and /spot/orders document a default of 100 records and, for open orders, no more.
    internal const int WithdrawalPageSize = 100;
    internal const int OrderPageSize = 100;
    // /spot/my_trades: "Default: 100, minimum: 1, maximum: 1000".
    internal const int TradePageSize = 1000;
    // A list that has not ended by then is not read on: the read fails, and in a lookup that leaves the
    // outcome open. No account of a shop comes near these figures within the time that is asked for.
    internal const int MaxDepositPages = 200;
    internal const int MaxLookupPages = 50;
    // A clock that differs a little must not cut the newest request out of the lookup window.
    private static readonly TimeSpan LookupMargin = TimeSpan.FromMinutes(5);
    // How far back an order that has ended is searched for by its label: the lookup window every adapter
    // works within. Gate filters the ended orders and the trades by the time the order ended.
    internal static readonly TimeSpan OrderLookupWindow = ExchangeLookup.ClientIdWindow + LookupMargin;
    /// <summary>
    /// How long after it was sent Gate may still take an order: the order carries this deadline in the
    /// "x-gate-exptime" header ("if the GATE receives the request time greater than the expiration time, the
    /// request will be rejected"). Not verified live.
    /// </summary>
    internal static readonly TimeSpan OrderDeadline = TimeSpan.FromSeconds(5);
    /// <summary>
    /// How long Gate takes a signed request for valid: its "Timestamp" has to be within 60 seconds of Gate's
    /// clock. A withdrawal has no deadline of its own, so one whose answer was lost can still be taken that
    /// long after it was sent, and so can an order if Gate does not honour <see cref="OrderDeadline"/>. A null
    /// from a lookup by client id is only proof once this time has passed since the request was sent.
    /// </summary>
    internal static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(60);
    /// <summary>Raw status of an order or a withdrawal Gate gave an id to and does not show under it.</summary>
    internal const string NotListed = ExchangeLookup.NotListed;
    private const string ExpiresHeader = "x-gate-exptime";
    private const string ClassicMode = "1";
    // Gate takes a label of 28 characters after its "t-" prefix.
    internal const int MaxLabelLength = 28;
    private const string LabelPrefix = "t-";
    private const string NoSuchOrderLabel = "ORDER_NOT_FOUND";
    private const string ApiPrefix = "/api/v4";

    private static readonly HashSet<string> Fiat = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "TRY", "BRL", "AUD", "CAD", "CHF", "JPY"
    };

    private bool IsTurkey => string.Equals(Options.Region?.Trim(), GateExchange.TurkeyRegion, StringComparison.OrdinalIgnoreCase);

    public override bool SupportsWithdrawal => true;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await SignedAsync(HttpMethod.Get, "/account/detail", [], null, cancellationToken).ConfigureAwait(false);
            return new AccountInfo { AccountId = NullIfEmpty(detail.Str("user_id")), Permissions = ParsePermissions(detail) };
        }
        catch (ExchangeApiException ex) when (!IsTransient(ex))
        {
            // The account call is outside the wallet permission group. A key that can read the deposit
            // history still works; the account is then told apart by its key.
            await SignedAsync(HttpMethod.Get, "/wallet/deposits", [new("limit", "1")], null, cancellationToken).ConfigureAwait(false);
            return new AccountInfo { AccountId = null, Permissions = ParsePermissions(default) };
        }
    }

    /// <summary>Gate does not report what a key may do, only the IP addresses it is bound to.</summary>
    internal static KeyPermissionReport ParsePermissions(JsonElement detail)
    {
        var notes = new List<string>();
        bool? ipRestricted = null;
        if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("ip_whitelist", out var ips))
        {
            ipRestricted = ips.ValueKind == JsonValueKind.Array &&
                           ips.EnumerateArray().Any(ip => ip.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ip.GetString()));
            if (ipRestricted == false)
                notes.Add("The key is not bound to an IP address. Gate lets such a key expire 90 days after it was created.");
        }
        if (AccountMode(detail) is { } mode && mode != ClassicMode)
            notes.Add("Gate reports that this key works in unified account mode. Nothing is sold with such a key: selling is written for the classic spot account, so use a key in classic mode.");
        return new KeyPermissionReport
        {
            // The call needs a valid key, so the key can read.
            CanRead = true,
            CanTrade = null,
            CanWithdraw = null,
            IpRestricted = ipRestricted,
            Notes = notes
        };
    }

    /// <summary>
    /// The mode Gate reports for the key in /account/detail: "Mode: 1 - Classic mode, 2 - Legacy unified mode".
    /// Null when the answer does not say.
    /// </summary>
    internal static string? AccountMode(JsonElement detail) =>
        detail.Obj("key") is { ValueKind: JsonValueKind.Object } key ? NullIfEmpty(key.Str("mode")) : null;

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri(ApiPrefix + "/spot/currencies"));
        request.Headers.Add("Accept", "application/json");
        var currencies = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        // The public list has no fees. They come from a wallet call that needs the key; when the key may
        // not make it the catalogue is still good for receiving, only without sweep routes.
        JsonElement withdrawStatus = default;
        try
        {
            withdrawStatus = await SignedAsync(HttpMethod.Get, "/wallet/withdraw_status", [], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (!IsTransient(ex))
        {
        }
        return await WithChainDetailsAsync(ParseAssetNetworks(currencies, withdrawStatus, Chains), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds what only Gate's list of one asset's networks tells: how many decimals a withdrawal may carry,
    /// what Gate calls the network, and whether a deposit needs a tag. Neither catalogue call says any of it.
    /// That list covers one asset per call, so it is asked for the assets the caller works with and for no
    /// other. Without the decimals an amount is planned with more of them than the network takes, and
    /// <see cref="WithdrawAsync"/> then refuses it. A read that fails in a way that may pass fails the
    /// catalogue, as it does for the fees: a catalogue that has lost the figure would be worse than the one
    /// before it. A read Gate turns down leaves the asset without these details.
    /// </summary>
    private async Task<IReadOnlyList<AssetNetwork>> WithChainDetailsAsync(IReadOnlyList<AssetNetwork> networks, CancellationToken cancellationToken)
    {
        if (Options.Assets is not { Count: > 0 } named)
            return networks;
        var listed = networks.Select(n => n.Asset).ToHashSet(StringComparer.Ordinal);
        var details = new Dictionary<string, IReadOnlyDictionary<string, GateChainDetails>>(StringComparer.Ordinal);
        foreach (var asset in named.Select(a => a.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).Where(listed.Contains))
        {
            try
            {
                details[asset] = ParseChainDetails(await CurrencyChainsAsync(asset, cancellationToken).ConfigureAwait(false));
            }
            catch (ExchangeApiException ex) when (!IsTransient(ex))
            {
            }
        }
        return networks
            .Select(n => details.TryGetValue(n.Asset, out var byChain) && byChain.TryGetValue(n.Chain, out var d)
                ? n with
                {
                    WithdrawPrecision = d.Decimals ?? n.WithdrawPrecision,
                    ChainName = d.Name ?? n.ChainName,
                    MemoRequired = d.Memo ?? n.MemoRequired
                }
                : n)
            .ToArray();
    }

    /// <summary>What Gate's list of one asset's networks says about one of them. A part it does not say is null.</summary>
    internal sealed record GateChainDetails(int? Decimals, string? Name, bool? Memo);

    /// <summary>The public list of an asset's networks, the one place that tells the decimals of a withdrawal.</summary>
    private async Task<JsonElement> CurrencyChainsAsync(string currency, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"{ApiPrefix}/wallet/currency_chains?currency={Uri.EscapeDataString(currency)}"));
        request.Headers.Add("Accept", "application/json");
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The decimals a withdrawal may have, by network code. A network whose figure cannot be read as a
    /// number is left out: nothing is known about it then.
    /// </summary>
    internal static IReadOnlyDictionary<string, int> ParseWithdrawDecimals(JsonElement chains)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in chains.Items())
        {
            if (c.Str("chain") is { Length: > 0 } chain
                && int.TryParse(c.Str("decimal"), NumberStyles.None, CultureInfo.InvariantCulture, out var decimals) && decimals <= 18)
                result.TryAdd(chain, decimals);
        }
        return result;
    }

    /// <summary>
    /// Everything this client reads from the list of an asset's networks, by network code: the decimals of a
    /// withdrawal, Gate's English name of the network and whether deposits carry a tag.
    /// </summary>
    internal static IReadOnlyDictionary<string, GateChainDetails> ParseChainDetails(JsonElement chains)
    {
        var decimals = ParseWithdrawDecimals(chains);
        var result = new Dictionary<string, GateChainDetails>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in chains.Items())
        {
            if (c.Str("chain") is not { Length: > 0 } chain)
                continue;
            result.TryAdd(chain, new GateChainDetails(
                decimals.TryGetValue(chain, out var places) ? places : null,
                DisplayText(c.Str("name_en")),
                c.Bool("is_tag")));
        }
        return result;
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement currencies, JsonElement withdrawStatus, ChainMap chains)
    {
        var fees = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var status in withdrawStatus.Items())
        {
            if (status.Str("currency") is { Length: > 0 } code)
                fees[code] = status;
        }

        var listed = new List<AssetNetwork>();
        var legacy = new List<AssetNetwork>();
        foreach (var coin in currencies.Items())
        {
            var code = coin.Str("currency");
            if (string.IsNullOrEmpty(code))
                continue;
            if (coin.Arr("chains").Any())
            {
                var asset = code.ToUpperInvariant();
                if (Fiat.Contains(asset))
                    continue;
                fees.TryGetValue(code, out var fee);
                // On the currency "name" is the asset's name; on one of its chains it is the network's code.
                var assetName = DisplayText(coin.Str("name"));
                // A code that can also be withdrawn on first, so it wins when two codes mean one network (GRAM and TON).
                foreach (var c in coin.Arr("chains").OrderByDescending(c => c.Bool("withdraw_disabled") == false))
                {
                    if (Network(asset, null, assetName, c.Str("name"), c.Bool("deposit_disabled"), c.Bool("withdraw_disabled"), c.Str("addr"), fee, chains) is { } network)
                        listed.Add(network);
                }
            }
            else if (coin.Str("chain") is { Length: > 0 } chain)
            {
                // The older shape: one entry per network, the network appended to the code (USDT_TRX).
                var asset = StripChain(code, chain).ToUpperInvariant();
                if (Fiat.Contains(asset))
                    continue;
                fees.TryGetValue(asset, out var fee);
                var exchangeAsset = asset.Equals(code, StringComparison.OrdinalIgnoreCase) ? null : code;
                if (Network(asset, exchangeAsset, DisplayText(coin.Str("name")), chain, coin.Bool("deposit_disabled"), coin.Bool("withdraw_disabled"), null, fee, chains) is { } network)
                    legacy.Add(network);
            }
        }
        // Where both shapes describe a network the current one wins.
        return KeepFirstPerNetwork(listed.Concat(legacy));
    }

    private static AssetNetwork? Network(string asset, string? exchangeAsset, string? assetName, string? chain, bool? depositDisabled, bool? withdrawDisabled,
        string? contract, JsonElement fee, ChainMap chains)
    {
        if (string.IsNullOrEmpty(chain))
            return null;
        var networkId = chains.Resolve(asset, chain);
        // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
        if (networkId == "lightning")
            return null;
        return new AssetNetwork
        {
            Asset = asset,
            ExchangeAsset = exchangeAsset,
            Chain = chain,
            NetworkId = networkId,
            AssetName = assetName,
            DepositEnabled = depositDisabled == false,
            WithdrawEnabled = withdrawDisabled == false,
            WithdrawFee = WithdrawFee(fee, chain),
            // One minimum per asset; Gate lists none per network here.
            WithdrawMin = fee.Dec("withdraw_amount_mini"),
            WithdrawMax = Positive(fee.Dec("withdraw_eachtime_limit")),
            ContractAddress = NullIfEmpty(contract)
        };
    }

    /// <summary>
    /// The flat fee of one network. Where Gate also charges a percentage the fee grows with the amount and
    /// counts as unknown, so no sweep is planned on a figure that is too low.
    /// </summary>
    private static decimal? WithdrawFee(JsonElement fee, string chain)
    {
        if (fee.ValueKind != JsonValueKind.Object)
            return null;
        var percent = fee.Obj("withdraw_percent_on_chains") is { } percents ? Percent(ByChain(percents, chain)) : Percent(fee.Str("withdraw_percent"));
        if (percent > 0)
            return null;
        var text = fee.Obj("withdraw_fix_on_chains") is { } fixes ? ByChain(fixes, chain) : fee.Str("withdraw_fix");
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var flat) && flat >= 0 ? flat : null;
    }

    private static string? ByChain(JsonElement map, string chain)
    {
        if (map.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Name.Equals(chain, StringComparison.OrdinalIgnoreCase))
                return entry.Value.ValueKind switch
                {
                    JsonValueKind.String => entry.Value.GetString(),
                    JsonValueKind.Number => entry.Value.GetRawText(),
                    _ => null
                };
        }
        return null;
    }

    /// <summary>Gate writes percentages as "0%" or "0.1%".</summary>
    private static decimal? Percent(string? text) =>
        decimal.TryParse(text?.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>"USDT_TRX" on chain TRX is USDT. Any other underscore is part of the asset's own code.</summary>
    private static string StripChain(string currency, string? chain) =>
        !string.IsNullOrEmpty(chain) && currency.Length > chain.Length + 1 && currency.EndsWith("_" + chain, StringComparison.OrdinalIgnoreCase)
            ? currency[..^(chain.Length + 1)]
            : currency;

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var currency = asset.ToUpperInvariant();
        // One call reads the addresses of every network and creates them on first use. An account has one
        // address per network; there is no call to make another.
        var r = await SignedAsync(HttpMethod.Get, "/wallet/deposit_address", [new("currency", currency)], null, cancellationToken).ConfigureAwait(false);
        foreach (var a in r.Arr("multichain_addresses"))
        {
            if (!string.Equals(a.Str("chain"), chain, StringComparison.OrdinalIgnoreCase))
                continue;
            if (a.Str("obtain_failed") is "1" or "true")
                throw new ExchangeApiException(Exchange, null, null, $"Gate is still generating the deposit address for {currency} on {chain}. Ask again in a moment.");
            var address = a.Str("address");
            // While an address is being generated the field can hold a sentence instead of an address.
            if (string.IsNullOrWhiteSpace(address) || address.Trim().Any(char.IsWhiteSpace))
                break;
            return new DepositAddress
            {
                Asset = currency,
                Chain = chain,
                NetworkId = Chains.Resolve(currency, chain),
                Address = address.Trim(),
                Memo = NullIfEmpty(a.Str("payment_id"))
            };
        }
        // The top-level "address" is not used: the answer does not say which network it belongs to.
        throw new ExchangeApiException(Exchange, null, null, $"Gate returned no deposit address for {currency} on {chain}.");
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Both lists cover every asset in one request, so the asset filter is not needed.
        var result = new Dictionary<string, DepositRecord>();
        var readTransfers = true;
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            KeyValuePair<string, string?>[] window =
            [
                new("from", start.ToUnixTimeSeconds().Inv()),
                new("to", end.ToUnixTimeSeconds().Inv())
            ];
            await foreach (var item in PagesAsync("/wallet/deposits", window, DepositPageSize, MaxDepositPages, ListError, cancellationToken).ConfigureAwait(false))
            {
                if (ParseDeposit(item, Chains) is { } record)
                    result[record.DepositId] = record;
            }

            if (!readTransfers)
                continue;
            try
            {
                await foreach (var item in PagesAsync("/wallet/push", [.. window, new("transaction_type", "deposit")], PushPageSize, MaxDepositPages, ListError, cancellationToken).ConfigureAwait(false))
                {
                    if (ParsePush(item) is { } record)
                        result[record.DepositId] = record;
                }
            }
            catch (ExchangeApiException ex) when (IsRefusal(ex))
            {
                // UID transfers are for main accounts on gate.com; sub-accounts and the regional platforms may
                // not have the call. That must not cost the on-chain deposits, which were read above.
                readTransfers = false;
            }
        }
        return result.Values.ToArray();
    }

    /// <summary>
    /// Reads a list page by page until a short page. Only an answer that is a list of records counts as one:
    /// an answer of another shape, a list that does not move on and a list that does not end are failures,
    /// made by <paramref name="fail"/>, and never an empty or a shortened list.
    /// </summary>
    private async IAsyncEnumerable<JsonElement> PagesAsync(string path, KeyValuePair<string, string?>[] filter, int pageSize, int maxPages,
        Func<string, ExchangeApiException> fail, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? firstOfPageBefore = null;
        for (var page = 0; ; page++)
        {
            if (page == maxPages)
                throw fail($"Gate's list did not end within {maxPages} pages, so it could not be read to its end.");
            var answer = await SignedAsync(HttpMethod.Get, path,
                [.. filter, new("limit", pageSize.Inv()), new("offset", (page * pageSize).Inv())], null, cancellationToken).ConfigureAwait(false);
            if (answer.ValueKind != JsonValueKind.Array)
                throw fail("Gate's answer holds no list.");
            var count = 0;
            string? first = null;
            foreach (var item in answer.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw fail("Gate's list holds an entry that cannot be read.");
                if (count++ == 0)
                    first = item.Str("id");
                yield return item;
            }
            if (count < pageSize)
                yield break;
            // A list that ignores the offset hands out its first page again and again.
            if (first is not null && first == firstOfPageBefore)
                throw fail("Gate's list did not move on, so it could not be read to its end.");
            firstOfPageBefore = first;
        }
    }

    /// <summary>A list that could not be read, in a call that moves nothing.</summary>
    private ExchangeApiException ListError(string message) => new(Exchange, null, null, message);

    /// <summary>A list that could not be read in a lookup: nothing is proven by it.</summary>
    private ExchangeApiException LookupError(string message) => UnknownOutcome(message);

    /// <summary>One record of the deposit list. Null for entries that are not a credit (redeemed codes are listed with a sign).</summary>
    internal static DepositRecord? ParseDeposit(JsonElement item, ChainMap chains)
    {
        var amount = item.Dec("amount") ?? 0m;
        if (amount <= 0)
            return null;
        var status = item.Str("status") ?? "";
        var refund = NullIfEmpty(item.Str("refund_status"));
        var chain = NullIfEmpty(item.Str("chain"));
        // Old records append the network to the code. It is only taken off when the record names that network itself.
        var asset = StripChain(item.Str("currency") ?? "", chain).ToUpperInvariant();
        return new DepositRecord
        {
            DepositId = item.RequiredStr("id"),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = amount,
            State = MapStatus(status, refund),
            RawStatus = refund is null ? status : $"{status}/{refund}",
            // A transfer from another Gate account to a deposit address is not marked as such in this list.
            IsInternal = false,
            TxId = NullIfEmpty(item.Str("txid")),
            Address = NullIfEmpty(item.Str("address")),
            Memo = NullIfEmpty(item.Str("memo")),
            Timestamp = FromUnix(item.Dec("timestamp") ?? 0m)
        };
    }

    internal static DepositState MapStatus(string status, string? refundStatus = null)
    {
        var state = status.ToUpperInvariant() switch
        {
            // "Funds Credited to Spot Account".
            "DONE" => DepositState.Settled,
            // Credited to the account, withdrawal not unlocked yet.
            "DEP_CREDITED" => DepositState.Processing,
            // Seen, waiting for block confirmations.
            "PEND" or "TRACK" => DepositState.Pending,
            "INVALID" => DepositState.Failed,
            // Compliance review, manual review and blocked deposits wait for the account owner or for Gate.
            "REVIEW" or "MANUAL" or "BLOCKED" => DepositState.Held,
            _ => DepositState.Pending
        };
        return refundStatus?.ToUpperInvariant() switch
        {
            // The amount went back to the sender.
            "REFUNDED" => DepositState.Failed,
            // On its way back: whatever the status says, the amount cannot be counted on.
            "REFUNDING" when state is DepositState.Settled or DepositState.Processing => DepositState.Held,
            _ => state
        };
    }

    /// <summary>One UID transfer. Null for outgoing transfers.</summary>
    internal static DepositRecord? ParsePush(JsonElement item)
    {
        var type = item.Str("transaction_type");
        if (!string.IsNullOrEmpty(type) && !type.Equals("deposit", StringComparison.OrdinalIgnoreCase))
            return null;
        var amount = item.Dec("amount") ?? 0m;
        if (amount <= 0)
            return null;
        var status = item.Str("status") ?? "";
        return new DepositRecord
        {
            // The two lists number their records separately.
            DepositId = InternalIdPrefix + item.RequiredStr("id"),
            Asset = (item.Str("currency") ?? "").ToUpperInvariant(),
            Chain = null,
            NetworkId = null,
            Amount = amount,
            State = MapPushStatus(status),
            RawStatus = status,
            IsInternal = true,
            From = NullIfEmpty(item.Str("push_uid")),
            Timestamp = FromUnix(item.Dec("create_time") ?? 0m)
        };
    }

    internal static DepositState MapPushStatus(string status) => status.ToUpperInvariant() switch
    {
        "RECEIVED" => DepositState.Settled,
        // "Waiting for recipient": the account owner has to accept the transfer on Gate's website.
        "PENDING" => DepositState.Held,
        "CANCELLED" or "REFUSED" => DepositState.Failed,
        // CREATING, RECEIVING, CANCELLING, REFUSING and anything new: not final either way.
        _ => DepositState.Pending
    };

    /// <summary>Gate sends seconds; a value that can only be milliseconds is read as such.</summary>
    private static DateTimeOffset FromUnix(decimal value) =>
        value > 100_000_000_000m ? Json.FromMs((long)value) : Json.FromMs((long)(value * 1000m));

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // The spot account: deposits are credited to it and withdrawals leave from it.
        var r = await SignedAsync(HttpMethod.Get, "/spot/accounts",
            [new("currency", assets is { Count: 1 } ? assets.First().ToUpperInvariant() : null)], null, cancellationToken).ConfigureAwait(false);
        // An answer of another shape is not an account without balances.
        if (r.ValueKind != JsonValueKind.Array)
            throw new ExchangeApiException(Exchange, null, null, "Gate's answer holds no list of balances.");
        return r.EnumerateArray()
            .Select(a => new AssetBalance((a.Str("currency") ?? "").ToUpperInvariant(), a.Dec("available") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    /// <summary>
    /// Asks Gate to send funds to an address. The request is sent once. A signed request is good for
    /// <see cref="RequestLifetime"/>, so a withdrawal whose answer was lost can still be taken that long
    /// after it was sent: a null from <see cref="GetWithdrawalAsync"/> is final only after that time.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        // Before the public read below, which needs no key and would go out all the same.
        RequireKeyThatCanBeSent();
        var currency = request.Asset.ToUpperInvariant();
        await RequireWithdrawPrecisionAsync(currency, request.Chain, request.Amount, cancellationToken).ConfigureAwait(false);
        var body = new JsonObject
        {
            // The client id travels as Gate's own "withdraw_order_id", which the withdrawal list can be asked
            // for. What Gate does with a second request under the same id is not documented: nothing here
            // counts on a refusal, and the caller looks a withdrawal up before it ever sends one again.
            ["withdraw_order_id"] = request.ClientId,
            ["currency"] = currency,
            ["amount"] = request.Amount.Inv(),
            ["address"] = request.Address,
            ["chain"] = request.Chain
        };
        if (!string.IsNullOrEmpty(request.Memo))
            body["memo"] = request.Memo;
        JsonElement r;
        try
        {
            r = await SignedAsync(HttpMethod.Post, "/withdrawals", [], body.ToJsonString(), cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysMadeBefore(ex))
        {
            return await FindEarlierWithdrawalAsync(request.ClientId, currency, ex, cancellationToken).ConfigureAwait(false);
        }
        // Gate took the request ("Withdrawal request accepted"). An answer that does not name the withdrawal,
        // or names one with another client id, is no refusal: the client id finds what became of it.
        if (r.Str("id") is not { Length: > 0 } id)
            throw UnknownOutcome("Gate answered the withdrawal request without a withdrawal id.");
        if (r.Str("withdraw_order_id") is { Length: > 0 } echoed && !string.Equals(echoed, request.ClientId, StringComparison.Ordinal))
            throw UnknownOutcome("Gate answered the withdrawal request with a withdrawal that carries another client id.");
        return new WithdrawalResult(id);
    }

    /// <summary>
    /// Gate turned the withdrawal down as one that was made before. That is no proof that nothing was sent
    /// under this client id: the first request may have gone through. The withdrawal that carries the id is
    /// the answer; when none can be shown the outcome stays open.
    /// </summary>
    private async Task<WithdrawalResult> FindEarlierWithdrawalAsync(string clientId, string asset, ExchangeApiException refusal, CancellationToken cancellationToken)
    {
        WithdrawalStatus? first;
        try
        {
            first = await GetWithdrawalAsync(null, clientId, asset, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw UnknownOutcome($"Gate says that this withdrawal was requested before, and the first one could not be read ({ex.ExchangeMessage}). Look it up before sending again.", refusal.Code);
        }
        return first is null
            ? throw UnknownOutcome("Gate says that this withdrawal was requested before, but lists no withdrawal with its client id. Look it up before sending again.", refusal.Code)
            : new WithdrawalResult(first.WithdrawalId);
    }

    /// <summary>
    /// A refusal that says the request was made before. "REPEATED_CREATION" ("Repeated creation") stands with
    /// the spot errors in Gate's error list. "DUPLICATE_REQUEST" and "ORDER_EXISTS" are not in the part of
    /// that list that could be read and are treated the same, which costs nothing if Gate never sends them.
    /// Which label answers a second order or withdrawal under one client id, if any does, is not documented
    /// (not verified live).
    /// </summary>
    private static bool SaysMadeBefore(ExchangeApiException ex) =>
        !ex.OutcomeUnknown && ex.Code?.ToUpperInvariant() is "REPEATED_CREATION" or "DUPLICATE_REQUEST" or "ORDER_EXISTS";

    /// <summary>
    /// Refuses an amount that has more decimals than Gate takes on that network. The amount is never cut
    /// here: the caller books what it asked for, so what leaves the account has to be that amount or
    /// nothing. The figure is read right before the withdrawal, in the public call the catalogue reads it
    /// from, because the catalogue only carries it for the assets it was asked about and may be older than
    /// a change on Gate's side. When the read fails in a way that may pass (a fault on Gate's side, a rate
    /// limit, a dropped connection) the withdrawal is not sent, so nothing can have moved: that is reported
    /// as a refusal, not as an open outcome.
    /// </summary>
    private async Task RequireWithdrawPrecisionAsync(string currency, string chain, decimal amount, CancellationToken cancellationToken)
    {
        JsonElement chains;
        try
        {
            chains = await CurrencyChainsAsync(currency, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (!IsTransient(ex))
        {
            // Without the figure the amount goes out as asked for, and Gate has the last word on it.
            return;
        }
        catch (ExchangeApiException ex)
        {
            throw ex.WithMessage($"Nothing was sent, a read before the withdrawal failed: {ex.ExchangeMessage}", outcomeUnknown: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The type and nothing else: a transport error's text is not written for the merchant.
            throw new ExchangeApiException(Exchange, null, null, $"Nothing was sent, a read before the withdrawal failed ({ex.GetType().Name}).");
        }
        if (ParseWithdrawDecimals(chains).TryGetValue(chain, out var decimals) && Math.Round(amount, decimals, MidpointRounding.ToZero) != amount)
            throw new ExchangeApiException(Exchange, null, null,
                $"Nothing was sent: Gate takes {currency} on {chain} with at most {decimals.Inv()} decimals, and {amount.Inv()} has more. The amount is not cut on the way out, so that what leaves the account is what was asked for.");
    }

    /// <summary>
    /// Where a withdrawal stands. By Gate's own id a withdrawal is never missing: Gate gave the id out, so one
    /// the list does not show is <see cref="WithdrawalState.Unknown"/> ("not listed"), not null. By the client
    /// id, null means that Gate's list was read to its end and holds no withdrawal with it. That is only proof
    /// once <see cref="RequestLifetime"/> has passed since the request was sent. Not verified live: how soon an
    /// accepted withdrawal shows in the list.
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        var byId = !string.IsNullOrWhiteSpace(withdrawalId);
        if (!byId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        // "When withdraw_id is not empty, only this specific withdrawal record will be queried", and the same
        // is said of the order id WithdrawAsync sent. Every record is still compared with what was asked for
        // and the list is read to its end, so a platform that ignores the filter cannot pass another
        // withdrawal off as this one. The start time matters only then: without it such a list would cover
        // seven days.
        KeyValuePair<string, string?>[] query =
        [
            byId ? new("withdraw_id", withdrawalId) : new("withdraw_order_id", clientId),
            new("from", (Time.GetUtcNow() - MaxWindow).ToUnixTimeSeconds().Inv())
        ];
        JsonElement? found = null;
        await foreach (var item in PagesAsync("/wallet/withdrawals", query, WithdrawalPageSize, MaxLookupPages, LookupError, cancellationToken).ConfigureAwait(false))
        {
            if (byId)
            {
                if (!string.Equals(item.Str("id"), withdrawalId, StringComparison.Ordinal))
                    continue;
            }
            else
            {
                // A record that does not show a client id may be the one asked about.
                if (!item.TryGetProperty("withdraw_order_id", out _))
                    throw UnknownOutcome("Gate listed a withdrawal without saying which client id it carries.");
                if (!string.Equals(item.Str("withdraw_order_id"), clientId, StringComparison.Ordinal))
                    continue;
            }
            // A page that moved while the list was read shows one withdrawal twice, which its id tells.
            if (found is { } first && !string.Equals(first.Str("id"), item.Str("id"), StringComparison.Ordinal))
                throw UnknownOutcome("More than one Gate withdrawal carries this client id.");
            found ??= item;
        }
        if (found is not { } record)
        {
            return byId
                ? new WithdrawalStatus { WithdrawalId = withdrawalId!, State = WithdrawalState.Unknown, RawStatus = NotListed }
                : null;
        }
        if (byId && !string.IsNullOrWhiteSpace(clientId)
            && record.Str("withdraw_order_id") is { Length: > 0 } other && !string.Equals(other, clientId, StringComparison.Ordinal))
            throw UnknownOutcome("The Gate withdrawal with this id carries another client id than the one asked about.");
        try
        {
            return ParseWithdrawal(record);
        }
        catch (FormatException)
        {
            throw UnknownOutcome("Gate lists the withdrawal, but its record cannot be read.");
        }
    }

    /// <summary>One record of the withdrawal list.</summary>
    internal static WithdrawalStatus ParseWithdrawal(JsonElement item)
    {
        var status = item.Str("status") ?? "";
        return new WithdrawalStatus
        {
            WithdrawalId = item.RequiredStr("id"),
            State = MapWithdrawalStatus(status),
            TxId = NullIfEmpty(item.Str("txid")),
            // The list names it "fee". The answer to a new withdrawal has the same record with "fee_amount".
            Fee = item.Dec("fee") ?? item.Dec("fee_amount"),
            Amount = item.Dec("amount"),
            RawStatus = NullIfEmpty(status),
            Asset = NullIfEmpty(item.Str("currency"))?.ToUpperInvariant(),
            Address = NullIfEmpty(item.Str("address")),
            Memo = NullIfEmpty(item.Str("memo")),
            ClientId = NullIfEmpty(item.Str("withdraw_order_id"))
        };
    }

    internal static WithdrawalState MapWithdrawalStatus(string status) => status.ToUpperInvariant() switch
    {
        // "Completed".
        "DONE" => WithdrawalState.Completed,
        // "Cancelled" (the record then gives a "fail_reason") and "Rejected". The older list of statuses,
        // which the answer to a new withdrawal still documents, also has "INVALID: Invalid order".
        "CANCEL" or "REJECT" or "INVALID" => WithdrawalState.Failed,
        // Requested, in one of Gate's reviews, locked by the wallet, sent and waiting for confirmations, or
        // being cancelled.
        "REQUEST" or "REVIEW" or "MANUAL" or "FVERIFY" or "LOCKED" or "EXTPEND" or "CANCELPEND" => WithdrawalState.Pending,
        // The older list: "Verifying", "Processing" (twice) and "Pending manual review".
        "VERIFY" or "PROCES" or "PEND" or "DMOVE" => WithdrawalState.Pending,
        // "On-Chain Failure Pending Confirmation": Gate has not decided yet, and the amount is not back. Gate
        // names two ends of a withdrawal, CANCEL and DONE ("Withdrawal final time, i.e.: withdrawal
        // cancellation time or withdrawal success time"), and this is neither. Called failed here, the same
        // amount could be sent a second time while the first is still on its way. Not verified live.
        "FAIL" => WithdrawalState.Pending,
        // BCODE is a redeemable code, not a withdrawal to an address. A new value cannot be placed either.
        _ => WithdrawalState.Unknown
    };

    // Gate TR documents the order calls, but no call that describes a market and its limits. A sale is not
    // started without them.
    public override bool SupportsTrading => !IsTurkey;

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetSpotMarketAsync(baseAsset, quoteAsset, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var baseCode = baseAsset.Trim().ToUpperInvariant();
        var quoteCode = quoteAsset.Trim().ToUpperInvariant();
        // A pair is named after its two currency codes. The answer is still checked against both.
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"{ApiPrefix}/spot/currency_pairs/{Uri.EscapeDataString($"{baseCode}_{quoteCode}")}"));
        request.Headers.Add("Accept", "application/json");
        JsonElement pair;
        try
        {
            pair = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysNoSuchMarket(ex))
        {
            return null;
        }
        if (ParseSpotMarket(pair, baseCode, quoteCode, Time.GetUtcNow()) is not { } market)
            return null;
        // Selling is written for the classic account. A key that reports another mode is offered no market.
        return await IsClassicAccountAsync(cancellationToken).ConfigureAwait(false) ? market : null;
    }

    /// <summary>
    /// False when Gate reports a mode other than classic for the key. A key that may not read its own details
    /// (the call is outside the wallet and spot permission groups) and an answer that names no mode do not
    /// show the mode: such a key is taken for classic, which is what a Gate account is unless its owner
    /// changed it. Not verified live: what an order with "account": "spot" does for a key in unified mode.
    /// </summary>
    private async Task<bool> IsClassicAccountAsync(CancellationToken cancellationToken)
    {
        JsonElement detail;
        try
        {
            detail = await SignedAsync(HttpMethod.Get, "/account/detail", [], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsRefusal(ex))
        {
            return true;
        }
        return AccountMode(detail) is null or ClassicMode;
    }

    /// <summary>
    /// Gate has no such pair. Which label it answers with is not documented for this call, so both labels
    /// that name a bad pair or currency count, and so does a plain "not found".
    /// </summary>
    private static bool SaysNoSuchMarket(ExchangeApiException ex) =>
        ex.Code is "INVALID_CURRENCY_PAIR" or "INVALID_CURRENCY" || ex.HttpStatus is HttpStatusCode.NotFound;

    /// <summary>One currency pair with its order limits. Null when it is not the pair asked for or cannot be sold on now.</summary>
    internal static SpotMarket? ParseSpotMarket(JsonElement pair, string baseAsset, string quoteAsset, DateTimeOffset now)
    {
        if (pair.Str("id") is not { Length: > 0 } id
            || !string.Equals(pair.Str("base"), baseAsset, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pair.Str("quote"), quoteAsset, StringComparison.OrdinalIgnoreCase))
            return null;
        // "tradable" can be bought and sold, "sellable" only sold. "untradable" and "buyable" leave no way to sell.
        if (pair.Str("trade_status")?.ToLowerInvariant() is not ("tradable" or "sellable"))
            return null;
        // A pair that is listed ahead of time says when selling starts.
        if (pair.Dec("sell_start") is { } sellStart && FromUnix(sellStart) > now)
            return null;
        return new SpotMarket
        {
            Symbol = id,
            Base = baseAsset.ToUpperInvariant(),
            Quote = quoteAsset.ToUpperInvariant(),
            // Gate leaves a minimum out when the pair has none.
            MinAmount = Positive(pair.Dec("min_base_amount")),
            MinValue = Positive(pair.Dec("min_quote_amount")),
            AmountDecimals = pair.Long("amount_precision") is >= 0 and <= 28 and var decimals ? (int)decimals : null,
            // Two limits each: one for any order ("Maximum amount of base currency to trade, null means no
            // limit") and one for market orders ("Maximum market order quantity. null or 0 means no limit").
            // The smaller one that is stated counts.
            MaxAmount = Smaller(Positive(pair.Dec("max_base_amount")), Positive(pair.Dec("market_order_max_stock"))),
            MaxValue = Smaller(Positive(pair.Dec("max_quote_amount")), Positive(pair.Dec("market_order_max_money")))
        };
    }

    /// <summary>
    /// Sells at market, once. The order carries a deadline of <see cref="OrderDeadline"/>, after which Gate
    /// documents that it turns the request down. Whether it does is not verified live, and a signed request
    /// is good for <see cref="RequestLifetime"/>: a null from <see cref="GetOrderAsync"/> by the client id is
    /// final only after that time.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsTrading)
            return await base.SellMarketAsync(request, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        // The label is what finds the order again. What Gate does with a second order under the same label
        // is not documented: nothing here counts on a refusal.
        var label = OrderLabel(request.ClientId);
        var body = new JsonObject
        {
            ["text"] = label,
            ["currency_pair"] = request.Market.Symbol,
            ["type"] = "market",
            // The account the balances are read from. Named because an account in unified mode would
            // otherwise trade from its unified account.
            ["account"] = "spot",
            ["side"] = "sell",
            // For a market sale the amount is in the base currency.
            ["amount"] = request.Amount.Inv(),
            // A market order takes "ioc" or "fok" only. "ioc" sells what the book takes and cancels the rest.
            ["time_in_force"] = "ioc"
        };
        JsonElement r;
        try
        {
            r = await SignedAsync(HttpMethod.Post, "/spot/orders", [], body.ToJsonString(), cancellationToken,
                expires: Time.GetUtcNow() + OrderDeadline).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysMadeBefore(ex))
        {
            return await FindEarlierOrderAsync(request.Market, request.ClientId, ex, cancellationToken).ConfigureAwait(false);
        }
        // Gate took the request. From here on nothing is a refusal: an answer that does not name the order,
        // or describes another order than the one that was sent, leaves open what was sold.
        if (r.Str("id") is not { Length: > 0 })
            throw UnknownOutcome("Gate answered the order request without an order id.");
        if (r.Str("text") is { Length: > 0 } text && !string.Equals(text, label, StringComparison.Ordinal))
            throw UnknownOutcome("Gate answered the order request with an order that carries another client id.");
        if (r.Str("side") is { Length: > 0 } side && !side.Equals("sell", StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("Gate answered the order request with an order that is not a sale.");
        if (r.Str("currency_pair") is { Length: > 0 } pair && !pair.Equals(request.Market.Symbol, StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("Gate answered the order request with an order on another market.");
        // The answer is the order itself, as far as it got by then.
        return ReadOrder(r);
    }

    /// <summary>
    /// Gate turned the order down as one that was made before. That is no proof that nothing was sold under
    /// this client id: the first request may have gone through. The order that carries the label is the
    /// answer; when none can be shown the outcome stays open.
    /// </summary>
    private async Task<SpotOrderResult> FindEarlierOrderAsync(SpotMarket market, string clientId, ExchangeApiException refusal, CancellationToken cancellationToken)
    {
        SpotOrderResult? first;
        try
        {
            first = await GetOrderAsync(market, null, clientId, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw UnknownOutcome($"Gate says that this order was made before, and the first one could not be read ({ex.ExchangeMessage}). Look it up before selling again.", refusal.Code);
        }
        return first ?? throw UnknownOutcome("Gate says that this order was made before, but shows no order with its client id. Look it up before selling again.", refusal.Code);
    }

    /// <summary>
    /// The label an order carries for a client id: "t-" and at most 28 characters. A longer id is replaced by
    /// the start of its SHA-256, which is the same on every call, so the order can still be found by it.
    /// </summary>
    internal static string OrderLabel(string clientId)
    {
        if (Encoding.UTF8.GetByteCount(clientId) <= MaxLabelLength)
            return LabelPrefix + clientId;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)));
        return LabelPrefix + digest[..MaxLabelLength];
    }

    /// <summary>
    /// Where an order stands. By Gate's own id an order is never missing: Gate gave the id out, so one it
    /// does not show is <see cref="SpotOrderState.Pending"/> ("not listed"), not null.
    /// <para>
    /// By the client id: Gate finds an order by its label only while the order is open, and a market order
    /// ends at once. So Gate is asked for the label, and then the open orders, the ended orders and the
    /// trades of the lookup window are read to their end, in that order, because an order that ends between
    /// two requests is then in the later list. Null only when Gate answered "order not found" for the label
    /// itself and none of the lists holds an order or a trade with it. Found nowhere without that answer,
    /// more than one order under the label, a list that cannot be read to its end and a record that does not
    /// show its label are an open outcome.
    /// </para>
    /// <para>
    /// A null is only proof once the order can no longer arrive: <see cref="RequestLifetime"/> after it was
    /// sent. Not verified live: how soon an order that has ended shows in the two lists.
    /// </para>
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!SupportsTrading)
            return await base.GetOrderAsync(market, orderId, clientId, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(market.Symbol);
        if (!string.IsNullOrWhiteSpace(orderId))
            return await ReadOrderByIdAsync(market, orderId, string.IsNullOrWhiteSpace(clientId) ? null : OrderLabel(clientId), cancellationToken).ConfigureAwait(false);

        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var label = OrderLabel(clientId);
        var listed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var orderIds = new HashSet<string>(StringComparer.Ordinal);
        // A record without a label may belong to the order asked about.
        var unlabelled = false;

        void Note(JsonElement order)
        {
            if (!order.TryGetProperty("text", out _))
            {
                unlabelled = true;
                return;
            }
            if (!string.Equals(order.Str("text"), label, StringComparison.Ordinal))
                return;
            if (order.Str("id") is not { Length: > 0 } id)
                throw UnknownOutcome("Gate lists an order with this client id, but its record names no order id.");
            // The later list wins: it shows the order as it is after it left the earlier one.
            listed[id] = order;
            orderIds.Add(id);
        }

        // "Operations based on custom IDs can only be checked in pending orders."
        var saidNotFound = false;
        try
        {
            var open = await SignedAsync(HttpMethod.Get, $"/spot/orders/{Uri.EscapeDataString(label)}",
                [new("currency_pair", market.Symbol)], null, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(open.Str("text"), label, StringComparison.Ordinal))
                throw UnknownOutcome("Gate answered the lookup of this client id with an order that does not carry it.");
            Note(open);
        }
        catch (ExchangeApiException ex) when (SaysNoSuchOrder(ex))
        {
            saidNotFound = true;
        }
        catch (ExchangeApiException ex) when (IsRefusal(ex))
        {
            // A platform that does not look orders up by their label. The lists can still find the order;
            // they cannot prove that there is none.
        }

        var since = (Time.GetUtcNow() - OrderLookupWindow).ToUnixTimeSeconds().Inv();
        KeyValuePair<string, string?>[] openOrders = [new("currency_pair", market.Symbol), new("status", "open")];
        KeyValuePair<string, string?>[] endedOrders = [new("currency_pair", market.Symbol), new("status", "finished"), new("from", since)];
        foreach (var filter in new[] { openOrders, endedOrders })
        {
            await foreach (var order in NumberedPagesAsync("/spot/orders", filter, OrderPageSize, cancellationToken).ConfigureAwait(false))
                Note(order);
        }
        // An order the lists do not show yet has left its trades behind if anything was sold.
        KeyValuePair<string, string?>[] trades = [new("currency_pair", market.Symbol), new("from", since)];
        await foreach (var trade in NumberedPagesAsync("/spot/my_trades", trades, TradePageSize, cancellationToken).ConfigureAwait(false))
        {
            if (!trade.TryGetProperty("text", out _))
            {
                unlabelled = true;
                continue;
            }
            if (!string.Equals(trade.Str("text"), label, StringComparison.Ordinal))
                continue;
            orderIds.Add(trade.Str("order_id") is { Length: > 0 } id
                ? id
                : throw UnknownOutcome("Gate lists a trade with this client id, but its record names no order id."));
        }

        if (orderIds.Count > 1)
            throw UnknownOutcome("More than one Gate order carries this client id.");
        if (orderIds.Count == 1)
        {
            var id = orderIds.Single();
            return listed.TryGetValue(id, out var order)
                ? ReadOrder(order)
                // Only the trades name the order: it is read by the id they give.
                : await ReadOrderByIdAsync(market, id, label, cancellationToken).ConfigureAwait(false);
        }
        if (unlabelled)
            throw UnknownOutcome("Gate's lists hold records that do not show a client id, so they cannot tell whether the order exists.");
        if (!saidNotFound)
            throw UnknownOutcome("Gate's lists hold no order with this client id, but Gate did not answer that it knows none.");
        return null;
    }

    /// <summary>Reads one order by the id Gate gave it.</summary>
    private async Task<SpotOrderResult> ReadOrderByIdAsync(SpotMarket market, string orderId, string? label, CancellationToken cancellationToken)
    {
        JsonElement order;
        try
        {
            order = await SignedAsync(HttpMethod.Get, $"/spot/orders/{Uri.EscapeDataString(orderId)}",
                [new("currency_pair", market.Symbol)], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysNoSuchOrder(ex))
        {
            // Gate gave this id out, so the order exists or existed. What Gate answers for an order it no
            // longer shows is not documented (not verified live): never "no such order".
            return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending, RawStatus = NotListed };
        }
        if (order.Str("id") is not { Length: > 0 } id)
            throw UnknownOutcome("Gate's answer names no order.");
        if (!string.Equals(id, orderId, StringComparison.Ordinal))
            throw UnknownOutcome("Gate answered with another order than the one asked for.");
        if (label is not null && order.Str("text") is { Length: > 0 } text && !string.Equals(text, label, StringComparison.Ordinal))
            throw UnknownOutcome("The Gate order with this id carries another client id than the one asked about.");
        return ReadOrder(order);
    }

    /// <summary>Gate's "Order not found", as an answer and not as part of a fault on its side.</summary>
    private static bool SaysNoSuchOrder(ExchangeApiException ex) => ex.Code == NoSuchOrderLabel && !ex.OutcomeUnknown;

    /// <summary>An order Gate described. A record that cannot be read does not say what was sold.</summary>
    private SpotOrderResult ReadOrder(JsonElement order)
    {
        try
        {
            return ParseOrder(order);
        }
        catch (FormatException)
        {
            throw UnknownOutcome("Gate describes the order, but its record cannot be read.");
        }
    }

    /// <summary>
    /// Reads a list of orders or trades page by page until a short page; Gate numbers these pages from one.
    /// The lists are only read in a lookup, where an answer that is no list, a list that does not move on
    /// and a list that does not end leave the outcome open.
    /// </summary>
    private async IAsyncEnumerable<JsonElement> NumberedPagesAsync(string path, KeyValuePair<string, string?>[] filter, int pageSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? firstOfPageBefore = null;
        for (var page = 1; ; page++)
        {
            if (page > MaxLookupPages)
                throw UnknownOutcome($"Gate's list did not end within {MaxLookupPages} pages, so it could not be read to its end.");
            var answer = await SignedAsync(HttpMethod.Get, path,
                [.. filter, new("page", page.Inv()), new("limit", pageSize.Inv())], null, cancellationToken).ConfigureAwait(false);
            if (answer.ValueKind != JsonValueKind.Array)
                throw UnknownOutcome("Gate's answer holds no list.");
            var count = 0;
            string? first = null;
            foreach (var item in answer.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw UnknownOutcome("Gate's list holds an entry that cannot be read.");
                if (count++ == 0)
                    first = item.Str("id");
                yield return item;
            }
            if (count < pageSize)
                yield break;
            // A list that ignores the page number hands out its first page again and again.
            if (first is not null && first == firstOfPageBefore)
                throw UnknownOutcome("Gate's list did not move on, so it could not be read to its end.");
            firstOfPageBefore = first;
        }
    }

    /// <summary>
    /// One order. "open" is still working. "closed" (filled in full) and "cancelled" have ended. An ended
    /// order is done when it says what it sold and what that brought in, and failed when it was cancelled
    /// with nothing sold. Anything short of that is not called either way.
    /// </summary>
    internal static SpotOrderResult ParseOrder(JsonElement order)
    {
        var status = order.Str("status") ?? "";
        var finishAs = NullIfEmpty(order.Str("finish_as"));
        var lowerStatus = status.ToLowerInvariant();
        var ended = lowerStatus is "closed" or "cancelled";
        var sold = order.Dec("filled_amount") ?? SoldFromLeft(order);
        // "fill_price" is the older name of the same figure.
        var received = order.Dec("filled_total") ?? order.Dec("fill_price");
        var fee = order.Dec("fee");
        var feeAsset = NullIfEmpty(order.Str("fee_currency"))?.ToUpperInvariant();
        // With the GT discount switched on the fee is paid in GT and reported in a field of its own.
        if (fee is null or 0 && order.Dec("gt_fee") is > 0 and var gtFee)
        {
            fee = gtFee;
            feeAsset = "GT";
        }
        return new SpotOrderResult
        {
            OrderId = order.RequiredStr("id"),
            State = !ended || sold is null ? SpotOrderState.Pending
                // A sale is only done with its proceeds: never done with nothing received.
                : sold > 0 ? received > 0 ? SpotOrderState.Done : SpotOrderState.Pending
                // "closed" means filled in full, which nothing sold contradicts.
                : sold == 0 && lowerStatus == "cancelled" ? SpotOrderState.Failed
                : SpotOrderState.Pending,
            Sold = sold is > 0 ? sold.Value : 0m,
            Received = received is > 0 ? received.Value : 0m,
            Fee = fee,
            FeeAsset = fee is null ? null : feeAsset,
            RawStatus = finishAs is null || finishAs.Equals(status, StringComparison.OrdinalIgnoreCase) ? NullIfEmpty(status) : $"{status}/{finishAs}"
        };
    }

    /// <summary>What a sale has sold so far, worked out from its amount and what is left of it.</summary>
    private static decimal? SoldFromLeft(JsonElement order) =>
        string.Equals(order.Str("side"), "sell", StringComparison.OrdinalIgnoreCase)
        && order.Dec("amount") is { } amount && order.Dec("left") is { } left && left >= 0 && left <= amount
            ? amount - left
            : null;

    /// <summary>
    /// Sends a signed request: hex HMAC-SHA512 over method, /api/v4 path, query, SHA-512 of the body and the
    /// time in seconds. Query and body are signed exactly as sent. <paramref name="expires"/> is the time after
    /// which Gate is to turn the request down; it travels in a header that is not part of the signature.
    /// </summary>
    private async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> parameters, string? body,
        CancellationToken cancellationToken, DateTimeOffset? expires = null)
    {
        RequireKeyThatCanBeSent();
        var fullPath = ApiPrefix + path;
        var query = RequestSigner.BuildQuery(parameters);
        var timestamp = Time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(method, MakeUri(query.Length == 0 ? fullPath : $"{fullPath}?{query}"));
        if (body is not null)
            request.Content = JsonBody(body);
        request.Headers.Add("Accept", "application/json");
        if (!request.Headers.TryAddWithoutValidation("KEY", Credentials.ApiKey))
            throw CannotBeSent("API key");
        request.Headers.Add("Timestamp", timestamp.Inv());
        request.Headers.Add("SIGN", RequestSigner.Gate(Credentials.ApiSecret, method.Method, fullPath, query, body ?? "", timestamp));
        if (expires is { } deadline)
            request.Headers.Add(ExpiresHeader, deadline.ToUnixTimeMilliseconds().Inv());
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // Errors come with an HTTP error status and {"label": "...", "message": "..."}.
    // Gate names the kind of error in "label" and says it in "message"; some answers carry "detail"
    // instead of it or beside it. Both are passed on.
    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("label"), ExchangeWords.WithDetail(root.Str("message"), root.Str("detail")) ?? ExchangeWords.NoMessage);

    /// <summary>
    /// Gate's labels for a fault on its own side: INTERNAL and SERVER_ERROR ("Internal server error") and
    /// TOO_BUSY ("Server is too busy at the moment"). None of them says that the request was turned down, so
    /// they leave the outcome open whatever HTTP status they come with.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code) || code?.ToUpperInvariant() is "INTERNAL" or "SERVER_ERROR" or "TOO_BUSY";

    /// <summary>The exchange answered that this key or platform may not make the call at all.</summary>
    private static bool IsRefusal(ExchangeApiException ex) =>
        !ex.IsRateLimited && ex.HttpStatus is not HttpStatusCode.Unauthorized && (int?)ex.HttpStatus is >= 400 and < 500;
}
