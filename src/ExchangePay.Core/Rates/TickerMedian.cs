namespace ExchangePay.Core.Rates;

/// <summary>
/// Combines the spot prices of several exchanges into one price per market: the median bid and the median
/// ask of the exchanges that list it. A median ignores one exchange that is far off, which an average does not.
/// </summary>
public static class TickerMedian
{
    /// <summary>
    /// One ticker per market that at least one source lists. Each source counts once per market (its first
    /// usable ticker); unusable tickers are skipped. A market and its inverse (ETH/USDT and USDT/ETH) are
    /// two markets: nothing is inverted here. The result is ordered by base, then quote.
    /// </summary>
    public static IReadOnlyList<Ticker> Combine(IEnumerable<IEnumerable<Ticker>> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        var byMarket = new Dictionary<(string Base, string Quote), (List<decimal> Bids, List<decimal> Asks)>();
        foreach (var source in sources)
        {
            if (source is null)
                continue;
            var seen = new HashSet<(string, string)>();
            foreach (var ticker in source)
            {
                if (!IsUsable(ticker))
                    continue;
                var market = (ticker.Base.Trim().ToUpperInvariant(), ticker.Quote.Trim().ToUpperInvariant());
                if (!seen.Add(market))
                    continue;
                if (!byMarket.TryGetValue(market, out var prices))
                    byMarket[market] = prices = (new List<decimal>(), new List<decimal>());
                prices.Bids.Add(ticker.Bid);
                prices.Asks.Add(ticker.Ask);
            }
        }

        var result = new List<Ticker>(byMarket.Count);
        foreach (var (market, prices) in byMarket)
        {
            var bid = Median(prices.Bids);
            // Every source has ask >= bid, so the median ask cannot be below the median bid; the guard only
            // protects whoever consumes this against a rounding surprise.
            var ask = Math.Max(bid, Median(prices.Asks));
            result.Add(new Ticker(market.Base, market.Quote, bid, ask));
        }
        result.Sort(static (a, b) =>
        {
            var byBase = string.CompareOrdinal(a.Base, b.Base);
            return byBase != 0 ? byBase : string.CompareOrdinal(a.Quote, b.Quote);
        });
        return result;
    }

    /// <summary>The middle value, or the mean of the two middle values for an even count.</summary>
    public static decimal Median(IEnumerable<decimal> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.ToArray();
        if (sorted.Length == 0)
            throw new ArgumentException("A median needs at least one value.", nameof(values));
        Array.Sort(sorted);
        var middle = sorted.Length / 2;
        if (sorted.Length % 2 == 1)
            return sorted[middle];
        var low = sorted[middle - 1];
        var high = sorted[middle];
        // Neither form can overflow: with opposite signs the sum stays in range, with the same sign the
        // difference does. (Halving both first can round each half up and then overflow at the top end.)
        return (low < 0m) != (high < 0m) ? (low + high) / 2m : low + (high - low) / 2m;
    }

    /// <summary>A ticker with both codes, a positive bid and an ask that is not below the bid.</summary>
    public static bool IsUsable(Ticker? ticker) =>
        ticker is not null
        && !string.IsNullOrWhiteSpace(ticker.Base)
        && !string.IsNullOrWhiteSpace(ticker.Quote)
        && ticker.Bid > 0m
        && ticker.Ask >= ticker.Bid;
}
