using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Rates;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Rates;

/// <summary>Names of the plugin's rate sources and the conversion from exchange tickers to BTCPay rates.</summary>
public static class ExchangePayRates
{
    /// <summary>Id of the combined source: the median over every exchange.</summary>
    public const string CombinedId = ExchangePayConstants.RateSourcePrefix;

    /// <summary>
    /// Id of one exchange's source. BTCPay has sources of its own called "binance", "kraken" and so on, and
    /// two sources with the same id stop the server from starting, hence the prefix.
    /// </summary>
    public static string SourceId(string exchangeId) => ExchangePayConstants.RateSourcePrefix + exchangeId.ToLowerInvariant();

    public const string CombinedName = "Median of the exchanges (" + ExchangePayConstants.DisplayName + ")";

    /// <summary>
    /// Where the page of the combined source is served, below the root of the server. BTCPay Server's rate
    /// settings make a link of the address of a rate source: of the one a store uses ("Current Rates source
    /// is ...") and of every source in the help for rate scripts. They do so whatever the address is, and an
    /// empty one becomes a link that opens the settings page again, so every source needs a page. An
    /// exchange's is its public price list. The median is worked out on this server and has no address
    /// anywhere else, so the plugin serves its page itself.
    /// </summary>
    public const string CombinedRoute = "plugins/exchangepay/rates/" + CombinedId;

    /// <summary>
    /// The address of that page for a link on a page of this server: the path from the root of the host, so
    /// it does not matter which page the link is on. <paramref name="rootPath"/> is what BTCPay Server is
    /// served below ("/" unless the operator set a root path).
    /// </summary>
    public static string CombinedAddress(string? rootPath) =>
        "/" + string.Join('/', (rootPath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Append(CombinedRoute));

    private const string CombinedDescription =
        "For each market, the median of the best bid and the median of the best ask over the exchanges below that list it. " +
        "An exchange that does not answer is left out until it answers again, and there is no rate when none answers. " +
        "Each exchange is a rate source of its own as well, under the id given here; \"prices\" is its public price list.";

    // The page is opened in a browser: indented, and an address stays readable.
    private static readonly JsonSerializerOptions PageFormat = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// What the page of the combined source says: what the source is and which price lists it is made of.
    /// Like the page of any other source it is a JSON document. It holds no prices: following a link never
    /// sends a request to an exchange.
    /// </summary>
    public static string DescribeCombined(IEnumerable<ITickerSource> sources)
    {
        var exchanges = new JsonArray();
        foreach (var source in sources)
        {
            exchanges.Add(new JsonObject
            {
                ["id"] = SourceId(source.Id),
                ["name"] = source.DisplayName,
                ["prices"] = source.Url
            });
        }
        return new JsonObject
        {
            ["id"] = CombinedId,
            ["name"] = CombinedName,
            ["description"] = CombinedDescription,
            ["exchanges"] = exchanges
        }.ToJsonString(PageFormat);
    }

    /// <summary>The price sources of every exchange that has one.</summary>
    public static IReadOnlyList<ITickerSource> Sources { get; } =
        ExchangeRegistry.All.Where(d => d.Tickers is not null).Select(d => d.Tickers!).ToArray();

    /// <summary>One rate per market; tickers that cannot be a rate are left out.</summary>
    public static PairRate[] ToPairRates(IEnumerable<Ticker> tickers)
    {
        var rates = new List<PairRate>();
        var seen = new HashSet<(string, string)>();
        foreach (var ticker in tickers)
        {
            if (!TickerMedian.IsUsable(ticker))
                continue;
            var pair = new CurrencyPair(ticker.Base.Trim(), ticker.Quote.Trim());
            if (pair.Left == pair.Right || !seen.Add((pair.Left, pair.Right)))
                continue;
            rates.Add(new PairRate(pair, new BidAsk(ticker.Bid, ticker.Ask)));
        }
        return rates.ToArray();
    }
}

/// <summary>
/// The spot prices of one exchange as a BTCPay rate source. BTCPay wraps it in its background fetcher like
/// its own sources: fetched when a store first asks, refreshed every minute while in use, not at all otherwise.
/// </summary>
public sealed class ExchangeRateProvider(ITickerSource source, TickerCache cache) : IRateProvider
{
    public RateSourceInfo RateSourceInfo { get; } = new(
        ExchangePayRates.SourceId(source.Id),
        $"{source.DisplayName} ({ExchangePayConstants.DisplayName})",
        source.Url);

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken)
    {
        var tickers = await cache.GetAsync(source, cancellationToken).ConfigureAwait(false);
        return ExchangePayRates.ToPairRates(tickers);
    }
}

/// <summary>
/// The median price over every exchange that lists a market. An exchange that does not answer is left out
/// of that round; the request only fails when none answers.
/// </summary>
/// <param name="rootPath">What the server is served below; see <see cref="ExchangePayRates.CombinedAddress"/>.</param>
public sealed class CombinedRateProvider(
    IEnumerable<ITickerSource> sources, TickerCache cache, ILogger<CombinedRateProvider> logger, string? rootPath = null)
    : IRateProvider
{
    private readonly ITickerSource[] _sources = sources.ToArray();

    public RateSourceInfo RateSourceInfo { get; } = new(
        ExchangePayRates.CombinedId,
        ExchangePayRates.CombinedName,
        ExchangePayRates.CombinedAddress(rootPath));

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken)
    {
        var fetches = _sources.Select(s => (Source: s, Tickers: cache.GetAsync(s, cancellationToken))).ToArray();
        var answered = new List<IReadOnlyList<Ticker>>(fetches.Length);
        var failures = new List<Exception>();
        foreach (var fetch in fetches)
        {
            try
            {
                answered.Add(await fetch.Tickers.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                logger.LogDebug("Prices of {Exchange} are left out of the median: {Error}",
                    fetch.Source.DisplayName, DescribeFailure(ex));
            }
        }

        if (answered.Count == 0)
        {
            throw new InvalidOperationException("None of the exchanges answered the price request.",
                failures.Count == 0 ? null : new AggregateException(failures));
        }
        return ExchangePayRates.ToPairRates(TickerMedian.Combine(answered));
    }

    // The failures the price cache words itself say more than "could not be reached", and name no address.
    private static string DescribeFailure(Exception exception) =>
        exception is TimeoutException or PriceRequestRedirectedException or PriceAnswerTooLargeException
            ? exception.Message
            : ErrorText.Describe(exception);
}
