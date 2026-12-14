using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>
/// Kraken Spot REST API, the /0/private funding calls. Kraken marks them as frozen in favour of its Funding
/// (Beta) API, but they are the ones whose deposit records carry the method name, the address and the hold flag.
/// Selling goes through the ordinary order calls of the same API. An order and a withdrawal are sent once
/// and never again by this class; what an answer leaves open is reported as an open outcome, never as a refusal.
/// </summary>
/// <param name="catalogueAssets">
/// Canonical codes of the assets <see cref="GetAssetNetworksAsync"/> asks about. Kraken lists deposit methods
/// one asset per call and counts every call against a small budget, so the catalogue cannot cover every
/// asset. Null uses <see cref="DefaultCatalogueAssets"/>.
/// </param>
/// <param name="countryCode">
/// Two-letter ISO 3166-1 code of the country the account is registered in. Null takes it from
/// <see cref="ExchangeConnectionOptions.Country"/>. Kraken's market list is then limited to the markets
/// offered there, so <see cref="GetSpotMarketAsync"/> does not return one the account may not trade. Without
/// a country only the markets every account may trade are returned.
/// </param>
public sealed class KrakenClient(
    HttpClient http,
    ExchangeConnectionOptions options,
    TimeProvider? time = null,
    IReadOnlyCollection<string>? catalogueAssets = null,
    string? countryCode = null)
    : ExchangeClientBase(KrakenExchange.Descriptor, http, options, time)
{
    // The documented default page size. The largest size Kraken accepts is not documented, and a page that
    // was cut by the server would look like the last one.
    internal const int PageSize = 25;

    /// <summary>
    /// The assets the catalogue covers unless the caller names others. Ten calls stay inside the call budget
    /// of the smallest account tier (15) with room left for the deposit poll.
    /// </summary>
    public static IReadOnlyList<string> DefaultCatalogueAssets { get; } =
        ["USDT", "USDC", "BTC", "ETH", "LTC", "SOL", "XRP", "TRX", "DOGE", "BNB"];

    /// <summary>
    /// Private catalogue calls that go out without a pause: the default list and the withdrawal methods,
    /// as it always was. Eleven calls stay under the budget of the smallest account tier (15).
    /// </summary>
    internal const int CatalogueBurst = 11;

    /// <summary>
    /// The pause before every catalogue call after the first <see cref="CatalogueBurst"/>. The smallest
    /// account tier gets back one call every three seconds; five seconds per call leaves the rest of that
    /// to the deposit poll of the same key, so a long catalogue does not starve it.
    /// </summary>
    internal static readonly TimeSpan CataloguePace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The pause before every catalogue call but the first when nobody waits for the catalogue
    /// (<see cref="ExchangeConnectionOptions.UnhurriedCatalogue"/>). There is no burst then: the catalogue
    /// takes a third of what the smallest tier gets back, whatever else the key is doing.
    /// </summary>
    internal static readonly TimeSpan UnhurriedCataloguePace = TimeSpan.FromSeconds(10);

    /// <summary>How long a catalogue call waits before it asks again after Kraken said the budget is used up.</summary>
    internal static readonly TimeSpan CatalogueRateLimitPause = TimeSpan.FromSeconds(15);

    /// <summary>How often one catalogue call is asked again after a rate limit before the catalogue gives up.</summary>
    internal const int CatalogueRateLimitRetries = 2;

    /// <summary>How the catalogue waits. Tests replace it so that they do not wait for real.</summary>
    internal Func<TimeSpan, CancellationToken, Task>? CatalogueWait { get; set; }

    // Kraken rejects a nonce that is not larger than the last one of the same key. Clients come and go, so
    // the last value is kept for the whole process: one rising counter is rising for every key.
    private static long _lastNonce;

    private readonly IReadOnlyCollection<string> _catalogueAssets = catalogueAssets ?? DefaultCatalogueAssets;

    private readonly bool _unhurriedCatalogue = options.UnhurriedCatalogue;

    private readonly string? _countryCode = NormalizeCountry(countryCode ?? options.Country);

    public override bool SupportsWithdrawal => true;

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // Any key may ask about itself, so this call also proves that key and signature are accepted.
        // Kraken has no call that returns an id of the account, so the account is told apart by its key.
        var info = await PrivateAsync("/0/private/GetApiKeyInfo", [], cancellationToken).ConfigureAwait(false);
        return new AccountInfo { AccountId = null, Permissions = ParsePermissions(info) };
    }

    // Permissions that cannot place or cancel an order. A key that holds only these cannot trade.
    private static readonly HashSet<string> NonTradingPermissions = new(StringComparer.OrdinalIgnoreCase)
    {
        "query-funds", "add-funds", "withdraw-funds", "query-ledger", "create-ws-token", "add-withdraw-address",
        "query-open-trades", "query-closed-trades", "query-open-orders", "query-closed-orders", "export-data"
    };

    internal static KeyPermissionReport ParsePermissions(JsonElement info)
    {
        var granted = ReadPermissionNames(info);
        if (granted is null)
        {
            return new KeyPermissionReport { Notes = ["Kraken did not report this key's permissions."] };
        }

        var notes = new List<string>();
        if (granted.Contains("add-withdraw-address"))
            notes.Add("The key may add withdrawal addresses. Remove that permission: it lets the key send funds anywhere.");

        // The names of the trading permissions are not documented, so they are recognised by what they say.
        var unknown = granted.Where(p => !NonTradingPermissions.Contains(p)).ToArray();
        bool? canTrade = false;
        if (unknown.Any(LooksLikeTrading))
            canTrade = true;
        else if (unknown.Length > 0)
        {
            canTrade = null;
            notes.Add("The key has permissions this plugin does not know: " + string.Join(", ", unknown) + ".");
        }

        return new KeyPermissionReport
        {
            CanRead = granted.Contains("query-funds"),
            CanTrade = canTrade,
            CanWithdraw = granted.Contains("withdraw-funds"),
            IpRestricted = ReadIpRestricted(info),
            Notes = notes
        };
    }

    private static bool LooksLikeTrading(string permission) =>
        !permission.StartsWith("query", StringComparison.OrdinalIgnoreCase) &&
        (permission.Contains("order", StringComparison.OrdinalIgnoreCase) ||
         permission.Contains("trade", StringComparison.OrdinalIgnoreCase));

    /// <summary>The granted permissions, whether Kraken sends a list of names or an object of switches.</summary>
    private static HashSet<string>? ReadPermissionNames(JsonElement info)
    {
        if (info.Obj("permissions") is not { } permissions)
            return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        switch (permissions.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var p in permissions.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } name)
                        names.Add(name);
                }
                return names;
            case JsonValueKind.Object:
                foreach (var p in permissions.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.True)
                        names.Add(p.Name);
                }
                return names;
            default:
                return null;
        }
    }

    private static bool? ReadIpRestricted(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("ip_allowlist", out var list))
            return null;
        return list.ValueKind switch
        {
            JsonValueKind.Array => list.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(list.GetString()),
            JsonValueKind.Null => false,
            _ => null
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // The public asset list has no networks. It tells which of the wanted assets Kraken has, under which
        // code, and whether their funding is switched on.
        var assets = await PublicAsync("/0/public/Assets", cancellationToken).ConfigureAwait(false);
        var result = new List<AssetNetwork>();
        var calls = 0;
        foreach (var asset in ParseAssets(assets, _catalogueAssets))
        {
            JsonElement methods;
            try
            {
                methods = await CatalogueCallAsync("/0/private/DepositMethods", [new("asset", asset.Code)], calls++, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (IsAboutTheAsset(ex))
            {
                // An asset this account cannot fund must not hide the others.
                continue;
            }
            result.AddRange(ParseDepositMethods(asset, methods, Chains));
        }

        try
        {
            // One call lists the withdrawal methods of every asset. It needs the withdraw permission, which
            // a key that only receives does not have: the catalogue then simply carries no withdrawal fees.
            var withdrawMethods = await CatalogueCallAsync("/0/private/WithdrawMethods", [], calls, cancellationToken).ConfigureAwait(false);
            result = AddWithdrawData(result, withdrawMethods, Chains);
        }
        catch (ExchangeApiException ex) when (!ex.IsRateLimited)
        {
            // A rate limit is passed on instead: the fees would be missing only because of a busy moment.
        }
        return KeepFirstPerNetwork(result);
    }

    /// <summary>
    /// One private call of the catalogue. Every private call counts against the key's budget, which the
    /// deposit poll shares: calls beyond the first few are spaced out, and a call that Kraken turns away
    /// because the budget is used up is asked again after a pause. That is safe because it only reads.
    /// </summary>
    private async Task<JsonElement> CatalogueCallAsync(string path, KeyValuePair<string, string?>[] parameters, int callsBefore,
        CancellationToken cancellationToken)
    {
        if (_unhurriedCatalogue)
        {
            if (callsBefore > 0)
                await WaitForCatalogueAsync(UnhurriedCataloguePace, cancellationToken).ConfigureAwait(false);
        }
        else if (callsBefore >= CatalogueBurst)
        {
            await WaitForCatalogueAsync(CataloguePace, cancellationToken).ConfigureAwait(false);
        }
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await PrivateAsync(path, parameters, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (ex.IsRateLimited && attempt < CatalogueRateLimitRetries)
            {
                await WaitForCatalogueAsync(CatalogueRateLimitPause, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task WaitForCatalogueAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        CatalogueWait is { } wait ? wait(delay, cancellationToken) : Task.Delay(delay, Time, cancellationToken);

    /// <summary>An asset of Kraken's public list that the catalogue should ask about.</summary>
    internal sealed record KrakenAsset(string Canonical, string Code, string? Status, int? Decimals);

    internal static IReadOnlyList<KrakenAsset> ParseAssets(JsonElement assets, IReadOnlyCollection<string> wanted)
    {
        var result = new Dictionary<string, KrakenAsset>(StringComparer.Ordinal);
        if (assets.ValueKind != JsonValueKind.Object)
            return [];
        foreach (var entry in assets.EnumerateObject())
        {
            var info = entry.Value;
            // The call code is the alternate name (XBT for XXBT), as in Kraken's request examples.
            var code = info.Str("altname") is { Length: > 0 } altname ? altname : entry.Name;
            // Names with a dot are staked and rewards variants of an asset, not assets to deposit.
            if (code.Contains('.') || entry.Name.Contains('.'))
                continue;
            if (info.Str("aclass") is { Length: > 0 } aclass && aclass != "currency")
                continue;
            var canonical = KrakenAssets.ToCanonical(code);
            if (KrakenAssets.IsFiat(canonical) || !Wanted(wanted, canonical))
                continue;
            result.TryAdd(canonical, new KrakenAsset(canonical, code, info.Str("status"), (int?)Number(info, "decimals")));
        }
        return result.Values.ToArray();
    }

    internal static IReadOnlyList<AssetNetwork> ParseDepositMethods(KrakenAsset asset, JsonElement methods, ChainMap chains)
    {
        // enabled, deposit_only, withdrawal_only, funding_temporarily_disabled.
        var deposits = asset.Status is null or "enabled" or "deposit_only";
        var withdrawals = asset.Status is null or "enabled" or "withdrawal_only";
        var result = new List<AssetNetwork>();
        // The Unified names first: while Kraken moves EVM methods to them an asset can list a network under
        // its old and its new name, and the new one is the one to offer.
        foreach (var m in methods.Items().OrderByDescending(m => KrakenChains.IsUnified(m.Str("method") ?? "")))
        {
            var method = m.Str("method");
            if (string.IsNullOrWhiteSpace(method))
                continue;
            var networkId = chains.Resolve(asset.Canonical, method);
            // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
            if (networkId == "lightning" || method.Contains("Lightning", StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(new AssetNetwork
            {
                Asset = asset.Canonical,
                ExchangeAsset = asset.Code == asset.Canonical ? null : asset.Code,
                Chain = method,
                NetworkId = networkId,
                ChainName = method,
                DepositEnabled = deposits,
                WithdrawEnabled = withdrawals,
                MinDeposit = Positive(Number(m, "minimum")),
                // Amounts of an asset are kept with this many decimals, so a withdrawal cannot have more.
                WithdrawPrecision = asset.Decimals
            });
        }
        return result;
    }

    /// <summary>
    /// Adds fee and minimum of the withdrawal method on the same network. Deposit and withdrawal methods are
    /// separate lists with names of their own, so they are paired by canonical network and only when that
    /// network is known for both.
    /// </summary>
    internal static List<AssetNetwork> AddWithdrawData(List<AssetNetwork> networks, JsonElement withdrawMethods, ChainMap chains)
    {
        var byNetwork = withdrawMethods.Items()
            .Select(w => (Method: w, Asset: KrakenAssets.ToCanonical(w.Str("asset") ?? ""), Network: w.Str("network")))
            .Where(x => x.Asset.Length > 0 && !string.IsNullOrWhiteSpace(x.Network))
            .Select(x => (x.Method, x.Asset, NetworkId: chains.Resolve(x.Asset, x.Network!)))
            .Where(x => !NetworkCatalog.IsFallback(x.NetworkId))
            .GroupBy(x => (x.Asset, x.NetworkId))
            // Two withdrawal methods on one network: no telling which fee applies, so none is given.
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Method);

        return networks.Select(n =>
        {
            if (!byNetwork.TryGetValue((n.Asset, n.NetworkId), out var w))
                return n;
            return n with { WithdrawFee = FlatFee(w, n.Asset), WithdrawMin = Positive(Number(w, "minimum")) };
        }).ToList();
    }

    /// <summary>The flat fee of a withdrawal method, or null when the fee is a percentage or in another asset.</summary>
    private static decimal? FlatFee(JsonElement withdrawMethod, string asset)
    {
        if (withdrawMethod.Obj("fee") is not { } fee)
            return null;
        if (Number(fee, "fee_percentage") is > 0)
            return null;
        if (fee.Str("asset") is { Length: > 0 } feeAsset && KrakenAssets.ToCanonical(feeAsset) != asset)
            return null;
        return Number(fee, "fee") is >= 0 and var flat ? flat : null;
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var parameters = new KeyValuePair<string, string?>[]
        {
            new("asset", KrakenAssets.ToExchange(asset)),
            new("method", chain)
        };
        var list = await PrivateAsync("/0/private/DepositAddresses", parameters, cancellationToken).ConfigureAwait(false);
        var entry = PickAddress(list);
        if (entry is null)
        {
            // Kraken keeps at most five unused addresses per method and expires old ones when new ones are
            // made, so a new address is asked for only when the method has none to give.
            list = await PrivateAsync("/0/private/DepositAddresses", [.. parameters, new("new", "true")], cancellationToken).ConfigureAwait(false);
            entry = PickAddress(list);
        }
        if (entry is not { } found)
            throw new ExchangeApiException(Exchange, null, null, $"Kraken returned no deposit address for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = asset.ToUpperInvariant(),
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = found.Str("address")!,
            // XRP addresses come with a tag, other memo networks with a memo.
            Memo = NullIfEmpty(found.Str("tag")) ?? NullIfEmpty(found.Str("memo"))
        };
    }

    /// <summary>The first address that does not expire. An address on its way out is never handed to a payer.</summary>
    internal static JsonElement? PickAddress(JsonElement list)
    {
        foreach (var entry in list.Items())
        {
            if (string.IsNullOrWhiteSpace(entry.Str("address")))
                continue;
            if (Number(entry, "expiretm") is null or 0m)
                return entry;
        }
        return null;
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Without an asset filter one request returns every asset. No maximum range is documented.
        var result = new Dictionary<string, DepositRecord>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var cursor = "true";
        while (true)
        {
            var page = await PrivateAsync("/0/private/DepositStatus",
            [
                new("start", query.From.ToUnixTimeSeconds().Inv()),
                new("end", query.To.ToUnixTimeSeconds().Inv()),
                new("cursor", cursor),
                new("limit", PageSize.Inv())
            ], cancellationToken).ConfigureAwait(false);

            var count = 0;
            foreach (var item in DepositItems(page))
            {
                count++;
                if (ParseDeposit(item, Chains) is { } record && record.Timestamp >= Floor(query.From) && record.Timestamp <= query.To)
                    result[record.DepositId] = record;
            }
            var next = page.Str("next_cursor");
            if (count < PageSize || string.IsNullOrEmpty(next) || next is "true" or "false" || !cursors.Add(next))
                break;
            cursor = next;
        }
        return result.Values.ToArray();
    }

    // Kraken's times are whole seconds; the start of the range is compared the way it was sent.
    private static DateTimeOffset Floor(DateTimeOffset t) => DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds());

    /// <summary>
    /// The records of one answer. With a cursor Kraken wraps them as {deposit, next_cursor}; without one the
    /// result is the bare list. The reference types "deposit" as one object but shows a list, so both are read.
    /// </summary>
    private static IEnumerable<JsonElement> DepositItems(JsonElement page)
    {
        if (page.ValueKind == JsonValueKind.Array)
            return page.Items();
        if (page.Obj("deposit") is not { } deposit)
            return [];
        return deposit.ValueKind == JsonValueKind.Object ? [deposit] : deposit.Items();
    }

    /// <summary>One row of DepositStatus. Null for deposits of national currencies, which are not payments.</summary>
    internal static DepositRecord? ParseDeposit(JsonElement item, ChainMap chains)
    {
        var asset = KrakenAssets.ToCanonical(item.Str("asset") ?? "");
        if (asset.Length == 0 || KrakenAssets.IsFiat(asset))
            return null;
        var method = NullIfEmpty(item.Str("method"));
        var status = item.Str("status") ?? "";
        var property = NullIfEmpty(item.Str("status-prop"));
        var txId = NullIfEmpty(item.Str("txid"));
        var amount = Number(item, "amount") ?? 0m;
        var fee = Number(item, "fee");
        return new DepositRecord
        {
            // The reference id stays the same from the first sighting to the credit.
            DepositId = item.RequiredStr("refid"),
            Asset = asset,
            Chain = method,
            NetworkId = chains.ResolveOrNull(asset, method),
            // Kraken reports the deposited amount and its fee side by side; the account gets the difference.
            Amount = fee is > 0 ? amount - fee.Value : amount,
            Fee = fee,
            State = MapStatus(status, property),
            RawStatus = property is null ? status : $"{status}/{property}",
            // Transfers between Kraken accounts have no transaction hash.
            IsInternal = txId is null,
            TxId = txId,
            // "Method transaction information": in Kraken's examples the address the deposit was sent to.
            Address = NullIfEmpty(item.Str("info")),
            Timestamp = Json.FromSeconds((long)(Number(item, "time") ?? 0m))
        };
    }

    /// <summary>
    /// Initial, Pending, EarlyConfirmed, Settled, Success, Failure. Kraken's "Settled" means settled on the
    /// chain, not credited: only "Success" is money on the account. The property refines the status.
    /// </summary>
    internal static DepositState MapStatus(string status, string? property)
    {
        var state = status.ToLowerInvariant() switch
        {
            "success" => DepositState.Settled,
            "failure" => DepositState.Failed,
            _ => DepositState.Pending
        };
        if (state == DepositState.Failed)
            return state;
        return property?.ToLowerInvariant() switch
        {
            null or "" => state,
            // Held for review, for EU and UK accounts until the owner answers Kraken's travel-rule e-mail.
            "onhold" => DepositState.Held,
            // A return transaction started by Kraken: the amount goes back and never counts as a payment.
            "return" or "canceled" => DepositState.Failed,
            "cancel-denied" => state,
            // A cancellation in progress or a property this code does not know: not final either way.
            _ => DepositState.Pending
        };
    }

    public override async Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        var balances = await PrivateAsync("/0/private/BalanceEx", [], cancellationToken).ConfigureAwait(false);
        return ParseBalances(balances, assets);
    }

    internal static IReadOnlyList<AssetBalance> ParseBalances(JsonElement balances, IReadOnlyCollection<string>? assets)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (balances.ValueKind != JsonValueKind.Object)
            return [];
        foreach (var entry in balances.EnumerateObject())
        {
            // "USDT.F" earns rewards and is spent as USDT. The other suffixes (.B, .S, .M, .T) are bonded,
            // staked or tokenized balances that cannot be withdrawn as they are.
            var name = entry.Name;
            var dot = name.IndexOf('.');
            if (dot >= 0 && !name.AsSpan(dot).Equals(".F", StringComparison.OrdinalIgnoreCase))
                continue;
            var asset = KrakenAssets.ToCanonical(dot < 0 ? name : name[..dot]);
            if (KrakenAssets.IsFiat(asset) || !Wanted(assets, asset))
                continue;
            // What open orders hold cannot be withdrawn. A credit line is left out on purpose.
            var available = (Number(entry.Value, "balance") ?? 0m) - (Number(entry.Value, "hold_trade") ?? 0m);
            totals[asset] = totals.GetValueOrDefault(asset) + available;
        }
        return totals.Where(t => t.Value > 0).Select(t => new AssetBalance(t.Key, t.Value)).ToArray();
    }

    /// <summary>
    /// Kraken only sends to addresses saved in the account under a name, and has no client id that would make
    /// it reject a repeated request. The saved address is looked up by address, memo and network; the call is
    /// refused unless exactly one fits.
    /// </summary>
    public override async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var asset = request.Asset.ToUpperInvariant();
        var code = KrakenAssets.ToExchange(asset);
        var networkId = Chains.Resolve(asset, request.Chain);
        if (NetworkCatalog.IsFallback(networkId))
            throw new ExchangeApiException(Exchange, null, null, $"The network of '{request.Chain}' is not known, so a withdrawal cannot be checked against it.");

        // Two reads go before the request. While they fail nothing was asked of Kraken that could move funds.
        var saved = await BeforeSendingAsync(() => PrivateAsync("/0/private/WithdrawAddresses", [new("asset", code)], cancellationToken), cancellationToken).ConfigureAwait(false);
        var methods = await BeforeSendingAsync(() => PrivateAsync("/0/private/WithdrawMethods", [new("asset", code)], cancellationToken), cancellationToken).ConfigureAwait(false);
        var key = FindWithdrawKey(saved, methods, request, networkId, Chains)
                  ?? throw new ExchangeApiException(Exchange, null, null,
                      $"No saved Kraken withdrawal address fits {asset} to {request.Address} on {request.Chain}. Save the address in Kraken first; if it is saved for more than one network or name, keep one.");

        var r = await PrivateAsync("/0/private/Withdraw",
        [
            new("asset", code),
            new("key", key),
            // Kraken compares it with the saved address and refuses the withdrawal when they differ.
            new("address", request.Address),
            new("amount", request.Amount.Inv())
        ], cancellationToken).ConfigureAwait(false);
        // Kraken took the request. An answer that does not name the withdrawal is no refusal, and without the
        // reference id there is nothing to look the withdrawal up by: the outcome is open.
        return new WithdrawalResult(NullIfEmpty(r.Str("refid"))
            ?? throw UnknownOutcome("Kraken answered the withdrawal request without a reference id. Whether the funds were sent has to be checked in the account."));
    }

    /// <summary>
    /// Runs a read that has to go before a request that moves money. When the read fails the request is not
    /// sent, so nothing can have moved: whatever the read failed with, a server error, a dropped connection
    /// and a timeout included, is reported as a refusal and not as an open outcome. A caller that cancels
    /// gets its cancellation back.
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

    /// <summary>The name of the one saved address that matches the request, or null when none or several do.</summary>
    internal static string? FindWithdrawKey(JsonElement saved, JsonElement methods, WithdrawalRequest request, string networkId, ChainMap chains)
    {
        var asset = request.Asset.ToUpperInvariant();
        var networkOfMethod = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in methods.Items())
        {
            if (m.Str("method") is { Length: > 0 } method && m.Str("network") is { Length: > 0 } network)
                networkOfMethod[method] = chains.Resolve(asset, network);
        }

        var keys = saved.Items()
            .Where(a => KrakenAssets.ToCanonical(a.Str("asset") ?? "") == asset)
            .Where(a => a.Bool("verified") != false)
            .Where(a => SameAddress(a.Str("address"), request.Address))
            .Where(a => (NullIfEmpty(a.Str("tag")) ?? NullIfEmpty(a.Str("memo"))) == NullIfEmpty(request.Memo))
            .Where(a => a.Str("method") is { } method && networkOfMethod.TryGetValue(method, out var id) && id == networkId)
            .Select(a => a.Str("key"))
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return keys.Length == 1 ? keys[0] : null;
    }

    private static bool SameAddress(string? saved, string requested)
    {
        if (string.IsNullOrEmpty(saved))
            return false;
        // Hex addresses are the same whatever the case of their checksum letters; everything else is exact.
        var hex = saved.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && requested.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return string.Equals(saved, requested, hex ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// Looks a withdrawal up by the reference id <see cref="WithdrawAsync"/> returned. Kraken's withdrawals
    /// carry no client id, so there is nothing else to find one by. Without the reference id the answer is
    /// "cannot tell" and never "not found", which would be read as "never accepted" and invite a second
    /// withdrawal. This lookup never returns null.
    /// </summary>
    public override async Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        if (string.IsNullOrWhiteSpace(withdrawalId))
            throw UnknownOutcome("Kraken withdrawals carry no client id. One can only be looked up by the reference id Kraken returned for it, so whether this withdrawal was made cannot be told from here.");

        // The withdrawals of the asset, newest first. The list takes an asset, a method and a time range, but
        // no reference id, and without a cursor it is one page (documented as 500 rows). No cursor is sent:
        // the reference does not show what a paged answer looks like (not verified live).
        var list = await PrivateAsync("/0/private/WithdrawStatus", [new("asset", KrakenAssets.ToExchange(asset))], cancellationToken).ConfigureAwait(false);
        return FindWithdrawal(list, withdrawalId.Trim());
    }

    /// <summary>
    /// The withdrawal with this reference id: only a row that carries the id itself is used, never a row the
    /// list happens to return. Kraken has no call that answers for one withdrawal, only a list of recent
    /// ones, and a reference id exists only for a withdrawal Kraken accepted. A list that does not hold the
    /// id is therefore no proof that there is no such withdrawal: how far back the list reaches and how soon
    /// a new withdrawal shows in it is not documented. That case is reported as unknown and never as
    /// "no such withdrawal", which a caller would take as leave to send the funds again.
    /// </summary>
    internal static WithdrawalStatus FindWithdrawal(JsonElement list, string referenceId)
    {
        if (WithdrawalRows(list) is not { } rows)
            return new WithdrawalStatus { WithdrawalId = referenceId, State = WithdrawalState.Unknown };
        foreach (var row in rows)
        {
            if (string.Equals(row.Str("refid"), referenceId, StringComparison.Ordinal))
                return ParseWithdrawal(row, referenceId);
        }
        return new WithdrawalStatus { WithdrawalId = referenceId, State = WithdrawalState.Unknown, RawStatus = ExchangeLookup.NotListed };
    }

    /// <summary>The rows of the answer: the bare list of the reference, or a list wrapped the way a paged answer wraps it.</summary>
    private static IEnumerable<JsonElement>? WithdrawalRows(JsonElement list)
    {
        if (list.ValueKind == JsonValueKind.Array)
            return list.Items();
        foreach (var name in (string[])["withdrawals", "withdrawal"])
        {
            if (list.Obj(name) is { ValueKind: JsonValueKind.Array } wrapped)
                return wrapped.Items();
        }
        return null;
    }

    internal static WithdrawalStatus ParseWithdrawal(JsonElement row, string referenceId)
    {
        var status = row.Str("status") ?? "";
        var property = NullIfEmpty(row.Str("status-prop"));
        return new WithdrawalStatus
        {
            WithdrawalId = referenceId,
            State = MapWithdrawalStatus(status, property),
            TxId = NullIfEmpty(row.Str("txid")),
            Fee = Number(row, "fee"),
            Amount = Number(row, "amount"),
            RawStatus = property is null ? status : $"{status}/{property}"
        };
    }

    /// <summary>
    /// Initial, Pending, Settled, Success, Failure, refined by a property (cancel-pending, canceled,
    /// cancel-denied, return, onhold). Only "Success" is a withdrawal that was sent, and only "Failure" one
    /// whose funds are back: saying either too early would end in a missing or a doubled payout. A final
    /// status with a property that contradicts it is reported as unknown.
    /// </summary>
    internal static WithdrawalState MapWithdrawalStatus(string status, string? property)
    {
        var refined = property?.Trim().ToLowerInvariant();
        switch (status.Trim().ToLowerInvariant())
        {
            case "success":
                // A cancellation that was asked for and denied did not stop the withdrawal.
                return refined is null or "" or "cancel-denied" ? WithdrawalState.Completed : WithdrawalState.Unknown;
            case "failure":
                return refined is null or "" or "canceled" or "return" ? WithdrawalState.Failed : WithdrawalState.Unknown;
            case "initial":
            case "pending":
            case "settled":
                // Whatever the property says, the last word is still to come.
                return WithdrawalState.Pending;
            default:
                return WithdrawalState.Unknown;
        }
    }

    public override bool SupportsTrading => true;

    // HasSeparateTradingWallet stays false. Kraken keeps one spot wallet: a deposit can be sold where it was
    // credited and the proceeds are withdrawn from where they land, so the balances that can be sold are the
    // ones GetBalancesAsync reads.

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        if (!MayTrade(baseAsset) || !MayTrade(quoteAsset))
            return null;
        // The whole list is read and searched by the two assets of each market. Market names are not built
        // by rule: Kraken's first assets carry codes of their own (XXBTZUSD), and a name that was guessed
        // could be the name of another market.
        var path = _countryCode is null ? "/0/public/AssetPairs" : "/0/public/AssetPairs?country_code=" + _countryCode;
        var pairs = await PublicAsync(path, cancellationToken).ConfigureAwait(false);
        return FindMarket(pairs, baseAsset, quoteAsset);
    }

    /// <summary>
    /// Whether a market with this asset is offered to the account at all. Kraken lets its clients in the
    /// European Economic Area hold USDT and some other stablecoins but not trade them. With a country of the
    /// area such a market is never returned, whatever Kraken's list for the country holds: that the list
    /// leaves these markets out is documented, but not verified live. Without a country nothing tells where
    /// the account is registered, so the same markets are left out: what remains are the markets every
    /// account may trade. Only a country outside the area gets everything Kraken lists for it.
    /// </summary>
    private bool MayTrade(string asset) =>
        (_countryCode is not null && !KrakenAssets.IsEeaCountry(_countryCode))
        || !KrakenAssets.IsClosedToEea(asset.Trim().ToUpperInvariant());

    /// <summary>
    /// The one market of the list that trades the two assets, or null when there is none, when it does not
    /// take market orders right now, or when more than one fits and there is no telling which is meant.
    /// </summary>
    internal static SpotMarket? FindMarket(JsonElement pairs, string baseAsset, string quoteAsset)
    {
        if (pairs.ValueKind != JsonValueKind.Object)
            return null;
        var wantedBase = baseAsset.Trim().ToUpperInvariant();
        var wantedQuote = quoteAsset.Trim().ToUpperInvariant();
        var matches = pairs.EnumerateObject()
            .Where(p => KrakenAssets.ToCanonical(p.Value.Str("base") ?? "") == wantedBase &&
                        KrakenAssets.ToCanonical(p.Value.Str("quote") ?? "") == wantedQuote)
            // Tokenized shares and the like are other asset classes with rules of their own.
            .Where(p => p.Value.Str("aclass_base") is null or "currency" && p.Value.Str("aclass_quote") is null or "currency")
            .Take(2)
            .ToArray();
        if (matches.Length != 1)
            return null;

        var pair = matches[0].Value;
        // online, cancel_only, post_only, limit_only, reduce_only: only the first takes a market order.
        if (pair.Str("status") is { } status && !string.Equals(status, "online", StringComparison.OrdinalIgnoreCase))
            return null;
        return new SpotMarket
        {
            // The alternate name is the form Kraken's own order examples use (XBTUSD); the key is the pair id.
            Symbol = pair.Str("altname") is { Length: > 0 } altname ? altname : matches[0].Name,
            Base = wantedBase,
            Quote = wantedQuote,
            MinAmount = Positive(Number(pair, "ordermin")),
            MinValue = Positive(Number(pair, "costmin")),
            // Kraken publishes the decimals of an order size, not a step.
            AmountDecimals = Number(pair, "lot_decimals") is >= 0 and <= 28 and var decimals && decimals == decimal.Truncate(decimals)
                ? (int)decimals
                : null
        };
    }

    /// <summary>
    /// A market order that sells an exact amount of the base asset. Kraken's answer names the order and says
    /// nothing about what it sold; <see cref="GetOrderAsync"/> tells. Kraken's client order id is unique only
    /// among open orders and a market order closes at once, so Kraken is not known to refuse the same id a
    /// second time: a request whose answer was lost has to be looked up by its client id, and is never sent
    /// again on the strength of that id. The request goes out once. No limit on the size of an order is
    /// published with the market, so an order that is too large is only found out by Kraken's refusal.
    /// </summary>
    public override async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Market);
        if (string.IsNullOrWhiteSpace(request.Market.Symbol))
            throw new ArgumentException("The market has no symbol.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ClientId))
            throw new ArgumentException("A sale needs a client id.", nameof(request));
        if (request.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The amount to sell must be positive.");

        var r = await PrivateAsync("/0/private/AddOrder",
        [
            new("ordertype", "market"),
            new("type", "sell"),
            new("volume", request.Amount.Inv()),
            new("pair", request.Market.Symbol),
            // The fee is taken from what the sale brings in. Kraken's default for a sale is a fee in the
            // asset sold, which a sale of the whole balance would have nothing left to pay from.
            new("oflags", "fciq"),
            new("cl_ord_id", ClientOrderId(request.ClientId))
        ], cancellationToken).ConfigureAwait(false);

        var orderId = r.Arr("txid")
                          .Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null)
                          .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                      ?? NullIfEmpty(r.Str("txid"))
                      // Kraken took the request. An answer that does not name the order is no refusal.
                      ?? throw UnknownOutcome("Kraken accepted the order without naming it. Look it up by its client id before selling again.");
        return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending };
    }

    /// <summary>
    /// The client order id Kraken gets for a client id of the caller. Kraken takes free text of up to 18
    /// characters or a UUID, so a longer id is turned into a UUID that is always the same for the same id.
    /// </summary>
    internal static string ClientOrderId(string clientId)
    {
        var id = clientId.Trim();
        if (id.Length <= 18 && id.All(char.IsAsciiLetterOrDigit))
            return id;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        // The version and variant marks of a random UUID, so that the value reads as a UUID to any parser.
        hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Where an order stands. This lookup never returns null: nothing Kraken documents proves that an order
    /// was not placed. An order id comes from Kraken itself, so an order it does not show under that id is
    /// one it has not reported on yet. By the client id the open and the closed orders are read, and an order
    /// that is in neither may still have been taken: Kraken accepts an order before its trading engine has
    /// processed it, and how soon it is listed is not documented (not verified live). That is "cannot tell".
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            var id = orderId.Trim();
            JsonElement orders;
            try
            {
                orders = await PrivateAsync("/0/private/QueryOrders", [new("txid", id)], cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (IsUnknownOrder(ex))
            {
                return NotListed(id);
            }
            // Only the entry under the id that was asked for. Another order in the answer is not this one,
            // even when it is the only one.
            if (orders.Obj(id) is not { ValueKind: JsonValueKind.Object } order)
                return NotListed(id);
            // The order is Kraken's answer for the id, but it has to be the order the caller means: one that
            // names another client order id is somebody else's, and its fills are not reported as this sale.
            if (!string.IsNullOrWhiteSpace(clientId) && order.Str("cl_ord_id") is { Length: > 0 } reported &&
                !SameClientOrderId(reported, ClientOrderId(clientId)))
                throw CannotTell($"Kraken order {id} carries another client order id than the one it was asked about.");
            return ParseOrder(id, order, market);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        // QueryOrders cannot be asked without an order id, the two lists can. Open orders first, closed ones
        // second: an order that closes between the two calls is then still seen by the second, while the
        // other way round it could slip through both. Both are always read, so that a second order under the
        // same client order id is seen wherever it is.
        var clientOrderId = ClientOrderId(clientId);
        var open = await ListedOrdersAsync("/0/private/OpenOrders", "open", clientOrderId, cancellationToken).ConfigureAwait(false);
        var closed = await ListedOrdersAsync("/0/private/ClosedOrders", "closed", clientOrderId, cancellationToken).ConfigureAwait(false);
        return PickByClientId(open, closed, market);
    }

    /// <summary>
    /// What is reported for an order id Kraken does not show. Kraken gave the id out when it took the order,
    /// so the order exists: it is not "no such order", which a caller would take as leave to sell again, and
    /// nothing says how it ended. What QueryOrders answers for an id it does not have is not documented
    /// (not verified live).
    /// </summary>
    private static SpotOrderResult NotListed(string orderId) =>
        new() { OrderId = orderId, State = SpotOrderState.Pending, RawStatus = ExchangeLookup.NotListed };

    /// <summary>The orders of one list that carry the client order id, and whether the list held any that do not.</summary>
    internal sealed record ListedOrders(IReadOnlyList<(string Id, JsonElement Order)> Matches, bool Others);

    private async Task<ListedOrders> ListedOrdersAsync(string path, string listName, string clientOrderId, CancellationToken cancellationToken)
    {
        JsonElement result;
        try
        {
            result = await PrivateAsync(path, [new("cl_ord_id", clientOrderId)], cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsUnknownOrder(ex))
        {
            // This list has no such order. That alone settles nothing: see PickByClientId.
            return new ListedOrders([], false);
        }
        return FindByClientId(result, listName, clientOrderId);
    }

    // Kraken's words for an order it does not have. They are not documented for the calls made here (not
    // verified live), so they are never taken as proof that an order was not placed.
    private static bool IsUnknownOrder(ExchangeApiException ex) =>
        string.Equals(ex.Code, "EOrder:Unknown order", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The orders with this client order id in a list that was asked for by that id. The filter is documented
    /// ("Restrict results to given client order id"), but that Kraken applies it is not verified live, so every
    /// order is checked for the id it carries itself and an order without it is never used.
    /// </summary>
    internal static ListedOrders FindByClientId(JsonElement result, string listName, string clientOrderId)
    {
        if (result.Obj(listName) is not { ValueKind: JsonValueKind.Object } list)
            throw CannotTell($"Kraken's answer holds no list of {listName} orders.");

        var matches = new List<(string Id, JsonElement Order)>();
        var others = false;
        foreach (var entry in list.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Object && SameClientOrderId(entry.Value.Str("cl_ord_id"), clientOrderId))
                matches.Add((entry.Name, entry.Value));
            else
                others = true;
        }
        return new ListedOrders(matches, others);
    }

    /// <summary>
    /// The one order the two lists hold under the client order id. An order that closed between the two
    /// calls is in both lists and is one order; the closed entry is the later word on it. Two different
    /// orders under one id cannot be told apart, and Kraken does not promise that an id is used once: which
    /// of them is the sale that was asked about is "cannot tell". So is an id that neither list holds.
    /// </summary>
    internal static SpotOrderResult PickByClientId(ListedOrders open, ListedOrders closed, SpotMarket market)
    {
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (id, order) in open.Matches.Concat(closed.Matches))
            found[id] = order;

        if (found.Count > 1)
            throw CannotTell("Kraken lists more than one order under this client order id: " + string.Join(", ", found.Keys.Order(StringComparer.Ordinal)) + ".");
        if (found.Count == 1)
        {
            var (id, order) = found.Single();
            return ParseOrder(id, order, market);
        }
        if (open.Others || closed.Others)
            throw CannotTell("Kraken answered a lookup by client order id with orders that do not carry that id, so it cannot be told whether the order exists.");
        throw CannotTell("Kraken lists no order under this client order id. That does not prove that the order was never placed: an order can be taken before it is listed.");
    }

    /// <summary>An error for a lookup whose answer does not tell where the request stands. Never a refusal.</summary>
    private static ExchangeApiException CannotTell(string message) =>
        new(ExchangeKind.Kraken, null, null, message, outcomeUnknown: true);

    /// <summary>A UUID may come back with dashes or in capitals; free text has to come back as it was sent.</summary>
    private static bool SameClientOrderId(string? reported, string sent)
    {
        if (string.IsNullOrEmpty(reported))
            return false;
        if (string.Equals(reported, sent, StringComparison.Ordinal))
            return true;
        return sent.Length == 32 && string.Equals(reported.Replace("-", ""), sent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One order of QueryOrders, OpenOrders or ClosedOrders. Status: pending, open, closed, canceled,
    /// expired. An order that ended counts as a sale only with an executed amount and what it brought in,
    /// and as failed only when Kraken says in so many words that nothing was executed.
    /// </summary>
    internal static SpotOrderResult ParseOrder(string orderId, JsonElement order, SpotMarket market)
    {
        // Only a sale is reported as one.
        if (order.Obj("descr")?.Str("type") is { Length: > 0 } side && !string.Equals(side, "sell", StringComparison.OrdinalIgnoreCase))
            throw CannotTell($"Kraken order {orderId} is not a sell order.");

        var status = (order.Str("status") ?? "").Trim().ToLowerInvariant();
        var sold = Number(order, "vol_exec");
        var cost = Number(order, "cost");
        SpotOrderState state;
        if (status is not ("closed" or "canceled" or "expired"))
            state = SpotOrderState.Pending;
        else if (sold is > 0 && cost is > 0)
            state = SpotOrderState.Done;
        // "closed" is Kraken's word for an order that was executed, so a closed order with nothing executed
        // contradicts itself and is left open rather than called a failure.
        else if (status != "closed" && sold is 0m && cost is null or 0m)
            state = SpotOrderState.Failed;
        else
            state = SpotOrderState.Pending;

        var reason = NullIfEmpty(order.Str("reason"));
        // The fee figure is documented in the quote asset. Which asset it was taken from is only certain
        // when the order carries the flag that asks for the quote asset.
        var feeInQuote = (order.Str("oflags") ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("fciq", StringComparer.OrdinalIgnoreCase);
        return new SpotOrderResult
        {
            OrderId = orderId,
            State = state,
            Sold = sold ?? 0m,
            Received = cost ?? 0m,
            Fee = Number(order, "fee"),
            FeeAsset = feeInQuote ? market.Quote : null,
            RawStatus = reason is null ? status : $"{status}/{reason}"
        };
    }

    private static string? NormalizeCountry(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return null;
        var code = countryCode.Trim().ToUpperInvariant();
        if (code.Length != 2 || !char.IsAsciiLetterUpper(code[0]) || !char.IsAsciiLetterUpper(code[1]))
            throw new ArgumentException("The country must be a two-letter ISO 3166-1 code.", nameof(countryCode));
        return code;
    }

    /// <summary>The token the private WebSocket asks for. Needs the "Access WebSocket API" permission.</summary>
    internal async Task<string> GetWebSocketsTokenAsync(CancellationToken cancellationToken)
    {
        var r = await PrivateAsync("/0/private/GetWebSocketsToken", [], cancellationToken).ConfigureAwait(false);
        return r.RequiredStr("token");
    }

    /// <summary>
    /// Sends a private request: the parameters as a form body that starts with the nonce, signed over the
    /// path and that body. Returns the "result" part of the answer.
    /// </summary>
    internal async Task<JsonElement> PrivateAsync(string path, IEnumerable<KeyValuePair<string, string?>> parameters, CancellationToken cancellationToken)
    {
        // A key that cannot travel in a header is turned down before anything is built from it, in words
        // that do not repeat it. Nothing was sent, so this is a refusal.
        if (!IsHeaderValue(Credentials.ApiKey))
            throw KeyCannotBeSent();
        var nonce = NextNonce(NowMs()).Inv();
        var body = RequestSigner.BuildQuery(parameters.Prepend(new("nonce", nonce)));
        using var request = new HttpRequestMessage(HttpMethod.Post, MakeUri(path))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        if (!request.Headers.TryAddWithoutValidation("API-Key", Credentials.ApiKey))
            throw KeyCannotBeSent();
        request.Headers.Add("API-Sign", KrakenSigner.Sign(Credentials.ApiSecret, path, nonce, body));
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("result") ?? default;
    }

    private ExchangeApiException KeyCannotBeSent() =>
        new(Exchange, null, null, "The API key holds characters that cannot be sent to Kraken. Nothing was sent.");

    /// <summary>Printable ASCII without spaces: what a key is made of, and all a header value may safely carry.</summary>
    private static bool IsHeaderValue(string value) => value.Length > 0 && value.All(c => c is > ' ' and < (char)127);

    private async Task<JsonElement> PublicAsync(string pathAndQuery, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MakeUri(pathAndQuery));
        var root = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return root.Obj("result") ?? default;
    }

    /// <summary>The current time in milliseconds, pushed up when it would not be larger than the last nonce.</summary>
    internal static long NextNonce(long nowMs)
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastNonce);
            var next = Math.Max(nowMs, last + 1);
            if (Interlocked.CompareExchange(ref _lastNonce, next, last) == last)
                return next;
        }
    }

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        FirstError(root) is { } error ? (error, Describe(error)) : (null, "Request failed");

    // Kraken answers HTTP 200 and puts its errors in the body.
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root) =>
        FirstError(root) is { } error ? (error, Describe(error), StatusOf(error)) : null;

    /// <summary>The first entry of "error" that is an error. Entries that start with W are warnings.</summary>
    internal static string? FirstError(JsonElement root) =>
        root.Arr("error")
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)
            .FirstOrDefault(e => e is { Length: > 0 } && e[0] != 'W');

    /// <summary>
    /// Kraken answers HTTP 200 whatever happened, so the errors that leave open what became of a request are
    /// told by their words. "EService:Deadline elapsed": Kraken's error guide says the order may have been
    /// placed despite it. "EService:Unavailable", "EService:Busy" and "EGeneral:Internal error" say that
    /// something on Kraken's side failed, not that the request was turned down. A service error this code
    /// does not know is treated the same way. The service errors that do refuse are the ones that name the
    /// market's mode (cancel_only, post_only) and the ones that throttle.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code) || LeavesOutcomeOpen(code);

    internal static bool LeavesOutcomeOpen(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;
        if (error.StartsWith("EGeneral:Internal error", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!error.StartsWith("EService:", StringComparison.OrdinalIgnoreCase))
            return false;
        var what = error["EService:".Length..].TrimStart();
        return !what.StartsWith("Market in ", StringComparison.OrdinalIgnoreCase) && StatusOf(error) != HttpStatusCode.TooManyRequests;
    }

    /// <summary>"EAPI:Rate limit exceeded" reads better without its category.</summary>
    private static string Describe(string error)
    {
        var colon = error.IndexOf(':');
        return colon < 0 || colon == error.Length - 1 ? error : error[(colon + 1)..].Trim();
    }

    /// <summary>The HTTP status an error would have had, so callers can tell a rate limit from a bad key.</summary>
    internal static HttpStatusCode? StatusOf(string error)
    {
        if (error.Contains("Rate limit", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Throttled", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Too many requests", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.TooManyRequests;
        if (error.StartsWith("EAPI:Invalid key", StringComparison.OrdinalIgnoreCase) ||
            error.StartsWith("EAPI:Invalid signature", StringComparison.OrdinalIgnoreCase) ||
            error.StartsWith("EAPI:Invalid nonce", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.Unauthorized;
        if (error.StartsWith("EGeneral:Permission denied", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.Forbidden;
        return null;
    }

    /// <summary>True for an error about the asset asked for, as opposed to the key, the signature or the rate limit.</summary>
    private static bool IsAboutTheAsset(ExchangeApiException ex) =>
        !ex.IsRateLimited && !ex.IsAuthenticationError &&
        ex.Code is { } code &&
        (code.StartsWith("EFunding:", StringComparison.OrdinalIgnoreCase) ||
         code.StartsWith("EQuery:", StringComparison.OrdinalIgnoreCase) ||
         code.StartsWith("EGeneral:Invalid arguments", StringComparison.OrdinalIgnoreCase));

    /// <summary>A number Kraken may send as a string, as a number, or as <c>false</c> for "none".</summary>
    private static decimal? Number(JsonElement e, string name) =>
        decimal.TryParse(e.Str(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
}
