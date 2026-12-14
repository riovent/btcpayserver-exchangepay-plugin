using System.Text.Json;
using ExchangePay.Core.Exchanges.Bitget;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class BitgetTickerTests
{
    // The example of Bitget's tickers page. Its market has no orders, so both prices are zero.
    private const string OfficialRow = """
        {"symbol":"BTCUSDT","high24h":"37775.65","open":"35134.2","low24h":"34413.1","lastPr":"34413.1","quoteVolume":"0","baseVolume":"0",
         "usdtVolume":"0","bidPr":"0","askPr":"0","bidSz":"0.0663","askSz":"0.0119","openUtc":"23856.72","ts":"1625125755277",
         "changeUtc24h":"0.00301","change24h":"0.00069"}
        """;

    private static string Ok(params string[] rows) =>
        $$"""{"code":"00000","msg":"success","requestTime":1695808949356,"data":[{{string.Join(",", rows)}}]}""";

    [Fact]
    public void Splits_symbols_and_skips_markets_without_a_price()
    {
        using var doc = JsonDocument.Parse(Ok(
            OfficialRow,
            """{"symbol":"ETHUSDT","bidPr":"3000.1","askPr":"3000.2","bidSz":"1","askSz":"1"}""",
            """{"symbol":"BTCUSDC","bidPr":"90000","askPr":"90001","bidSz":"1","askSz":"1"}""",
            """{"symbol":"ETHBTC","bidPr":"0.033","askPr":"0.0331","bidSz":"1","askSz":"1"}""",
            """{"symbol":"USDTEUR","bidPr":"0.92","askPr":"0.921","bidSz":"1","askSz":"1"}""",
            """{"symbol":"btcgbp","bidPr":"70000","askPr":"70010","bidSz":"1","askSz":"1"}""",
            """{"symbol":"NEWUSDT","bidPr":"","askPr":"1.2","bidSz":"","askSz":"5"}""",
            """{"symbol":"ONEUSDT","bidPr":"0.5","bidSz":"1"}""",
            """{"symbol":"USDT","bidPr":"1","askPr":"1","bidSz":"1","askSz":"1"}""",
            """{"symbol":"ABCXYZ","bidPr":"1","askPr":"1","bidSz":"1","askSz":"1"}"""));
        var tickers = BitgetTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("ETH", "USDT", 3000.1m, 3000.2m),
            new Ticker("BTC", "USDC", 90000m, 90001m),
            new Ticker("ETH", "BTC", 0.033m, 0.0331m),
            new Ticker("USDT", "EUR", 0.92m, 0.921m),
            new Ticker("BTC", "GBP", 70000m, 70010m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_in_one_request_without_a_key()
    {
        var http = new FakeHttp().On("/api/v2/spot/market/tickers",
            Ok(OfficialRow, """{"symbol":"SOLUSDT","bidPr":"150","askPr":"150.1","bidSz":"1","askSz":"1"}"""));
        var source = new BitgetTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(new Ticker("SOL", "USDT", 150m, 150.1m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.Equal(new Uri(source.Url), req.Uri);
        Assert.Equal("api.bitget.com", req.Uri.Host);
        // No symbol filter: every market in one request.
        Assert.Equal("", req.Uri.Query);
        Assert.DoesNotContain(req.Headers.Keys, h => h.StartsWith("ACCESS-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("bitget", source.Id);
    }

    [Fact]
    public void An_error_answer_is_not_read_as_an_empty_market_list()
    {
        using var doc = JsonDocument.Parse("""{"code":"40034","msg":"Parameter does not exist","requestTime":1,"data":null}""");
        var ex = Assert.Throws<ExchangeApiException>(() => BitgetTickerSource.Parse(doc.RootElement));
        Assert.Equal(ExchangeKind.Bitget, ex.Exchange);
        Assert.Equal("40034", ex.Code);
    }
}
