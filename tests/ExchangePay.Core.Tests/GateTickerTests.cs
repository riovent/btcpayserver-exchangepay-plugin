using System.Text.Json;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class GateTickerTests
{
    private const string Tickers = """
        [
          {"currency_pair":"BTC_USDT","last":"67193","lowest_ask":"67192.6","lowest_size":"0.2","highest_bid":"67192.5","highest_size":"0.1","change_percentage":"-0.14","base_volume":"1836.03","quote_volume":"124068431.06","high_24h":"68321.4","low_24h":"66683.3"},
          {"currency_pair":"eth_usdc","last":"3000.15","lowest_ask":3000.2,"highest_bid":3000.1},
          {"currency_pair":"MY_TOKEN_USDT","last":"0.5","lowest_ask":"0.51","highest_bid":"0.49"},
          {"currency_pair":"OLD_USDT","last":"0.1","lowest_ask":"0","highest_bid":"0"},
          {"currency_pair":"HALF_USDT","last":"1.5","lowest_ask":"","highest_bid":"1.5"},
          {"currency_pair":"NONE_USDT","last":"1.5"},
          {"currency_pair":"NOSEPARATOR","lowest_ask":"2","highest_bid":"1"},
          {"currency_pair":"_USDT","lowest_ask":"2","highest_bid":"1"},
          {"currency_pair":"BTC_","lowest_ask":"2","highest_bid":"1"},
          {"last":"1","lowest_ask":"2","highest_bid":"1"}
        ]
        """;

    [Fact]
    public void Splits_pairs_and_skips_markets_without_a_bid_or_an_ask()
    {
        using var doc = JsonDocument.Parse(Tickers);
        var tickers = GateTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 67192.5m, 67192.6m),
            new Ticker("ETH", "USDC", 3000.1m, 3000.2m),
            // The quote is what follows the last underscore.
            new Ticker("MY_TOKEN", "USDT", 0.49m, 0.51m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v4/spot/tickers", Tickers);
        var source = new GateTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());
        Assert.Equal(3, tickers.Count);
        var req = Assert.Single(http.Requests);
        Assert.Equal(source.Url, req.Uri.ToString());
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.False(req.Headers.ContainsKey("KEY"));
        Assert.False(req.Headers.ContainsKey("SIGN"));
        Assert.Equal("gate", source.Id);
        Assert.Equal("Gate", source.DisplayName);
    }
}
