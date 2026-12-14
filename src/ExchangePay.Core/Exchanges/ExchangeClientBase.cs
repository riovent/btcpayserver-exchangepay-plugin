using System.Net;
using System.Text;
using System.Text.Json;

namespace ExchangePay.Core.Exchanges;

/// <summary>HTTP plumbing shared by the exchange clients.</summary>
public abstract class ExchangeClientBase : IExchangeClient
{
    protected ExchangeClientBase(ExchangeDescriptor descriptor, HttpClient http, ExchangeConnectionOptions options, TimeProvider? time)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Credentials.ApiKey) || string.IsNullOrWhiteSpace(options.Credentials.ApiSecret))
            throw new ArgumentException("API key and secret are required.", nameof(options));
        if (descriptor.RequiresPassphrase && string.IsNullOrWhiteSpace(options.Credentials.Passphrase))
            throw new ArgumentException($"{descriptor.DisplayName} needs the API key passphrase.", nameof(options));
        Descriptor = descriptor;
        Http = http;
        Options = options;
        Time = time ?? TimeProvider.System;
        BaseUri = descriptor.ResolveRestBase(options);
    }

    protected ExchangeDescriptor Descriptor { get; }
    protected HttpClient Http { get; }
    protected ExchangeConnectionOptions Options { get; }
    protected ExchangeCredentials Credentials => Options.Credentials;
    protected TimeProvider Time { get; }
    protected Uri BaseUri { get; }
    protected ChainMap Chains => Descriptor.Chains;

    public ExchangeKind Exchange => Descriptor.Kind;
    public virtual bool SupportsWithdrawal => false;

    public abstract Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default);
    public abstract Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default);
    public abstract Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default);
    public abstract Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default);

    public virtual Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Withdrawals are not implemented for {Descriptor.DisplayName}.");

    public virtual Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Withdrawals are not implemented for {Descriptor.DisplayName}.");

    public virtual Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Looking up a withdrawal is not implemented for {Descriptor.DisplayName}.");

    public virtual bool SupportsTrading => false;
    public virtual bool HasSeparateTradingWallet => false;

    public virtual Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Trading is not implemented for {Descriptor.DisplayName}.");

    public virtual Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default) =>
        HasSeparateTradingWallet
            ? throw new NotSupportedException($"Trading is not implemented for {Descriptor.DisplayName}.")
            : GetBalancesAsync(assets, cancellationToken);

    public virtual Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{Descriptor.DisplayName} keeps one wallet, there is nothing to transfer.");

    public virtual Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{Descriptor.DisplayName} keeps one wallet, there is nothing to transfer.");

    public virtual Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Trading is not implemented for {Descriptor.DisplayName}.");

    public virtual Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Trading is not implemented for {Descriptor.DisplayName}.");

    /// <summary>Cuts an amount down to a market's step or decimals. Never rounds up: more than the balance can't be sold.</summary>
    protected static decimal CutToStep(decimal amount, SpotMarket market) => market.CutToStep(amount);

    protected long NowMs() => Time.GetUtcNow().ToUnixTimeMilliseconds();

    protected Uri MakeUri(string pathAndQuery) => new(BaseUri, pathAndQuery);

    protected static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    /// <summary>
    /// Sends the request and returns the parsed JSON. Non-success HTTP codes are turned into
    /// <see cref="ExchangeApiException"/> using <see cref="ReadError"/>.
    /// </summary>
    protected async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement root = default;
        var parsed = false;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                root = doc.RootElement.Clone();
                parsed = true;
            }
            catch (JsonException)
            {
            }
        }

        if (!response.IsSuccessStatusCode || !parsed)
        {
            var (code, message) = parsed ? ReadError(root) : (null, Truncate(text));
            // A success code with an empty or unreadable body says nothing about what the exchange did.
            var unknown = response.IsSuccessStatusCode || IsOutcomeUnknown(response.StatusCode, code);
            // An error text may repeat what the request carried. No part of the key travels on in an exception.
            throw new ExchangeApiException(Exchange, response.StatusCode, code,
                string.IsNullOrWhiteSpace(message) ? response.ReasonPhrase ?? "Request failed" : Credentials.Redact(message), unknown);
        }

        // Some exchanges answer HTTP 200 with an error code in the body.
        var bodyError = ReadBodyError(root);
        if (bodyError is { } err)
        {
            var status = err.Status ?? response.StatusCode;
            throw new ExchangeApiException(Exchange, status, err.Code, Credentials.Redact(err.Message), IsOutcomeUnknown(status, err.Code));
        }
        return root;
    }

    /// <summary>Reads the error code and message from an error answer.</summary>
    protected abstract (string? Code, string Message) ReadError(JsonElement root);

    /// <summary>
    /// Whether an error answer leaves open if the request took effect, see <see cref="ExchangeApiException.OutcomeUnknown"/>.
    /// Server errors and request timeouts do. Adapters add the exchange's own "timed out, status unknown" codes.
    /// </summary>
    protected virtual bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
        (int)status >= 500 || status == HttpStatusCode.RequestTimeout;

    /// <summary>An error for an answer that was read but does not tell what the exchange did, or for a lookup that can't tell.</summary>
    protected ExchangeApiException UnknownOutcome(string message, string? code = null) =>
        new(Exchange, null, code, message, outcomeUnknown: true);

    /// <summary>Returns an error when a successful HTTP answer still carries an error code.</summary>
    protected virtual (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root) => null;

    /// <summary>Keeps the assets the caller asked for. A null filter keeps everything.</summary>
    protected static bool Wanted(IReadOnlyCollection<string>? assets, string asset) =>
        assets is null || assets.Contains(asset, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps one entry per (asset, network). When an exchange has two codes for one network the first one
    /// that accepts deposits wins, otherwise the first listed.
    /// </summary>
    protected static IReadOnlyList<AssetNetwork> KeepFirstPerNetwork(IEnumerable<AssetNetwork> networks) =>
        networks
            .GroupBy(n => (n.Asset, n.NetworkId))
            .Select(g => g.FirstOrDefault(n => n.DepositEnabled) ?? g.First())
            .ToArray();

    protected static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}
