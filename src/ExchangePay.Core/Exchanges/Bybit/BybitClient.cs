using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Bybit;

/// <summary>
/// Bybit V5 REST API. The regional sites speak the same API on their own hosts. Deposits are credited to
/// the Funding wallet, which is also the wallet balances are read from and withdrawals are taken from.
/// Spot orders trade from the Unified Trading Account, so a sale needs a transfer there and back.
/// An account can be set to have its deposits credited to the Unified Trading Account instead. No call that
/// reads this setting is documented, so it cannot be noticed here: such a deposit is not among the balances
/// of the Funding wallet and is then neither sold nor swept. The key hints ask to leave the setting alone.
/// </summary>
public sealed class BybitClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(BybitExchange.Descriptor, http, options, time)
{
    // Both deposit lists reject ranges of 30 days or more.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(29);
    internal const int PageSize = 50;
    internal const int RecvWindow = 10_000;
    /// <summary>Transfers from other Bybit users come from their own list, with their own ids.</summary>
    internal const string InternalPrefix = "int:";
    private const string FundingWallet = "FUND";
    private const string TradingWallet = "UNIFIED";
    private const string SpotCategory = "spot";
    private const string EuropeHost = "api.bybit.eu";

    private static readonly string[] TradeGroups =
        ["ContractTrade", "Spot", "Options", "Derivatives", "Exchange", "CopyTrading", "BlockTrade", "FiatP2P", "FiatConvertBroker"];

    private static readonly string[] TransferPermissions = ["AccountTransfer", "SubMemberTransfer", "SubMemberTransferList"];

    public override bool SupportsWithdrawal => true;
    // The order and transfer calls were read for Bybit.com. Bybit EU only gives API access through the
    // applications of its brokers, and that it takes these calls the same way is not verified. Nothing that
    // sells or moves funds is sent there.
    public override bool SupportsTrading => !IsEurope;
    // Deposits and withdrawals use the Funding wallet, spot orders the Unified Trading Account.
    public override bool HasSeparateTradingWallet => SupportsTrading;

