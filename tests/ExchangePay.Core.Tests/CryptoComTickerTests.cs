using System.Text.Json;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class CryptoComTickerTests
{
    [Fact]
    public void Keeps_spot_markets_and_skips_contracts_and_empty_books()
    {
        using var doc = JsonDocument.Parse("""
            {"id":-1,"method":"public/get-tickers","code":0,"result":{"data":[
              {"i":"BTC_USDT","h":"91000.5","l":"89000","a":"90000.1","v":"1200.5","vv":"108000000","c":"0.012","b":"90000.00","k":"90000.10","oi":"0","t":1765540800000},
              {"i":"CRO_USD","h":"0.11","l":"0.10","a":"0.105","v":"5000000","vv":"525000","c":"-0.01","b":"0.1049","k":"0.1051","t":1765540800000},
              {"i":"BTCUSD-PERP","h":"91000","l":"89000","a":"90010","v":"800","vv":"72000000","c":"0.01","b":"90009","k":"90011","oi":"1200","t":1765540800000},
              {"i":"BTCUSD-270326","h":"92000","l":"90000","a":"91000","v":"10","vv":"910000","c":"0.01","b":"90990","k":"91010","oi":"50","t":1765540800000},
              {"i":"OLD_USDT","h":"1","l":"1","a":null,"v":"0","vv":"0","c":null,"b":null,"k":null,"t":1765540800000},
              {"i":"HALF_USDT","h":"1","l":"1","a":"1","v":"0","vv":"0","c":"0","b":"0.9","k":"0","t":1765540800000},
              {"i":"NOSEPARATOR","b":"1","k":"1"}
            ]}}
            """);
        var tickers = CryptoComTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USDT", 90000.00m, 90000.10m),
            new Ticker("CRO", "USD", 0.1049m, 0.1051m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/exchange/v1/public/get-tickers",
            """{"id":-1,"method":"public/get-tickers","code":0,"result":{"data":[{"i":"SOL_USDT","b":"150","k":"150.1","t":1765540800000}]}}""");
        var source = new CryptoComTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());
        Assert.Equal(new Ticker("SOL", "USDT", 150m, 150.1m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal(source.Url, req.Uri.AbsoluteUri);
        Assert.Equal("", req.Body);
        Assert.Equal("cryptocom", source.Id);
    }
}
