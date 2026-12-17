using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using ExchangePay.Core.Internal;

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
    /// The most rows one read of a list takes from an exchange, whatever the size of its pages. A list
    /// that does not end, because the exchange keeps answering full pages or cursors that lead on, ends
    /// here with an error: it would otherwise hold a worker for as long as the exchange answers and fill
    /// the memory with what it returned. No account's history comes near it within the time one read covers.
    /// </summary>
    public const int MaxRowsPerList = 100_000;

    /// <summary>How many pages of a size one read of a list may ask for, see <see cref="MaxRowsPerList"/>.</summary>
    public static int MaxPagesOf(int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return (MaxRowsPerList + pageSize - 1) / pageSize;
    }

    /// <summary>
    /// Counts the pages of one read of a list. <see cref="ListPages.Next"/> is called before every page is
    /// asked for and throws once the list has had <see cref="MaxPagesOf"/> pages without ending.
    /// </summary>
    protected ListPages Pages(int pageSize) => new(this, MaxPagesOf(pageSize));

    /// <summary>The pages one read of a list has asked for, see <see cref="Pages"/>.</summary>
    protected sealed class ListPages
    {
        private readonly ExchangeClientBase _client;
        private readonly int _most;
        private int _asked;

        internal ListPages(ExchangeClientBase client, int most)
        {
            _client = client;
            _most = most;
        }

        /// <summary>
        /// Before a page is asked for. A list that did not end tells nothing about what it did not show,
        /// so the error leaves the outcome open: a lookup that meets it has not found out.
        /// </summary>
        public void Next()
        {
            if (_asked == _most)
                throw _client.UnknownOutcome($"The list did not end within {_most} pages, so it could not be read to its end.");
            _asked++;
        }
    }

    /// <summary>What an answer that is larger than the HTTP client takes is reported with.</summary>
    public virtual Task<GiftCardCheck> CheckGiftCardAsync(string number, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Reading a gift card by its number is not implemented for {Descriptor.DisplayName}.");

    public virtual Task<GiftCardRedemption> RedeemGiftCardAsync(GiftCardRedemptionRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Redeeming gift cards is not implemented for {Descriptor.DisplayName}.");

    public virtual Task<GiftCardRedemption?> GetGiftCardRedemptionAsync(string code, DateTimeOffset since, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Looking up a redeemed gift card is not implemented for {Descriptor.DisplayName}.");

    /// <summary>What every exchange says the same way: a key that was turned away. Adapters add their own codes and words.</summary>
    public virtual GiftCardRefusal ReadGiftCardRefusal(ExchangeApiException refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return refusal.IsAuthenticationError ? GiftCardRefusal.KeyCannot : GiftCardRefusal.Other;
    }

    /// <summary>
    /// Runs a request that carries a gift card's code and keeps the code out of whatever the exchange
    /// answers with: an error text can repeat what the request carried, and whoever reads a code can redeem it.
    /// </summary>
    protected async Task<T> WithoutRepeatingAsync<T>(Func<Task<T>> send, params string?[] secrets)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw ex.WithMessage(Credentials.Redact(ex.ExchangeMessage, secrets));
        }
    }

    internal const string AnswerTooLarge = "The answer is larger than this server takes from an exchange, so it was not read.";

    /// <summary>
    /// Sends the request and returns the parsed JSON. Non-success HTTP codes are turned into
    /// <see cref="ExchangeApiException"/> using <see cref="ReadError"/>.
    /// </summary>
    protected async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage answer;
        try
        {
            answer = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            // The request went out and an answer came, only it was not taken: what the exchange did is open.
            throw UnknownOutcome(AnswerTooLarge);
        }
        using var response = answer;
        var body = await ReadBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        var root = body.Json;
        var parsed = body.Text is null;

        if (!response.IsSuccessStatusCode || !parsed)
        {
            // An answer that is not JSON is passed on as its words: a page of a gateway without its markup.
            var (code, message) = parsed ? ReadError(root) : (null, ExchangeWords.Readable(body.Text));
            // A success code with an empty or unreadable body says nothing about what the exchange did.
            var unknown = response.IsSuccessStatusCode || IsOutcomeUnknown(response.StatusCode, code);
            // An error text may repeat what the request carried. No part of the key travels on in an exception.
            throw new ExchangeApiException(Exchange, response.StatusCode, code,
                string.IsNullOrWhiteSpace(message) ? NullIfEmpty(response.ReasonPhrase) ?? ExchangeWords.NoMessage : Credentials.Redact(message), unknown);
        }

        // Some exchanges answer HTTP 200 with an error code in the body.
        var bodyError = ReadBodyError(root);
        if (bodyError is { } err)
        {
            var status = err.Status ?? response.StatusCode;
            throw new ExchangeApiException(Exchange, status, err.Code,
                string.IsNullOrWhiteSpace(err.Message) ? ExchangeWords.NoMessage : Credentials.Redact(err.Message), IsOutcomeUnknown(status, err.Code),
                answeredWith: response.StatusCode);
        }
        return root;
    }

    /// <summary>What an answer holds: its JSON, or its text where it is no JSON.</summary>
    private readonly record struct AnswerBody(JsonElement Json, string? Text);

    /// <summary>
    /// Reads what an answer holds. JSON is written in UTF-8, and an answer in UTF-8 is read from its bytes:
    /// as text first it would take twice its bytes more, in one block for every answer, and be turned back
    /// into bytes to be read. Only an answer that is written in another way, holds a byte that is no text
    /// or is no JSON is turned into text, the one as the answer names it, the others for their words.
    /// </summary>
    private static async Task<AnswerBody> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var named = NamedEncoding(content, out var known);
        var noJson = false;
        string? asUtf8 = null;
        if (!known || named is null or { CodePage: Utf8CodePage })
        {
            // The answer is whole in memory by now, so this reads what is there and waits for nothing.
            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var length = checked((int)stream.Length);
            var rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                stream.ReadExactly(rented, 0, length);
                var bytes = rented.AsMemory(0, length);
                if (bytes.Span.StartsWith(Encoding.UTF8.Preamble))
                    bytes = bytes[Encoding.UTF8.Preamble.Length..];
                // A byte that is no text would only show when an adapter reads the word it stands in, as an
                // error of its own. Read as text, such a byte is the sign for it and every word can be read.
                if (Utf8.IsValid(bytes.Span))
                {
                    if (TryParse(bytes, out var json))
                        return new AnswerBody(json, null);
                    noJson = true;
                }
                // A way of writing this server does not know cannot be read as that: JSON is UTF-8 by its
                // rules, so that is what the bytes are read as, whatever the answer calls it.
                if (!known)
                    asUtf8 = Encoding.UTF8.GetString(bytes.Span);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        var text = asUtf8 ?? await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return !noJson && TryParse(text, out var read) ? new AnswerBody(read, null) : new AnswerBody(default, text);
    }

    private const int Utf8CodePage = 65001;

    /// <summary>
    /// The way of writing an answer names for itself, null when it names none. <paramref name="known"/> is
    /// false when it names one this server cannot read.
    /// </summary>
    private static Encoding? NamedEncoding(HttpContent content, out bool known)
    {
        known = true;
        var name = content.Headers.ContentType?.CharSet;
        if (name is null)
            return null;
        if (name.Length > 2 && name.StartsWith('"') && name.EndsWith('"'))
            name = name[1..^1];
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            known = false;
            return null;
        }
    }

    // What is read is copied out of the document: the document's own memory goes back to be used again.
    private static bool TryParse(ReadOnlyMemory<byte> utf8, out JsonElement root)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }
    }

    private static bool TryParse(string text, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the error code and message from an error answer: the exchange's own code and its own words,
    /// whole. What an answer spreads over several fields is joined with <see cref="ExchangeWords"/>; where
    /// the exchange sent no words, <see cref="ExchangeWords.NoMessage"/> stands in their place.
    /// </summary>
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

    /// <summary>
    /// Runs a read that has to go before a request that moves money. When the read fails the request is not
    /// sent, so nothing can have moved: whatever the read failed with, a server error, a dropped connection
    /// and a timeout included, is reported as a refusal and not as an open outcome. A caller that cancels
    /// gets its cancellation back.
    /// </summary>
    protected async Task<T> BeforeSendingAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (ExchangeApiException ex)
        {
            throw ex.WithMessage($"Nothing was sent, a read before the request failed: {ex.ExchangeMessage}", outcomeUnknown: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The type and nothing else: a transport error's text is not written for the merchant.
            throw new ExchangeApiException(Exchange, null, null, $"Nothing was sent, a read before the request failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Reads the entry a lookup found. An entry that cannot be read does not tell where the request stands.
    /// That is "cannot tell" as well: the request exists, so it must not pass for missing or refused.
    /// </summary>
    protected T ReadListed<T>(Func<T> read, string what)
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

    /// <summary>The text, or null when it is missing, empty or only white space.</summary>
    protected static string? NullIfEmpty(string? s) => Strings.NullIfEmpty(s);

    /// <summary>A limit or a step as an exchange gives it, kept only when it says something: zero and less mean "none".</summary>
    protected static decimal? Positive(decimal? value) => value is > 0 ? value : null;

    /// <summary>The stricter of two upper limits. A limit that is not given does not count.</summary>
    protected static decimal? Smaller(decimal? a, decimal? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <summary>Printable ASCII without spaces: what a key is made of, and all a header value may safely carry.</summary>
    protected static bool IsHeaderValue(string value) => value.Length > 0 && value.All(c => c is > ' ' and < (char)127);

    /// <summary>
    /// The key can travel in a header. A key that cannot is turned down before anything is built from it, in
    /// words that do not repeat it. Nothing was sent, so this is a refusal.
    /// </summary>
    protected void RequireKeyThatCanBeSent()
    {
        if (!IsHeaderValue(Credentials.ApiKey))
            throw CannotBeSent("API key");
    }

    /// <summary>
    /// The same for a passphrase that travels in a header as it is. People choose it themselves, so a space
    /// inside it is let through; a line break or a letter outside ASCII is not.
    /// </summary>
    protected void RequirePassphraseThatCanBeSent()
    {
        if (Credentials.Passphrase is { } passphrase && !passphrase.All(c => c is >= ' ' and < (char)127))
            throw CannotBeSent("passphrase");
    }

    protected ExchangeApiException CannotBeSent(string what) =>
        new(Exchange, null, null, $"The {what} holds characters that cannot be sent to {Descriptor.DisplayName}. Nothing was sent.");

    /// <summary>Rate limits and server faults pass; the same call may well work a moment later.</summary>
    protected static bool IsTransient(ExchangeApiException ex) => ex.IsRateLimited || (int?)ex.HttpStatus >= 500;

    /// <summary>
    /// A success status whose body is missing or could not be read. It does not say what the exchange did:
    /// the request may have been carried out.
    /// </summary>
    protected static bool IsUnreadableSuccess(ExchangeApiException ex) =>
        ex.Code is null && ex.HttpStatus is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices;

    /// <summary>
    /// A display name as an exchange's list gives it, made safe to keep and to show: one line, no control
    /// characters, never longer than <see cref="Catalog.NameBook.MaxNameLength"/>. Null when nothing is left.
    /// </summary>
    protected static string? DisplayText(string? s) => Catalog.NameBook.Clean(s);

}
