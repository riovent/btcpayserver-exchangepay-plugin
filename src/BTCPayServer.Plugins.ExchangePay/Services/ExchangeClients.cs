using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Builds the client of an exchange account. Tests replace it with one that hands out fakes.</summary>
public interface IExchangeClientFactory
{
    IExchangeClient Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options);
}

/// <summary>The real clients, all on one named <see cref="HttpClient"/> with short timeouts.</summary>
public sealed class ExchangeClientFactory(IHttpClientFactory httpClientFactory, TimeProvider time) : IExchangeClientFactory
{
    /// <summary>An exchange that does not answer in this time is treated as failing; the caller tries later.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The largest answer that is taken from an exchange, in bytes. An answer is read into memory whole
    /// before it is parsed, and the largest real ones, the list of every asset with its networks, are a few
    /// megabytes. Without a limit one answer could take the memory of the whole server, whether it comes
    /// from an exchange that is out of order or from somebody who answers in its place. A larger answer is
    /// not read: the request fails, and what the exchange did with it stays open.
    /// </summary>
    public const int MaxAnswerBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Registers the <see cref="HttpClient"/> every request to an exchange goes through. A request can move
    /// money, and only the exchange client knows what a failure means for it, so nothing below the exchange
    /// client may send a request again: no handler that retries is added, a redirect is handed back instead
    /// of followed (following one would send the request, and the key with it, somewhere else), and
    /// <see cref="SendOnceHandler"/> stops the transport's own second try.
    /// <para>
    /// The transport keeps no cookies. One transport serves every account of every store, and it would keep
    /// the cookies of all of them in one place: what the answer to one account's request sets would travel
    /// with the next request of any other account to the same exchange. An exchange knows an account by its
    /// key and the signature of each request, never by a cookie, so nothing is lost; an exchange client is
    /// still handed the header of an answer.
    /// </para>
    /// <para>
    /// An answer of more than <see cref="MaxAnswerBytes"/> is not taken.
    /// </para>
    /// </summary>
    internal static void AddHttpClient(IServiceCollection services) =>
        services.AddHttpClient(ExchangePayConstants.ExchangeHttpClient, client =>
            {
                client.Timeout = RequestTimeout;
                client.MaxResponseContentBufferSize = MaxAnswerBytes;
            })
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.AllowAutoRedirect = false;
                handler.UseCookies = false;
            })
            .AddHttpMessageHandler(() => new SendOnceHandler())
            // The framework's own log of requests writes the whole address of each, and some exchanges take
            // the key and the signature in the address. Whether that log is written must not depend on how
            // the server's logging is set, so this client has none.
            .RemoveAllLoggers();

    public IExchangeClient Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options) =>
        descriptor.CreateClient(httpClientFactory.CreateClient(ExchangePayConstants.ExchangeHttpClient), options, time);
}

/// <summary>
/// Keeps the transport from sending a request that can change something a second time. .NET's HTTP transport
/// sends a request again by itself when the connection ends before any answer came, as long as it has not
/// begun to send a request body. That is meant for a kept-alive connection the server closed in the meantime,
/// but the server may just as well have received the request and carried it out. Once a body is being sent,
/// even an empty one, the transport never sends the request again: so a request without a body is given an
/// empty one. On the wire that is the same request, at most with a "Content-Length: 0" line it did not
/// have. Reads keep the transport's own second try.
/// </summary>
internal sealed class SendOnceHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is null && request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            request.Content = new ByteArrayContent([]);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>The account could not be used: unknown exchange, or its stored key can no longer be read.</summary>
public sealed class AccountUnavailableException(string message) : Exception(message);

/// <summary>Turns a stored account into a client. The only place stored credentials are decrypted for use.</summary>
public sealed class ExchangeClientProvider(IExchangeClientFactory factory, SecretProtector secrets, ExchangePayAssets assets)
{
    public IExchangeClient GetClient(AccountData account) => GetClient(account, out _);

    public IExchangeClient GetClient(AccountData account, out ExchangeCredentials credentials)
    {
        var descriptor = GetDescriptor(account);
        var options = GetOptions(account, descriptor, null);
        credentials = options.Credentials;
        return factory.Create(descriptor, options);
    }

    /// <summary>
    /// A client for reading the catalogue. The assets only matter for exchanges that describe assets one by
    /// one. Unhurried is for a read nobody waits for: such an exchange is then asked slowly.
    /// </summary>
    public IExchangeClient GetClient(AccountData account, IReadOnlyCollection<string>? catalogueAssets, bool unhurried = false)
    {
        var descriptor = GetDescriptor(account);
        return factory.Create(descriptor, GetOptions(account, descriptor, catalogueAssets) with { UnhurriedCatalogue = unhurried });
    }

    public IExchangeClient GetClient(ExchangeDescriptor descriptor, string? region, ExchangeCredentials credentials) =>
        GetClient(descriptor, region, null, credentials);

    /// <summary>A client for a key that is not stored yet, as when a key is tested before it is saved.</summary>
    public IExchangeClient GetClient(ExchangeDescriptor descriptor, string? region, string? country, ExchangeCredentials credentials) =>
        factory.Create(descriptor, new ExchangeConnectionOptions
        {
            Exchange = descriptor.Kind,
            Credentials = credentials,
            Region = region,
            Country = country
        });

    public static ExchangeDescriptor GetDescriptor(AccountData account) =>
        ExchangeRegistry.Find(account.Exchange)
        ?? throw new AccountUnavailableException($"The exchange '{account.Exchange}' is not supported by this version.");

    public ExchangeConnectionOptions GetOptions(AccountData account, ExchangeDescriptor descriptor, IReadOnlyCollection<string>? catalogueAssets)
    {
        if (!secrets.TryUnprotectCredentials(account.Credentials, out var credentials))
            throw new AccountUnavailableException("The stored API key can't be read on this server. Enter the key again.");
        return new ExchangeConnectionOptions
        {
            Exchange = descriptor.Kind,
            Credentials = credentials,
            Region = account.Region,
            Country = account.Country,
            Assets = catalogueAssets is { Count: > 0 } ? catalogueAssets.Where(assets.Catalog.Contains).ToArray() : null
        };
    }
}
