using System.Text.Json;
using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class BinanceTickerTests
{
    [Fact]
    public void Splits_symbols_and_skips_halted_markets()
    {
        using var doc = JsonDocument.Parse("""
            [
              {"symbol":"ETHUSDT","bidPrice":"3000.10","bidQty":"1","askPrice":"3000.20","askQty":"2"},
              {"symbol":"BTCFDUSD","bidPrice":"90000","bidQty":"1","askPrice":"90001","askQty":"2"},
              {"symbol":"ETHBTC","bidPrice":"0.033","bidQty":"1","askPrice":"0.0331","askQty":"2"},
              {"symbol":"OLDUSDT","bidPrice":"0.00000000","bidQty":"0","askPrice":"0.00000000","askQty":"0"},
              {"symbol":"USDT","bidPrice":"1","bidQty":"1","askPrice":"1","askQty":"1"},
              {"symbol":"ABCXYZ","bidPrice":"1","bidQty":"1","askPrice":"1","askQty":"1"}
            ]
            """);
        var tickers = BinanceTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("ETH", "USDT", 3000.10m, 3000.20m),
            new Ticker("BTC", "FDUSD", 90000m, 90001m),
            new Ticker("ETH", "BTC", 0.033m, 0.0331m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v3/ticker/bookTicker", """[{"symbol":"SOLUSDT","bidPrice":"150","bidQty":"1","askPrice":"150.1","askQty":"1"}]""");
        var tickers = await new BinanceTickerSource().GetTickersAsync(http.Client());
        Assert.Equal(new Ticker("SOL", "USDT", 150m, 150.1m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.False(req.Headers.ContainsKey("X-MBX-APIKEY"));
    }
}
