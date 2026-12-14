using System.Text.Json;
using ExchangePay.Core.Exchanges.Bybit;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class BybitTickerTests
{
    // The spot example of Bybit's tickers page.
    private const string Official = """
        {"retCode":0,"retMsg":"OK","result":{"category":"spot","list":[
          {"symbol":"BTCUSDT","bid1Price":"20517.96","bid1Size":"2","ask1Price":"20527.77","ask1Size":"1.862172","lastPrice":"20533.13",
           "prevPrice24h":"20393.48","price24hPcnt":"0.0068","highPrice24h":"21128.12","lowPrice24h":"20318.89",
           "turnover24h":"243765620.65899866","volume24h":"11801.27771","usdIndexPrice":"20784.12009279"}
        ]},"retExtInfo":{},"time":1673859087947}
        """;

    [Fact]
    public void Splits_symbols_and_skips_markets_without_a_price()
    {
        using var doc = JsonDocument.Parse("""
            {"retCode":0,"retMsg":"OK","result":{"category":"spot","list":[
              {"symbol":"BTCUSDT","bid1Price":"20517.96","bid1Size":"2","ask1Price":"20527.77","ask1Size":"1.862172"},
              {"symbol":"ETHUSDC","bid1Price":"3000.1","bid1Size":"1","ask1Price":"3000.2","ask1Size":"1"},
              {"symbol":"ETHBTC","bid1Price":"0.033","bid1Size":"1","ask1Price":"0.0331","ask1Size":"1"},
              {"symbol":"USDEUSDT","bid1Price":"0.9995","bid1Size":"1","ask1Price":"0.9996","ask1Size":"1"},
              {"symbol":"USDTEUR","bid1Price":"0.92","bid1Size":"1","ask1Price":"0.921","ask1Size":"1"},
              {"symbol":"USDTTRY","bid1Price":"41.5","bid1Size":"1","ask1Price":"41.6","ask1Size":"1"},
              {"symbol":"OLDUSDT","bid1Price":"0","bid1Size":"0","ask1Price":"0","ask1Size":"0"},
              {"symbol":"NEWUSDT","bid1Price":"","bid1Size":"","ask1Price":"1.2","ask1Size":"5"},
              {"symbol":"ONEUSDT","bid1Price":"0.5","bid1Size":"1"},
              {"symbol":"USDT","bid1Price":"1","bid1Size":"1","ask1Price":"1","ask1Size":"1"},
              {"symbol":"ABCXYZ","bid1Price":"1","bid1Size":"1","ask1Price":"1","ask1Size":"1"}
            ]},"retExtInfo":{},"time":1673859087947}
            """);
        var tickers = BybitTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 20517.96m, 20527.77m),
            new Ticker("ETH", "USDC", 3000.1m, 3000.2m),
            new Ticker("ETH", "BTC", 0.033m, 0.0331m),
            new Ticker("USDE", "USDT", 0.9995m, 0.9996m),
            new Ticker("USDT", "EUR", 0.92m, 0.921m),
            new Ticker("USDT", "TRY", 41.5m, 41.6m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_in_one_request_without_a_key()
    {
        var http = new FakeHttp().On("/v5/market/tickers", Official);
        var source = new BybitTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(new Ticker("BTC", "USDT", 20517.96m, 20527.77m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.Equal(new Uri(source.Url), req.Uri);
        Assert.Equal("api.bybit.com", req.Uri.Host);
        Assert.Equal("spot", req.Query("category"));
        Assert.DoesNotContain(req.Headers.Keys, h => h.StartsWith("X-BAPI", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("bybit", source.Id);
    }

    [Fact]
    public void An_error_answer_is_not_read_as_an_empty_market_list()
    {
        using var doc = JsonDocument.Parse("""{"retCode":10001,"retMsg":"params error: Category is invalid","result":{},"retExtInfo":{},"time":1}""");
        var ex = Assert.Throws<ExchangeApiException>(() => BybitTickerSource.Parse(doc.RootElement));
        Assert.Equal(ExchangeKind.Bybit, ex.Exchange);
        Assert.Equal("10001", ex.Code);
    }
}