    // Told by the host, so an address that was entered by hand counts as much as the region.
    private bool IsEurope => string.Equals(BaseUri.Host, EuropeHost, StringComparison.OrdinalIgnoreCase);

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // One call tells both: whose key it is and what it may do.
        var key = await SignedAsync(HttpMethod.Get, "/v5/user/query-api", [], null, cancellationToken).ConfigureAwait(false);
        var uid = NullIfEmpty(key.Str("userID"));
        return new AccountInfo { AccountId = uid == "0" ? null : uid, Permissions = ParsePermissions(key) };
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement r)
    {
        var readOnly = r.Long("readOnly"); // 1 read only, 0 read and write
        var permissions = r.Obj("permissions");
        var granted = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (permissions is { ValueKind: JsonValueKind.Object } p)
        {
            foreach (var group in p.EnumerateObject())
            {
                var values = group.Value.ValueKind == JsonValueKind.Array
                    ? group.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray()
                    : [];
                if (values.Length > 0)
                    granted[group.Name] = values;
            }
        }
        var wallet = granted.GetValueOrDefault("Wallet") ?? [];

        bool? canTrade = null, canWithdraw = null;
        var notes = new List<string>();
        if (readOnly == 1)
        {
            // A read-only key still lists the areas it may read; none of them allows a change.
            canTrade = false;
            canWithdraw = false;
        }
        else if (readOnly == 0)
        {
            if (permissions is not null)
            {
                canTrade = TradeGroups.Any(granted.ContainsKey);
                canWithdraw = wallet.Contains("Withdraw");
                if (wallet.Any(TransferPermissions.Contains))
                    notes.Add("The key may move funds between accounts.");
            }
            notes.Add(granted.Count > 0
                ? $"Bybit marks this key read-write ({string.Join(", ", granted.Keys)})."
                : "Bybit marks this key read-write.");
        }

        bool? ipRestricted = null;
        if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ips", out var ips))
        {
            IEnumerable<string?> list = ips.ValueKind switch
            {
                JsonValueKind.Array => ips.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : null),
                JsonValueKind.String => ips.GetString()!.Split(','),
                _ => []
            };
            // "*" means any address.
            var bound = list.Select(i => i?.Trim()).Where(i => !string.IsNullOrEmpty(i)).ToArray();
            ipRestricted = bound.Length > 0 && !bound.Contains("*");
        }

        if (r.Long("deadlineDay") is >= 0 and var days)
            notes.Add($"Bybit will disable this key in {days} days (no IP address bound, or the password changed).");
        if (r.Bool("isMaster") == false)
            notes.Add("This key belongs to a sub-account. Bybit only accepts withdrawals from a main-account key.");
        if (r.Long("type") == 2)
            notes.Add("This key is connected to a third-party application.");

        return new KeyPermissionReport
        {
            // The call answers any valid key, and every key can read.
            CanRead = r.ValueKind == JsonValueKind.Object ? true : null,
            CanTrade = canTrade,
            CanWithdraw = canWithdraw,
            IpRestricted = ipRestricted,
            Notes = notes
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // Every regional site has its own coin list, so the catalogue is read with the account's key.
        var result = await SignedAsync(HttpMethod.Get, "/v5/asset/coin/query-info", [], null, cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(result, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement result, ChainMap chains)
    {
        var list = new List<AssetNetwork>();
        foreach (var row in result.Arr("rows"))
        {
            var asset = row.Str("coin")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(asset))
                continue;
            foreach (var c in row.Arr("chains"))
            {
                // "chain" is the code the other calls expect back; "chainType" is only a label.
                var chain = c.Str("chain");
                if (string.IsNullOrEmpty(chain))
                    continue;
                var networkId = chains.Resolve(asset, chain);
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                if (networkId == "lightning")
                    continue;
                // An empty fee means the coin cannot be withdrawn on this chain.
                var flatFee = c.Dec("withdrawFee");
                var percentageFee = c.Dec("withdrawPercentageFee") ?? 0m;
                list.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = chain,
                    NetworkId = networkId,
                    ChainName = NullIfEmpty(c.Str("chainType")),
                    DepositEnabled = c.Bool("chainDeposit") ?? false,
                    WithdrawEnabled = (c.Bool("chainWithdraw") ?? false) && flatFee is not null,
                    MinDeposit = Positive(c.Dec("depositMin")),
                    Confirmations = (int?)c.Long("confirmation"),
                    // With a percentage fee on top the flat figure is not the whole cost. The fee is then
                    // left unknown, so nothing is swept over this chain without knowing what it costs.
                    WithdrawFee = percentageFee > 0 ? null : flatFee,
                    WithdrawMin = c.Dec("withdrawMin"),
                    WithdrawPrecision = (int?)c.Long("minAccuracy"),
                    // The catalogue has no memo flag; a tag only shows up with the address itself.
                    MemoRequired = null,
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
        // Bybit has no call that creates an address; the query hands out the account's address for the chain.
        var result = await SignedAsync(HttpMethod.Get, "/v5/asset/deposit/query-address",
            [new("coin", asset.ToUpperInvariant()), new("chainType", chain)], null, cancellationToken).ConfigureAwait(false);
        // Only an entry that names the chain that was asked for is accepted, never just the first one.
        var entry = AddressEntries(result).FirstOrDefault(c => string.Equals(c.Str("chain"), chain, StringComparison.OrdinalIgnoreCase));
        var address = entry.Str("addressDeposit");
        if (string.IsNullOrWhiteSpace(address))
            throw new ExchangeApiException(Exchange, null, null, $"Bybit returned no deposit address for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = address,
            Memo = NullIfEmpty(entry.Str("tagDeposit"))
        };
    }

    /// <summary>The docs show "chains" as a list in one example and as a single object in another.</summary>
    private static IEnumerable<JsonElement> AddressEntries(JsonElement result) =>
        result.Obj("chains") is { ValueKind: JsonValueKind.Object } single ? [single] : result.Arr("chains");

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Time.GetUtcNow();
        var onChain = new Dictionary<string, DepositRecord>();
        var transfers = new Dictionary<string, DepositRecord>();
        foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
        {
            // Without a coin filter each list returns every asset.
            await CollectAsync("/v5/asset/deposit/query-record", start, end, row => ParseDeposit(row, Chains, now), onChain, cancellationToken).ConfigureAwait(false);
            await CollectAsync("/v5/asset/deposit/query-internal-record", start, end, row => ParseInternalDeposit(row, now), transfers, cancellationToken).ConfigureAwait(false);
        }
        return Merge(onChain.Values, transfers.Values);
    }

    private async Task CollectAsync(string path, DateTimeOffset start, DateTimeOffset end,
        Func<JsonElement, DepositRecord> parse, Dictionary<string, DepositRecord> into, CancellationToken cancellationToken)
    {
        string? cursor = null;
        while (true)
        {
            var page = await SignedAsync(HttpMethod.Get, path,
            [
                new("startTime", start.ToUnixTimeMilliseconds().Inv()),
                new("endTime", end.ToUnixTimeMilliseconds().Inv()),
                new("limit", PageSize.Inv()),
                new("cursor", cursor)
            ], null, cancellationToken).ConfigureAwait(false);
            var count = 0;
            foreach (var row in page.Arr("rows"))
            {
                count++;
                var record = parse(row);
                into[record.DepositId] = record;
            }
            // The cursor is set on the last page too, so a short page ends the listing as well.
            var next = page.Str("nextPageCursor");
            if (count < PageSize || string.IsNullOrEmpty(next) || next == cursor)
                break;
            cursor = next;
        }
    }

    /// <summary>
    /// Puts the two lists together. The docs do not say whether a transfer from another Bybit user can show
    /// up in both. If one does, both rows carry the same transfer id, and it is reported once, under the id
    /// of the main list.
    /// </summary>
    internal static IReadOnlyList<DepositRecord> Merge(IReadOnlyCollection<DepositRecord> onChain, IReadOnlyCollection<DepositRecord> transfers)
    {
        var transferIds = transfers.Where(t => t.TxId is not null).Select(t => (t.Asset, t.TxId)).ToHashSet();
        var inBoth = onChain.Where(d => d.TxId is not null && transferIds.Contains((d.Asset, d.TxId))).Select(d => (d.Asset, d.TxId)).ToHashSet();
        return onChain
            .Select(d => inBoth.Contains((d.Asset, d.TxId)) ? d with { IsInternal = true } : d)
            .Concat(transfers.Where(t => !inBoth.Contains((t.Asset, t.TxId))))
            .ToArray();
    }

    /// <summary>A row of the deposit list (deposits that came over a blockchain).</summary>
    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains, DateTimeOffset now)
    {
        var status = item.Long("status") ?? -1;
        var depositType = NullIfEmpty(item.Str("depositType"));
        var travelRule = item.Long("travelRuleStatus");
        var asset = (item.Str("coin") ?? "").ToUpperInvariant();
        var chain = NullIfEmpty(item.Str("chain"));
        var txId = NullIfEmpty(item.Str("txID"));
        var address = NullIfEmpty(item.Str("toAddress"));

        var rawStatus = status.Inv();
        if (depositType is not (null or "0"))
            rawStatus += $" (depositType {depositType})";
        if (travelRule is > 0)
            rawStatus += $" (travelRuleStatus {travelRule.Value.Inv()})";

        return new DepositRecord
        {
            DepositId = DepositIdOf(item, chain, txId, address),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amount") ?? 0m,
            Fee = item.Dec("depositFee"),
            State = MapStatus(status, depositType, travelRule),
            RawStatus = rawStatus,
            IsInternal = false,
            TxId = txId,
            Address = address,
            Memo = NullIfEmpty(item.Str("tag")),
            From = NullIfEmpty(item.Str("fromAddress")),
            // The row's only time. While it is still empty, the deposit is at least as old as this read.
            Timestamp = TimeOf(item.Long("successAt")) ?? now
        };
    }

    /// <summary>
    /// The row's own id. Bybit added it to the API in 2025; should a row come without one, the transaction
    /// output it describes identifies the deposit just as well and never changes either.
    /// </summary>
    private static string DepositIdOf(JsonElement item, string? chain, string? txId, string? address)
    {
        if (item.Str("id") is { Length: > 0 } id)
            return id;
        if (txId is null)
            throw new FormatException("A Bybit deposit carries neither an id nor a transaction id.");
        return $"tx:{chain}:{txId}:{item.Str("txIndex")}:{address}";
    }

    /// <summary>
    /// Deposit status: 0 unknown, 1 to be confirmed, 2 processing, 3 success, 4 failed, 7 rollback in
    /// progress, 70011 rolled back and deducted, 70012 still successful after the rollback review, 70013
    /// rollback failed and under manual review, 10011 and 10012 "funding pool" states whose meaning for the
    /// account is not documented. A success only counts when nothing else holds the deposit back.
    /// </summary>
    internal static DepositState MapStatus(long status, string? depositType, long? travelRuleStatus)
    {
        var state = status switch
        {
            3 or 70012 => DepositState.Settled,
            4 or 70011 => DepositState.Failed,
            7 => DepositState.Processing,
            70013 => DepositState.Held,
            _ => DepositState.Pending
        };
        if (state == DepositState.Failed)
            return state;
        // Travel rule: 0 approved, 1 the account owner has to name the sender, 2 under review, 3 rejected.
        switch (travelRuleStatus)
        {
            case 3:
                return DepositState.Failed;
            case 1 or 2:
                return DepositState.Held;
        }
        return depositType switch
        {
            null or "0" => state,
            // 20: stopped by the AML check, documents wanted. 50: blocked, has to be withdrawn on the website.
            "20" or "50" => DepositState.Held,
            // 10 is the part over the daily credit limit, which Bybit releases on its own. That, and any
            // type added later, is not final for as long as Bybit does not call the deposit a normal one.
            _ => state == DepositState.Settled ? DepositState.Pending : state
        };
    }

    /// <summary>A row of the internal deposit list (transfers from another Bybit account, off the blockchain).</summary>
    internal static DepositRecord ParseInternalDeposit(JsonElement item, DateTimeOffset now)
    {
        var status = item.Long("status") ?? -1;
        var compliance = item.Long("complianceStatus");
        var sender = NullIfEmpty(item.Str("fromMemberId"));
        if (sender == "0")
            sender = null;
        return new DepositRecord
        {
            DepositId = InternalPrefix + item.RequiredStr("id"),
            Asset = (item.Str("coin") ?? "").ToUpperInvariant(),
            // The row names no network and no deposit address, whatever the sender typed in.
            Chain = null,
            NetworkId = null,
            Amount = item.Dec("amount") ?? 0m,
            State = MapInternalStatus(status, compliance),
            RawStatus = compliance is > 0 ? $"{status.Inv()} (complianceStatus {compliance.Value.Inv()})" : status.Inv(),
            IsInternal = true,
            TxId = NullIfEmpty(item.Str("txID")),
            // The row's "address" is a masked e-mail address or phone number, not a deposit address, and
            // the docs do not say whose. Only the sender's UID is passed on.
            From = sender,
            Timestamp = TimeOf(item.Long("createdTime")) ?? now
        };
    }

    /// <summary>
    /// 1 processing, 2 success, 3 failed. Bybit Turkey adds a compliance status: 1 information still has to
    /// be collected, 2 collected, 3 completed. Until it is completed a successful transfer counts as held.
    /// </summary>
    internal static DepositState MapInternalStatus(long status, long? complianceStatus = null) => status switch
    {
        2 => complianceStatus is 1 or 2 ? DepositState.Held : DepositState.Settled,
        3 => DepositState.Failed,
        _ => complianceStatus == 1 ? DepositState.Held : DepositState.Pending
    };

    /// <summary>Bybit sends milliseconds in one list and seconds in the other. Null when the row has no time yet.</summary>
    private static DateTimeOffset? TimeOf(long? value) => value switch
    {
        null or <= 0 => null,
        < 100_000_000_000 => Json.FromSeconds(value.Value),
        _ => Json.FromMs(value.Value)
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        var coins = assets?.Select(a => a.ToUpperInvariant()).Distinct().ToArray()
                    ?? await FundingCoinsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<AssetBalance>();
        foreach (var coin in coins)
        {
            // Asked per coin: only this call knows what risk control still holds back, for example a
            // deposit that is credited but short of its security confirmations.
            var r = await SignedAsync(HttpMethod.Get, "/v5/asset/withdraw/withdrawable-amount", [new("coin", coin)], null, cancellationToken).ConfigureAwait(false);
            var available = r.Obj("withdrawableAmount")?.Obj(FundingWallet)?.Dec("withdrawableAmount") ?? 0m;
            if (available > 0)
                result.Add(new AssetBalance(coin, available));
        }
        return result;
    }

    /// <summary>The coins the Funding wallet holds anything of.</summary>
    private async Task<string[]> FundingCoinsAsync(CancellationToken cancellationToken)
    {
        var r = await SignedAsync(HttpMethod.Get, "/v5/asset/transfer/query-account-coins-balance",
            [new("accountType", FundingWallet)], null, cancellationToken).ConfigureAwait(false);
        return r.Arr("balance")
            .Where(b => b.Dec("walletBalance") is > 0)
            .Select(b => (b.Str("coin") ?? "").ToUpperInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToArray();
    }

    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await SignedAsync(HttpMethod.Post, "/v5/asset/withdraw/create", [], WithdrawBody(request, NowMs()), cancellationToken).ConfigureAwait(false);
        return new WithdrawalResult(Acknowledged(result, "id", "withdrawal"));
    }

    /// <summary>
    /// A field of the answer to a request that moved money. Bybit has taken the request by then. When the
    /// field cannot be read, that says nothing about what Bybit did with it, so it is neither a refusal nor
    /// an error in the answer's format: the outcome is open and has to be looked up.
    /// </summary>
    private string Acknowledged(JsonElement result, string field, string what) =>
        NullIfEmpty(result.Str(field))
        ?? throw UnknownOutcome($"The {what} request was accepted, but the answer has no readable '{field}'. Whether it went through has to be looked up.");

    internal static string WithdrawBody(WithdrawalRequest request, long timestampMs)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("coin", request.Asset.ToUpperInvariant());
            w.WriteString("chain", request.Chain);
            w.WriteString("address", request.Address);
            if (!string.IsNullOrEmpty(request.Memo))
                w.WriteString("tag", request.Memo);
            w.WriteString("amount", request.Amount.Inv());
            w.WriteNumber("timestamp", timestampMs);
            // Always over the blockchain. Left to itself Bybit turns a withdrawal to an address of another
            // Bybit account into an internal transfer, which is not what the caller asked for.
            w.WriteNumber("forceChain", 1);
            w.WriteString("accountType", FundingWallet);
            // Bybit uses it for "idempotent verification". What a second request with the same id is
            // answered with is not documented (not verified), so nothing here counts on a refusal.
            w.WriteString("requestId", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        // The withdrawal list is asked by Bybit's own id. As far as it is documented it neither takes nor
        // returns the request id that went out with the withdrawal, so no reading of it can prove that a
        // withdrawal was never made. Without Bybit's id the answer is "cannot tell", never "not found": a
        // caller that took a null for "not sent" would send the funds a second time.
        if (string.IsNullOrWhiteSpace(withdrawalId))
            throw UnknownOutcome("A withdrawal can only be looked up by the id the exchange gave it, not by the request id. Whether this withdrawal was made cannot be told from here.");
        // Type 2 lists withdrawals over a blockchain and transfers inside Bybit alike. Only a main-account key may ask.
        var result = await SignedAsync(HttpMethod.Get, "/v5/asset/withdraw/query-record",
            [new("withdrawID", withdrawalId), new("withdrawType", "2")], null, cancellationToken).ConfigureAwait(false);
        // Only the row that carries the id that was asked for is accepted, never just the first one.
        foreach (var row in result.Arr("rows"))
        {
            if (row.Str("withdrawId") == withdrawalId)
                return ReadListed(() => ParseWithdrawal(row), "withdrawal");
        }
        // Bybit gave this id out itself, so "never accepted" cannot be the reason. Without a time range
        // the list covers 30 days; an older withdrawal is simply not shown any more.
        return new WithdrawalStatus { WithdrawalId = withdrawalId, State = WithdrawalState.Unknown, RawStatus = ExchangeLookup.NotListed };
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

    internal static WithdrawalStatus ParseWithdrawal(JsonElement row)
    {
        var status = row.Str("status") ?? "";
        // Empty when the withdrawal failed or was cancelled, and until it has been sent.
        var txId = NullIfEmpty(row.Str("txID"));
        // 1: a transfer inside Bybit, which has no blockchain transaction to wait for.
        var offChain = row.Long("withdrawType") == 1;
        return new WithdrawalStatus
        {
            WithdrawalId = row.RequiredStr("withdrawId"),
            State = MapWithdrawalStatus(status, sent: txId is not null || offChain),
            TxId = txId,
            Fee = row.Dec("withdrawFee"),
            Amount = row.Dec("amount"),
            RawStatus = status
        };
    }

    /// <summary>
    /// Bybit lists the status words without explaining them. "BlockchainConfirmed" is final by its name.
    /// "success" is where the documented examples end up; it only counts as completed once the row carries
    /// the transaction that was sent. The "HighValueReview" words are Bybit Turkey's: a rejection there is
    /// followed by a refund, and only the refund puts the funds back on the account.
    /// </summary>
    internal static WithdrawalState MapWithdrawalStatus(string status, bool sent) => status.ToLowerInvariant() switch
    {
        "blockchainconfirmed" => WithdrawalState.Completed,
        "success" => sent ? WithdrawalState.Completed : WithdrawalState.Pending,
        "securitycheck" or "pending" or "moreinformationrequired"
            or "highvaluereviewpending" or "highvaluerevieweddsubmission"
            or "highvaluereviewrejected" or "highvaluereviewrejectedrfunding" or "highvaluereviewrejectedrefunding" => WithdrawalState.Pending,
        "cancelbyuser" or "reject" or "fail" or "highvaluereviewrejectedrefunded" => WithdrawalState.Failed,
        // "Unknown" is a status of Bybit's own ("a rare status"); a word added later is not guessed at either.
        _ => WithdrawalState.Unknown
    };

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetSpotMarketAsync(baseAsset, quoteAsset, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var baseCoin = baseAsset.ToUpperInvariant();
        var quoteCoin = quoteAsset.ToUpperInvariant();
        JsonElement result;
        try
        {
            // Public, and asked of the account's own site: every regional site lists its own markets.
            result = await PublicAsync("/v5/market/instruments-info",
                [new("category", SpotCategory), new("symbol", baseCoin + quoteCoin)], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException e) when (e.Code is "10001" or "170121")
        {
            // The docs do not say how a symbol that does not exist is answered: with an empty list, or with
            // "Request parameter error" or "Invalid symbol". Either way there is no such market.
            return null;
        }
        return ParseSpotMarket(result, baseCoin, quoteCoin);
    }

    internal static SpotMarket? ParseSpotMarket(JsonElement result, string baseAsset, string quoteAsset)
    {
        foreach (var item in result.Arr("list"))
        {
            // Told by its two coins, so a symbol that merely reads like the pair is never taken for it.
            if (!string.Equals(item.Str("baseCoin"), baseAsset, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Str("quoteCoin"), quoteAsset, StringComparison.OrdinalIgnoreCase))
                continue;
            var symbol = item.Str("symbol");
            if (string.IsNullOrEmpty(symbol) || !string.Equals(item.Str("status"), "Trading", StringComparison.OrdinalIgnoreCase))
                return null;
            var lot = item.Obj("lotSizeFilter") ?? default;
            return new SpotMarket
            {
                Symbol = symbol,
                Base = baseAsset,
                Quote = quoteAsset,
                // minOrderQty is still listed, but Bybit no longer checks it and says to go by the order value.
                MinAmount = null,
                MinValue = Positive(lot.Dec("minOrderAmt")),
                AmountStep = Positive(lot.Dec("basePrecision")),
                // Documented as the most one market order may sell. Bybit adjusts it from time to time.
                MaxAmount = Positive(lot.Dec("maxMarketOrderQty")),
                // The symbol also carries maxOrderAmt. What it limits is not documented (not verified), so
                // it is not passed on as the largest value of a market order.
                MaxValue = null
            };
        }
        return null;
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetTradingBalancesAsync(assets, cancellationToken).ConfigureAwait(false);
        // Without a coin filter the call returns every coin the Unified account holds anything of.
        var result = await SignedAsync(HttpMethod.Get, "/v5/account/wallet-balance",
            [new("accountType", TradingWallet)], null, cancellationToken).ConfigureAwait(false);
        return ParseTradingBalances(result, assets);
    }

    internal static IReadOnlyList<AssetBalance> ParseTradingBalances(JsonElement result, IReadOnlyCollection<string>? assets)
    {
        var balances = new List<AssetBalance>();
        foreach (var account in result.Arr("list"))
        {
            if (account.Str("accountType") is { Length: > 0 } type && type != TradingWallet)
                continue;
            foreach (var c in account.Arr("coin"))
            {
                var coin = (c.Str("coin") ?? "").ToUpperInvariant();
                // What open spot orders hold cannot be sold again, and what was borrowed is not the account's own.
                // Not verified: the research notes do not describe this call. They name walletBalance and
                // locked only for the coin entries of the private wallet stream, and spotBorrow nowhere. A
                // field that is missing counts as zero, so at worst more is reported than can be sold.
                var available = (c.Dec("walletBalance") ?? 0m) - (c.Dec("locked") ?? 0m) - (c.Dec("spotBorrow") ?? 0m);
                if (coin.Length > 0 && available > 0 && Wanted(assets, coin))
                    balances.Add(new AssetBalance(coin, available));
            }
        }
        return balances;
    }

    public override async Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsTrading)
            return await base.TransferAsync(request, cancellationToken).ConfigureAwait(false);
        var transferId = TransferIdOf(request.ClientId);
        var result = await SignedAsync(HttpMethod.Post, "/v5/asset/transfer/inter-transfer", [], TransferBody(request, transferId), cancellationToken).ConfigureAwait(false);
        // The id that was sent is the one the transfer list is asked by. Bybit may answer before the transfer is through.
        return new WalletTransferResult(transferId, MapTransferStatus(Acknowledged(result, "status", "transfer")));
    }

    internal static string TransferBody(WalletTransferRequest request, string transferId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Asset);
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to transfer must be positive.");
        if (request.From == request.To)
            throw new ArgumentException("A transfer needs two different wallets.", nameof(request));
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            // Bybit refuses a second transfer with the same id ("TransferId exist").
            w.WriteString("transferId", transferId);
            w.WriteString("coin", request.Asset.ToUpperInvariant());
            w.WriteString("amount", Plain(request.Amount));
            w.WriteString("fromAccountType", WalletCode(request.From));
            w.WriteString("toAccountType", WalletCode(request.To));
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string WalletCode(WalletKind wallet) => wallet switch
    {
        WalletKind.Funding => FundingWallet,
        WalletKind.Trading => TradingWallet,
        _ => throw new ArgumentOutOfRangeException(nameof(wallet), wallet, "Unknown wallet.")
    };

    // Any fixed value does; it only has to stay the same, or old client ids would get new transfer ids.
    private static readonly Guid TransferNamespace = new("5c0f6f0e-8f4b-4a53-9d5e-2a6f0c1b7e34");

    /// <summary>
    /// Bybit wants a UUID as the id of a transfer. A client id of 32 hex digits is one once the dashes are
    /// in. Any other client id is turned into a name-based UUID (RFC 4122, version 5), so the same client
    /// id always gives the same transfer id and a transfer can be found again from its client id alone.
    /// </summary>
    internal static string TransferIdOf(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (Guid.TryParseExact(clientId, "N", out var guid) || Guid.TryParseExact(clientId, "D", out guid))
            return guid.ToString("D");
        return NameBasedUuid(TransferNamespace, clientId).ToString("D");
    }

    /// <summary>The version 5 UUID of a name: the SHA-1 of namespace and name, stamped with version and variant.</summary>
    internal static Guid NameBasedUuid(Guid nameSpace, string name)
    {
        var text = Encoding.UTF8.GetBytes(name);
        var input = new byte[16 + text.Length];
        nameSpace.TryWriteBytes(input, bigEndian: true, out _);
        text.CopyTo(input, 16);
        // SHA-1 is what version 5 is defined with. Nothing here is a secret; the hash only spreads the name.
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(input, hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }

    public override async Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetTransferAsync(transferId, clientId, asset, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(transferId) ? TransferIdOf(clientId) : transferId;
        // Without a time range the list covers the last seven days.
        var result = await SignedAsync(HttpMethod.Get, "/v5/asset/transfer/query-inter-transfer-list",
            [new("transferId", id)], null, cancellationToken).ConfigureAwait(false);
        foreach (var row in result.Arr("list"))
        {
            if (IsTransfer(row.Str("transferId"), id))
                return new WalletTransferResult(id, MapTransferStatus(row.Str("status")));
        }
        // Never "no such transfer". That a transfer is listed as soon as Bybit has taken it is not documented:
        // a list without it can mean that it was never made, that it is not listed yet, or that it is older
        // than the list goes back. A caller that took a null for "not moved" would move the funds again.
        return new WalletTransferResult(id, WalletTransferState.Unknown);
    }

    /// <summary>The documented example lists a transfer as "selfTransfer_" followed by the UUID.</summary>
    private static bool IsTransfer(string? listedId, string id) =>
        listedId is not null &&
        (string.Equals(listedId, id, StringComparison.OrdinalIgnoreCase) || listedId.EndsWith("_" + id, StringComparison.OrdinalIgnoreCase));

    internal static WalletTransferState MapTransferStatus(string? status) => status?.ToUpperInvariant() switch
    {
        "SUCCESS" => WalletTransferState.Done,
        "PENDING" => WalletTransferState.Pending,
        "FAILED" => WalletTransferState.Failed,
        // STATUS_UNKNOWN, a missing status, or a word added later.
        _ => WalletTransferState.Unknown
    };

    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsTrading)
            return await base.SellMarketAsync(request, cancellationToken).ConfigureAwait(false);
        var result = await SignedAsync(HttpMethod.Post, "/v5/order/create", [], SellBody(request), cancellationToken).ConfigureAwait(false);
        // Bybit only confirms that it took the order. How the order ended is read from the order lists.
        return new SpotOrderResult { OrderId = Acknowledged(result, "orderId", "order"), State = SpotOrderState.Pending };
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
            w.WriteString("category", SpotCategory);
            w.WriteString("symbol", request.Market.Symbol);
            w.WriteString("side", "Sell");
            w.WriteString("orderType", "Market");
            w.WriteString("qty", Plain(request.Amount));
            // Says outright that the quantity is in the coin that is sold, not in the coin it is sold for.
            w.WriteString("marketUnit", "baseCoin");
            // Never on borrowed funds.
            w.WriteNumber("isLeverage", 0);
            // Bybit refuses a second order with the same id.
            w.WriteString("orderLinkId", request.ClientId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // Where an order is looked for, in this order: the list of open orders, which also holds the latest
    // closed ones, then the history for older orders. Both are asked by the id alone. No filter by status
    // is sent: how the history takes one, let alone several statuses in one, is not documented (not
    // verified), and an order that a filter hid would pass for one that was never placed.
    private static readonly string[] OrderLists = ["/v5/order/realtime", "/v5/order/history"];

    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!SupportsTrading)
            return await base.GetOrderAsync(market, orderId, clientId, cancellationToken).ConfigureAwait(false);
        var byOrderId = !string.IsNullOrWhiteSpace(orderId);
        if (!byOrderId)
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var (field, value) = byOrderId ? ("orderId", orderId!) : ("orderLinkId", clientId);
        foreach (var path in OrderLists)
        {
            var result = await SignedAsync(HttpMethod.Get, path,
                [new("category", SpotCategory), new(field, value)], null, cancellationToken).ConfigureAwait(false);
            // Only the row that carries the id that was asked for is accepted, never just the first one.
            foreach (var row in result.Arr("list"))
            {
                if (row.Str(field) == value)
                    return ReadListed(() => ParseOrder(row, market), "order");
            }
        }
        // Bybit takes an order before it lists it: placing one is asynchronous. An order whose id Bybit gave
        // out is therefore never reported as missing; it has just not said yet how the order ended.
        if (byOrderId)
            return new SpotOrderResult { OrderId = orderId!, State = SpotOrderState.Pending };
        // By the client id alone nothing proves that the order was not placed. Neither list has to show an
        // order the moment it was taken, and no error code that says "no such order" is documented. Null would
        // tell the caller that it may sell again, so this is never answered with null.
        throw UnknownOutcome("No order with this client id is listed. The lists can be behind, so that does not prove the order was never placed.");
    }

    internal static SpotOrderResult ParseOrder(JsonElement row, SpotMarket market)
    {
        var status = row.Str("orderStatus") ?? "";
        var sold = row.Dec("cumExecQty") ?? 0m;
        var rawStatus = status;
        if (row.Str("rejectReason") is { Length: > 0 } reason && reason != "EC_NoError")
            rawStatus += $" (rejectReason {reason})";
        if (row.Str("cancelType") is { Length: > 0 } cancel && cancel != "UNKNOWN")
            rawStatus += $" (cancelType {cancel})";
        var (fee, feeAsset) = ReadFee(row, market.Quote);
        return new SpotOrderResult
        {
            OrderId = row.RequiredStr("orderId"),
            State = MapOrderStatus(status, sold),
            Sold = sold,
            // The value of the fills in the quote coin, before the fee.
            Received = row.Dec("cumExecValue") ?? 0m,
            Fee = fee,
            FeeAsset = feeAsset,
            RawStatus = rawStatus
        };
    }

    /// <summary>
    /// Open: New, PartiallyFilled, Untriggered. Ended: Filled, PartiallyFilledCanceled (a market order that
    /// found too little to sell everything), Cancelled, Rejected, Deactivated. An order that ended counts as
    /// done when anything was sold, and as failed when nothing was.
    /// </summary>
    internal static SpotOrderState MapOrderStatus(string status, decimal sold) => status.ToLowerInvariant() switch
    {
        // A filled order without a filled quantity contradicts itself; wait for an answer that adds up.
        "filled" => sold > 0 ? SpotOrderState.Done : SpotOrderState.Pending,
        "partiallyfilledcanceled" or "partiallyfilledcancelled" or "cancelled" or "canceled" or "rejected" or "deactivated" =>
            sold > 0 ? SpotOrderState.Done : SpotOrderState.Failed,
        _ => SpotOrderState.Pending
    };

    /// <summary>
    /// The fee of an order. <c>cumFeeDetail</c> names each coin a fee was taken in with its amount. One fee
    /// can be passed on; the one in the quote coin goes first, because it lowers what the sale brought in.
    /// The older <c>cumExecFee</c> is not used: Bybit has retired it for spot, and it does not name its coin.
    /// </summary>
    private static (decimal? Fee, string? Asset) ReadFee(JsonElement row, string quoteAsset)
    {
        var detail = row.Obj("cumFeeDetail");
        // Documented as an object; a text that holds the object is read as well.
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
        if (detail is not { ValueKind: JsonValueKind.Object } fees)
            return (null, null);
        (decimal Fee, string Asset)? other = null;
        foreach (var entry in fees.EnumerateObject())
        {
            if (!decimal.TryParse(fees.Str(entry.Name), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
                continue;
            var asset = entry.Name.ToUpperInvariant();
            if (string.Equals(asset, quoteAsset, StringComparison.OrdinalIgnoreCase))
                return (amount, asset);
            other ??= (amount, asset);
        }
        return other is { } fee ? (fee.Fee, fee.Asset) : (null, null);
    }

    /// <summary>An amount without trailing zeros, so a strict count of its decimals cannot trip over them.</summary>
    private static string Plain(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>Sends a request that needs no key and returns the answer's <c>result</c>.</summary>
    private async Task<JsonElement> PublicAsync(string path, IEnumerable<KeyValuePair<string, string?>> query, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"{path}?{RequestSigner.BuildQuery(query)}"));
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("result") ?? default;
    }

    /// <summary>
    /// Sends a signed request and returns the answer's <c>result</c>. The signature covers
    /// timestamp + key + receive window + (query string for GET, JSON body for POST).
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> query, string? body, CancellationToken cancellationToken)
    {
        var queryString = RequestSigner.BuildQuery(query);
        var timestamp = NowMs();
        var signature = RequestSigner.Bybit(Credentials.ApiSecret, timestamp, Credentials.ApiKey, RecvWindow, body ?? queryString);
        using var request = new HttpRequestMessage(method, MakeUri(queryString.Length == 0 ? path : $"{path}?{queryString}"));
        // Without validation, so a malformed value can never end up in an exception message.
        request.Headers.TryAddWithoutValidation("X-BAPI-API-KEY", Credentials.ApiKey);
        request.Headers.TryAddWithoutValidation("X-BAPI-TIMESTAMP", timestamp.Inv());
        request.Headers.TryAddWithoutValidation("X-BAPI-SIGN", signature);
        request.Headers.TryAddWithoutValidation("X-BAPI-RECV-WINDOW", RecvWindow.Inv());
        if (body is not null)
            request.Content = JsonBody(body);
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("result") ?? default;
    }

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("retCode"), Redact(NullIfEmpty(root.Str("retMsg")) ?? "Request failed"));

    /// <summary>Bybit answers HTTP 200 with a non-zero <c>retCode</c> when a request fails.</summary>
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        var code = root.Str("retCode");
        if (code is null || code == "0")
            return null;
        var (_, message) = ReadError(root);
        return (code, message, StatusFor(code));
    }

    // A few well-known codes, so callers can tell rate limits and key problems apart.
    private static HttpStatusCode? StatusFor(string code) => code switch
    {
        "10006" or "10018" => HttpStatusCode.TooManyRequests,
        "10003" or "10004" or "10007" or "33004" => HttpStatusCode.Unauthorized,
        "10005" or "10010" => HttpStatusCode.Forbidden,
        _ => null
    };

    // Bybit repeats the signed string in some error messages. It holds the API key and never the secret;
    // neither is passed on.
    private string Redact(string message)
    {
        foreach (var value in new[] { Credentials.ApiSecret, Credentials.ApiKey })
        {
            if (value.Length >= 4)
                message = message.Replace(value, "***", StringComparison.Ordinal);
        }
        return message;
    }

    private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
}
