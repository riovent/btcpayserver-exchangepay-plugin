using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.WhiteBit;

/// <summary>
/// WhiteBIT v4 API, Main balance: deposits arrive there and withdrawals leave from there. whitebit.eu,
/// whitebit.tr and whitebit.ge are the same API on their own hosts.
/// </summary>
public sealed class WhiteBitClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(WhiteBitExchange.Descriptor, http, options, time)
{
    // Rows per request. The history takes up to 500, but it is read newest first and the newest rows are
    // the ones wanted, so a smaller page keeps the usual answer short.
    internal const int PageSize = 100;
    // The history refuses a request whose offset + limit reaches this.
    internal const int MaxOffset = 10_000;
    private const string HistoryPath = "/api/v4/main-account/history";
    private const string TransferPath = "/api/v4/main-account/transfer";
    private const string TransferHistoryPath = "/api/v4/main-account/transfer/history";
    // Pages of the transfer history read to confirm one transfer. The record looked for is among the
    // newest; when it is not found this far up, the answer is "unknown" rather than a longer search.
    internal const int MaxTransferPages = 10;
    // Stands in the marker of a transfer for "this direction had no transfer before".
    private const string NoTransferBefore = "-";
    private const string OpenOrdersPath = "/api/v4/orders";
    private const string FinishedOrdersPath = "/api/v4/trade-account/order/history";
    private const string DealsPath = "/api/v4/trade-account/executed-history";
    // The most deals one request returns.
    internal const int DealPageSize = 500;
    // The raw status of an order or a withdrawal that WhiteBIT took and none of its lists shows.
    internal const string NotListed = ExchangeLookup.NotListed;

    /// <summary>
    /// How long WhiteBIT takes a signed request: its nonce is the time it was signed at and "must be within
    /// ±5 seconds of server time". An order, a withdrawal or a transfer whose answer was lost can still be
    /// taken that long after it was sent, so a lookup that finds nothing proves nothing before then.
    /// </summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(5);

