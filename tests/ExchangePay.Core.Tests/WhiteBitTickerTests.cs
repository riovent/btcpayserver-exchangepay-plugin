using System.Text.Json;
using ExchangePay.Core.Exchanges.WhiteBit;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class WhiteBitTickerTests
{
    private const string Tickers = """
        {
          "BTC_USDT": {"base_id":1,"quote_id":825,"last_price":"9164.09","quote_volume":"43341942.90416876","base_volume":"4723.286463","isFrozen":false,"change":"0.57"},
          "ETH_BTC": {"base_id":1027,"quote_id":1,"last_price":"0.033","quote_volume":"12","base_volume":"400","isFrozen":false,"change":"-1.2"},
          "sol_usdc": {"base_id":5426,"quote_id":3408,"last_price":"150.5","quote_volume":"1","base_volume":"1","isFrozen":false,"change":"0"},
          "HALT_USDT": {"base_id":2,"quote_id":825,"last_price":"1.5","quote_volume":"0","base_volume":"0","isFrozen":true,"change":"0"},
          "NEW_USDT": {"base_id":3,"quote_id":825,"last_price":"0","quote_volume":"0","base_volume":"0","isFrozen":false,"change":"0"},
          "BTC_PERP": {"base_id":1,"quote_id":0,"last_price":"9170","quote_volume":"5","base_volume":"5","isFrozen":false,"change":"0.5"},
          "A_B_C": {"last_price":"1","isFrozen":false},
          "NOPRICE_USDT": {"isFrozen":false}
        }
        """;

    [Fact]
    public void Uses_the_last_price_of_every_open_spot_market()
    {
        using var doc = JsonDocument.Parse(Tickers);
        var tickers = WhiteBitTickerSource.Parse(doc.RootElement);
        // The call has no bid and ask, so the last trade stands in for both.
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 9164.09m, 9164.09m),
            new Ticker("ETH", "BTC", 0.033m, 0.033m),
            new Ticker("SOL", "USDC", 150.5m, 150.5m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v4/public/ticker", Tickers);
        var source = new WhiteBitTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(3, tickers.Count);
        Assert.Equal("whitebit", source.Id);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(source.Url, req.Uri.ToString());
        Assert.False(req.Headers.ContainsKey("X-TXC-APIKEY"));
        Assert.False(req.Headers.ContainsKey("X-TXC-SIGNATURE"));
    }

    [Fact]
    public async Task An_error_answer_is_not_an_empty_market_list()
    {
        var http = new FakeHttp().On("/api/v4/public/ticker", """{"success":false,"message":"ERROR MESSAGE","params":[]}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => new WhiteBitTickerSource().GetTickersAsync(http.Client()));
        Assert.Equal("ERROR MESSAGE", ex.ExchangeMessage);
    }
}
