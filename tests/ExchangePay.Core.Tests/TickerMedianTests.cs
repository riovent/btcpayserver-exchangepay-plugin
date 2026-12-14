using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class TickerMedianTests
{
    private static Ticker T(string market, decimal bid, decimal ask)
    {
        var parts = market.Split('/');
        return new Ticker(parts[0], parts[1], bid, ask);
    }

    [Fact]
    public void Median_of_an_odd_count_is_the_middle_value()
    {
        Assert.Equal(3m, TickerMedian.Median([5m, 1m, 3m]));
        Assert.Equal(7m, TickerMedian.Median([7m]));
    }

    [Fact]
    public void Median_of_an_even_count_is_the_mean_of_the_two_middle_values()
    {
        Assert.Equal(2.5m, TickerMedian.Median([4m, 1m, 2m, 3m]));
        Assert.Equal(1.5m, TickerMedian.Median([2m, 1m]));
    }

    [Fact]
    public void Median_does_not_overflow_on_huge_values()
    {
        Assert.Equal(decimal.MaxValue, TickerMedian.Median([decimal.MaxValue, decimal.MaxValue]));
        Assert.Equal(decimal.MinValue, TickerMedian.Median([decimal.MinValue, decimal.MinValue]));
        Assert.Equal(0m, TickerMedian.Median([decimal.MinValue, decimal.MaxValue]));
        Assert.Equal(decimal.MaxValue - 1m, TickerMedian.Median([decimal.MaxValue - 2m, decimal.MaxValue]));
    }

    [Fact]
    public void Median_of_nothing_is_an_error()
    {
        Assert.Throws<ArgumentException>(() => TickerMedian.Median([]));
        Assert.Throws<ArgumentNullException>(() => TickerMedian.Median(null!));
    }

    [Fact]
    public void Median_leaves_its_input_untouched()
    {
        var values = new List<decimal> { 3m, 1m, 2m };
        TickerMedian.Median(values);
        Assert.Equal([3m, 1m, 2m], values);
    }

    [Fact]
    public void One_source_passes_through()
    {
        var combined = TickerMedian.Combine([[T("ETH/USDT", 2000m, 2001m)]]);

        var ticker = Assert.Single(combined);
        Assert.Equal(new Ticker("ETH", "USDT", 2000m, 2001m), ticker);
    }

    [Fact]
    public void Three_sources_give_the_middle_bid_and_the_middle_ask()
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", 2000m, 2002m)],
            [T("ETH/USDT", 1990m, 1991m)],
            [T("ETH/USDT", 2010m, 2015m)]
        ]);

        var ticker = Assert.Single(combined);
        Assert.Equal(2000m, ticker.Bid);
        Assert.Equal(2002m, ticker.Ask);
    }

    [Fact]
    public void One_exchange_far_off_does_not_move_the_price()
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", 2000m, 2001m)],
            [T("ETH/USDT", 2001m, 2002m)],
            [T("ETH/USDT", 20m, 21m)]
        ]);

        Assert.Equal(2000m, Assert.Single(combined).Bid);
    }

    [Fact]
    public void Two_sources_give_the_mean()
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", 2000m, 2002m)],
            [T("ETH/USDT", 2010m, 2011m)]
        ]);

        var ticker = Assert.Single(combined);
        Assert.Equal(2005m, ticker.Bid);
        Assert.Equal(2006.5m, ticker.Ask);
    }

    [Fact]
    public void Only_the_exchanges_that_list_a_market_count_for_it()
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", 2000m, 2001m), T("SOL/USDT", 150m, 151m)],
            [T("ETH/USDT", 2004m, 2005m)],
            [T("TON/USDT", 5m, 5.1m)]
        ]);

        Assert.Equal(["ETH/USDT", "SOL/USDT", "TON/USDT"], combined.Select(t => $"{t.Base}/{t.Quote}"));
        Assert.Equal(2002m, combined[0].Bid);
        Assert.Equal(150m, combined[1].Bid);
        Assert.Equal(5m, combined[2].Bid);
    }

    [Fact]
    public void A_market_and_its_inverse_stay_apart()
    {
        var combined = TickerMedian.Combine(
        [
            [T("USDC/USDT", 0.9998m, 0.9999m)],
            [T("USDT/USDC", 1.0001m, 1.0002m)]
        ]);

        Assert.Equal(2, combined.Count);
        Assert.Equal(0.9998m, combined.Single(t => t.Base == "USDC").Bid);
        Assert.Equal(1.0001m, combined.Single(t => t.Base == "USDT").Bid);
    }

    [Fact]
    public void A_source_counts_once_per_market()
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", 2000m, 2001m), T("ETH/USDT", 9000m, 9001m), T("eth/usdt", 9000m, 9001m)],
            [T("ETH/USDT", 2002m, 2003m)]
        ]);

        Assert.Equal(2001m, Assert.Single(combined).Bid);
    }

    [Fact]
    public void Codes_are_compared_without_case_and_returned_in_upper_case()
    {
        var combined = TickerMedian.Combine(
        [
            [T("eth/usdt", 2000m, 2001m)],
            [T(" ETH / USDT ", 2002m, 2003m)]
        ]);

        var ticker = Assert.Single(combined);
        Assert.Equal("ETH", ticker.Base);
        Assert.Equal("USDT", ticker.Quote);
        Assert.Equal(2001m, ticker.Bid);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(2, 1)]
    public void Unusable_tickers_are_skipped(int bid, int ask)
    {
        var combined = TickerMedian.Combine(
        [
            [T("ETH/USDT", bid, ask)],
            [T("ETH/USDT", 2000m, 2001m)],
            [new Ticker("", "USDT", 1m, 1m), new Ticker("ETH", " ", 1m, 1m)]
        ]);

        Assert.Equal(new Ticker("ETH", "USDT", 2000m, 2001m), Assert.Single(combined));
    }

    [Fact]
    public void The_ask_is_never_below_the_bid()
    {
        var combined = TickerMedian.Combine(
        [
            [T("A/B", 1m, 10m)],
            [T("A/B", 5m, 5m)],
            [T("A/B", 6m, 6m)],
            [T("A/B", 2m, 7m)]
        ]);

        var ticker = Assert.Single(combined);
        Assert.Equal(3.5m, ticker.Bid);
        Assert.Equal(6.5m, ticker.Ask);
        Assert.True(ticker.Ask >= ticker.Bid);
    }

    [Fact]
    public void Missing_sources_and_no_sources_give_nothing()
    {
        Assert.Empty(TickerMedian.Combine([]));
        Assert.Empty(TickerMedian.Combine([null!, []]));
        Assert.Throws<ArgumentNullException>(() => TickerMedian.Combine(null!));
    }

    [Fact]
    public void Usable_needs_codes_a_positive_bid_and_an_ask_not_below_it()
    {
        Assert.True(TickerMedian.IsUsable(new Ticker("ETH", "USDT", 1m, 1m)));
        Assert.False(TickerMedian.IsUsable(null));
        Assert.False(TickerMedian.IsUsable(new Ticker("ETH", "USDT", 0m, 1m)));
        Assert.False(TickerMedian.IsUsable(new Ticker("ETH", "USDT", 2m, 1m)));
        Assert.False(TickerMedian.IsUsable(new Ticker(" ", "USDT", 1m, 1m)));
    }
}