    // The states in which WhiteBIT reports an order that has ended. All but the first can come with a
    // part sold: a market order that the book could not fill is canceled for the rest.
    private static readonly HashSet<string> EndedOrderStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "FILLED", "CANCELED", "CANCELED_TAKER_BAND", "CANCELED_STP",
        "AUTO_CANCELED_REDUCE_ONLY", "AUTO_CANCELED_LIQUIDATION", "MAINTENANCE"
    };

    private long _lastNonce;

    // On whitebit.eu every withdrawal must name its recipient (travel rule) and the Turkish site, which
    // WhiteBIT's pages name both whitebit.tr and whitebit-tr.com, wants a payment description. A sweep
    // request carries neither, so sweeping is only offered on the other sites.
    private static readonly string[] HostsWithoutSweep = ["whitebit.eu", "whitebit.tr", "whitebit-tr.com"];
    private static readonly string[] RegionsWithoutSweep = ["eu", "tr"];

    /// <summary>
    /// False on the EU and the Turkish site. The site is told by the region that was picked and by the host
    /// the requests go to, a host under one of the sites' names included, so an address typed in by hand
    /// is recognised too.
    /// </summary>
    public override bool SupportsWithdrawal =>
        !RegionsWithoutSweep.Contains(Options.Region?.Trim(), StringComparer.OrdinalIgnoreCase) &&
        !HostsWithoutSweep.Any(site => BaseUri.Host.Equals(site, StringComparison.OrdinalIgnoreCase) ||
                                       BaseUri.Host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase));

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // WhiteBIT has no call that names the account or says what a key may do. Reading one row of the
        // history proves the key, the signature and the one endpoint that receiving payments cannot do without.
        await SignedAsync(HistoryPath, w =>
        {
            w.WriteNumber("transactionMethod", 1);
            w.WriteNumber("limit", 1);
            w.WriteNumber("offset", 0);
        }, cancellationToken).ConfigureAwait(false);
        return new AccountInfo { AccountId = null, Permissions = new KeyPermissionReport { CanRead = true } };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // Both lists are public. They are read from the account's own host: each WhiteBIT site has its own.
        var assets = await PublicAsync("/api/v4/public/assets", cancellationToken).ConfigureAwait(false);
        JsonElement? fees = null;
        try
        {
            fees = await PublicAsync("/api/v4/public/fee", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ExchangeApiException or HttpRequestException)
        {
            // Without the fee list the networks are still right; only withdrawal fees stay unknown.
        }
        return ParseAssetNetworks(assets, fees, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement assets, JsonElement? fees, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        if (assets.ValueKind != JsonValueKind.Object)
            return result;
        var feeByNetwork = IndexFees(fees);
        foreach (var entry in assets.EnumerateObject())
        {
            var asset = entry.Name.Trim().ToUpperInvariant();
            var a = entry.Value;
            // The list mixes three kinds of entries and has no type field. Crypto assets are the ones with
            // "confirmations"; fiat currencies carry "providers" instead, fiat payment methods neither.
            if (asset.Length == 0 || a.Obj("providers") is not null || a.Obj("confirmations") is not { ValueKind: JsonValueKind.Object } confirmations)
                continue;
            var networks = a.Obj("networks");
            var deposits = Strings(networks, "deposits");
            var withdraws = Strings(networks, "withdraws");
            // The default network first, so it wins when two codes mean the same network. A network that is
            // switched off drops out of "deposits" and "withdraws" but keeps its confirmation counts.
            var codes = new[] { networks?.Str("default") }
                .Concat(deposits).Concat(withdraws).Concat(confirmations.EnumerateObject().Select(p => p.Name))
                .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                .Where(c => chains.Resolve(asset, c) != "lightning")
                .ToArray();
            var canDeposit = a.Bool("can_deposit") ?? false;
            var canWithdraw = a.Bool("can_withdraw") ?? false;
            var limits = a.Obj("limits");
            var tradingConfirmations = a.Obj("confirmations_for_trading");
            var assetName = DisplayText(a.Str("name"));
            foreach (var code in codes)
            {
                var fee = FindFee(feeByNetwork, asset, code, single: codes.Length == 1);
                var withdrawFee = fee?.Obj("withdraw");
                result.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = code,
                    NetworkId = chains.Resolve(asset, code),
                    AssetName = assetName,
                    // The fee list also says when a direction is open on the site but closed to the API,
                    // which is the only way in here: the address is asked for and the withdrawal sent by API.
                    DepositEnabled = canDeposit && deposits.Contains(code, StringComparer.OrdinalIgnoreCase) &&
                                     fee?.Bool("is_api_depositable") != false,
                    WithdrawEnabled = canWithdraw && withdraws.Contains(code, StringComparer.OrdinalIgnoreCase) &&
                                      fee?.Bool("is_api_withdrawal") != false,
                    // Smaller deposits are not lost: WhiteBIT adds them up per address and credits the sum
                    // once it reaches the minimum, or cancels them after seven days.
                    MinDeposit = Positive(limits?.Obj("deposit")?.Obj(code)?.Dec("min")) ?? Positive(a.Dec("min_deposit")),
                    // The count after which the deposit is credited; withdrawing it takes "confirmations".
                    Confirmations = (int?)(tradingConfirmations?.Long(code) ?? confirmations.Long(code)),
                    // A percentage fee is not a flat fee, so it is left unknown rather than understated.
                    WithdrawFee = withdrawFee is { } w && w.Obj("flex") is null ? w.Dec("fixed") : null,
                    WithdrawMin = Positive(limits?.Obj("withdraw")?.Obj(code)?.Dec("min")) ?? Positive(withdrawFee?.Dec("min_amount")) ?? Positive(a.Dec("min_withdraw")),
                    // Zero stands for "no limit". The figures are read in the order of the minimum: the
                    // network's own first, the asset's last.
                    WithdrawMax = Positive(limits?.Obj("withdraw")?.Obj(code)?.Dec("max")) ?? Positive(withdrawFee?.Dec("max_amount")) ?? Positive(a.Dec("max_withdraw")),
                    WithdrawPrecision = (int?)a.Long("currency_precision"),
                    // The memo flags are per asset, not per network: only an asset with one network can be answered.
                    MemoRequired = codes.Length == 1 ? a.Obj("memo")?.Bool("deposit") ?? a.Bool("is_memo") : null
                });
            }
        }
        return KeepFirstPerNetwork(result);
    }

    /// <summary>
    /// The fee list by (ticker, network). WhiteBIT documents plain tickers as keys and does not show how an
    /// asset with several networks is listed; "USDT (ERC20)" style keys are read as ticker and network.
    /// </summary>
    private static Dictionary<(string Asset, string? Network), JsonElement> IndexFees(JsonElement? fees)
    {
        var index = new Dictionary<(string, string?), JsonElement>();
        if (fees is not { ValueKind: JsonValueKind.Object } list)
            return index;
        foreach (var entry in list.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
                continue;
            var key = entry.Name.Trim();
            string? network = null;
            var open = key.IndexOf(" (", StringComparison.Ordinal);
            if (open > 0 && key.EndsWith(')'))
            {
                network = key[(open + 2)..^1].Trim().ToUpperInvariant();
                key = key[..open];
            }
            var asset = (NullIfEmpty(entry.Value.Str("ticker")) ?? key).Trim().ToUpperInvariant();
            index[(asset, network)] = entry.Value;
        }
        return index;
    }

    private static JsonElement? FindFee(Dictionary<(string Asset, string? Network), JsonElement> fees, string asset, string code, bool single)
    {
        if (fees.TryGetValue((asset, code.ToUpperInvariant()), out var exact))
            return exact;
        // An entry without a network can only be trusted for an asset that has one network.
        return single && fees.TryGetValue((asset, null), out var plain) ? plain : null;
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        // Creates the address on the first call and returns the same one from then on.
        var r = await SignedAsync("/api/v4/main-account/address", w =>
        {
            w.WriteString("ticker", asset.ToUpperInvariant());
            w.WriteString("network", chain);
        }, cancellationToken).ConfigureAwait(false);
        var account = r.Obj("account");
        var address = account?.Str("address");
        if (string.IsNullOrWhiteSpace(address))
            throw new ExchangeApiException(Exchange, null, null, $"WhiteBIT returned no deposit address for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = address,
            Memo = NullIfEmpty(account?.Str("memo"))
        };
    }

    /// <summary>
    /// The history has no date filter: it is read newest first, a page at a time, until a page reaches back
    /// past the start of the range. One request covers every asset.
    /// </summary>
    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Records carry whole seconds, so the range is compared in whole seconds too.
        var from = query.From.ToUnixTimeSeconds();
        var to = query.To.ToUnixTimeSeconds();
        if (to < from)
            return [];
        // By id: a deposit that arrives while the pages are read pushes the rows down by one, and the last
        // row of a page then comes back as the first row of the next.
        var result = new Dictionary<string, DepositRecord>();
        for (var offset = 0; ; offset += PageSize)
        {
            if (offset + PageSize >= MaxOffset)
                throw new ExchangeApiException(Exchange, null, null,
                    $"WhiteBIT's history cannot be read past its newest {MaxOffset} records, and the requested range reaches further back.");
            var pageOffset = offset;
            var page = await SignedAsync(HistoryPath, w =>
            {
                w.WriteNumber("transactionMethod", 1);
                w.WriteNumber("limit", PageSize);
                w.WriteNumber("offset", pageOffset);
            }, cancellationToken).ConfigureAwait(false);
            // An answer without the list is no empty history: read as one, deposits would go unseen.
            if (page.Obj("records") is not { ValueKind: JsonValueKind.Array } records)
                throw new ExchangeApiException(Exchange, null, null, "WhiteBIT's history answer carries no list of records.");
            var count = 0;
            var reachedStart = false;
            foreach (var item in records.EnumerateArray())
            {
                count++;
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ExchangeApiException(Exchange, null, null, "WhiteBIT's history holds a record that cannot be read.");
                // Method 2 is a withdrawal. The request asks for deposits only; this guards against a filter that was ignored.
                if (item.Long("method") is { } method && method != 1)
                    continue;
                var record = ParseDeposit(item, Chains);
                var created = record.Timestamp.ToUnixTimeSeconds();
                if (created < from)
                    // A record without a time says nothing about how far back the page reaches.
                    reachedStart |= created > 0;
                else if (created <= to)
                    result[record.DepositId] = record;
            }
            if (count < PageSize || reachedStart)
                break;
            if (page.Long("total") is { } total && offset + count >= total)
                break;
        }
        return result.Values.ToArray();
    }

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains)
    {
        var status = item.Long("status") ?? -1;
        var asset = (item.Str("ticker") ?? "").ToUpperInvariant();
        // Only named for assets with more than one network.
        var chain = NullIfEmpty(item.Str("network"));
        var txId = NullIfEmpty(item.Str("transactionHash"));
        var address = NullIfEmpty(item.Str("address"));
        var memo = NullIfEmpty(item.Str("memo"));
        var amount = item.Str("amount") ?? "0";
        var createdAt = (long)(item.Dec("createdAt") ?? 0m);
        return new DepositRecord
        {
            // transaction_id is WhiteBIT's own id of the record, unique and never reused. A record without
            // one gets an id made of the fields that do not change while its status does.
            DepositId = NullIfEmpty(item.Str("transaction_id"))
                        ?? $"h:{asset}:{chain}:{txId}:{address}:{memo}:{amount}:{createdAt.Inv()}",
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = item.Dec("amount") ?? 0m,
            Fee = Positive(item.Dec("fee")),
            State = MapStatus(status),
            RawStatus = status.Inv(),
            // WhiteBIT may route a transfer from another of its users off-chain, but does not say how such
            // a record looks. Nothing in it can be relied on to tell, so it is never claimed.
            IsInternal = false,
            TxId = txId,
            Address = address,
            Memo = memo,
            // Documented in seconds; a value too large for that is taken as milliseconds.
            Timestamp = createdAt > 99_999_999_999 ? Json.FromMs(createdAt) : Json.FromSeconds(createdAt)
        };
    }

    // 3, 7 successful; 4, 9 canceled; 5 unconfirmed by user; 15, 23 pending; 21 on hold (AML);
    // 22 uncredited, below the minimum; 26 waiting for the AML check; 27 awaiting travel-rule verification;
    // 28 travel-rule confirmation in progress; 29 credited, part held until full confirmation.
    internal static DepositState MapStatus(long status) => status switch
    {
        3 or 7 => DepositState.Settled,
        29 => DepositState.Processing,
        4 or 9 => DepositState.Failed,
        // Waiting for the account owner: a confirmation, an answer to compliance, the sender's details.
        5 or 21 or 27 => DepositState.Held,
        _ => DepositState.Pending
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        // Asked without a ticker on purpose: with one the answer has a different shape.
        var r = await SignedAsync("/api/v4/main-account/balance", null, cancellationToken).ConfigureAwait(false);
        return Balances(r)
            // Deposits credited before their last confirmation count in main_balance but cannot be withdrawn yet.
            .Select(p => new AssetBalance(p.Name.ToUpperInvariant(),
                (p.Value.Dec("main_balance") ?? 0m) - (p.Value.Dec("pending_deposit_amount") ?? 0m)))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    /// <summary>
    /// Both balance calls answer with an object keyed by ticker. An account that holds nothing may answer
    /// with an empty list instead (not verified live); any other answer is not read as "no balance".
    /// </summary>
    private IEnumerable<JsonProperty> Balances(JsonElement answer) => answer.ValueKind switch
    {
        JsonValueKind.Object => answer.EnumerateObject(),
        JsonValueKind.Array when answer.GetArrayLength() == 0 => [],
        _ => throw new ExchangeApiException(Exchange, null, null, "WhiteBIT's answer holds no balances.")
    };

    /// <summary>
    /// Asks for the withdrawal once. WhiteBIT answers 201 with an empty list: "Validation succeeded and
    /// withdraw creation process is started", so the withdrawal itself is made after the answer and is
    /// tracked under the uniqueId of the request, which is the client id. Only that answer is read as
    /// accepted: a success without a body, or with another body, leaves open what happened. WhiteBIT refuses
    /// a uniqueId it has seen before ("The unique id has already been taken."); that refusal is answered
    /// with the withdrawal that carries the id, see <see cref="FindEarlierWithdrawalAsync"/>.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsWithdrawal)
            throw new NotSupportedException("This WhiteBIT site only takes withdrawals that name the recipient or the purpose, which a sweep does not.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var ticker = request.Asset.ToUpperInvariant();
        JsonElement answer;
        try
        {
            answer = await SignedAsync("/api/v4/main-account/withdraw", w =>
            {
                w.WriteString("ticker", ticker);
                // The fee is part of the amount: what arrives is the amount minus the network's fee.
                w.WriteString("amount", request.Amount.Inv());
                w.WriteString("address", request.Address);
                if (!string.IsNullOrEmpty(request.Memo))
                    w.WriteString("memo", request.Memo);
                w.WriteString("uniqueId", request.ClientId);
                w.WriteString("network", request.Chain);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysUniqueIdWasUsed(ex))
        {
            return await FindEarlierWithdrawalAsync(request.ClientId, ticker, ex, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnreadableSuccess(ex))
        {
            throw UnknownOutcome("WhiteBIT's answer to the withdrawal request could not be read. Look the withdrawal up by its client id; do not send it again.");
        }
        if (!IsEmptyList(answer))
            throw UnknownOutcome("WhiteBIT answered the withdrawal request with something else than the empty list that says it was taken. Look the withdrawal up by its client id; do not send it again.");
        // The answer carries no id: WhiteBIT tracks the withdrawal under the uniqueId of the request.
        return new WithdrawalResult(request.ClientId);
    }

    // The documented answer of the calls that move money: 201 with "[]".
    private static bool IsEmptyList(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Array && answer.GetArrayLength() == 0;

    // {"code":0,"message":"Validation failed","errors":{"uniqueId":["The unique id has already been taken."]}}
    private static bool SaysUniqueIdWasUsed(ExchangeApiException ex) =>
        !ex.OutcomeUnknown && ex.HttpStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
        ex.ExchangeMessage.Contains("already been taken", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// WhiteBIT turned the withdrawal down because its uniqueId was used before. That is no proof that
    /// nothing was sent under this client id: the first request may be the one whose answer was lost. The
    /// withdrawal that carries the id is the answer; when the history shows none, or one of another asset,
    /// the outcome stays open.
    /// </summary>
    private async Task<WithdrawalResult> FindEarlierWithdrawalAsync(string uniqueId, string ticker, ExchangeApiException refusal, CancellationToken cancellationToken)
    {
        JsonElement? first;
        try
        {
            first = await FindWithdrawalAsync(uniqueId, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw UnknownOutcome($"WhiteBIT says that this withdrawal was requested before, and the first one could not be read ({ex.ExchangeMessage}). Look it up before sending again.", refusal.Code);
        }
        if (first is not { } record)
            throw UnknownOutcome("WhiteBIT says that this withdrawal was requested before, but lists no withdrawal with its client id. Look it up before sending again.", refusal.Code);
        if (NullIfEmpty(record.Str("ticker")) is { } listed && !string.Equals(listed, ticker, StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("WhiteBIT says that this withdrawal was requested before, and the withdrawal with its client id is one of another asset.", refusal.Code);
        return new WithdrawalResult(uniqueId);
    }

    /// <summary>
    /// Where a withdrawal stands, read from the history by the uniqueId its request carried. WhiteBIT gives
    /// a withdrawal no id of its own, so the two ids of this lookup are the same value. Asked with the id
    /// <see cref="WithdrawAsync"/> handed out, a withdrawal the history does not show is
    /// <see cref="WithdrawalState.Unknown"/> ("not listed") and not null: WhiteBIT took it, and makes it after
    /// its answer. Asked with the client id alone, null means that WhiteBIT answered for exactly this id with
    /// an empty list. That is only proof once <see cref="RequestLifetime"/> has passed since the request was
    /// sent. Not verified live: how soon an accepted withdrawal shows in the history.
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        if (!SupportsWithdrawal)
            throw new NotSupportedException("Withdrawals are not made through this WhiteBIT site, so there is none to look up.");
        var accepted = NullIfEmpty(withdrawalId);
        var uniqueId = accepted ?? clientId;
        ArgumentException.ThrowIfNullOrWhiteSpace(uniqueId, nameof(clientId));
        if (await FindWithdrawalAsync(uniqueId, cancellationToken).ConfigureAwait(false) is { } record)
        {
            try
            {
                return ParseWithdrawal(record, uniqueId);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw UnknownOutcome("WhiteBIT lists the withdrawal, but the record cannot be read.");
            }
        }
        return accepted is null
            ? null
            : new WithdrawalStatus { WithdrawalId = uniqueId, State = WithdrawalState.Unknown, RawStatus = NotListed };
    }

    /// <summary>
    /// The record of the withdrawal with this uniqueId, null when WhiteBIT's history answers with an empty
    /// list. "No such withdrawal" lets the caller send it again, so nothing else may say it: an answer
    /// without the list, one that lists other records, and two withdrawals under one id leave it open.
    /// </summary>
    private async Task<JsonElement?> FindWithdrawalAsync(string uniqueId, CancellationToken cancellationToken)
    {
        var page = await SignedAsync(HistoryPath, w =>
        {
            w.WriteNumber("transactionMethod", 2);
            w.WriteString("unique_id", uniqueId);
            w.WriteNumber("limit", PageSize);
            w.WriteNumber("offset", 0);
        }, cancellationToken).ConfigureAwait(false);
        if (page.Obj("records") is not { ValueKind: JsonValueKind.Array } records)
            throw UnknownOutcome("WhiteBIT's history answer carries no list of records. Whether the withdrawal exists cannot be told from it.");
        var listed = 0;
        JsonElement? found = null;
        foreach (var item in records.EnumerateArray())
        {
            listed++;
            // Method 1 is a deposit, and deposits have a unique_id too.
            if (item.Str("method") is { } method && method != "2")
                continue;
            if (!string.Equals(item.Str("unique_id"), uniqueId, StringComparison.Ordinal))
                continue;
            // The same record listed twice is one withdrawal; two records are two.
            if (found is { } earlier && (item.Str("transaction_id") is not { Length: > 0 } id || id != earlier.Str("transaction_id")))
                throw UnknownOutcome("WhiteBIT's history lists more than one withdrawal under this client id. They have to be told apart by hand.");
            found = item;
        }
        if (found is null && listed > 0)
            throw UnknownOutcome("WhiteBIT's history listed other records than the withdrawal asked for. Whether it exists cannot be told from this answer.");
        return found;
    }

    internal static WithdrawalStatus ParseWithdrawal(JsonElement item, string uniqueId)
    {
        var status = item.Long("status");
        return new WithdrawalStatus
        {
            WithdrawalId = uniqueId,
            State = status is { } s ? MapWithdrawalStatus(s) : WithdrawalState.Unknown,
            TxId = NullIfEmpty(item.Str("transactionHash")),
            Fee = item.Dec("fee"),
            Amount = item.Dec("amount"),
            RawStatus = status?.Inv(),
            Asset = NullIfEmpty(item.Str("ticker"))?.ToUpperInvariant(),
            Address = NullIfEmpty(item.Str("address")),
            Memo = NullIfEmpty(item.Str("memo")),
            // WhiteBIT's only id of a withdrawal is the one its request carried.
            ClientId = NullIfEmpty(item.Str("unique_id"))
        };
    }

    // Withdrawals: 1, 2, 6 and 10 to 17 pending; 3, 7 successful; 4 canceled, the amount is back on the
    // balance; 5 waiting for the account owner's confirmation; 21 frozen by the AML check; 26 waiting for it.
    internal static WithdrawalState MapWithdrawalStatus(long status) => status switch
    {
        3 or 7 => WithdrawalState.Completed,
        4 => WithdrawalState.Failed,
        1 or 2 or 5 or 6 or (>= 10 and <= 17) or 21 or 26 => WithdrawalState.Pending,
        // 18 is "partially successful": part was sent and part was not, which is neither of the above.
        _ => WithdrawalState.Unknown
    };

    private const string ApplyCodePath = "/api/v4/main-account/codes/apply";
    private const string CodesHistoryPath = "/api/v4/main-account/codes/history";

    /// <summary>
    /// How far before the moment a caller names the list of codes is still read: the clock of this server
    /// and WhiteBIT's need not agree, and a record carries WhiteBIT's time.
    /// </summary>
    internal static readonly TimeSpan CodeListMargin = TimeSpan.FromHours(1);

    /// <summary>
    /// Applies a WhiteBIT Code. WhiteBIT has no read of a code before it is applied: its asset and amount
    /// are known from this answer, when the funds are already in the Main balance. The request has no id of
    /// its own; a lost answer is looked up by the code, see <see cref="GetGiftCardRedemptionAsync"/>.
    /// </summary>
    public override async Task<GiftCardRedemption> RedeemGiftCardAsync(GiftCardRedemptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Code);
        var code = request.Code.Trim();
        var passphrase = NullIfEmpty(request.Passphrase);
        return await WithoutRepeatingAsync(async () =>
        {
            var answer = await SignedAsync(ApplyCodePath, w =>
            {
                w.WriteString("code", code);
                if (passphrase is not null)
                    w.WriteString("passphrase", passphrase);
            }, cancellationToken).ConfigureAwait(false);
            var asset = NullIfEmpty(answer.Str("ticker"))?.ToUpperInvariant();
            // A success that does not say what was credited is no refusal: the code may be spent.
            if (asset is null || answer.Number("amount") is not { } amount || amount <= 0)
                throw UnknownOutcome("WhiteBIT answered the code without saying what was credited.");
            return new GiftCardRedemption { Asset = asset, Amount = amount, Reference = NullIfEmpty(answer.Str("external_id")) };
        }, code, passphrase).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks a code up in the account's list of codes, which is read newest first and has no filter. A
    /// record with an amount above zero is a code this account applied; one below zero is a code it made.
    /// Null is only said when the list was read to its end, or to a whole page that is older than
    /// <paramref name="since"/> by more than <see cref="CodeListMargin"/>, without the code among the applied.
    /// </summary>
    public override async Task<GiftCardRedemption?> GetGiftCardRedemptionAsync(string code, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        code = code.Trim();
        var oldest = since.Subtract(CodeListMargin).ToUnixTimeSeconds();
        for (var offset = 0; ; offset += PageSize)
        {
            if (offset + PageSize > MaxOffset)
                throw UnknownOutcome($"WhiteBIT's list of codes cannot be read past its newest {MaxOffset} records, and the code is not among them.");
            var pageOffset = offset;
            var page = await SignedAsync(CodesHistoryPath, w =>
            {
                w.WriteNumber("limit", PageSize);
                w.WriteNumber("offset", pageOffset);
            }, cancellationToken).ConfigureAwait(false);
            // An answer without the list is no empty list: read as one, a code that was applied would pass for unused.
            if (page.Obj("data") is not { ValueKind: JsonValueKind.Array } records)
                throw UnknownOutcome("WhiteBIT's answer carries no list of codes.");
            var count = 0;
            var dated = 0;
            var older = 0;
            foreach (var item in records.EnumerateArray())
            {
                count++;
                if (item.ValueKind != JsonValueKind.Object)
                    throw UnknownOutcome("WhiteBIT's list of codes holds a record that cannot be read.");
                // The letter case is not compared: a code the exchange took in another case than it lists must still be found.
                if (string.Equals(item.Str("code")?.Trim(), code, StringComparison.OrdinalIgnoreCase))
                {
                    var applied = ReadListed(() => ParseAppliedCode(item), "code");
                    if (applied is not null)
                        return applied;
                }
                if (item.Number("date") is > 0 and var date)
                {
                    dated++;
                    if (date < oldest)
                        older++;
                }
            }
            // One old record proves little about an order that is only documented as "newest first": a
            // whole page of them does.
            if (count < PageSize || (dated > 0 && older == dated))
                return null;
            if (page.Long("total") is { } total && offset + count >= total)
                return null;
        }
    }

    /// <summary>The redemption a record of the list of codes stands for, or null for a code this account made.</summary>
    internal static GiftCardRedemption? ParseAppliedCode(JsonElement item)
    {
        // "+0.002" for a code that was applied, "-0.002" for one that was made.
        if (item.Dec("amount") is not { } amount || amount == 0)
            throw new FormatException("The record carries no amount.");
        if (amount < 0)
            return null;
        return new GiftCardRedemption
        {
            Asset = item.RequiredStr("ticker").ToUpperInvariant(),
            Amount = amount,
            Reference = NullIfEmpty(item.Str("external_id")),
            RedeemedAt = item.Long("date") is > 0 and var date ? Json.FromSeconds(date) : null
        };
    }

    /// <summary>
    /// WhiteBIT tells two cases apart from every other wrong entry: a code that was applied before and a
    /// code the account made itself. A wrong, an expired and an unknown code and a wrong passphrase all get
    /// one answer on the field "code". The words of a 422 are localized, so the field decides there:
    /// "code" is about the code's currency, anything else about the account.
    /// </summary>
    public override GiftCardRefusal ReadGiftCardRefusal(ExchangeApiException refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        var words = refusal.ExchangeMessage;
        var aboutTheEntry = NamesField(words, "code") || NamesField(words, "passphrase");
        if (words.Contains("already applied", StringComparison.OrdinalIgnoreCase))
            return GiftCardRefusal.AlreadyRedeemed;
        if (words.Contains("created by you", StringComparison.OrdinalIgnoreCase))
            return GiftCardRefusal.AccountCannot;
        return refusal.HttpStatus switch
        {
            HttpStatusCode.UnprocessableEntity => aboutTheEntry ? GiftCardRefusal.NotAccepted : GiftCardRefusal.AccountCannot,
            HttpStatusCode.BadRequest when aboutTheEntry => GiftCardRefusal.WrongEntry,
            _ => base.ReadGiftCardRefusal(refusal)
        };
    }

    // ReadError writes what WhiteBIT says about a field as "(field: words; field: words)".
    private static bool NamesField(string words, string field) =>
        words.Contains($"({field}: ", StringComparison.Ordinal) || words.Contains($"; {field}: ", StringComparison.Ordinal);

    // Spot orders are documented for every site, but what a sale brings in has to leave again: on the sites
    // that are not swept a sale would only strand its proceeds, so none is made there. Which markets a
    // site has is read from the site itself.
    public override bool SupportsTrading => SupportsWithdrawal;

    private void RequireTrading()
    {
        if (!SupportsTrading)
            throw new NotSupportedException("Nothing is sold through this WhiteBIT site: what a sale brings in could not be withdrawn from it.");
    }

    // Deposits are credited to the Main balance and withdrawals leave from it; orders only use the Trade balance.
    public override bool HasSeparateTradingWallet => true;

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        RequireTrading();
        // Public, and read from the account's own host: each WhiteBIT site lists its own markets, and a
        // market that is missing there is not open to this account.
        var markets = await PublicAsync("/api/v4/public/markets", cancellationToken).ConfigureAwait(false);
        // "No such market" is only read from a list of markets.
        if (markets.ValueKind != JsonValueKind.Array)
            throw new ExchangeApiException(Exchange, null, null, "WhiteBIT's answer holds no list of markets.");
        return FindSpotMarket(markets, baseAsset.Trim().ToUpperInvariant(), quoteAsset.Trim().ToUpperInvariant());
    }

    internal static SpotMarket? FindSpotMarket(JsonElement markets, string baseAsset, string quoteAsset)
    {
        foreach (var m in markets.Items())
        {
            var stock = m.Str("stock");
            var money = m.Str("money");
            if (!string.Equals(stock, baseAsset, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(money, quoteAsset, StringComparison.OrdinalIgnoreCase))
                continue;
            // A perpetual carries the same two assets as its spot market (BTC_PERP is BTC against USDT).
            // Only the spot market is named after both, and the type says so where it is sent.
            var name = m.Str("name");
            if (!string.Equals(name, $"{stock}_{money}", StringComparison.Ordinal) ||
                (NullIfEmpty(m.Str("type")) is { } type && !string.Equals(type, "spot", StringComparison.OrdinalIgnoreCase)))
                continue;
            // The list is documented to hold only markets that trade; the flag is checked all the same.
            if (m.Bool("tradesEnabled") == false)
                return null;
            return new SpotMarket
            {
                Symbol = name!,
                Base = baseAsset,
                Quote = quoteAsset,
                MinAmount = Positive(m.Dec("minAmount")),
                MinValue = Positive(m.Dec("minTotal")),
                // Empty on markets that have none; an amount then only has to fit the decimals.
                AmountStep = Positive(m.Dec("stepSize")),
                AmountDecimals = (int?)m.Long("stockPrec"),
                // "Maximum order total (quantity × price) in the quote (money) currency", "0" for no upper
                // limit. WhiteBIT publishes no largest quantity.
                MaxValue = Positive(m.Dec("maxTotal"))
            };
        }
        return null;
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        RequireTrading();
        // Asked without a ticker, like the Main balance: one answer covers every asset, keyed by ticker.
        var r = await SignedAsync("/api/v4/trade-account/balance", null, cancellationToken).ConfigureAwait(false);
        return Balances(r)
            // "freeze" is held by open orders and cannot be sold or moved.
            .Select(p => new AssetBalance(p.Name.ToUpperInvariant(), p.Value.Dec("available") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    /// <summary>
    /// Moves an asset between the Main and the Trade balance. The request is sent once and never again by
    /// this client: WhiteBIT takes no id with it and cannot recognise a repeat, so a second request moves
    /// the amount a second time. Its answer names no id either, and the only trace a transfer leaves is a
    /// record in the transfer history. So the newest record of this direction is read first and goes into
    /// the marker the result carries: whatever stands above it later was made after this point. Without
    /// that read the transfer could not be recognised afterwards, so when the read fails nothing is sent
    /// and the error is a refusal. An error of the transfer itself that leaves the outcome open takes the
    /// marker with it: the lookup then answers "unknown" and the caller looks at the balances; it does not
    /// call again.
    /// </summary>
    public override async Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Asset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        if (request.From == request.To)
            throw new ArgumentException("A transfer needs two different wallets.", nameof(request));
        // WhiteBIT moves at most eight decimals. Cutting the rest here would move another amount than asked for.
        if (decimal.Round(request.Amount, 8) != request.Amount)
            throw new ArgumentException("WhiteBIT transfers an amount with at most 8 decimals.", nameof(request));
        RequireTrading();
        var from = BalanceName(request.From);
        var to = BalanceName(request.To);
        var amount = Digits.Plain(request.Amount);

        var newestBefore = await BeforeSendingAsync(() => NewestTransferAsync(from, to, cancellationToken), cancellationToken).ConfigureAwait(false);

        JsonElement answer;
        try
        {
            answer = await SignedAsync(TransferPath, w =>
            {
                w.WriteString("ticker", request.Asset.Trim().ToUpperInvariant());
                w.WriteString("amount", amount);
                w.WriteString("from", from);
                w.WriteString("to", to);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnreadableSuccess(ex))
        {
            throw UnknownOutcome("WhiteBIT's answer to the transfer could not be read. The transfer history and the balances show whether it was made; do not send it again.");
        }
        // The documented answer is 201 with "[]". Anything else that came with a success is no refusal,
        // and it is not the answer that says the transfer was taken.
        if (!IsEmptyList(answer))
            throw UnknownOutcome("WhiteBIT answered the transfer with something else than the empty list that says it was taken. The transfer history and the balances show whether it was made; do not send it again.");
        // 201 means queued: the funds move after the answer.
        return new WalletTransferResult(string.Join(':', from, to, amount, newestBefore), WalletTransferState.Pending);
    }

    /// <summary>
    /// Looks for the transfer in the transfer history, the way WhiteBIT describes it: a record with the same
    /// direction, asset and amount, made after the request. Exactly one such record means done, none means
    /// still queued (or failed after it was accepted, which WhiteBIT does not report). Two or more cannot
    /// be told apart, a record that cannot be read may be one of them, and without the marker of
    /// <see cref="TransferAsync"/> there is nothing to look for: all three answer "unknown". "Done" is as
    /// sure as the account is quiet: an equal transfer somebody else made in the same moment looks the same.
    /// </summary>
    public override async Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        RequireTrading();
        var unknown = new WalletTransferResult(transferId, WalletTransferState.Unknown);
        if (ParseTransferMarker(transferId) is not { } marker)
            return unknown;
        var ticker = asset.Trim();
        // By id: a transfer made while the pages are read pushes the rows down by one, and the last row
        // of a page then comes back as the first row of the next.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matches = 0;
        for (var page = 0; page < MaxTransferPages; page++)
        {
            var answer = await TransferHistoryAsync(marker.From, marker.To, PageSize, page * PageSize, cancellationToken).ConfigureAwait(false);
            if (answer.Obj("data") is not { ValueKind: JsonValueKind.Array } data)
                return unknown;
            var count = 0;
            var reachedMark = false;
            foreach (var record in data.EnumerateArray())
            {
                count++;
                if (record.ValueKind != JsonValueKind.Object)
                    return unknown;
                var id = NullIfEmpty(record.Str("id"));
                if (id == marker.NewestBefore)
                {
                    // Everything from here down was there before the request.
                    reachedMark = true;
                    break;
                }
                if (id is not null && !seen.Add(id))
                    continue;
                if (!string.Equals(record.Str("from_balance"), marker.From, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(record.Str("to_balance"), marker.To, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(record.Str("currency"), ticker, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Of this direction and asset, with an amount that cannot be read: it may be the transfer.
                if (!decimal.TryParse(record.Str("amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out var moved))
                    return unknown;
                if (moved == marker.Amount)
                    matches++;
            }
            // A short page is the end of the history. Reaching it without the noted record only covers
            // everything since the request when there was no record to note.
            if (reachedMark || (count < PageSize && marker.NewestBefore == NoTransferBefore))
                return new WalletTransferResult(transferId, matches switch
                {
                    0 => WalletTransferState.Pending,
                    1 => WalletTransferState.Done,
                    _ => WalletTransferState.Unknown
                });
            if (count < PageSize)
                break;
        }
        return unknown;
    }

    /// <summary>
    /// The id of the newest transfer in one direction, "-" when there is none yet. An answer that does not
    /// show it is an error: the transfer is not sent without it.
    /// </summary>
    private async Task<string> NewestTransferAsync(string from, string to, CancellationToken cancellationToken)
    {
        var answer = await TransferHistoryAsync(from, to, 1, 0, cancellationToken).ConfigureAwait(false);
        if (answer.Obj("data") is not { ValueKind: JsonValueKind.Array } data)
            throw new ExchangeApiException(Exchange, null, null, "WhiteBIT's transfer history answer carries no list of records.");
        if (data.GetArrayLength() == 0)
            return NoTransferBefore;
        return NullIfEmpty(data[0].Str("id"))
               ?? throw new ExchangeApiException(Exchange, null, null, "The newest record of WhiteBIT's transfer history has no id.");
    }

    // Newest first, in the order the transfers were carried out. Every record is a finished transfer.
    private Task<JsonElement> TransferHistoryAsync(string from, string to, int limit, int offset, CancellationToken cancellationToken) =>
        SignedAsync(TransferHistoryPath, w =>
        {
            w.WriteString("from_balance", from);
            w.WriteString("to_balance", to);
            w.WriteNumber("limit", limit);
            w.WriteNumber("offset", offset);
        }, cancellationToken);

    /// <summary>
    /// Reads the marker <see cref="TransferAsync"/> hands out: the two balances, the amount and the id of the
    /// newest record of that direction before the transfer. It is made here, WhiteBIT knows nothing of it.
    /// </summary>
    internal static (string From, string To, decimal Amount, string NewestBefore)? ParseTransferMarker(string? transferId)
    {
        var parts = transferId?.Split(':', 4);
        if (parts is not { Length: 4 } || parts[0] == parts[1] ||
            parts[0] is not ("main" or "spot") || parts[1] is not ("main" or "spot") ||
            !decimal.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0 ||
            parts[3].Length == 0)
            return null;
        return (parts[0], parts[1], amount, parts[3]);
    }

    // WhiteBIT's names: "main" is where deposits arrive, "spot" is the Trade balance.
    private static string BalanceName(WalletKind wallet) => wallet switch
    {
        WalletKind.Funding => "main",
        WalletKind.Trading => "spot",
        _ => throw new ArgumentOutOfRangeException(nameof(wallet), wallet, "Unknown wallet.")
    };

    /// <summary>
    /// Sells at market from the Trade balance, with one request that this client never sends again. The
    /// client id is only a label here: WhiteBIT compares it with the account's open orders alone, and a
    /// market order is not open for long, so a second request with the same id sells a second time. A
    /// success whose answer cannot be read, names no order or names another order than the one asked for
    /// is no refusal: the outcome is open and the client id finds what became of it.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        RequireTrading();
        JsonElement order;
        try
        {
            order = await SignedAsync("/api/v4/order/market", w =>
            {
                w.WriteString("market", request.Market.Symbol);
                w.WriteString("side", "sell");
                // For a sale the amount is in the asset sold. Sent as given: the caller has cut it to the step.
                w.WriteString("amount", request.Amount.Inv());
                w.WriteString("clientOrderId", request.ClientId);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnreadableSuccess(ex))
        {
            throw UnknownOutcome("WhiteBIT's answer to the order could not be read. Look the order up by its client id; do not send it again.");
        }
        if (OrderId(order) is null)
            throw UnknownOutcome("WhiteBIT answered the order without an order id. Look the order up by its client id; do not send it again.");
        // An answer about another order says nothing about this one.
        if (NullIfEmpty(order.Str("clientOrderId")) is { } label && !string.Equals(label, request.ClientId, StringComparison.Ordinal))
            throw UnknownOutcome("WhiteBIT answered the order with an order that carries another client id. Look the order up by its client id; do not send it again.");
        if (NullIfEmpty(order.Str("market")) is { } symbol && !string.Equals(symbol, request.Market.Symbol, StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("WhiteBIT answered the order with an order of another market. Look the order up by its client id; do not send it again.");
        if (NullIfEmpty(order.Str("side")) is { } side && !string.Equals(side, "sell", StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome("WhiteBIT answered the order with an order that is not a sale. Look the order up by its client id; do not send it again.");
        return ReadOrder(order, listedAsFinished: false);
    }

    /// <summary>
    /// Looks among the open orders first and the finished ones second, with both lookups naming the market:
    /// the open orders can only be searched by an id inside one market. An order that has left the first list
    /// may not stand in the second yet, so when neither shows it both are read once more, and after that the
    /// account's deals are asked for the client id: an order that sold something is known by its deals even
    /// when no list shows it. WhiteBIT says that it keeps no record of the cancelled orders of a B2B account,
    /// and a market order that the book could not fill is cancelled for the rest. Such an order comes back
    /// as pending, "not listed", with what its deals add up to, and stays so: how it ended is not shown
    /// anywhere (not verified live).
    /// <para>
    /// By WhiteBIT's own order id an order is never missing: WhiteBIT gave the id out, so one that nothing
    /// shows is pending and "not listed", not null. By the client id, null means that no open order carries
    /// it, the finished orders answered "OrderHistory was not found" (or with an empty list) and no deal
    /// carries it. That is only proof once <see cref="RequestLifetime"/> has passed since the order was sent:
    /// until then the order can still arrive. Not verified live: how long an order takes from one list to
    /// the other, and how soon its deals are listed.
    /// </para>
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentException.ThrowIfNullOrWhiteSpace(market.Symbol);
        RequireTrading();
        long? id = null;
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            // WhiteBIT's order ids are whole numbers, and both lookups take them as numbers.
            if (!long.TryParse(orderId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new ArgumentException("A WhiteBIT order id is a whole number.", nameof(orderId));
            id = number;
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        }
        var label = NullIfEmpty(clientId);
        // An entry that does not show the id it is looked for by may be the order.
        var unreadable = false;

        void WriteLookup(Utf8JsonWriter w)
        {
            w.WriteString("market", market.Symbol);
            if (id is { } n)
                w.WriteNumber("orderId", n);
            else
                w.WriteString("clientOrderId", clientId);
        }

        bool IsTheOrder(JsonElement order)
        {
            if (id is { } n)
            {
                if (OrderId(order) is not { } listed)
                    unreadable = true;
                else if (listed == n.Inv())
                    return true;
                return false;
            }
            if (order.ValueKind != JsonValueKind.Object || !order.TryGetProperty("clientOrderId", out _))
                unreadable = true;
            return string.Equals(order.Str("clientOrderId"), clientId, StringComparison.Ordinal);
        }

        // By its own id the order is the one asked for, but not when it carries another client id than
        // the caller knows it by.
        JsonElement Checked(JsonElement order) =>
            id is not null && label is not null && NullIfEmpty(order.Str("clientOrderId")) is { } other && !string.Equals(other, label, StringComparison.Ordinal)
                ? throw UnknownOutcome("WhiteBIT lists this order id with another client id than the one asked about.")
                : order;

        for (var pass = 0; pass < 2; pass++)
        {
            var open = await SignedAsync(OpenOrdersPath, w =>
            {
                WriteLookup(w);
                w.WriteNumber("limit", PageSize);
                w.WriteNumber("offset", 0);
            }, cancellationToken).ConfigureAwait(false);
            // An order in this list is still working, whatever its status text says; how it ended is read
            // from the list of finished orders once it has moved there.
            if (TheOne(OrderList(open, market.Symbol).Where(IsTheOrder)) is { } working)
                return ReadOrder(Checked(working), listedAsFinished: false) with { State = SpotOrderState.Pending };

            JsonElement finished;
            try
            {
                finished = await SignedAsync(FinishedOrdersPath, WriteLookup, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (IsOrderNotFound(ex))
            {
                continue;
            }
            if (TheOne(OrderList(finished, market.Symbol).Where(IsTheOrder)) is { } ended)
                return ReadOrder(Checked(ended), listedAsFinished: true);
        }

        if (label is not null && await SoldByDealsAsync(market.Symbol, label, id, cancellationToken).ConfigureAwait(false) is { } sold)
            return sold;
        if (id is { } known)
            return new SpotOrderResult { OrderId = known.Inv(), State = SpotOrderState.Pending, RawStatus = NotListed };
        return unreadable
            ? throw UnknownOutcome("WhiteBIT's lists hold an order that does not show its client id. Whether it is the one asked for cannot be told.")
            : null;
    }

    /// <summary>
    /// What the account's deals say about an order that neither list of orders shows: null when no deal
    /// carries the client id, otherwise the order the deals belong to, pending, with what they add up to. One
    /// page of deals is read, so an order with more deals than a page holds is reported with less than it
    /// sold; it is pending either way, and the list of finished orders has the full figures once it shows it.
    /// </summary>
    private async Task<SpotOrderResult?> SoldByDealsAsync(string symbol, string clientId, long? id, CancellationToken cancellationToken)
    {
        JsonElement answer;
        try
        {
            answer = await SignedAsync(DealsPath, w =>
            {
                w.WriteString("market", symbol);
                w.WriteString("clientOrderId", clientId);
                w.WriteNumber("limit", DealPageSize);
                w.WriteNumber("offset", 0);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsOrderNotFound(ex))
        {
            return null;
        }
        string? orderId = null;
        decimal sold = 0m, received = 0m, fee = 0m;
        string? feeAsset = null;
        var oneFeeAsset = true;
        foreach (var deal in OrderList(answer, symbol))
        {
            if (deal.ValueKind != JsonValueKind.Object || !deal.TryGetProperty("clientOrderId", out _))
                throw UnknownOutcome("WhiteBIT's deals hold an entry that does not show its client id. Whether it belongs to the order asked for cannot be told.");
            if (!string.Equals(deal.Str("clientOrderId"), clientId, StringComparison.Ordinal))
                continue;
            if (NullIfEmpty(deal.Str("orderId")) is not { } dealOrder)
                throw UnknownOutcome("WhiteBIT's deals under this client id do not name their order.");
            if (id is { } asked)
            {
                // Another order under the same client id is not the one asked for.
                if (dealOrder != asked.Inv())
                    continue;
            }
            else if (orderId is not null && orderId != dealOrder)
            {
                throw UnknownOutcome("WhiteBIT lists deals of more than one order under this client id. They have to be told apart by hand.");
            }
            orderId = dealOrder;
            try
            {
                sold += deal.Dec("amount") ?? 0m;
                received += deal.Dec("deal") ?? 0m;
                fee += deal.Dec("fee") ?? 0m;
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw UnknownOutcome("WhiteBIT's deals under this client id cannot be read.");
            }
            var asset = NullIfEmpty(deal.Str("feeAsset"));
            oneFeeAsset &= feeAsset is null || asset is null || string.Equals(feeAsset, asset, StringComparison.OrdinalIgnoreCase);
            feeAsset ??= asset;
        }
        if (orderId is null)
            return null;
        return new SpotOrderResult
        {
            OrderId = orderId,
            State = SpotOrderState.Pending,
            Sold = sold,
            Received = received,
            // Fees taken in two assets do not add up to one figure.
            Fee = oneFeeAsset ? fee : null,
            FeeAsset = oneFeeAsset ? feeAsset : null,
            RawStatus = NotListed
        };
    }

    /// <summary>
    /// The entries of an answer. The open orders come as a plain list; the finished orders and the deals as
    /// a list, or as an object with one list per market. "No such order" lets the caller sell again, so an
    /// answer of any other shape leaves open whether there is one.
    /// </summary>
    private IEnumerable<JsonElement> OrderList(JsonElement answer, string symbol)
    {
        if (answer.ValueKind == JsonValueKind.Array)
            return answer.EnumerateArray();
        if (answer.ValueKind == JsonValueKind.Object && answer.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Array))
            return answer.EnumerateObject()
                .Where(p => string.Equals(p.Name, symbol, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.Value.EnumerateArray());
        throw UnknownOutcome("WhiteBIT's answer to an order lookup is not a list. Whether the order exists cannot be told from it.");
    }

    // A client id is only unique among open orders. When a sale was sent twice under one id, both orders
    // are found by it, and picking one of them would hide the other.
    private JsonElement? TheOne(IEnumerable<JsonElement> orders)
    {
        var found = orders.ToArray();
        return found.Length switch
        {
            0 => null,
            1 => found[0],
            _ => throw UnknownOutcome("WhiteBIT lists more than one order for this lookup. They have to be told apart by hand.")
        };
    }

    // How the finished orders and the deals answer for a client id they do not know: "returns 422 with
    // OrderHistory was not found", and the same text in an example under 400. A lookup by order id answers
    // with an empty list instead.
    private static bool IsOrderNotFound(ExchangeApiException ex) =>
        !ex.OutcomeUnknown && ex.HttpStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
        ex.ExchangeMessage.Contains("OrderHistory was not found", StringComparison.OrdinalIgnoreCase);

    /// <summary>An order a lookup or the order call answered with. One without an id, or with figures that cannot be read, leaves open what became of it.</summary>
    private SpotOrderResult ReadOrder(JsonElement order, bool listedAsFinished)
    {
        try
        {
            return ParseOrder(order, listedAsFinished)
                   ?? throw UnknownOutcome("WhiteBIT lists the order without an order id.");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw UnknownOutcome("WhiteBIT's record of the order cannot be read.");
        }
    }

    // The order calls name the id "orderId", the list of finished orders "id".
    private static string? OrderId(JsonElement order) => NullIfEmpty(order.Str("orderId")) ?? NullIfEmpty(order.Str("id"));

    /// <summary>
    /// One order, as the order calls and the two lists report it. An order has ended when its status says
    /// so or when it stands in the list of finished orders; until then it is pending, whatever it has sold.
    /// A sale that ended with something sold is only done when it also says what it brought in.
    /// </summary>
    internal static SpotOrderResult? ParseOrder(JsonElement order, bool listedAsFinished)
    {
        var id = OrderId(order);
        if (id is null)
            return null;
        var status = NullIfEmpty(order.Str("status"));
        var sold = order.Dec("dealStock");
        var received = order.Dec("dealMoney");
        var ended = listedAsFinished || (status is not null && EndedOrderStatuses.Contains(status));
        SpotOrderState state;
        if (!ended || sold is null)
            state = SpotOrderState.Pending;
        else if (sold > 0)
            // Without the proceeds the sale cannot be settled: it waits until WhiteBIT reports them.
            state = received > 0 ? SpotOrderState.Done : SpotOrderState.Pending;
        else
            // "Filled" with nothing sold contradicts itself and is not taken for a failure.
            state = string.Equals(status, "FILLED", StringComparison.OrdinalIgnoreCase) ? SpotOrderState.Pending : SpotOrderState.Failed;
        return new SpotOrderResult
        {
            OrderId = id,
            State = state,
            Sold = sold ?? 0m,
            Received = received ?? 0m,
            Fee = order.Dec("dealFee"),
            // Left out by WhiteBIT while no fee has been charged.
            FeeAsset = NullIfEmpty(order.Str("feeAsset")),
            RawStatus = status
        };
    }

    private async Task<JsonElement> PublicAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri(path));
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        // The public API reports a failure as {"success":false,"message":...}, whatever the HTTP status.
        if (root.Bool("success") == false)
        {
            var (code, message) = ReadError(root);
            throw new ExchangeApiException(Exchange, null, code, message);
        }
        return root;
    }

    /// <summary>
    /// Sends a private request. Everything goes in a JSON body together with the path and a nonce; the
    /// body is sent as it is, in base64 as a header, and the signature covers that base64 text.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(string path, Action<Utf8JsonWriter>? parameters, CancellationToken cancellationToken)
    {
        // A key with characters a header cannot carry is turned down here, before anything is built from
        // it and in words that do not repeat it. Nothing was sent, so this is a refusal.
        RequireKeyThatCanBeSent();
        var body = BuildBody(path, NextNonce(), parameters);
        var payload = WhiteBitSigner.Payload(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, MakeUri(path));
        // Without validation, so a malformed value can never end up in an exception message.
        if (!request.Headers.TryAddWithoutValidation("X-TXC-APIKEY", Credentials.ApiKey))
            throw CannotBeSent("API key");
        request.Headers.TryAddWithoutValidation("X-TXC-PAYLOAD", payload);
        request.Headers.TryAddWithoutValidation("X-TXC-SIGNATURE", WhiteBitSigner.Sign(Credentials.ApiSecret, payload));
        request.Content = JsonBody(body);
        try
        {
            return await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.HttpStatus == HttpStatusCode.TooManyRequests &&
                                              ex.ExchangeMessage.Contains("nonce", StringComparison.OrdinalIgnoreCase))
        {
            // WhiteBIT answers a refused nonce with the status of a rate limit, and the status is passed on
            // as it came. Slowing down does not help: the nonce is this server's time, and WhiteBIT accepts
            // five seconds of difference, which the text says. The request was turned down, nothing happened.
            throw ex.WithMessage($"{ex.ExchangeMessage} Check this server's clock.", outcomeUnknown: false);
        }
    }

    internal static string BuildBody(string path, long nonce, Action<Utf8JsonWriter>? parameters)
    {
        var buffer = new ArrayBufferWriter<byte>();
        // Compact, and with nothing escaped that does not have to be: WhiteBIT compares the body with the payload.
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("request", path);
            w.WriteNumber("nonce", nonce);
            // Time-based nonces: any current time is accepted once, in any order. Without this every request
            // must carry a larger nonce than the one before, which two requests on their way at once can break.
            w.WriteBoolean("nonceWindow", true);
            parameters?.Invoke(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Unix milliseconds, never the same value twice from this client.</summary>
    private long NextNonce()
    {
        var now = NowMs();
        while (true)
        {
            var last = Volatile.Read(ref _lastNonce);
            // Step past the last value inside one millisecond, but follow the clock when it was set back.
            var next = now > last || last - now > 1000 ? now : last + 1;
            if (Interlocked.CompareExchange(ref _lastNonce, next, last) == last)
                return next;
        }
    }

    protected override (string? Code, string Message) ReadError(JsonElement root)
    {
        var message = NullIfEmpty(root.Str("message")) ?? ExchangeWords.NoMessage;
        // Validation answers name the field: {"code":0,"message":"Validation failed","errors":{"ticker":["..."]}}.
        if (root.Obj("errors") is { ValueKind: JsonValueKind.Object } errors)
        {
            var details = errors.EnumerateObject()
                // Every sentence WhiteBIT gives for a field, not only the first.
                .Select(p => (Field: p.Name, Text: ExchangeWords.List(p.Value.Items().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null))))
                .Where(d => d.Text is not null)
                .Select(d => $"{d.Field}: {d.Text}")
                .ToArray();
            if (details.Length > 0)
                message = $"{message} ({string.Join("; ", details)})";
        }
        // An error text is shown to people and logged; it must never carry any part of the key.
        return (root.Str("code"), Credentials.Redact(message));
    }

    private static string[] Strings(JsonElement? parent, string name) =>
        parent is { } p
            ? p.Arr(name).Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).Where(s => s.Length > 0).ToArray()
            : [];
}
