using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Coinbase;

/// <summary>
/// The Coinbase App API (/v2) of an ordinary coinbase.com account, signed with a Coinbase Developer Platform
/// key. Coinbase Exchange, Prime and Business are other products with other APIs and are not covered.
/// Receiving and selling, no sending: the API can send, but gives no fee in advance and no way to pass the
/// recipient details Coinbase asks for, so sweeping is left out. Selling uses the Advanced Trade calls
/// (/api/v3/brokerage) of the same account: they trade the balances the App API shows, with the same key.
/// </summary>
public sealed class CoinbaseClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(CoinbaseExchange.Descriptor, http, options, time)
{
    // Coinbase changes the shape of its answers by date and asks every client to say which date it was
    // written against. The transaction shape read here ("receive" for incoming funds) is the current one.
    internal const string ApiVersion = "2026-12-01";

    // The largest page the API gives.
    internal const int PageSize = 100;

    // Looking for an address of a network stops after this many pages. Making a new address costs nothing
    // and leaves the old ones valid, so a long search through an old account is not worth its requests.
    private const int MaxAddressPages = 10;

    // The largest page of the Advanced Trade account list.
    internal const int TradeAccountPageSize = 250;

    // An account has one entry per asset it ever held, so this many pages are never needed. The limit only
    // stops a list that does not end.
    private const int MaxTradeAccountPages = 40;

    // The order list has no filter for the client order id, so a lookup by that id reads the orders of the
    // lookup window page by page. Past this many pages it says that it cannot tell, never "no such order".
    internal const int OrderPageSize = 100;
    internal const int MaxOrderPages = 10;

    // The start of the order list of a lookup is set this much before the lookup window, because Coinbase's
    // clock and this one may differ.
    internal static readonly TimeSpan LookupMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after it was sent an order can still be taken: the lifetime of the token it travels with.
    /// Until then a lookup by the client id that finds nothing is not final.
    /// </summary>
    internal static readonly TimeSpan OrderRequestLifetime = TimeSpan.FromSeconds(CoinbaseSigner.LifetimeSeconds);

    /// <summary>The raw status of an order Coinbase gave an id to and does not show.</summary>
    internal const string NotListed = ExchangeLookup.NotListed;

    // Coinbase's filler for "no reason given". With "success": true its FAQ says to ignore it; with a
    // failure it leaves open why, and with that whether, the order was not taken.
    private const string NoReason = "UNKNOWN_FAILURE_REASON";
    private const string DuplicateClientOrderId = "DUPLICATE_CLIENT_ORDER_ID";

    /// <summary>
    /// The public currency list of Coinbase Exchange. The App API has no list of the networks of an asset;
    /// this one names them with the same network ids the address call takes.
    /// </summary>
    internal static readonly Uri CurrenciesUri = new("https://api.exchange.coinbase.com/currencies");

    // The id of the primary account of an asset never changes, so it is asked for once.
    private readonly ConcurrentDictionary<string, string> _accountIds = new(StringComparer.Ordinal);

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // Two calls of two API families. Which of them a given key may use is not spelled out by Coinbase,
        // so each may fail alone; the key is only refused when neither answers.
        KeyPermissionReport? permissions = null;
        string? userId = null;
        ExchangeApiException? failure = null;
        try
        {
            var p = await SignedAsync(HttpMethod.Get, "/api/v3/brokerage/key_permissions", null, null, cancellationToken).ConfigureAwait(false);
            permissions = ParsePermissions(p);
        }
        catch (ExchangeApiException ex)
        {
            failure = ex;
        }

        try
        {
            var user = await SignedAsync(HttpMethod.Get, "/v2/user", null, null, cancellationToken).ConfigureAwait(false);
            userId = NullIfEmpty(user.Obj("data")?.Str("id"));
        }
        catch (ExchangeApiException) when (failure is null)
        {
            // The key works, as the first call showed; the account is then told apart by its key.
        }

