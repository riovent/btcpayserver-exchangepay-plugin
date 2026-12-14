using System.Text.Json;
using ExchangePay.Core.Exchanges.KuCoin;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class KuCoinTickerTests
{
    private const string Tickers = """
        {"code":"200000","data":{"time":1729160299568,"ticker":[
          {"symbol":"BTC-USDT","symbolName":"BTC-USDT","buy":"67192.5","bestBidSize":"0.000025","sell":"67192.6","bestAskSize":"1.24949204","changeRate":"-0.0014","changePrice":"-98.5","high":"68321.4","low":"66683.3","vol":"1836.03034612","volValue":"124068431.06726933","last":"67193","averagePrice":"67281.21437289","takerFeeRate":"0.001","makerFeeRate":"0.001","takerCoefficient":"1","makerCoefficient":"1"},
          {"symbol":"eth-usdc","symbolName":"ETH-USDC","buy":3000.1,"sell":3000.2,"last":"3000.15"},
          {"symbol":"GALAX-USDT","symbolName":"GALA-USDT","buy":"0.021","sell":"0.022","last":"0.0215"},
          {"symbol":"OLD-USDT","symbolName":"OLD-USDT","buy":"0","sell":"0","last":"0.1"},
          {"symbol":"HALF-USDT","symbolName":"HALF-USDT","buy":"1.5","sell":null,"last":"1.5"},
          {"symbol":"EMPTY-USDT","symbolName":"EMPTY-USDT","buy":"","sell":"","last":""},
          {"symbol":"NOSEPARATOR","buy":"1","sell":"2"},
          {"symbol":"A-B-C","buy":"1","sell":"2"},
          {"symbolName":"NONE","buy":"1","sell":"2"}
        ]}}
        """;

    [Fact]
    public void Splits_symbols_and_skips_markets_without_a_bid_or_an_ask()
    {
        using var doc = JsonDocument.Parse(Tickers);
        var tickers = KuCoinTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 67192.5m, 67192.6m),
            new Ticker("ETH", "USDC", 3000.1m, 3000.2m),
            // The fixed market code is used, not the label that follows renames.
            new Ticker("GALAX", "USDT", 0.021m, 0.022m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v1/market/allTickers", Tickers);
        var source = new KuCoinTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());
        Assert.Equal(3, tickers.Count);
        var req = Assert.Single(http.Requests);
        Assert.Equal(source.Url, req.Uri.ToString());
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.False(req.Headers.ContainsKey("KC-API-KEY"));
        Assert.Equal("kucoin", source.Id);
        Assert.Equal("KuCoin", source.DisplayName);
    }

    [Fact]
    public void An_error_answer_is_not_an_empty_price_list()
    {
        using var doc = JsonDocument.Parse("""{"code":"429000","msg":"Too Many Requests"}""");
        Assert.Throws<HttpRequestException>(() => KuCoinTickerSource.Parse(doc.RootElement));
    }
}
