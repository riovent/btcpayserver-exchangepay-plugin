using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Exchanges.Bitstamp;

/// <summary>
/// Bitstamp API v2 with header authentication. Bitstamp's own reference could not be read when this was
/// written: the calls follow what client libraries send, and the parsers accept more than one shape where
/// those sources leave room. Withdrawals are left out for the same reason.
/// </summary>
public sealed class BitstampClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null)
    : ExchangeClientBase(BitstampExchange.Descriptor, http, options, time)
{
    // The default page size of Bitstamp's transaction lists, so it cannot be above the largest allowed one.
    internal const int PageSize = 100;
    internal const string FormContentType = "application/x-www-form-urlencoded";
    private const string DepositsPath = "crypto-transactions/deposits/";

    public override async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        // No call reports what a key may do. Reading the deposit list is what receiving needs, so it
        // doubles as the key check.
        await SignedAsync(HttpMethod.Get, DepositsPath, [new("limit", "1")], cancellationToken).ConfigureAwait(false);
        string? userId = null;
        try
        {
            // The only call that names the user: the token for the private WebSocket comes with the user id.
            var token = await SignedAsync(HttpMethod.Post, "websockets_token/", [], cancellationToken).ConfigureAwait(false);
            userId = NullIfEmpty(token.Str("user_id"));
        }
        catch (ExchangeApiException)
        {
            // The key still reads deposits; the account is then told apart by its key.
        }
        return new AccountInfo
        {
            AccountId = userId,
            Permissions = new KeyPermissionReport { CanRead = true }
        };
    }

    public override async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint("currencies/"));
        var currencies = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var fees = new Dictionary<string, decimal>();
        try
        {
            // The currency list is public but has no fees; those need the key.
            fees = ParseWithdrawalFees(await SignedAsync(HttpMethod.Post, "fees/withdrawal/", [], cancellationToken).ConfigureAwait(false));
        }
        catch (ExchangeApiException)
        {
            // A key that may not read fees still gets the networks, without fees.
        }
        return ParseAssetNetworks(currencies, fees, Chains);
    }

    internal static IReadOnlyList<AssetNetwork> ParseAssetNetworks(JsonElement currencies, IReadOnlyDictionary<string, decimal> fees, ChainMap chains)
    {
        var result = new List<AssetNetwork>();
        foreach (var currency in currencies.Items())
        {
            var asset = currency.Str("currency")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(asset) || string.Equals(currency.Str("type"), "fiat", StringComparison.OrdinalIgnoreCase))
                continue;
            var depositOpen = Enabled(currency, "deposit") ?? true;
            var withdrawOpen = Enabled(currency, "withdrawal") ?? true;
            var networks = currency.Arr("networks").ToArray();
            var assetName = DisplayText(currency.Str("name"));
            foreach (var n in networks)
            {
                var chain = n.Str("network");
                if (string.IsNullOrWhiteSpace(chain))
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
                    AssetName = assetName,
                    DepositEnabled = depositOpen && (Enabled(n, "deposit") ?? true),
                    WithdrawEnabled = withdrawOpen && (Enabled(n, "withdrawal") ?? true),
                    WithdrawFee = FeeOf(fees, asset, chain, networks.Length),
                    WithdrawMin = n.Dec("withdrawal_minimum_amount"),
                    WithdrawPrecision = (int?)n.Dec("withdrawal_decimals")
                });
            }
        }
        return KeepFirstPerNetwork(result);
    }

    /// <summary>
    /// Reads a deposit or withdrawal switch. Bitstamp sends a word ("Enabled"); a plain true or false is
    /// accepted as well. Null when the field is missing, so the caller decides what that means.
    /// </summary>
    internal static bool? Enabled(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p))
            return null;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            // Any other word (disabled, paused, maintenance...) means the switch is not on.
            JsonValueKind.String => p.GetString() is { } s &&
                                    (s.Equals("enabled", StringComparison.OrdinalIgnoreCase) || s.Equals("true", StringComparison.OrdinalIgnoreCase)),
            _ => null
        };
    }

    /// <summary>Withdrawal fees by asset and network, from a list of {currency, fee, network}.</summary>
    internal static Dictionary<string, decimal> ParseWithdrawalFees(JsonElement root)
    {
        var fees = new Dictionary<string, decimal>();
        foreach (var item in root.Items())
        {
            if (item.Str("currency") is { Length: > 0 } currency && item.Dec("fee") is { } fee)
                fees[FeeKey(currency, item.Str("network"))] = fee;
        }
        return fees;
    }

    private static string FeeKey(string asset, string? network) =>
        asset.Trim().ToUpperInvariant() + "|" + (network ?? "").Trim().ToLowerInvariant();

    private static decimal? FeeOf(IReadOnlyDictionary<string, decimal> fees, string asset, string chain, int networkCount)
    {
        if (fees.TryGetValue(FeeKey(asset, chain), out var fee))
            return fee;
        // A fee without a network can only belong to an asset that has a single network.
        return networkCount == 1 && fees.TryGetValue(FeeKey(asset, null), out fee) ? fee : null;
    }

    /// <summary>
    /// Asks for the address of the asset on the network. Bitstamp hands out the account's address for the
    /// pair and makes it on the first call, so there is no separate "create".
    /// </summary>
    public override async Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var code = asset.Trim().ToLowerInvariant();
        // The code becomes part of the path.
        if (!code.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException($"'{asset}' is not an asset code.", nameof(asset));
        var r = await SignedAsync(HttpMethod.Post, $"{code}_address/", [new("network", chain)], cancellationToken).ConfigureAwait(false);
        var address = r.Str("address");
        if (string.IsNullOrWhiteSpace(address))
            throw new ExchangeApiException(Exchange, null, null, $"Bitstamp returned no deposit address for {asset} on {chain}.");
        // An address on another network than the one asked for must never be shown to a payer.
        if (NullIfEmpty(r.Str("network")) is { } answered && !answered.Equals(chain, StringComparison.OrdinalIgnoreCase))
            throw new ExchangeApiException(Exchange, null, null, $"Bitstamp returned an address on {answered} for {asset} on {chain}.");
        return new DepositAddress
        {
            Asset = code.ToUpperInvariant(),
            Chain = chain,
            NetworkId = Chains.Resolve(asset, chain),
            Address = address.Trim(),
            Memo = NullIfEmpty(r.Str("destination_tag")) ?? NullIfEmpty(r.Str("memo_id"))
        };
    }

    public override async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // One list for every asset. Only the lower bound is sent, in seconds: should the API read the
        // number as milliseconds it returns more than asked, never less, and the window is applied here
        // anyway. An upper bound read in the wrong unit would hide every deposit.
        var since = query.From.ToUnixTimeSeconds().Inv();
        var result = new Dictionary<string, DepositRecord>();
        var pages = Pages(PageSize);
        for (var offset = 0; ; offset += PageSize)
        {
            pages.Next();
            var page = await SignedAsync(HttpMethod.Get, DepositsPath,
            [
                new("limit", PageSize.Inv()),
                new("offset", offset.Inv()),
                new("since", since)
            ], cancellationToken).ConfigureAwait(false);
            var count = 0;
            foreach (var item in Records(page))
            {
                count++;
                var record = ParseDeposit(item, Chains, out var hasTime);
                if (hasTime && (record.Timestamp < query.From || record.Timestamp > query.To))
                    continue;
                result[record.DepositId] = record;
            }
            if (count < PageSize)
                break;
        }
        return result.Values.ToArray();
    }

    /// <summary>The records of a deposit list: the list itself, or the list inside an envelope.</summary>
    private IEnumerable<JsonElement> Records(JsonElement page)
    {
        if (page.ValueKind == JsonValueKind.Array)
            return page.EnumerateArray();
        foreach (var name in new[] { "deposits", "data", "results" })
        {
            if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array)
                return list.EnumerateArray();
        }
        // Better a visible error than deposits that silently never show up.
        throw new ExchangeApiException(Exchange, null, null, "Bitstamp's deposit list has an unexpected shape.");
    }

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains) => ParseDeposit(item, chains, out _);

    internal static DepositRecord ParseDeposit(JsonElement item, ChainMap chains, out bool hasTime)
    {
        var asset = (item.Str("currency") ?? "").Trim().ToUpperInvariant();
        var chain = NullIfEmpty(item.Str("network"));
        var status = item.Str("status") ?? "";
        var reason = NullIfEmpty(item.Str("pending_reason"));
        var state = MapStatus(status);
        // A pending reason means Bitstamp waits for the account owner (address check, sender details).
        if (reason is not null && state == DepositState.Pending)
            state = DepositState.Held;
        var txId = NullIfEmpty(item.Str("txid"));
        // The older combined list spells the field destinationAddress.
        var address = NullIfEmpty(item.Str("destination_address")) ?? NullIfEmpty(item.Str("destinationAddress"));
        var amount = item.Dec("amount") ?? 0m;
        var time = ParseTime(item.Str("datetime"));
        hasTime = time is not null;
        return new DepositRecord
        {
            // Should a record ever come without an id, one is built from what never changes about a deposit.
            DepositId = NullIfEmpty(item.Str("id"))
                        ?? string.Join(':', "tx", txId, address, amount.Inv(), time?.ToUnixTimeSeconds().Inv()),
            Asset = asset,
            Chain = chain,
            NetworkId = chains.ResolveOrNull(asset, chain),
            Amount = amount,
            State = state,
            RawStatus = reason is null ? status : $"{status} ({reason})",
            TxId = txId,
            Address = address,
            From = NullIfEmpty(item.Str("originator_address")),
            Timestamp = time ?? DateTimeOffset.UnixEpoch
        };
    }

    // PENDING and IN_PROCESSING: seen, not credited yet. FINALIZED: credited for good.
    // REVERTED and REJECTED: the amount does not stay on the account.
    internal static DepositState MapStatus(string status) => status.Trim().ToUpperInvariant() switch
    {
        "FINALIZED" => DepositState.Settled,
        "REVERTED" or "REJECTED" => DepositState.Failed,
        _ => DepositState.Pending
    };

    /// <summary>
    /// Reads a time that is either a Unix number (seconds, or finer by the number of digits) or a written
    /// date and time in UTC. Null when the field is missing; an unreadable value is an error.
    /// </summary>
    internal static DateTimeOffset? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
        {
            var ms = number switch
            {
                < 100_000_000_000m => number * 1000m,                // seconds
                < 100_000_000_000_000m => number,                    // milliseconds
                < 100_000_000_000_000_000m => number / 1000m,        // microseconds
                _ => number / 1_000_000m                             // nanoseconds
            };
            return DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var written))
            return written;
        throw new FormatException("Field 'datetime' is not a time.");
    }

    /// <summary>
    /// Sends a private request. GET parameters go in the query string, POST parameters in a form body;
    /// both are part of the signed text exactly as sent.
    /// </summary>
    internal async Task<JsonElement> SignedAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>> parameters, CancellationToken cancellationToken)
    {
        RequireKeyThatCanBeSent();
        var encoded = RequestSigner.BuildQuery(parameters);
        var inQuery = method == HttpMethod.Get;
        var uri = Endpoint(inQuery && encoded.Length > 0 ? $"{path}?{encoded}" : path);
        var body = inQuery ? "" : encoded;
        // Without a body there must be no Content-Type, neither in the request nor in the signed text.
        var contentType = body.Length > 0 ? FormContentType : "";
        var nonce = Guid.NewGuid().ToString();
        var timestamp = NowMs();
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("X-Auth", BitstampSigner.AuthHeader(Credentials.ApiKey));
        request.Headers.TryAddWithoutValidation("X-Auth-Signature", BitstampSigner.Sign(Credentials.ApiSecret, Credentials.ApiKey,
            method.Method, uri.Authority, uri.AbsolutePath, uri.Query, contentType, nonce, timestamp, body));
        request.Headers.TryAddWithoutValidation("X-Auth-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-Auth-Timestamp", timestamp.Inv());
        request.Headers.TryAddWithoutValidation("X-Auth-Version", BitstampSigner.Version);
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            // Set by hand: the header must be exactly the signed text, without a charset.
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(FormContentType);
        }
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The address of a call. Paths are relative to the API root and end with a slash.</summary>
    private Uri Endpoint(string pathAndQuery) => new(BaseUri.AbsoluteUri.TrimEnd('/') + "/" + pathAndQuery);

    protected override (string? Code, string Message) ReadError(JsonElement root) =>
        (root.Str("code"), ErrorText(root) ?? ExchangeWords.NoMessage);

    // Some calls answer HTTP 200 with {"status":"error",...} or {"error":...}.
    protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var failed = string.Equals(root.Str("status"), "error", StringComparison.OrdinalIgnoreCase) || root.TryGetProperty("error", out _);
        return failed ? (root.Str("code"), ErrorText(root) ?? ExchangeWords.NoMessage, null) : null;
    }

    /// <summary>The reason of an error answer. Bitstamp sends it as text, as a list or as lists per field.</summary>
    internal static string? ErrorText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var name in new[] { "reason", "error", "message", "errors", "detail" })
        {
            if (root.TryGetProperty(name, out var p) && Flatten(p) is { Length: > 0 } text)
                return text.Length > 300 ? text[..300] : text;
        }
        return null;
    }

    private static string Flatten(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Number => e.GetRawText(),
        JsonValueKind.Array => string.Join("; ", e.EnumerateArray().Select(Flatten).Where(s => s.Length > 0)),
        // Reasons per field keep the field's name; "__all__" is Bitstamp's name for "the request as a whole".
        JsonValueKind.Object => string.Join("; ", e.EnumerateObject()
            .Select(p => (p.Name, Text: Flatten(p.Value)))
            .Where(p => p.Text.Length > 0)
            .Select(p => p.Name == "__all__" ? p.Text : $"{p.Name}: {p.Text}")),
        _ => ""
    };
}
