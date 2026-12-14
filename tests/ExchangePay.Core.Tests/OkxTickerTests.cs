using System.Text.Json;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class OkxTickerTests
{
    private const string Tickers = """
        {"code":"0","msg":"","data":[
          {"instType":"SPOT","instId":"BTC-USDT","last":"90000.5","lastSz":"0.1","askPx":"90000.6","askSz":"11","bidPx":"90000.4","bidSz":"5","open24h":"89000","high24h":"91000","low24h":"88000","volCcy24h":"2222","vol24h":"2222","ts":"1797033600000","sodUtc0":"89500","sodUtc8":"89600"},
          {"instType":"SPOT","instId":"ETH-BTC","last":"0.033","askPx":"0.0331","bidPx":"0.033","ts":"1797033600000"},
          {"instType":"SPOT","instId":"okb-usdc","last":"50","askPx":"50.2","bidPx":"50.1","ts":"1797033600000"},
          {"instType":"SPOT","instId":"OLD-USDT","last":"1","askPx":"","bidPx":"0.9","ts":"1797033600000"},
          {"instType":"SPOT","instId":"DEAD-USDT","last":"1","askPx":"0","bidPx":"0","ts":"1797033600000"},
          {"instType":"SWAP","instId":"BTC-USD-SWAP","last":"90000","askPx":"90001","bidPx":"89999","ts":"1797033600000"},
          {"instType":"SPOT","last":"1","askPx":"1","bidPx":"1"}
        ]}
        """;

    [Fact]
    public void Splits_instruments_and_skips_markets_without_both_prices()
    {
        using var doc = JsonDocument.Parse(Tickers);
        var tickers = OkxTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 90000.4m, 90000.6m),
            new Ticker("ETH", "BTC", 0.033m, 0.0331m),
            new Ticker("OKB", "USDC", 50.1m, 50.2m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v5/market/tickers", Tickers);
        var source = new OkxTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(3, tickers.Count);
        Assert.Equal("okx", source.Id);
        var req = Assert.Single(http.Requests);
        Assert.Equal(source.Url, req.Uri.ToString());
        Assert.Equal("SPOT", req.Query("instType"));
        Assert.False(req.Headers.ContainsKey("OK-ACCESS-KEY"));
        Assert.False(req.Headers.ContainsKey("OK-ACCESS-SIGN"));
    }

    [Fact]
    public async Task An_error_answer_is_not_an_empty_market_list()
    {
        var http = new FakeHttp().On("/api/v5/market/tickers", """{"code":"51000","msg":"Parameter instType error","data":[]}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => new OkxTickerSource().GetTickersAsync(http.Client()));
        Assert.Equal("51000", ex.Code);
    }
}
