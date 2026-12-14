using System.Text.Json;
using ExchangePay.Core.Exchanges.Kraken;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class KrakenTickerTests
{
    [Fact]
    public void Splits_market_names_and_skips_markets_without_both_sides()
    {
        using var doc = JsonDocument.Parse("""
            {"error":[],"result":{
              "BTC/USD":{"a":["30300.10000","1","1.000"],"b":["30300.00000","1","1.000"],"c":["30303.20000","0.00067643"]},
              "XBT/EUR":{"a":["28000.5","1","1.000"],"b":["28000.1","1","1.000"]},
              "ETH/USDT":{"a":[3000.20,1,1.0],"b":[3000.10,2,2.0]},
              "XDG/USD":{"a":["0.41","1","1.000"],"b":["0.40","1","1.000"]},
              "OLD/USD":{"a":["0.00000","0","0.000"],"b":["0.00000","0","0.000"]},
              "ONE/USD":{"a":["1.5","1","1.000"],"b":[]},
              "ETH2.S/ETH":{"a":["0.99","1","1.000"],"b":["0.98","1","1.000"]}
            }}
            """);
        var tickers = KrakenTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USD", 30300.00000m, 30300.10000m),
            new Ticker("BTC", "EUR", 28000.1m, 28000.5m),
            new Ticker("ETH", "USDT", 3000.10m, 3000.20m),
            new Ticker("DOGE", "USD", 0.40m, 0.41m)
        ], tickers);
    }

    [Theory]
    [InlineData("BTC/USD", "BTC", "USD")]
    [InlineData("XXBTZUSD", "BTC", "USD")]
    [InlineData("XETHXXBT", "ETH", "BTC")]
    [InlineData("XXDGZEUR", "DOGE", "EUR")]
    public void Reads_new_and_old_market_names(string name, string baseAsset, string quote) =>
        Assert.Equal((baseAsset, quote), KrakenTickerSource.SplitPair(name));

    [Theory]
    // No separator and not two of the old four-letter codes: base and quote cannot be told apart.
    [InlineData("ETHUSDT")]
    [InlineData("USDTZUSD")]
    [InlineData("ADAUSD")]
    [InlineData("/USD")]
    [InlineData("BTC/")]
    public void Names_that_cannot_be_split_safely_are_skipped(string name) =>
        Assert.Null(KrakenTickerSource.SplitPair(name));

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/0/public/Ticker",
            """{"error":[],"result":{"SOL/USDT":{"a":["150.1","1","1.000"],"b":["150","1","1.000"]}}}""");
        var source = new KrakenTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(new Ticker("SOL", "USDT", 150m, 150.1m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.kraken.com", req.Uri.Host);
        // One request for every market, with the names that carry a separator.
        Assert.Equal("?assetVersion=1", req.Uri.Query);
        Assert.False(req.Headers.ContainsKey("API-Key"));
        Assert.False(req.Headers.ContainsKey("API-Sign"));
        Assert.Equal("kraken", source.Id);
    }

    [Fact]
    public async Task An_error_in_the_body_is_an_exception()
    {
        var http = new FakeHttp().On("/0/public/Ticker", """{"error":["EService:Unavailable"]}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => new KrakenTickerSource().GetTickersAsync(http.Client()));
        Assert.Equal("EService:Unavailable", ex.Code);
    }
}
