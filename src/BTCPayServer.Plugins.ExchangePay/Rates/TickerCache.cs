using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ExchangePay.Core.Rates;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Rates;

/// <summary>
/// The public prices of each exchange, fetched at most once per <see cref="Freshness"/>. The rate provider
/// of an exchange and the combined provider both read through here, so a store that uses both does not
/// download the same ticker list twice. BTCPay keeps the result for longer on its side (its background
/// fetcher refreshes a provider every minute); this cache only joins requests that arrive close together.
/// </summary>
public sealed class TickerCache(IHttpClientFactory httpClientFactory, TimeProvider time)
{
    /// <summary>Shorter than BTCPay's own refresh interval, so a refresh always gets new prices.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromSeconds(20);

    /// <summary>A ticker list is one small public request; an exchange that takes longer is skipped.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The largest price list that is taken from an exchange, in bytes. The real lists are between a few
    /// hundred kilobytes and a few megabytes, and a list is read into memory whole. A larger answer is a
    /// failed read like any other: that exchange is left out of the median and asked again the next time.
    /// </summary>
    public const int MaxAnswerBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Registers the <see cref="HttpClient"/> the public prices are read through. It is not the client of the
    /// exchange accounts: a price read is public and unsigned, and this client is never given a key, so
    /// nothing of an account can travel with one of its requests, wherever the request ends.
    /// <para>
    /// A redirect is not followed all the same. A price decides how much a payer is asked for, so it is read
    /// from the address the plugin names or not at all: an answer that sends the reader elsewhere is in
    /// practice a block, a maintenance page or an interface that has moved, and what waits there is not
    /// known to be that exchange's price list. Following one would also let an answer send this server to
    /// any address it likes. An exchange that redirects is a failed read like any other: it is left out of
    /// the median, its own source has no rate, and it is asked again the next time.
    /// </para>
    /// <para>
    /// No cookie is kept either, so every read is the same request: it depends on nothing an earlier answer
    /// left behind.
    /// </para>
    /// <para>
    /// An answer of more than <see cref="MaxAnswerBytes"/> is not taken.
    /// </para>
    /// </summary>
    internal static void AddHttpClient(IServiceCollection services) =>
        services.AddHttpClient(ExchangePayConstants.TickerHttpClient, client =>
            {
                client.Timeout = RequestTimeout;
                client.MaxResponseContentBufferSize = MaxAnswerBytes;
            })
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.AllowAutoRedirect = false;
                handler.UseCookies = false;
            })
            // As for the exchange clients' own: no log of requests that the plugin did not word itself.
            .RemoveAllLoggers();

    private sealed record Entry(Lazy<Task<IReadOnlyList<Ticker>>> Tickers, DateTimeOffset StartedAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<Ticker>> GetAsync(ITickerSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var now = time.GetUtcNow();
        while (true)
        {
            if (_entries.TryGetValue(source.Id, out var entry))
            {
                var task = entry.Tickers.Value;
                var failed = task.IsFaulted || task.IsCanceled;
                if (!failed && now - entry.StartedAt < Freshness)
                    return task.WaitAsync(cancellationToken);
                // A failure is not kept: the next caller tries the exchange again.
                var replacement = NewEntry(source, now);
                if (_entries.TryUpdate(source.Id, replacement, entry))
                    return replacement.Tickers.Value.WaitAsync(cancellationToken);
            }
            else
            {
                var created = NewEntry(source, now);
                if (_entries.TryAdd(source.Id, created))
                    return created.Tickers.Value.WaitAsync(cancellationToken);
            }
        }
    }

    // Lazy, so that of two callers racing for the same exchange only the one whose entry is kept sends a request.
    private Entry NewEntry(ITickerSource source, DateTimeOffset now) =>
        new(new Lazy<Task<IReadOnlyList<Ticker>>>(() =>
        {
            var fetch = FetchAsync(source);
            // Every caller may have left before a failure arrives; look at it so it is not reported as unobserved.
            _ = fetch.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return fetch;
        }, LazyThreadSafetyMode.ExecutionAndPublication), now);

    // The fetch does not take a caller's token: the callers share it, and one of them leaving must not
    // fail the others.
    private async Task<IReadOnlyList<Ticker>> FetchAsync(ITickerSource source)
    {
        await Task.Yield();
        using var timeout = new CancellationTokenSource(RequestTimeout);
        var http = httpClientFactory.CreateClient(ExchangePayConstants.TickerHttpClient);
        try
        {
            return await source.GetTickersAsync(http, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"{source.DisplayName} did not answer the price request in time.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status && IsRedirect(status))
        {
            // The client hands a redirect back instead of following it, and a source takes an answer that is
            // no success for a failure. Say which failure it was: the exchange was reached, and waiting does
            // not make this one go away.
            throw new PriceRequestRedirectedException(source.DisplayName, status, ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            // The client takes no answer above its limit. The exchange was reached here too, so say what
            // happened and not that it could not be reached.
            throw new PriceAnswerTooLargeException(source.DisplayName, ex);
        }
    }

    /// <summary>The answers the transport would have followed, had it been allowed to.</summary>
    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MultipleChoices
        or HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
}

/// <summary>
/// An exchange answered the request for its public prices with a redirect, which is not followed (see
/// <see cref="TickerCache.AddHttpClient"/>). The message is the plugin's own and names no address.
/// </summary>
public sealed class PriceRequestRedirectedException(string exchange, HttpStatusCode status, Exception inner)
    : HttpRequestException(
        $"{exchange} answered the price request with a redirect ({(int)status}), which is not followed: " +
        "its prices are only read from the address the plugin names.", inner, status);

/// <summary>
/// An exchange answered the request for its public prices with more than <see cref="TickerCache.MaxAnswerBytes"/>,
/// which is not read (see <see cref="TickerCache.AddHttpClient"/>). The message is the plugin's own.
/// </summary>
public sealed class PriceAnswerTooLargeException(string exchange, Exception inner)
    : HttpRequestException(
        $"{exchange}'s answer to the price request is larger than this server takes, so it was not read.", inner);
