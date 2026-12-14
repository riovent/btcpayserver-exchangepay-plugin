using ExchangePay.Core.Exchanges.Bitstamp;

namespace ExchangePay.Core.Tests;

public class BitstampTickerTests
{
    private const string Tickers = """
        [
          {"timestamp":"1797076800","open":"97000","high":"99000","low":"96500","last":"98765","volume":"1234.5","vwap":"98000","bid":"98760","ask":"98770","side":"0","open_24":"97100","percent_change_24":"1.71","pair":"BTC/USD","market_type":"SPOT"},
          {"timestamp":"1797076800","last":"1.0001","bid":"1.0000","ask":"1.0002","pair":"usdc/eur"},
          {"timestamp":"1797076800","last":"3400","bid":"3399.5","ask":"3400.5","market":"ETH/USD"},
          {"timestamp":"1797076800","last":"98800","bid":"98790","ask":"98810","pair":"BTC/USD-PERP","market_type":"PERPETUAL"},
          {"timestamp":"1797076800","last":"3401","bid":"3400","ask":"3402","pair":"ETH/USD","market_type":"PERPETUAL"},
          {"timestamp":"1797076800","last":"0.5","bid":"0","ask":"0.51","pair":"XRP/USD","market_type":"SPOT"},
          {"timestamp":"1797076800","last":"0.5","bid":"0.49","ask":null,"pair":"XLM/USD","market_type":"SPOT"},
          {"timestamp":"1797076800","last":"0.5","bid":"0.49","pair":"ADA/USD","market_type":"SPOT"},
          {"timestamp":"1797076800","last":"7","bid":"6.9","ask":"7.1","pair":"LINKUSD","market_type":"SPOT"},
          {"timestamp":"1797076800","last":"7","bid":"6.9","ask":"7.1","market_type":"SPOT"}
        ]
        """;

    [Fact]
    public async Task Reads_every_spot_pair_with_a_bid_and_an_ask()
    {
        var http = new FakeHttp().On("/api/v2/ticker/", Tickers);
        var source = new BitstampTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(3, tickers.Count);
        var btc = Assert.Single(tickers, t => t.Base == "BTC");
        Assert.Equal("USD", btc.Quote);
        Assert.Equal(98760m, btc.Bid);
        Assert.Equal(98770m, btc.Ask);
        // Codes come out in upper case whatever the list uses.
        var usdc = Assert.Single(tickers, t => t.Base == "USDC");
        Assert.Equal("EUR", usdc.Quote);
        Assert.Equal(1.0000m, usdc.Bid);
        // Only the spot market of a pair that also has a perpetual one.
        var eth = Assert.Single(tickers, t => t.Base == "ETH");
        Assert.Equal(3399.5m, eth.Bid);
        Assert.Equal(3400.5m, eth.Ask);
    }

    [Fact]
    public async Task Is_one_public_request_without_a_key()
    {
        var http = new FakeHttp().On("/api/v2/ticker/", "[]");
        var source = new BitstampTickerSource();
        Assert.Empty(await source.GetTickersAsync(http.Client()));

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(new Uri(source.Url), req.Uri);
        Assert.Equal("https://www.bitstamp.net/api/v2/ticker/", source.Url);
        Assert.DoesNotContain(req.Headers.Keys, k => k.StartsWith("X-Auth", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("bitstamp", source.Id);
    }

    [Fact]
    public async Task A_failed_request_is_an_error()
    {
        var http = new FakeHttp().On("/api/v2/ticker/", "{}", System.Net.HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() => new BitstampTickerSource().GetTickersAsync(http.Client()));
    }
}
