using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.KuCoin;

/// <summary>
/// KuCoin's classic REST API (/api/v1 to /api/v3) on api.kucoin.com, and the older generation of it that
/// KuCoin TR runs on api.kucoin.tr. Deposits are credited to the funding ("main") account, which is also
/// the account withdrawals are taken from. Transfers from other KuCoin users are part of the deposit history.
/// Spot orders trade from the spot ("trade") account, so a sale needs a transfer before it and one after it.
/// <para>
/// The trading members are written for a classic account. A unified trading account uses other calls
/// (/api/ua/v2) that are not implemented here. How the API tells the two apart is not documented in what was
/// read (not verified), so the mode is not checked: the merchant is told in the key hints.
/// </para>
/// </summary>
public sealed class KuCoinClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(KuCoinExchange.Descriptor, http, options, time)
{
    // The docs state no maximum range for the history calls. A week per request is a guess on the safe side.
    internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);
    internal const int PageSize = 500;
    // More pages than a day of withdrawals of one asset fills. A lookup that gets this far stops without an answer.
    internal const int MaxLookupPages = 100;
    // How long the order view is given to book the fills of an order that has ended. KuCoin does not say how
    // far the view may trail the match (not verified).
    internal static readonly TimeSpan OrderSettleTime = TimeSpan.FromMinutes(1);
    internal const string FallbackIdPrefix = "nid-";
    private const string SuccessCode = "200000";
    // "symbol does not exist" in KuCoin's list of spot error codes.
    private const string NoSuchSymbolCode = "900001";
    // The two accounts of a classic KuCoin account, as the account list names them.
    private const string FundingAccount = "main";
    private const string SpotAccount = "trade";
    // What the current docs and KuCoin's own SDK send for every key. Keys made before version 3 existed were
    // documented with "2"; the passphrase is sent the same way for both.
    private const string KeyVersion = "3";
    private const string OlderKeyVersion = "2";
    // The only value of a withdrawal's "returnStatus" that the docs show.
    private const string NotReturned = "NOT_RETURN";

    private static readonly HashSet<string> Fiat = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "TRY", "BRL", "AUD", "CAD", "CHF", "JPY"
    };

    private static readonly string[] TradePermissions = ["Spot", "Margin", "Futures", "Unified", "LeadtradeFutures"];
    private static readonly string[] WithdrawPermissions = ["Withdrawal", "Withdraw", "Transfer"];
    private static readonly string[] MovePermissions = ["InnerTransfer", "FlexTransfers"];

    // The key version KuCoin accepted for this key, once a signed call went through.
    private string? _keyVersion;

    private bool IsTurkey => string.Equals(Options.Region?.Trim(), KuCoinExchange.TurkeyRegion, StringComparison.OrdinalIgnoreCase);

    private bool IsAustralia => string.Equals(Options.Region?.Trim(), KuCoinExchange.AustraliaRegion, StringComparison.OrdinalIgnoreCase);

    // KuCoin TR only takes withdrawals that carry the receiver's identity, which a sweep request does not have.
    public override bool SupportsWithdrawal => !IsTurkey;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var key = Data(await SignedAsync(HttpMethod.Get, "/api/v1/user/api-key", [], null, cancellationToken).ConfigureAwait(false));
            return new AccountInfo { AccountId = NullIfEmpty(key.Str("uid")), Permissions = ParsePermissions(key) };
        }
        catch (ExchangeApiException ex) when (!IsTransient(ex))
        {
            // KuCoin TR does not document the key information call. A key that can read the funding account
            // still works for deposits; the account is then told apart by its key.
            await SignedAsync(HttpMethod.Get, "/api/v1/accounts", [new("type", "main")], null, cancellationToken).ConfigureAwait(false);
            return new AccountInfo { AccountId = null, Permissions = new KeyPermissionReport { CanRead = true } };
        }
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement key)
    {
        var text = key.Str("permission");
        var permissions = (text ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        if (MovePermissions.Any(permissions.Contains))
            notes.Add("The key may move funds between accounts.");
        if (permissions.Contains("Earn"))
            notes.Add("The key may subscribe to and redeem Earn products.");
        if (key.Bool("isMaster") == false)
            notes.Add("The key belongs to a sub-account. KuCoin sub-accounts cannot receive deposits.");
        if (key.Str("siteType") is { Length: > 0 } site && !site.Equals("global", StringComparison.OrdinalIgnoreCase))
            notes.Add($"The account is on KuCoin's '{site}' site.");
        if (key.Long("expiredAt") is { } expires && expires > 0)
            notes.Add($"The key expires on {Json.FromMs(expires):yyyy-MM-dd}.");

        // An empty whitelist is reported as an empty text; a missing field says nothing.
        bool? ipRestricted = null;
        if (key.ValueKind == JsonValueKind.Object && key.TryGetProperty("ipWhitelist", out var ip) && ip.ValueKind != JsonValueKind.Null)
            ipRestricted = ip.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ip.GetString());

        var known = text is not null;
        return new KeyPermissionReport
        {
            CanRead = known ? permissions.Contains("General") : null,
            CanTrade = known ? TradePermissions.Any(permissions.Contains) : null,
            // The withdrawal permission is called "Transfer" in the key's own data.
            CanWithdraw = known ? WithdrawPermissions.Any(permissions.Contains) : null,
            IpRestricted = ipRestricted,
            Notes = notes
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // Public market data. Private calls are routed by the key's own site, public ones need to be told.
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri("/api/v3/currencies"));
        if (IsAustralia)
            request.Headers.Add("X-SITE-TYPE", "australia");
        var r = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(Data(r), Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement data, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        foreach (var coin in data.Items())
        {
            // "currency" is the code that never changes and the one every other call uses; "name" is only a label.
            var asset = coin.Str("currency")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(asset) || Fiat.Contains(asset))
                continue;
            // A code that can also be withdrawn on first, so it wins when two codes mean one network (btc and bech32).
            foreach (var c in coin.Arr("chains").OrderByDescending(c => c.Bool("isWithdrawEnabled") == true))
            {
                var chain = c.Str("chainId");
                if (string.IsNullOrEmpty(chain))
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
                    ChainName = NullIfEmpty(c.Str("chainName")),
                    DepositEnabled = c.Bool("isDepositEnabled") ?? false,
                    WithdrawEnabled = c.Bool("isWithdrawEnabled") ?? false,
                    MinDeposit = Positive(c.Dec("depositMinSize")),
                    // KuCoin credits after "preConfirms" blocks; "confirms" is when the amount can be withdrawn.
                    Confirmations = (int?)(c.Long("preConfirms") ?? c.Long("confirms")),
                    WithdrawFee = WithdrawFee(c),
                    WithdrawMin = c.Dec("withdrawalMinSize"),
                    WithdrawPrecision = (int?)c.Long("withdrawPrecision"),
                    MemoRequired = c.Bool("needTag"),
                    ContractAddress = NullIfEmpty(c.Str("contractAddress"))
                });
            }
        }
        return KeepFirstPerNetwork(result);
    }

    /// <summary>
    /// The fee as one flat figure. Where KuCoin also charges a rate the fee grows with the amount, and only
    /// its ceiling is a figure a sweep can plan with; without a ceiling the fee counts as unknown.
    /// </summary>
    private static decimal? WithdrawFee(JsonElement chain)
    {
        if (chain.Dec("withdrawFeeRate") is not > 0)
            return chain.Dec("withdrawalMinFee");
        var ceiling = chain.Dec("withdrawMaxFee");
        return ceiling > 0 ? ceiling : null;
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var currency = asset.ToUpperInvariant();
        var found = IsTurkey
            ? await TurkeyAddressAsync(currency, chain, cancellationToken).ConfigureAwait(false)
            : await AddressAsync(currency, chain, cancellationToken).ConfigureAwait(false);
        if (found is not { } address)
            throw new ExchangeApiException(Exchange, null, null, $"KuCoin returned no deposit address for {currency} on {chain}.");
        return new DepositAddress
        {
            Asset = currency,
            Chain = chain,
            NetworkId = Chains.Resolve(currency, chain),
            Address = address.Address,
            Memo = address.Memo
        };
    }

    private async Task<(string Address, string? Memo)?> AddressAsync(string currency, string chain, CancellationToken cancellationToken)
    {
        string[] names = [chain];
        var list = await SignedAsync(HttpMethod.Get, "/api/v3/deposit-addresses",
            [new("currency", currency), new("chain", chain)], null, cancellationToken).ConfigureAwait(false);
        if (PickAddress(Data(list), names) is { } existing)
            return existing;
        // Reading never creates an address. A new one is asked for on the funding account: that is where
        // withdrawals are taken from and the only account whose deposits the balance stream announces.
        var body = new JsonObject { ["currency"] = currency, ["chain"] = chain, ["to"] = "main" }.ToJsonString();
        var created = await SignedAsync(HttpMethod.Post, "/api/v3/deposit-address/create", [], body, cancellationToken).ConfigureAwait(false);
        return PickAddress(Data(created), names);
    }

    /// <summary>
    /// KuCoin TR still runs the older address calls. Their answers may name a network by its display name
    /// ("TRC20") instead of its code ("trx"), so both are looked up first and either one is accepted.
    /// </summary>
    private async Task<(string Address, string? Memo)?> TurkeyAddressAsync(string currency, string chain, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"/api/v3/currencies/{Uri.EscapeDataString(currency)}"));
        var detail = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var names = new List<string> { chain };
        foreach (var c in Data(detail).Arr("chains"))
        {
            if (string.Equals(c.Str("chainId"), chain, StringComparison.OrdinalIgnoreCase) && c.Str("chainName") is { Length: > 0 } name)
                names.Add(name);
        }
        var list = await SignedAsync(HttpMethod.Get, "/api/v2/deposit-addresses", [new("currency", currency)], null, cancellationToken).ConfigureAwait(false);
        if (PickAddress(Data(list), names) is { } existing)
            return existing;
        var body = new JsonObject { ["currency"] = currency, ["chain"] = chain }.ToJsonString();
        var created = await SignedAsync(HttpMethod.Post, "/api/v1/deposit-addresses", [], body, cancellationToken).ConfigureAwait(false);
        return PickAddress(Data(created), names);
    }

    /// <summary>
    /// The address of one network out of an address answer: a list, or the single address a create call returns.
    /// </summary>
    internal static (string Address, string? Memo)? PickAddress(JsonElement data, IReadOnlyCollection<string> chainNames)
    {
        var single = data.ValueKind == JsonValueKind.Object;
        IEnumerable<JsonElement> candidates = single ? [data] : data.Items();
        // An address on the funding account first, when the account has one on each side.
        foreach (var a in candidates.OrderByDescending(a => string.Equals(a.Str("to"), "MAIN", StringComparison.OrdinalIgnoreCase)))
        {
            var address = a.Str("address");
            if (string.IsNullOrWhiteSpace(address) || address.Any(char.IsWhiteSpace))
                continue;
            var named = NullIfEmpty(a.Str("chainId")) ?? NullIfEmpty(a.Str("chain"));
            // In a list every entry must name its network. The answer to a create call is about the
            // network that was asked for even when it does not repeat it.
            var matches = named is null ? single : chainNames.Contains(named, StringComparer.OrdinalIgnoreCase);
            if (matches)
                return (address, NullIfEmpty(a.Str("memo")));
        }
        return null;
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // The currency is a required parameter on kucoin.com, so the history is read asset by asset.
        // KuCoin TR documents it as optional: there one read without a filter covers every asset.
        IEnumerable<string?> currencies;
        if (IsTurkey)
            currencies = [null];
        else if (query.Assets is { } assets)
            currencies = assets.Select(a => a.Trim().ToUpperInvariant()).Where(a => a.Length > 0).Distinct().ToArray();
        else
            throw new ArgumentException("KuCoin's deposit history can only be read per asset: DepositQuery.Assets is required.", nameof(query));

        var result = new Dictionary<string, DepositRecord>();
        foreach (var currency in currencies)
        {
            foreach (var (start, end) in TimeWindows.Split(query.From, query.To, MaxWindow))
            {
                await foreach (var item in PagesAsync("/api/v1/deposits",
                               [
                                   new("currency", currency),
                                   new("startAt", start.ToUnixTimeMilliseconds().Inv()),
                                   new("endAt", end.ToUnixTimeMilliseconds().Inv())
                               ], cancellationToken).ConfigureAwait(false))
                {
                    var record = ParseDeposit(item, Chains);
                    result[record.DepositId] = record;
                }
            }
        }
        return result.Values.ToArray();
    }

    /// <summary>Reads a paged list, newest first, until the last or a short page.</summary>
    private async IAsyncEnumerable<JsonElement> PagesAsync(string path, KeyValuePair<string, string?>[] filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var page = 1; ; page++)
        {
            var r = await SignedAsync(HttpMethod.Get, path,
                [.. filter, new("currentPage", page.Inv()), new("pageSize", PageSize.Inv())], null, cancellationToken).ConfigureAwait(false);
            var data = Data(r);
            var count = 0;
            foreach (var item in data.Arr("items"))
            {
                count++;
                yield return item;
            }
            if (count < PageSize || (data.Long("totalPage") is { } total && page >= total))
                yield break;
        }
    }

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains)
    {
        var status = item.Str("status") ?? "";
        var asset = (item.Str("currency") ?? "").ToUpperInvariant();
        var chain = NullIfEmpty(item.Str("chain"));
        var isInner = item.Bool("isInner") == true;
        var address = NullIfEmpty(item.Str("address"));
        var memo = NullIfEmpty(item.Str("memo"));
        var amount = item.Dec("amount") ?? 0m;
        var createdAt = item.Long("createdAt") ?? item.Long("updatedAt") ?? 0;
        var walletTxId = NullIfEmpty(item.Str("walletTxId"));
        // A transfer sent to the account's UID, e-mail or phone names no network, and its "address" is the
        // masked id of the sender, not an address of this account.
        var fromSender = isInner && chain is null;
        var state = MapStatus(status);
        // "arrears": KuCoin took a credited deposit back and the account owes the amount.
        if (item.Bool("arrears") == true)
            state = DepositState.Failed;
        return new DepositRecord
        {
            // The id is a recent addition to this record. Without it the fields that never change stand in.
            DepositId = NullIfEmpty(item.Str("id")) ?? FallbackId(asset, chain, walletTxId, address, memo, amount, createdAt),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = amount,
            Fee = item.Dec("fee"),
            State = state,
            RawStatus = status,
            IsInternal = isInner,
            // Some records append "@address" to the transaction id; a transaction id itself never holds an @.
            TxId = walletTxId?.Split('@')[0] is { Length: > 0 } txId ? txId : null,
            Address = fromSender ? null : address,
            Memo = memo,
            From = fromSender ? address : null,
            Timestamp = Json.FromMs(createdAt)
        };
    }

    /// <summary>
    /// An id for a record that carries none: a hash of the fields that stay the same for the life of the
    /// deposit (asset, network, transaction id, address, memo, amount and creation time).
    /// </summary>
    internal static string FallbackId(string asset, string? chain, string? walletTxId, string? address, string? memo, decimal amount, long createdAt)
    {
        var text = string.Join('\n', asset, chain?.ToLowerInvariant(), walletTxId, address, memo,
            amount.ToString("G29", CultureInfo.InvariantCulture), createdAt.Inv());
        return FallbackIdPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    internal static DepositState MapStatus(string status) => status.ToUpperInvariant() switch
    {
        "SUCCESS" => DepositState.Settled,
        // Credited ahead of the final confirmation (only the unified-account history reports it).
        "PRE_SUCCESS" => DepositState.Processing,
        "PROCESSING" => DepositState.Pending,
        "FAILURE" or "ROLLBACK" or "TRM_MGT_REJECTED" or "RISK_MGT_REJECTED" => DepositState.Failed,
        // Compliance and travel-rule reviews.
        "WAIT_TRM_MGT" or "WAIT_RISK_MGT" => DepositState.Held,
        // ROLLBACKING and anything new: not final either way.
        _ => DepositState.Pending
    };

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        if (!SupportsWithdrawal)
            return await base.GetBalancesAsync(assets, cancellationToken).ConfigureAwait(false);
        // The funding account: deposits arrive there and withdrawals leave from there.
        return await AccountBalancesAsync(FundingAccount, assets, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What can be used right now on one of the two accounts.</summary>
    private async Task<IReadOnlyList<AssetBalance>> AccountBalancesAsync(string type, IReadOnlyCollection<string>? assets, CancellationToken cancellationToken)
    {
        var r = await SignedAsync(HttpMethod.Get, "/api/v1/accounts",
        [
            new("currency", assets is { Count: 1 } ? assets.First().ToUpperInvariant() : null),
            new("type", type)
        ], null, cancellationToken).ConfigureAwait(false);
        return Data(r).Items()
            .Where(a => string.Equals(a.Str("type") ?? type, type, StringComparison.OrdinalIgnoreCase))
            .Select(a => new AssetBalance((a.Str("currency") ?? "").ToUpperInvariant(), a.Dec("available") ?? 0m))
            .Where(b => b.Asset.Length > 0 && b.Available > 0 && Wanted(assets, b.Asset))
            .ToArray();
    }

    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsWithdrawal)
            return await base.WithdrawAsync(request, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        var currency = request.Asset.ToUpperInvariant();
        // KuCoin has no client-side id and would send a repeated request a second time. The id travels in
        // the remark instead, and a withdrawal that already carries it is answered with, not sent again.
        // Without the list an earlier withdrawal can't be recognised, so this one is not sent.
        var sent = await BeforeSendingAsync(() => FindSentWithdrawalAsync(currency, request.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (sent is { } earlier)
        {
            return new WithdrawalResult(earlier.Str("id") is { Length: > 0 } earlierId
                ? earlierId
                : throw UnknownOutcome("A KuCoin withdrawal already carries this client id, but its id could not be read."));
        }
        var body = new JsonObject
        {
            ["currency"] = currency,
            ["toAddress"] = request.Address,
            ["amount"] = request.Amount.Inv(),
            ["withdrawType"] = "ADDRESS",
            ["chain"] = request.Chain
        };
        if (!string.IsNullOrEmpty(request.Memo))
            body["memo"] = request.Memo;
        body["remark"] = request.ClientId;
        // The fee type is left to KuCoin's default: on top of the amount while the balance covers it.
        var r = await MoveAsync("/api/v3/withdrawals", body.ToJsonString(), cancellationToken).ConfigureAwait(false);
        // KuCoin took the request. An answer that does not name the withdrawal is no refusal.
        return new WithdrawalResult(Data(r).Str("withdrawalId") is { Length: > 0 } id
            ? id
            : throw UnknownOutcome("KuCoin answered the withdrawal request without a withdrawal id."));
    }

    /// <summary>
    /// A withdrawal of the last days whose remark is the given client id, if there is one. This is the guard
    /// against sending twice, so it looks further back than a lookup has to and stops at the first one.
    /// </summary>
    private async Task<JsonElement?> FindSentWithdrawalAsync(string currency, string clientId, CancellationToken cancellationToken)
    {
        await foreach (var item in WithdrawalsSinceAsync(currency, Time.GetUtcNow() - MaxWindow, cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(item.Str("remark"), clientId, StringComparison.Ordinal))
                return item;
        }
        return null;
    }

    /// <summary>
    /// The withdrawal within the lookup window whose remark is the given client id. Null only after the list
    /// was read to its end.
    /// </summary>
    private async Task<JsonElement?> FindWithdrawalRecordAsync(string currency, string clientId, CancellationToken cancellationToken)
    {
        JsonElement? found = null;
        await foreach (var item in WithdrawalsSinceAsync(currency, Time.GetUtcNow() - ExchangeLookup.ClientIdWindow, cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(item.Str("remark"), clientId, StringComparison.Ordinal))
                continue;
            // The remark is no key: KuCoin takes the same one twice. A page that moved while the list was read
            // shows one withdrawal twice, which is told by its id; two withdrawals can't be told apart here.
            if (found is { } first && !string.Equals(first.Str("id"), item.Str("id"), StringComparison.Ordinal))
                throw UnknownOutcome("More than one KuCoin withdrawal carries this client id.");
            found ??= item;
        }
        return found;
    }

    /// <summary>
    /// The withdrawals of one asset since a point in time, newest first, read to the end of the list. A list
    /// that can't be read to its end throws: a withdrawal that was not seen may still be there.
    /// </summary>
    private async IAsyncEnumerable<JsonElement> WithdrawalsSinceAsync(string currency, DateTimeOffset since,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var page = 1; ; page++)
        {
            var r = await SignedAsync(HttpMethod.Get, "/api/v1/withdrawals",
            [
                new("currency", currency),
                new("startAt", since.ToUnixTimeMilliseconds().Inv()),
                new("currentPage", page.Inv()),
                new("pageSize", PageSize.Inv())
            ], null, cancellationToken).ConfigureAwait(false);
            var data = Data(r);
            if (data.Obj("items") is not { ValueKind: JsonValueKind.Array } items)
                throw UnknownOutcome("KuCoin's withdrawal list could not be read.");
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                yield return item;
            }
            // The list says how many pages it has, and that is what ends the reading: a short page alone only
            // does where the list does not say, because KuCoin may hand out smaller pages than asked for.
            if (!TryReadLong(data, "totalPage", out var totalPages))
                throw UnknownOutcome("KuCoin's withdrawal list does not tell where it ends.");
            if (totalPages is { } total ? page >= total : count < PageSize)
                yield break;
            if (count == 0 || page >= MaxLookupPages)
                throw UnknownOutcome("KuCoin's withdrawal list could not be read to its end.");
        }
    }

    /// <summary>A whole number that may be missing. False when the field holds something else.</summary>
    private static bool TryReadLong(JsonElement e, string name, out long? value)
    {
        value = null;
        var text = e.Str(name);
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return false;
        value = number;
        return true;
    }

    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        if (!SupportsWithdrawal)
            return await base.GetWithdrawalAsync(withdrawalId, clientId, asset, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(withdrawalId))
        {
            JsonElement r;
            try
            {
                r = await SignedAsync(HttpMethod.Get, $"/api/v1/withdrawals/{Uri.EscapeDataString(withdrawalId)}", [], null, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (SaysNothing(ex))
            {
                throw CannotTell(ex);
            }
            // What KuCoin answers for an id it does not know is not documented (not verified). The id comes
            // from KuCoin's own answer to a withdrawal request, so an answer without a record, or with
            // another one, is no proof that there is none.
            var detail = Data(r);
            if (detail.ValueKind != JsonValueKind.Object)
                throw UnknownOutcome("KuCoin's answer holds no withdrawal, and that is not its documented answer for one it does not have.");
            if (detail.Str("id") is { Length: > 0 } answered && !string.Equals(answered, withdrawalId, StringComparison.Ordinal))
                throw UnknownOutcome("KuCoin answered with another withdrawal than the one asked for.");
            return Read(() => ParseWithdrawal(detail, withdrawalId));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        // The client id travelled in the remark, and the list can't be asked for a remark: it is read from
        // the start of the lookup window to its end. Only then is "not in it" an answer.
        JsonElement? found;
        try
        {
            found = await FindWithdrawalRecordAsync(asset.ToUpperInvariant(), clientId, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysNothing(ex))
        {
            throw CannotTell(ex);
        }
        return found is { } item ? Read(() => ParseWithdrawal(item)) : null;
    }

    /// <summary>One withdrawal, from the list or from the lookup by id. Both name these fields alike.</summary>
    internal static WithdrawalStatus ParseWithdrawal(JsonElement item, string? knownId = null)
    {
        var status = item.Str("status") ?? "";
        var reason = NullIfEmpty(item.Str("failureReason"));
        var walletTxId = NullIfEmpty(item.Str("walletTxId")) ?? NullIfEmpty(item.Str("txId"));
        var state = MapWithdrawalStatus(status);
        // "returnStatus" says that the amount is coming, or has come, back to the account. Only its value for
        // "not returned" is documented in what was read; what the others are called, and which of them is
        // final, is not verified. A withdrawal that reports any of them is therefore not called completed, and
        // not failed either: the caller must not pay again on a guess.
        var returning = NullIfEmpty(item.Str("returnStatus")) is { } returned && !returned.Equals(NotReturned, StringComparison.OrdinalIgnoreCase)
            ? returned
            : null;
        if (returning is not null && state == WithdrawalState.Completed)
            state = WithdrawalState.Unknown;
        var rawStatus = reason is null ? status : $"{status}/{reason}";
        return new WithdrawalStatus
        {
            WithdrawalId = NullIfEmpty(item.Str("id")) ?? knownId ?? throw new FormatException("Field 'id' is missing."),
            State = state,
            // As in the deposit list an address may follow the transaction id; an id itself never holds an @.
            TxId = walletTxId?.Split('@')[0] is { Length: > 0 } txId ? txId : null,
            Fee = item.Dec("fee"),
            Amount = item.Dec("amount"),
            RawStatus = returning is null ? rawStatus : $"{rawStatus}/return:{returning}"
        };
    }

    internal static WithdrawalState MapWithdrawalStatus(string status) => status.ToUpperInvariant() switch
    {
        // The chain and KuCoin's wallet have both finished.
        "SUCCESS" => WithdrawalState.Completed,
        "FAILURE" => WithdrawalState.Failed,
        // Accepted, under review or handed to the wallet: each of them can still end either way.
        "PROCESSING" or "REVIEW" or "WALLET_PROCESSING" => WithdrawalState.Pending,
        _ => WithdrawalState.Unknown
    };

    // KuCoin TR is a platform of its own whose order and transfer calls were not read for this client.
    // On kucoin.com the calls below are those of a classic account. A unified trading account is not served
    // by them, and nothing documented tells the two apart over the API (not verified), so this can't say no
    // for such an account: its orders and transfers are refused by KuCoin itself.
    public override bool SupportsTrading => !IsTurkey;

    // Deposits and withdrawals use the funding account, spot orders the spot account.
    public override bool HasSeparateTradingWallet => SupportsTrading;

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetSpotMarketAsync(baseAsset, quoteAsset, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var baseCode = baseAsset.Trim().ToUpperInvariant();
        var quoteCode = quoteAsset.Trim().ToUpperInvariant();
        // A symbol is named after its two currency codes, and neither the symbol nor the codes ever change.
        // The answer is still checked against both codes before it is used.
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri($"/api/v2/symbols/{Uri.EscapeDataString($"{baseCode}-{quoteCode}")}"));
        if (IsAustralia)
            request.Headers.Add("X-SITE-TYPE", "australia");
        JsonElement r;
        try
        {
            r = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (ex.Code == NoSuchSymbolCode)
        {
            return null;
        }
        return ParseSpotMarket(Data(r), baseCode, quoteCode);
    }

    /// <summary>One symbol with its order limits. Null when it is not the market asked for or is not trading.</summary>
    internal static SpotMarket? ParseSpotMarket(JsonElement symbol, string baseAsset, string quoteAsset)
    {
        if (symbol.Str("symbol") is not { Length: > 0 } name
            || !string.Equals(symbol.Str("baseCurrency"), baseAsset, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(symbol.Str("quoteCurrency"), quoteAsset, StringComparison.OrdinalIgnoreCase)
            || symbol.Bool("enableTrading") != true)
            return null;
        return new SpotMarket
        {
            Symbol = name,
            Base = baseAsset.ToUpperInvariant(),
            Quote = quoteAsset.ToUpperInvariant(),
            MinAmount = Positive(symbol.Dec("baseMinSize")),
            // For a market sale KuCoin measures it as the amount times the last price.
            MinValue = Positive(symbol.Dec("minFunds")),
            AmountStep = Positive(symbol.Dec("baseIncrement")),
            // The documented upper limit of an order's "size". The symbol may also carry "maxMarketOrderSize";
            // its unit is not documented (not verified), so it is not used.
            MaxAmount = Positive(symbol.Dec("baseMaxSize")),
            // Documented as the upper limit of "funds", the quote amount of an order. Whether a sale by size
            // is held to it as well is not verified; staying below it is the safe side.
            MaxValue = Positive(symbol.Dec("quoteMaxSize"))
        };
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        if (!SupportsTrading)
            return await base.GetTradingBalancesAsync(assets, cancellationToken).ConfigureAwait(false);
        return await AccountBalancesAsync(SpotAccount, assets, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsTrading)
            return await base.TransferAsync(request, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Asset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        if (request.From == request.To)
            throw new ArgumentException("A transfer needs two different wallets.", nameof(request));
        var body = new JsonObject
        {
            ["clientOid"] = request.ClientId,
            // Between two accounts of the same user; the other types move funds to and from sub-accounts.
            ["type"] = "INTERNAL",
            ["currency"] = request.Asset.ToUpperInvariant(),
            ["amount"] = request.Amount.Inv(),
            ["fromAccountType"] = TransferAccount(request.From),
            ["toAccountType"] = TransferAccount(request.To)
        };
        var r = await MoveAsync("/api/v3/accounts/universal-transfer", body.ToJsonString(), cancellationToken).ConfigureAwait(false);
        // The answer is an order id and nothing else. An answer without it does not say what KuCoin did.
        if (Data(r).Str("orderId") is not { Length: > 0 } transferId)
            throw UnknownOutcome("KuCoin answered the transfer request without an order id.");
        // Whether the amount has arrived by then is not documented, so the transfer counts as under way
        // until the balances show it.
        return new WalletTransferResult(transferId, WalletTransferState.Pending);
    }

    private static string TransferAccount(WalletKind wallet) => wallet switch
    {
        WalletKind.Funding => "MAIN",
        WalletKind.Trading => "TRADE",
        _ => throw new ArgumentOutOfRangeException(nameof(wallet), wallet, "Unknown wallet.")
    };

    public override Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default) =>
        SupportsTrading
            // KuCoin has no call that looks a transfer up, neither by its order id nor by the client id, and
            // the account ledger does not say which transfer an entry belongs to. Only the balances can tell.
            ? Task.FromResult<WalletTransferResult?>(new WalletTransferResult(NullIfEmpty(transferId), WalletTransferState.Unknown))
            : base.GetTransferAsync(transferId, clientId, asset, cancellationToken);

    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsTrading)
            return await base.SellMarketAsync(request, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request.Market);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Market.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Amount);
        var body = new JsonObject
        {
            ["clientOid"] = request.ClientId,
            ["symbol"] = request.Market.Symbol,
            ["type"] = "market",
            ["side"] = "sell",
            // A market order names either the base amount ("size") or the quote amount ("funds"). The base
            // amount is the exact amount to sell.
            ["size"] = request.Amount.Inv()
        };
        var r = await MoveAsync("/api/v1/hf/orders", body.ToJsonString(), cancellationToken).ConfigureAwait(false);
        // KuCoin took the request. An answer that does not name the order is no refusal.
        if (Data(r).Str("orderId") is not { Length: > 0 } placed)
            throw UnknownOutcome("KuCoin answered the order request without an order id.");
        // KuCoin answers once the order is accepted, before it is matched. What it sold is read with GetOrderAsync.
        return new SpotOrderResult { OrderId = placed, State = SpotOrderState.Pending };
    }

    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!SupportsTrading)
            return await base.GetOrderAsync(market, orderId, clientId, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(market.Symbol);
        string path;
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            path = $"/api/v1/hf/orders/{Uri.EscapeDataString(orderId)}";
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
            path = $"/api/v1/hf/orders/client-order/{Uri.EscapeDataString(clientId)}";
        }
        // KuCoin documents no answer, no error code and no error text for an order it does not have (not
        // verified). So nothing it answers here is taken as proof that the order was never placed: an answer
        // without the order, and an error, both leave it open. This lookup therefore never returns null.
        JsonElement r;
        try
        {
            r = await SignedAsync(HttpMethod.Get, path, [new("symbol", market.Symbol)], null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (SaysNothing(ex))
        {
            throw CannotTell(ex);
        }
        var order = Data(r);
        if (order.Str("id") is not { Length: > 0 } answeredId)
            throw UnknownOutcome("KuCoin's answer holds no order, and that is not its documented answer for one it does not have.");
        var isTheOrder = string.IsNullOrWhiteSpace(orderId)
            ? order.Str("clientOid") is not { Length: > 0 } answeredClientId || string.Equals(answeredClientId, clientId, StringComparison.Ordinal)
            : string.Equals(answeredId, orderId, StringComparison.Ordinal);
        if (!isTheOrder)
            throw UnknownOutcome("KuCoin answered with another order than the one asked for.");
        var now = Time.GetUtcNow();
        return Read(() => ParseOrder(order, now));
    }

    internal static SpotOrderResult ParseOrder(JsonElement order, DateTimeOffset now)
    {
        var active = order.Bool("active");
        var sold = order.Dec("dealSize");
        SpotOrderState state;
        if (active != false || sold is null)
        {
            // Still working, or the answer does not say how it ended. An order that does not say what it
            // sold is never counted as failed: its amount may be gone.
            state = SpotOrderState.Pending;
        }
        else if (sold > 0)
        {
            state = SpotOrderState.Done;
        }
        else if (order.Bool("cancelExist") == true || HasSettled(order, now))
        {
            state = SpotOrderState.Failed;
        }
        else
        {
            // Ended with nothing sold and without a cancellation. Right after the order was placed its fills
            // may not be booked yet, so this is believed only once the order has had time to settle.
            state = SpotOrderState.Pending;
        }
        return new SpotOrderResult
        {
            OrderId = order.RequiredStr("id"),
            State = state,
            Sold = sold ?? 0m,
            // Both amounts are reported before the fee.
            Received = order.Dec("dealFunds") ?? 0m,
            Fee = order.Dec("fee"),
            FeeAsset = NullIfEmpty(order.Str("feeCurrency"))?.ToUpperInvariant(),
            RawStatus = active switch
            {
                true => "active",
                // What was left of the order was cancelled; the number says why (11: too small to sell).
                false when order.Bool("cancelExist") == true => $"done/cancelled:{order.Str("cancelReason")}",
                false => "done",
                null => null
            }
        };
    }

    /// <summary>Whether the order was placed long enough ago for its fills to be booked. An order that does not say when is not.</summary>
    private static bool HasSettled(JsonElement order, DateTimeOffset now) =>
        order.Long("createdAt") is > 0 and var createdAt && now - Json.FromMs(createdAt) >= OrderSettleTime;

    /// <summary>
    /// Sends a request that moves money (an order, a withdrawal, a transfer), and sends it exactly once.
    /// Which key version the key answers to is therefore learned before it, with a read that moves nothing:
    /// the request itself is never tried a second way.
    /// </summary>
    private async Task<JsonElement> MoveAsync(string path, string body, CancellationToken cancellationToken)
    {
        if (_keyVersion is not { } version)
        {
            // The key's own data: a read every key may make.
            await BeforeSendingAsync(() => SignedAsync(HttpMethod.Get, "/api/v1/user/api-key", [], null, cancellationToken), cancellationToken).ConfigureAwait(false);
            version = _keyVersion ?? KeyVersion;
        }
        return await SendSignedAsync(HttpMethod.Post, path, body, version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a read that has to go before a request that moves money. When the read fails the request is not
    /// sent, so nothing can have moved: whatever the read failed with, a dropped connection and a timeout
    /// included, is reported as a refusal and not as an open outcome. A caller that cancels gets its
    /// cancellation back.
    /// </summary>
    private async Task<T> BeforeSendingAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw new ExchangeApiException(Exchange, ex.HttpStatus, ex.Code, $"Nothing was sent, a read before the request failed: {ex.ExchangeMessage}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The type and nothing else: a transport error's text is not written for the merchant.
            throw new ExchangeApiException(Exchange, null, null, $"Nothing was sent, a read before the request failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Whether an error answer to a lookup says nothing the caller could act on. Rate limits and rejected
    /// keys do: they stay what they are. An answer that already leaves the outcome open stays as well.
    /// </summary>
    private static bool SaysNothing(ExchangeApiException ex) =>
        !ex.OutcomeUnknown && !ex.IsRateLimited && !ex.IsAuthenticationError && !IsCredentialRefusal(ex);

    /// <summary>
    /// What a lookup throws when KuCoin answered it with an error. KuCoin documents no "does not exist"
    /// answer for an order or a withdrawal, so no error is proof that there is none.
    /// </summary>
    private ExchangeApiException CannotTell(ExchangeApiException cause) =>
        UnknownOutcome($"KuCoin did not answer the lookup, which is no proof that there is nothing to find: {cause.ExchangeMessage}", cause.Code);

    /// <summary>Reads a record a lookup found. A field of another kind than documented leaves open what the record says.</summary>
    private T Read<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or InvalidOperationException or KeyNotFoundException or JsonException)
        {
            throw UnknownOutcome("KuCoin's answer holds a field that could not be read.");
        }
    }

    /// <summary>
    /// Sends a signed request. The query is signed as part of the endpoint, in the order it is sent, and a
    /// body exactly as it is sent. While the key version is not known yet the request may go out twice, so
    /// this is for reads and for the calls that move nothing. Orders, withdrawals and transfers go through
    /// <see cref="MoveAsync"/>.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> parameters, string? body, CancellationToken cancellationToken)
    {
        var query = RequestSigner.BuildQuery(parameters);
        var endpoint = query.Length == 0 ? path : $"{path}?{query}";
        if (_keyVersion is { } accepted)
            return await SendSignedAsync(method, endpoint, body, accepted, cancellationToken).ConfigureAwait(false);

        ExchangeApiException refused;
        try
        {
            var answer = await SendSignedAsync(method, endpoint, body, KeyVersion, cancellationToken).ConfigureAwait(false);
            _keyVersion = KeyVersion;
            return answer;
        }
        catch (ExchangeApiException ex) when (IsCredentialRefusal(ex))
        {
            refused = ex;
        }
        // Whether KuCoin takes "3" for a key that was made as version 2 is not documented. A request it
        // refused over the credentials did nothing, so it is tried once more the way such keys were documented.
        try
        {
            var answer = await SendSignedAsync(method, endpoint, body, OlderKeyVersion, cancellationToken).ConfigureAwait(false);
            _keyVersion = OlderKeyVersion;
            return answer;
        }
        catch (ExchangeApiException ex) when (IsCredentialRefusal(ex))
        {
            // Not the version: the passphrase or the secret is wrong. The first answer is the one to show.
            throw refused;
        }
    }

    private async Task<JsonElement> SendSignedAsync(HttpMethod method, string endpoint, string? body, string keyVersion, CancellationToken cancellationToken)
    {
        // A key that cannot travel in a header is turned down before anything is built from it, in words
        // that do not repeat it. Nothing was sent, so this is a refusal.
        if (!IsHeaderValue(Credentials.ApiKey))
            throw KeyCannotBeSent();
        var timestamp = NowMs();
        using var request = new HttpRequestMessage(method, MakeUri(endpoint));
        if (body is not null)
            request.Content = JsonBody(body);
        if (!request.Headers.TryAddWithoutValidation("KC-API-KEY", Credentials.ApiKey))
            throw KeyCannotBeSent();
        request.Headers.Add("KC-API-SIGN", RequestSigner.KuCoin(Credentials.ApiSecret, timestamp, method.Method, endpoint, body ?? ""));
        request.Headers.Add("KC-API-TIMESTAMP", timestamp.Inv());
        // The passphrase never travels in the clear: it is sent as an HMAC of itself.
        request.Headers.Add("KC-API-PASSPHRASE", RequestSigner.KuCoinPassphrase(Credentials.ApiSecret, Credentials.Passphrase ?? ""));
        request.Headers.Add("KC-API-KEY-VERSION", keyVersion);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private ExchangeApiException KeyCannotBeSent() =>
        new(Exchange, null, null, "The API key holds characters that cannot be sent to KuCoin. Nothing was sent.");

    /// <summary>Printable ASCII without spaces: what a key is made of, and all a header value may safely carry.</summary>
    private static bool IsHeaderValue(string value) => value.Length > 0 && value.All(c => c is > ' ' and < (char)127);

    /// <summary>400004 and 400005: KuCoin could not verify the passphrase or the signature.</summary>
    private static bool IsCredentialRefusal(ExchangeApiException ex) =>
        ex.Code is "400004" or "400005" || ex.ExchangeMessage.Contains("KC-API-KEY-VERSION", StringComparison.OrdinalIgnoreCase);

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("code"), root.Str("msg") ?? "Request failed");

    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        var code = root.Str("code");
        if (code is null || code == SuccessCode)
            return null;
        // 429000: too many requests, also seen with HTTP 200.
        return (code, root.Str("msg") ?? "Request failed", code == "429000" ? HttpStatusCode.TooManyRequests : null);
    }

    /// <summary>The answer's payload. Every answer wraps it in "data".</summary>
    internal static JsonElement Data(JsonElement root) => root.Obj("data") ?? default;

    /// <summary>Rate limits and server faults pass; the same call may well work a moment later.</summary>
    private static bool IsTransient(ExchangeApiException ex) => ex.IsRateLimited || (int?)ex.HttpStatus >= 500;

    private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
}
