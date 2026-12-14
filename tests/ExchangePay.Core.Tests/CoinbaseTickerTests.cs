using System.Text.Json;
using ExchangePay.Core.Exchanges.Coinbase;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

public class CoinbaseTickerTests
{
    private static string Product(string id, string bid, string ask, string extra = "") =>
        $$"""{"product_id":"{{id}}","price":"1","base_currency_id":"{{id.Split('-')[0]}}","quote_currency_id":"{{id.Split('-')[1]}}","product_type":"SPOT","is_disabled":false,"trading_disabled":false,"view_only":false,"best_bid_price":"{{bid}}","best_ask_price":"{{ask}}"{{extra}}}""";

    [Fact]
    public void Reads_bid_and_ask_and_skips_markets_that_are_closed_or_empty()
    {
        using var doc = JsonDocument.Parse($$"""
            {"products":[
              {{Product("BTC-USD", "90000.01", "90000.02")}},
              {{Product("ETH-USDC", "3000.1", "3000.2")}},
              {"product_id":"SOL-EUR","price":"140","product_type":"SPOT","best_bid_price":"139.9","best_ask_price":"140.1"},
              {{Product("OLD-USD", "0", "0")}},
              {{Product("EMPTY-USD", "", "")}},
              {"product_id":"NOBOOK-USD","price":"2","base_currency_id":"NOBOOK","quote_currency_id":"USD","product_type":"SPOT"},
              {"product_id":"OFF-USD","price":"2","base_currency_id":"OFF","quote_currency_id":"USD","product_type":"SPOT","is_disabled":true,"best_bid_price":"1.9","best_ask_price":"2.1"},
              {"product_id":"HALT-USD","price":"2","base_currency_id":"HALT","quote_currency_id":"USD","product_type":"SPOT","trading_disabled":true,"best_bid_price":"1.9","best_ask_price":"2.1"},
              {"product_id":"VIEW-USD","price":"2","base_currency_id":"VIEW","quote_currency_id":"USD","product_type":"SPOT","view_only":true,"best_bid_price":"1.9","best_ask_price":"2.1"},
              {"product_id":"BIT-26DEC26-CDE","price":"90000","base_currency_id":"","quote_currency_id":"USD","product_type":"FUTURE","best_bid_price":"90000","best_ask_price":"90001"}
            ],"num_products":10}
            """);
        var tickers = CoinbaseTickerSource.Parse(doc.RootElement);
        Assert.Equal(
        [
            new Ticker("BTC", "USD", 90000.01m, 90000.02m),
            new Ticker("ETH", "USDC", 3000.1m, 3000.2m),
            new Ticker("SOL", "EUR", 139.9m, 140.1m)
        ], tickers);
    }

    [Fact]
    public async Task Reads_the_public_endpoint_without_a_key()
    {
        var http = new FakeHttp().On("/api/v3/brokerage/market/products", $$"""{"products":[{{Product("SOL-USDT", "150", "150.1")}}],"num_products":1}""");
        var source = new CoinbaseTickerSource();
        var tickers = await source.GetTickersAsync(http.Client());

        Assert.Equal(new Ticker("SOL", "USDT", 150m, 150.1m), Assert.Single(tickers));
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.coinbase.com", req.Uri.Host);
        Assert.Equal("SPOT", req.Query("product_type"));
        Assert.False(req.Headers.ContainsKey("Authorization"));
        Assert.Equal("coinbase", source.Id);
    }

    [Fact]
    public async Task Follows_the_cursor_when_the_list_comes_in_pages()
    {
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("cursor=")
            ? $$"""{"products":[{{Product("ETH-USD", "3000", "3001")}}],"pagination":{"next_cursor":"","has_next":false} }"""
            : $$"""{"products":[{{Product("BTC-USD", "90000", "90001")}}],"pagination":{"next_cursor":"page 2","has_next":true} }""");
        var tickers = await new CoinbaseTickerSource().GetTickersAsync(http.Client());

        Assert.Equal(["BTC", "ETH"], tickers.Select(t => t.Base));
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("page 2", http.Requests[1].Query("cursor"));
        Assert.Equal("SPOT", http.Requests[1].Query("product_type"));
    }
}