        return new AccountInfo
        {
            AccountId = userId,
            Permissions = permissions ?? new KeyPermissionReport { Notes = ["Coinbase did not report this key's permissions."] }
        };
    }

    internal static KeyPermissionReport ParsePermissions(JsonElement p) => new()
    {
        CanRead = p.Bool("can_view"),
        CanTrade = p.Bool("can_trade"),
        // "Transfer" is the permission that moves funds out of the account.
        CanWithdraw = p.Bool("can_transfer"),
        // The IP allowlist of a key is not reported.
        IpRestricted = null,
        Notes = PortfolioNotes(p.Str("portfolio_type"))
    };

    /// <summary>
    /// A key belongs to one portfolio and sees and trades only what that portfolio holds. Coinbase does not
    /// say which portfolio a deposit is credited to; the default one is expected (not verified live). A key
    /// of another portfolio is therefore pointed out. Coinbase's types: UNDEFINED, DEFAULT, CONSUMER, INTX.
    /// </summary>
    private static string[] PortfolioNotes(string? portfolioType) =>
        string.IsNullOrWhiteSpace(portfolioType) || portfolioType is "DEFAULT" or "UNDEFINED"
            ? []
            : [$"This key belongs to a portfolio of the type {portfolioType}, not to the default portfolio. A key sees and sells only the balances of its own portfolio, " +
               "and payments are expected in the default one. Create the key for the default portfolio."];

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        // The account's own wallets say which assets it can hold; the public list says on which networks.
        var held = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var page in ListAsync("/v2/accounts", cancellationToken).ConfigureAwait(false))
        {
            foreach (var account in page)
            {
                if (CryptoCurrencyOf(account) is { } code)
                    held.Add(code);
            }
        }

        // Another host and no key: the token of this account is not sent there.
        using var request = new HttpRequestMessage(HttpMethod.Get, CurrenciesUri);
        var currencies = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return ParseAssetNetworks(currencies, held, Chains);
    }

    /// <summary>The upper-case currency code of a crypto wallet. Null for fiat accounts.</summary>
    internal static string? CryptoCurrencyOf(JsonElement account)
    {
        if (account.Str("type") == "fiat")
            return null;
        // Newer answers carry the currency as an object with its code and kind, older ones as the bare code.
        var code = account.Str("currency");
        if (account.Obj("currency") is { ValueKind: JsonValueKind.Object } currency)
        {
            if (currency.Str("type") == "fiat")
                return null;
            code = currency.Str("code");
        }
        return string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant();
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement currencies, IReadOnlyCollection<string> held, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        foreach (var currency in currencies.Items())
        {
            var asset = currency.Str("id")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(asset) || !held.Contains(asset) || currency.Obj("details")?.Str("type") == "fiat")
                continue;
            var assetOnline = currency.Str("status") is null or "online";
            var assetName = DisplayText(currency.Str("name")) ?? DisplayText(currency.Obj("details")?.Str("display_name"));
            var defaultNetwork = currency.Str("default_network");
            // The default network first, so it wins when two ids mean the same network.
            foreach (var n in currency.Arr("supported_networks").OrderByDescending(n => n.Str("id") == defaultNetwork))
            {
                var chain = n.Str("id");
                if (string.IsNullOrWhiteSpace(chain))
                    continue;
                var networkId = chains.Resolve(asset, chain);
                // A Lightning deposit needs a fresh invoice per payment; there is no address to hand out.
                if (networkId == "lightning")
                    continue;
                var online = assetOnline && (n.Str("status") is null or "online");
                result.Add(new AssetNetwork
                {
                    Asset = asset,
                    Chain = chain,
                    NetworkId = networkId,
                    ChainName = DisplayText(n.Str("name")),
                    AssetName = assetName,
                    DepositEnabled = online,
                    WithdrawEnabled = online,
                    Confirmations = (int?)n.Number("network_confirmations"),
                    // Fee and smallest deposit are not published. Without a fee the sweep planner leaves
                    // the network out, which fits: this client does not withdraw.
                    WithdrawMin = Positive(n.Number("min_withdrawal_amount")),
                    ContractAddress = NullIfEmpty(n.Str("contract_address"))
                });
            }
        }
        return KeepFirstPerNetwork(result);
    }

    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var code = asset.Trim().ToUpperInvariant();
        var accountId = await GetAccountIdAsync(code, cancellationToken).ConfigureAwait(false);
        var path = $"/v2/accounts/{Uri.EscapeDataString(accountId)}/addresses";

        JsonElement? found = null;
        var pages = 0;
        await foreach (var page in ListAsync(path, cancellationToken).ConfigureAwait(false))
        {
            foreach (var address in page)
            {
                if (IsAddressOn(address, chain))
                {
                    found = address;
                    break;
                }
            }
            if (found is not null || ++pages >= MaxAddressPages)
                break;
        }

        if (found is null)
        {
            // Every call makes a new address, so this is only done when the network has none yet.
            var body = JsonSerializer.Serialize(new { network = chain });
            var created = await SignedAsync(HttpMethod.Post, path, null, body, cancellationToken).ConfigureAwait(false);
            var data = created.Obj("data") ?? default;
            if (string.IsNullOrWhiteSpace(data.Str("address")))
                throw new ExchangeApiException(Exchange, null, null, $"Coinbase returned no deposit address for {code} on {chain}.");
            // An address that is not confirmed to be on the network asked for must never reach a payer.
            if (!IsAddressOn(data, chain))
                throw new ExchangeApiException(Exchange, null, null,
                    $"Coinbase made an address for {code} but did not confirm that it is on {chain}.");
            found = data;
        }

        var entry = found.Value;

        var networkId = Chains.Resolve(code, chain);
        var memo = NullIfEmpty(entry.Str("destination_tag")) ?? NullIfEmpty(entry.Obj("address_info")?.Str("destination_tag"));
        // On a network where the address is shared between customers a deposit without its tag is lost.
        if (memo is null && NetworkCatalog.Find(networkId)?.HasMemo == true)
            throw new ExchangeApiException(Exchange, null, null,
                $"Coinbase returned an address for {code} on {chain} without the tag or memo this network needs.");

        return new DepositAddress
        {
            Asset = code,
            Chain = chain,
            NetworkId = networkId,
            Address = entry.Str("address")!,
            Memo = memo
        };
    }

    private static bool IsAddressOn(JsonElement address, string chain) =>
        !string.IsNullOrWhiteSpace(address.Str("address")) &&
        string.Equals(address.Str("network"), chain, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The id of the primary account of an asset. Coinbase takes the currency code in place of an account
    /// id and answers with that account.
    /// </summary>
    private async Task<string> GetAccountIdAsync(string asset, CancellationToken cancellationToken)
    {
        if (_accountIds.TryGetValue(asset, out var known))
            return known;
        var r = await SignedAsync(HttpMethod.Get, $"/v2/accounts/{Uri.EscapeDataString(asset)}", null, null, cancellationToken).ConfigureAwait(false);
        // An answer that names no account says nothing about the asset. It is an error of its own, so that
        // nobody reads it as "there is no such account" and with that as "nothing was received".
        if (r.Obj("data") is not { ValueKind: JsonValueKind.Object } account || account.Str("id") is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id))
            throw new ExchangeApiException(Exchange, null, null, $"Coinbase's answer names no account for {asset}.");
        if (CryptoCurrencyOf(account) != asset)
            // The status is this adapter's reading, not an answer of Coinbase's, so it is not shown as one.
            throw new ExchangeApiException(Exchange, HttpStatusCode.NotFound, "not_found", $"Coinbase has no crypto account for {asset}.", outcomeUnknown: false, answeredWith: null);
        _accountIds[asset] = id;
        return id;
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // Transactions are listed per account, and an account holds one asset.
        if (query.Assets is null)
            throw new ArgumentException("Coinbase lists deposits per asset: the assets to read must be named.", nameof(query));

        var result = new Dictionary<string, DepositRecord>();
        foreach (var asset in query.Assets.Select(a => a.Trim().ToUpperInvariant()).Where(a => a.Length > 0).Distinct())
        {
            string accountId;
            try
            {
                accountId = await GetAccountIdAsync(asset, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (ex.HttpStatus == HttpStatusCode.NotFound)
            {
                // No account for this asset, so nothing was received in it.
                continue;
            }

            // There is no time filter. The list comes newest first and is read back to the start of the range.
            // A list that breaks off before that is an error: what it left out would pass for "no payment".
            var path = $"/v2/accounts/{Uri.EscapeDataString(accountId)}/transactions";
            await foreach (var page in ListAsync(path, cancellationToken, toTheEnd: true).ConfigureAwait(false))
            {
                foreach (var item in page)
                {
                    if (ParseDeposit(item, asset, Chains) is { } record && record.Timestamp >= query.From && record.Timestamp <= query.To)
                        result[record.DepositId] = record;
                }
                if (page.Count > 0 && TimeOf(page[^1]) is { } oldest && oldest < query.From)
                    break;
            }
        }
        return result.Values.ToArray();
    }

    /// <summary>One transaction of an account. Null for everything that is not incoming crypto of that asset.</summary>
    internal static DepositRecord? ParseDeposit(JsonElement item, string asset, ChainMap chains)
    {
        var money = item.Obj("amount") ?? default;
        var amount = money.Number("amount");
        // "receive" is incoming crypto. Before Coinbase split its types, incoming transfers were "send" with
        // a positive amount; outgoing ones are negative. Buys, trades, rewards and fiat are other types.
        if (item.Str("type") is not ("receive" or "send") || amount is not > 0)
            return null;
        if (!string.Equals(money.Str("currency"), asset, StringComparison.OrdinalIgnoreCase))
            return null;
        if (TimeOf(item) is not { } created)
            return null;

        var status = item.Str("status") ?? "";
        var network = item.Obj("network") ?? default;
        var networkStatus = NullIfEmpty(network.Str("status"));
        // Only what the record itself names. Most incoming records do not say their network.
        var chain = NullIfEmpty(network.Str("network_name")) ?? NullIfEmpty(network.Str("name"));
        var from = item.Obj("from") ?? default;
        return new DepositRecord
        {
            DepositId = item.RequiredStr("id"),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = amount.Value,
            State = MapStatus(status, networkStatus),
            RawStatus = networkStatus is null ? status : $"{status}/{networkStatus}",
            // A transfer from another Coinbase customer never touches a blockchain.
            IsInternal = networkStatus == "off_blockchain",
            TxId = NullIfEmpty(network.Str("hash")),
            // Coinbase took the receiving address out of the record in 2024; it is read where it still shows.
            Address = NullIfEmpty(item.Obj("address")?.Str("address")),
            From = NullIfEmpty(from.Str("address")) ?? NullIfEmpty(from.Str("email")) ?? NullIfEmpty(from.Str("id")),
            Timestamp = created
        };
    }

    /// <summary>
    /// Transaction status: pending, completed, failed, expired, canceled, waiting_for_signature,
    /// waiting_for_clearing. Network status: off_blockchain, confirmed, pending, unconfirmed.
    /// </summary>
    internal static DepositState MapStatus(string status, string? networkStatus) => status.ToLowerInvariant() switch
    {
        // Completed counts only when the network part does not contradict it.
        "completed" => networkStatus is null or "confirmed" or "off_blockchain" ? DepositState.Settled : DepositState.Pending,
        "failed" or "expired" or "canceled" => DepositState.Failed,
        _ => DepositState.Pending
    };

    private static DateTimeOffset? TimeOf(JsonElement item) =>
        DateTimeOffset.TryParse(item.Str("created_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    /// <summary>
    /// Reads a list page by page, newest first. A page can be shorter than the limit, because Coinbase
    /// leaves out what the key may not see; only an empty next_uri means the end. An answer without the
    /// list is an error, never an empty page: an answer that cannot be read says nothing about what the
    /// account holds.
    /// </summary>
    /// <param name="toTheEnd">
    /// True when the caller needs every entry up to where it stops reading by itself. A list that names a
    /// next page and gives no new cursor for it is then an error instead of the end.
    /// </param>
    private async IAsyncEnumerable<IReadOnlyList<JsonElement>> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken, bool toTheEnd = false)
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var pages = Pages(PageSize);
        while (true)
        {
            pages.Next();
            var query = RequestSigner.BuildQuery(
            [
                new("limit", PageSize.Inv()),
                new("order", "desc"),
                new("starting_after", cursor)
            ]);
            var page = await SignedAsync(HttpMethod.Get, path, query, null, cancellationToken).ConfigureAwait(false);
            if (page.Obj("data") is not { ValueKind: JsonValueKind.Array } data)
                throw new ExchangeApiException(Exchange, null, null, "Coinbase's answer holds no list.");
            var items = data.EnumerateArray().ToArray();
            yield return items;

            var next = page.Obj("pagination")?.Str("next_uri");
            if (string.IsNullOrEmpty(next))
                yield break;
            cursor = CursorOf(next) ?? (items.Length > 0 ? items[^1].Str("id") : null);
            // A cursor that comes back a second time would loop forever.
            if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
            {
                if (toTheEnd)
                    throw new ExchangeApiException(Exchange, null, null, "Coinbase's list did not move on, so it could not be read to its end.");
                yield break;
            }
        }
    }

    /// <summary>The starting_after value of a next_uri such as /v2/accounts?limit=25&amp;starting_after=5d5aed5f.</summary>
    internal static string? CursorOf(string nextUri)
    {
        var question = nextUri.IndexOf('?');
        if (question < 0)
            return null;
        foreach (var part in nextUri[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            const string name = "starting_after=";
            if (part.StartsWith(name, StringComparison.Ordinal) && part.Length > name.Length)
                return Uri.UnescapeDataString(part[name.Length..]);
        }
        return null;
    }

    public override bool SupportsTrading => true;

    // HasSeparateTradingWallet stays false. Advanced Trade sells from the balances of the Coinbase account
    // itself, the ones deposits are credited to: there is nothing to move before a sale.

    public override async Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAsset);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteAsset);
        var wantedBase = baseAsset.Trim().ToUpperInvariant();
        var wantedQuote = quoteAsset.Trim().ToUpperInvariant();
        JsonElement product;
        try
        {
            // Asked with the key and with the tradability flag: the answer then says whether this account
            // may trade the product, not only whether Coinbase has it.
            product = await SignedAsync(HttpMethod.Get,
                $"/api/v3/brokerage/products/{Uri.EscapeDataString($"{wantedBase}-{wantedQuote}")}",
                "get_tradability_status=true", null, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException ex) when (IsNotFound(ex) ||
                                              (ex.HttpStatus == HttpStatusCode.BadRequest && string.Equals(ex.Code, "INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase)))
        {
            // A product Coinbase does not know, or a name it does not take as a product.
            return null;
        }
        return ParseMarket(product, wantedBase, wantedQuote);
    }

    // Any of these switches means a market order would not trade, or not for this account. view_only is
    // the one that speaks for the account: asked with get_tradability_status, the reference fills it with
    // "the tradability status of the product" for spot. That it is set for a pair that is closed to
    // accounts of the European Economic Area (USDT) is not verified live; an order on such a pair is then
    // refused by Coinbase itself (GEOFENCING_RESTRICTION, INELIGIBLE_PAIR, UNTRADABLE_PRODUCT).
    private static readonly string[] NotTradingFlags =
        ["is_disabled", "trading_disabled", "cancel_only", "limit_only", "post_only", "auction_mode", "view_only"];

    /// <summary>One product of Advanced Trade. Null unless it is the spot market asked for and takes market orders.</summary>
    internal static SpotMarket? ParseMarket(JsonElement product, string baseAsset, string quoteAsset)
    {
        // The answer has to be the product that was asked for and to name the two assets. A product that
        // stands in for another book could pay out another asset than the one wanted.
        var id = product.Str("product_id");
        if (!string.Equals(id, $"{baseAsset}-{quoteAsset}", StringComparison.OrdinalIgnoreCase))
            return null;
        if (product.Str("base_currency_id") is { Length: > 0 } sold && !string.Equals(sold, baseAsset, StringComparison.OrdinalIgnoreCase))
            return null;
        if (product.Str("quote_currency_id") is { Length: > 0 } received && !string.Equals(received, quoteAsset, StringComparison.OrdinalIgnoreCase))
            return null;
        if (product.Str("product_type") is { Length: > 0 } type && !string.Equals(type, "SPOT", StringComparison.OrdinalIgnoreCase))
            return null;
        if (product.Str("status") is { Length: > 0 } status && !string.Equals(status, "online", StringComparison.OrdinalIgnoreCase))
            return null;
        if (NotTradingFlags.Any(flag => product.Bool(flag) == true))
            return null;
        return new SpotMarket
        {
            Symbol = id!,
            Base = baseAsset,
            Quote = quoteAsset,
            MinAmount = Positive(product.Number("base_min_size")),
            MinValue = Positive(product.Number("quote_min_size")),
            // "Maximum size that can be represented" of the base and of the quote currency.
            MaxAmount = Positive(product.Number("base_max_size")),
            MaxValue = Positive(product.Number("quote_max_size")),
            AmountStep = Positive(product.Number("base_increment"))
        };
    }

    /// <summary>
    /// What Advanced Trade can sell. <see cref="GetBalancesAsync"/> stays unsupported because this client
    /// does not withdraw, so the balances are read here from the trading side of the same account.
    /// </summary>
    public override async Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < MaxTradeAccountPages; page++)
        {
            var query = RequestSigner.BuildQuery([new("limit", TradeAccountPageSize.Inv()), new("cursor", cursor)]);
            var r = await SignedAsync(HttpMethod.Get, "/api/v3/brokerage/accounts", query, null, cancellationToken).ConfigureAwait(false);
            // An answer without the list says nothing about the balances. It is not an account that holds nothing.
            if (r.Obj("accounts") is not { ValueKind: JsonValueKind.Array })
                throw new ExchangeApiException(Exchange, null, null, "Coinbase's answer holds no list of accounts.");
            AddTradingBalances(r, assets, totals, seen);
            cursor = r.Str("cursor");
            // A cursor that comes back a second time would loop forever.
            if (r.Bool("has_next") != true || string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                break;
        }
        return totals.Where(t => t.Value > 0).Select(t => new AssetBalance(t.Key, t.Value)).ToArray();
    }

    /// <summary>Adds the available balances of one page of accounts, leaving out what a spot order cannot sell.</summary>
    internal static void AddTradingBalances(JsonElement page, IReadOnlyCollection<string>? assets, Dictionary<string, decimal> totals, HashSet<string> seen)
    {
        foreach (var account in page.Arr("accounts"))
        {
            var asset = account.Str("currency")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(asset) || !Wanted(assets, asset))
                continue;
            // An account that a later page repeats is counted once.
            if (account.Str("uuid") is { Length: > 0 } id && !seen.Add(id))
                continue;
            // National currencies are not sold here, a vault has to be opened first, and the futures and
            // international accounts are other products.
            if (account.Str("type") is "ACCOUNT_TYPE_FIAT" or "ACCOUNT_TYPE_VAULT" or "ACCOUNT_TYPE_PERP_FUTURES")
                continue;
            if (account.Str("platform") is "ACCOUNT_PLATFORM_CFM_CONSUMER" or "ACCOUNT_PLATFORM_INTX")
                continue;
            if (account.Bool("active") == false || account.Bool("ready") == false)
                continue;
            // The available balance already leaves out what open orders hold.
            if ((account.Obj("available_balance") ?? default).Number("value") is > 0 and var available)
                totals[asset] = totals.GetValueOrDefault(asset) + available;
        }
    }

    /// <summary>
    /// A market order that sells an exact amount of the base asset and cancels what it cannot fill at once.
    /// Coinbase's answer names the order and says nothing about what it sold; <see cref="GetOrderAsync"/>
    /// tells. The order is sent once.
    /// <para>
    /// The client id travels unchanged as Coinbase's client order id and is the text the order is found by
    /// again. Coinbase documents that a request that repeats an id places no second order and is answered
    /// with the order that carries the id. Nothing here counts on that: an answer about an order that is not
    /// this sale leaves the outcome open.
    /// </para>
    /// <para>
    /// Only an answer in which Coinbase turns the order down and says why is a refusal. An answer that says
    /// neither yes nor no, a yes that names no order, a no without a reason and an order of another product
    /// or side under the client id are "cannot tell": the client id finds the order. A request can be taken
    /// for as long as its token lives (<see cref="OrderRequestLifetime"/>), so a lookup that finds nothing
    /// before that time has passed since the order was sent is not final.
    /// </para>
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

        var symbol = request.Market.Symbol;
        var body = JsonSerializer.Serialize(new
        {
            client_order_id = request.ClientId,
            product_id = symbol,
            side = "SELL",
            order_configuration = new { market_market_ioc = new { base_size = request.Amount.Inv() } }
        });
        var r = await SignedAsync(HttpMethod.Post, "/api/v3/brokerage/orders", null, body, cancellationToken).ConfigureAwait(false);

        var accepted = r.Obj("success_response") ?? default;
        var error = r.Obj("error_response") ?? default;
        var orderId = NullIfEmpty(accepted.Str("order_id")) ?? NullIfEmpty(r.Str("order_id"));
        // Coinbase answers HTTP 200 for an order it did not take, and says so with "success".
        var success = r.Bool("success");
        if (success == false || (success is null && orderId is null && error.ValueKind == JsonValueKind.Object))
        {
            var code = FailureReason(r, error);
            // An error text may repeat what the request carried; no part of the key travels on.
            var message = Credentials.Redact(ExchangeWords.WithDetail(error.Str("message"), error.Str("error_details")) ?? "Coinbase did not accept the order.");
            // A no that names an order contradicts itself.
            if (orderId is not null)
                throw UnknownOutcome($"Coinbase answered that the order was not created and named order {orderId} all the same. Look the order up by its client id before selling again.", code);
            // The id is taken: an order carries it. It is the sale an earlier request placed, or it is
            // another order; nothing was placed now, and which of the two it is the order itself tells.
            if (code == DuplicateClientOrderId)
                return await FindPlacedAsync(request, cancellationToken).ConfigureAwait(false);
            // A no without a reason does not say what stood in the way, and a fault on Coinbase's side
            // would look the same. It is not passed on as proof that nothing was sold.
            if (code is null or NoReason)
                throw UnknownOutcome($"Coinbase did not create the order and gave no reason ({message}). Look the order up by its client id before selling again.", code);
            throw new ExchangeApiException(Exchange, HttpStatusCode.OK, code, message);
        }

        // Neither a yes nor a no: the answer does not say what became of the order.
        if (success is null && orderId is null)
            throw UnknownOutcome("Coinbase's answer says neither that the order was created nor that it was not. Look the order up by its client id before selling again.");
        if (orderId is null)
            throw UnknownOutcome("Coinbase accepted the order without naming it. Look the order up by its client id before selling again.");

        // Coinbase answers a repeated client id with the order that carries it. An answer about an order of
        // another side, another product or another client id is therefore not this sale, and it does not
        // prove either that nothing was sold: the caller looks the client id up and a person decides.
        if (accepted.Str("side") is { Length: > 0 } side && !string.Equals(side, "SELL", StringComparison.OrdinalIgnoreCase))
            throw UnknownOutcome($"Coinbase answered with order {orderId}, which is not a sell order. The client id belongs to that order; whether anything was sold now is not known.");
        if (accepted.Str("client_order_id") is { Length: > 0 } echoed && !string.Equals(echoed, request.ClientId, StringComparison.Ordinal))
            throw UnknownOutcome($"Coinbase answered with order {orderId}, which carries another client id than the one sent. Whether anything was sold now is not known.");
        if (accepted.Str("product_id") is { Length: > 0 } product && !string.Equals(product, symbol, StringComparison.OrdinalIgnoreCase))
        {
            bool sameBook;
            try
            {
                sameBook = await SharesBookAsync(symbol, product, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException)
            {
                // The order was taken. That its product could not be checked is no refusal.
                sameBook = false;
            }
            if (!sameBook)
                throw UnknownOutcome($"Coinbase answered with order {orderId} for {product}, not for {symbol}. The client id belongs to that order; whether anything was sold on {symbol} is not known.");
        }
        return new SpotOrderResult { OrderId = orderId, State = SpotOrderState.Pending };
    }

    /// <summary>
    /// The reason of a refused order: the first field that names one. The reference has it in
    /// <c>error_response.new_order_failure_reason</c>, older answers in <c>error</c> or at the top level.
    /// </summary>
    private static string? FailureReason(JsonElement root, JsonElement error)
    {
        string?[] candidates = [error.Str("new_order_failure_reason"), error.Str("error"), root.Str("failure_reason")];
        return candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && c != NoReason)
               ?? candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
    }

    /// <summary>
    /// The order that carries the client id of a sale Coinbase turned down as a duplicate. When the order
    /// cannot be found or read, or is not this sale, the outcome stays open: an order exists under the id,
    /// and nothing here says what it sold.
    /// </summary>
    private async Task<SpotOrderResult> FindPlacedAsync(SpotSellRequest request, CancellationToken cancellationToken)
    {
        SpotOrderResult? first;
        try
        {
            first = await GetOrderAsync(request.Market, null, request.ClientId, cancellationToken).ConfigureAwait(false);
        }
        catch (ExchangeApiException e)
        {
            throw UnknownOutcome($"Coinbase says that an order already carries this client id, and that order could not be read ({e.ExchangeMessage}). Look it up before selling again.", DuplicateClientOrderId);
        }
        return first ?? throw UnknownOutcome(
            "Coinbase says that an order already carries this client id, and its order list of the last day does not show one. Look it up before selling again.", DuplicateClientOrderId);
    }

    /// <summary>
    /// Whether an order filed under <paramref name="other"/> trades the book of the product
    /// <paramref name="symbol"/>. Coinbase keeps one book for some pairs of products (USD and USDC) and
    /// names the partner in <c>alias</c> ("Product id for the corresponding unified book") and
    /// <c>alias_to</c> ("Product ids that this product serves as an alias for"). Not verified live: under
    /// which of the two names an order is reported.
    /// </summary>
    private async Task<bool> SharesBookAsync(string symbol, string other, CancellationToken cancellationToken)
    {
        var product = await SignedAsync(HttpMethod.Get, $"/api/v3/brokerage/products/{Uri.EscapeDataString(symbol)}", null, null, cancellationToken).ConfigureAwait(false);
        return SharesBook(product, symbol, other);
    }

    internal static bool SharesBook(JsonElement product, string symbol, string other)
    {
        // The answer has to be about the product that was asked for.
        if (string.IsNullOrWhiteSpace(other) || !string.Equals(product.Str("product_id"), symbol, StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(product.Str("alias"), other, StringComparison.OrdinalIgnoreCase)
               || product.Arr("alias_to").Any(a => a.ValueKind == JsonValueKind.String && string.Equals(a.GetString(), other, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reads one order, by Coinbase's id or by the client id of the request.
    /// <para>
    /// By Coinbase's id the order is never reported as missing: Coinbase gave the id out when it took the
    /// order, so an id it does not show (not yet, or not any more) is a pending order with the raw status
    /// <see cref="NotListed"/> and the caller keeps asking. What Coinbase answers for an order it does not
    /// have is not documented (not verified live).
    /// </para>
    /// <para>
    /// By the client id the order list is read, because Coinbase has no lookup by that id. The list is asked
    /// for the orders created since <see cref="ExchangeLookup.ClientIdWindow"/> ago (<c>start_date</c>) and
    /// read page by page. Null only when Coinbase said that the list ended (<c>has_next</c> false) and no
    /// order in it carries the id. Everything else is "cannot tell": an answer without a list or without
    /// <c>has_next</c>, a list that does not move on or has more than <see cref="MaxOrderPages"/> pages, a
    /// second factor asked for (EU accounts), orders that do not show their client id, two orders under the
    /// id, an order under the id that is of another product or a purchase. A null is not final before
    /// <see cref="OrderRequestLifetime"/> has passed since the order was sent. Not verified live: how soon
    /// an accepted order shows in the list, and that orders placed over the API are among those the list
    /// returns by default (the reference gives the default of <c>order_placement_source</c> as
    /// RETAIL_ADVANCED).
    /// </para>
    /// </summary>
    public override async Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            var id = orderId.Trim();
            JsonElement r;
            try
            {
                r = await SignedAsync(HttpMethod.Get,
                    $"/api/v3/brokerage/orders/historical/{Uri.EscapeDataString(id)}", null, null, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (IsNotFound(ex) && !ex.OutcomeUnknown)
            {
                // "Not known" lets the caller sell again, and that cannot be said of an id Coinbase gave out.
                return new SpotOrderResult { OrderId = id, State = SpotOrderState.Pending, RawStatus = NotListed };
            }
            if (r.Obj("order") is not { ValueKind: JsonValueKind.Object } order)
                throw UnknownOutcome("Coinbase's answer holds no order.");
            if (order.Str("order_id") is { Length: > 0 } listedId && !string.Equals(listedId, id, StringComparison.OrdinalIgnoreCase))
                throw UnknownOutcome($"Coinbase answered a lookup of order {id} with another order.");
            if (!string.IsNullOrWhiteSpace(clientId) && order.Str("client_order_id") is { Length: > 0 } itsClientId
                && !string.Equals(itsClientId, clientId, StringComparison.Ordinal))
                throw UnknownOutcome($"Coinbase order {id} does not carry the client id it was asked about.");
            return await ReadOrderAsync(order, market, cancellationToken).ConfigureAwait(false);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        // The list is read without a filter by product. Such a filter would miss an order that Coinbase
        // files under another product name, and the list has none for the client order id.
        var since = (Time.GetUtcNow() - ExchangeLookup.ClientIdWindow - LookupMargin).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < MaxOrderPages; page++)
        {
            var query = RequestSigner.BuildQuery([new("limit", OrderPageSize.Inv()), new("start_date", since), new("cursor", cursor)]);
            var r = await SignedAsync(HttpMethod.Get, "/api/v3/brokerage/orders/historical/batch", query, null, cancellationToken).ConfigureAwait(false);
            // Accounts in the EU can be asked for a second factor before their history is shown.
            if (r.Bool("proof_token_required") == true)
                throw UnknownOutcome("Coinbase asks for a second factor before it lists orders, so the order cannot be looked up by its client id.");
            if (r.Obj("orders") is not { ValueKind: JsonValueKind.Array } list)
                throw UnknownOutcome("Coinbase's answer holds no list of orders.");
            var orders = list.EnumerateArray().ToArray();
            // Only an order that carries the id that was asked for is used.
            var found = orders.Where(o => string.Equals(o.Str("client_order_id"), clientId, StringComparison.Ordinal)).ToArray();
            if (found.Length > 0)
            {
                // One order listed twice is told by its id. Two orders under one client id are two orders,
                // and which of them was asked about cannot be told.
                if (found.Select(o => o.Str("order_id") ?? "").Distinct(StringComparer.Ordinal).Count() > 1)
                    throw UnknownOutcome("More than one Coinbase order carries this client id.");
                return await ReadOrderAsync(found[0], market, cancellationToken).ConfigureAwait(false);
            }
            // An entry that does not show its client id may be the order that is looked for.
            if (orders.Any(o => o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("client_order_id", out _)))
                throw UnknownOutcome("Coinbase listed orders without their client ids, so it cannot be told whether the order is among them.");
            // "Not known" lets the caller sell again, so it is only said here: Coinbase stated that the
            // list of the lookup window ended, and no order in it carries the id.
            var more = r.Bool("has_next");
            if (more == false)
                return null;
            if (more is null)
                throw UnknownOutcome("Coinbase did not say whether its order list goes on, so it cannot be told whether the order exists.");
            cursor = r.Str("cursor");
            // Without a new cursor the rest of the list cannot be asked for.
            if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                throw UnknownOutcome("Coinbase's order list did not move on, so it could not be read to its end.");
        }
        throw UnknownOutcome($"Coinbase lists more than {MaxOrderPages} pages of orders for the last day, more than a lookup reads.");
    }

    /// <summary>
    /// Reads an order a lookup found as the sale on <paramref name="market"/>. An order that Coinbase files
    /// under another product name is only read when that product shares the market's book.
    /// </summary>
    private async Task<SpotOrderResult> ReadOrderAsync(JsonElement order, SpotMarket market, CancellationToken cancellationToken)
    {
        var sameBook = false;
        if (order.Str("product_id") is { Length: > 0 } product && !string.Equals(product, market.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                sameBook = await SharesBookAsync(market.Symbol, product, cancellationToken).ConfigureAwait(false);
            }
            catch (ExchangeApiException ex) when (IsNotFound(ex) && !ex.OutcomeUnknown)
            {
                // Coinbase does not know the market's product, so it cannot vouch for the other one.
            }
        }
        return ParseOrder(order, market, sameBook);
    }

    /// <summary>
    /// One order of Advanced Trade. Status: PENDING, OPEN, FILLED, CANCELLED, EXPIRED, FAILED, QUEUED,
    /// CANCEL_QUEUED, EDIT_QUEUED, UNKNOWN_ORDER_STATUS. An order that ended counts as a sale only with a
    /// filled amount and what it brought in, and as failed only when Coinbase reports a filled amount of zero.
    /// An order that cannot be read as this sale (no id, another product, a purchase) is "cannot tell": it
    /// exists, so it must not pass for missing or refused.
    /// </summary>
    /// <param name="sameBook">True when the order's product is known to share the book of the market.</param>
    internal static SpotOrderResult ParseOrder(JsonElement order, SpotMarket market, bool sameBook = false)
    {
        var orderId = NullIfEmpty(order.Str("order_id")) ?? throw CannotRead("Coinbase's answer does not name the order.");
        // The figures are read as a sale on this market. An order of another product or a purchase would
        // be booked in the wrong assets.
        if (!sameBook && order.Str("product_id") is { Length: > 0 } product && !string.Equals(product, market.Symbol, StringComparison.OrdinalIgnoreCase))
            throw CannotRead($"Coinbase order {orderId} is for {product}, not for {market.Symbol}.");
        if (order.Str("side") is { Length: > 0 } side && !string.Equals(side, "SELL", StringComparison.OrdinalIgnoreCase))
            throw CannotRead($"Coinbase order {orderId} is not a sell order.");

        var status = (order.Str("status") ?? "").Trim().ToUpperInvariant();
        var sold = order.Number("filled_size");
        var value = order.Number("filled_value");
        SpotOrderState state;
        if (status is not ("FILLED" or "CANCELLED" or "EXPIRED" or "FAILED"))
            state = SpotOrderState.Pending;
        else if (sold is > 0 && value is > 0)
            state = SpotOrderState.Done;
        // A filled order with nothing filled contradicts itself and is left open rather than called a failure.
        else if (status != "FILLED" && sold is 0m && value is null or 0m && order.Number("number_of_fills") is null or 0m)
            state = SpotOrderState.Failed;
        else
            state = SpotOrderState.Pending;

        var fee = order.Number("total_fees");
        var reason = NullIfEmpty(order.Str("reject_reason"));
        return new SpotOrderResult
        {
            OrderId = orderId,
            State = state,
            Sold = sold ?? 0m,
            Received = value ?? 0m,
            Fee = fee,
            // Coinbase names no fee asset. It computes what a sale brought in as the filled value less the
            // fees, which only works when the fees are in the quote asset.
            FeeAsset = fee is null ? null : market.Quote,
            RawStatus = reason is null or "REJECT_REASON_UNSPECIFIED" ? status : $"{status}/{reason}"
        };
    }

    /// <summary>An order that is listed and cannot be read as the sale that was asked about.</summary>
    private static ExchangeApiException CannotRead(string message) =>
        new(ExchangeKind.Coinbase, null, null, message, outcomeUnknown: true);

    private static bool IsNotFound(ExchangeApiException ex) =>
        ex.HttpStatus == HttpStatusCode.NotFound || string.Equals(ex.Code, "NOT_FOUND", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sends a request with a token made for exactly this method, host and path. The query string is not
    /// part of what the token names.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, string? query, string? jsonBody, CancellationToken cancellationToken)
    {
        var uri = MakeUri(string.IsNullOrEmpty(query) ? path : path + "?" + query);
        using var request = new HttpRequestMessage(method, uri);
        if (jsonBody is not null)
            request.Content = JsonBody(jsonBody);
        var token = CoinbaseSigner.BuildJwt(Credentials.ApiKey, Credentials.ApiSecret, method.Method, uri.Host, uri.AbsolutePath, Time.GetUtcNow());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("CB-VERSION", ApiVersion);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Advanced Trade reports errors with the names of the gRPC status codes. Those that stand for a fault,
    /// a timeout or a broken-off call on Coinbase's side do not say that the request was turned down, so
    /// they are not read as refusals whatever HTTP status carries them (a gateway sends ABORTED as 409 and
    /// CANCELLED as 499). Not verified live: which of them the order call can answer with.
    /// </summary>
    protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        base.IsOutcomeUnknown(status, code)
        || code?.ToUpperInvariant() is "INTERNAL" or "UNKNOWN" or "UNAVAILABLE" or "DEADLINE_EXCEEDED" or "ABORTED" or "CANCELLED" or "DATA_LOSS";

    protected override (string? Code, string Message) ReadError(JsonElement root)
    {
        // The App API: {"errors":[{"id":"not_found","message":"Not found"}]}.
        // Every entry is passed on; the first one's id is the code.
        var errors = root.Arr("errors").Where(e => e.ValueKind == JsonValueKind.Object).ToArray();
        if (errors.Length > 0)
            return (errors[0].Str("id"), ExchangeWords.List(errors.Select(e => NullIfEmpty(e.Str("message")) ?? e.Str("id"))) ?? ExchangeWords.NoMessage);
        // The Advanced Trade calls: {"error":"PERMISSION_DENIED","message":"...","error_details":"..."}.
        // The public list: {"message":"..."}.
        return (root.Str("error") ?? root.Str("code"),
            ExchangeWords.WithDetail(root.Str("message"), root.Str("error_details")) ?? ExchangeWords.NoMessage);
    }
}
