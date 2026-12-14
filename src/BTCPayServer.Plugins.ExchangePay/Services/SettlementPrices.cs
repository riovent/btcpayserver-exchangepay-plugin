using BTCPayServer.Plugins.ExchangePay.Rates;
using ExchangePay.Core.Rates;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The public prices the price guard of a sale reads: the best bid of the selling
/// exchange, and the bids of the other exchanges that list the same market. No key is involved.
/// </summary>
public interface ISettlementPrices
{
    /// <summary>The best bid of one exchange for selling <paramref name="baseAsset"/> for <paramref name="quoteAsset"/>; null when it can't be read.</summary>
    Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default);

    /// <summary>The best bids of every other exchange that lists the market and answered.</summary>
    Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default);
}

/// <summary>The prices of the exchanges' public tickers, read through the same cache as the store rates.</summary>
public sealed class TickerPrices(TickerCache cache, ILogger<TickerPrices> logger) : ISettlementPrices
{
    public async Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        var source = ExchangePayRates.Sources.FirstOrDefault(s => string.Equals(s.Id, exchangeId, StringComparison.OrdinalIgnoreCase));
        return source is null ? null : await ReadAsync(source, baseAsset, quoteAsset, cancellationToken);
    }

    public async Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        var reads = ExchangePayRates.Sources
            .Where(s => !string.Equals(s.Id, exchangeId, StringComparison.OrdinalIgnoreCase))
            .Select(s => ReadAsync(s, baseAsset, quoteAsset, cancellationToken))
            .ToArray();
        var bids = await Task.WhenAll(reads);
        return bids.Where(b => b is not null).Select(b => b!.Value).ToArray();
    }

    private async Task<decimal?> ReadAsync(ITickerSource source, string baseAsset, string quoteAsset, CancellationToken cancellationToken)
    {
        try
        {
            var tickers = await cache.GetAsync(source, cancellationToken);
            var ticker = tickers.FirstOrDefault(t => TickerMedian.IsUsable(t) &&
                                                     string.Equals(t.Base, baseAsset, StringComparison.OrdinalIgnoreCase) &&
                                                     string.Equals(t.Quote, quoteAsset, StringComparison.OrdinalIgnoreCase));
            return ticker?.Bid;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(e, "The prices of {Exchange} could not be read for the price guard", source.Id);
            return null;
        }
    }
}

/// <summary>
/// Wakes the settlement worker at once, when something in this process made a pool due: a counted
/// deposit, saved settings, a sale's proceeds. Other processes find the pool at their next pass.
/// </summary>
public sealed class SettlementSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Raise()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already raised: the worker wakes once for all of them.
        }
    }

    /// <summary>Waits for a signal or for <paramref name="timeout"/>, whichever comes first.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _signal.WaitAsync(timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
