using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Coinbase;

/// <summary>Best bid and ask of every Coinbase spot market, from the public product list of Advanced Trade.</summary>
public sealed class CoinbaseTickerSource : ITickerSource
{
    // The list comes whole in one answer. Should Coinbase start to cut it into pages they are followed,
    // but not without end.
    private const int MaxPages = 20;

    public string Id => "coinbase";
    public string DisplayName => "Coinbase";
    public string Url => "https://api.coinbase.com/api/v3/brokerage/market/products?product_type=SPOT";

    public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        var result = new List<Ticker>();
        var url = Url;
        for (var page = 0; page < MaxPages; page++)
        {
            var (tickers, cursor) = await PublicAnswer.ReadAsync(http, url, root => (Parse(root), NextCursor(root)), cancellationToken).ConfigureAwait(false);
            result.AddRange(tickers);
            if (string.IsNullOrEmpty(cursor))
                break;
            url = Url + "&cursor=" + Uri.EscapeDataString(cursor);
        }
        return result;
    }

    /// <summary>Where the next page of the list starts, or null when the answer is the last page.</summary>
    private static string? NextCursor(JsonElement root) =>
        root.Obj("pagination") is { } pagination && pagination.Bool("has_next") == true ? pagination.Str("next_cursor") : null;

    internal static IReadOnlyList<Ticker> Parse(JsonElement root)
    {
        var result = new List<Ticker>();
        foreach (var product in root.Arr("products"))
        {
            if (product.Str("product_type") is { Length: > 0 } type && type != "SPOT")
                continue;
            // Markets that are switched off or closed for trading keep their last prices.
            if (product.Bool("is_disabled") == true || product.Bool("trading_disabled") == true || product.Bool("view_only") == true)
                continue;
            var bid = product.Number("best_bid_price");
            var ask = product.Number("best_ask_price");
            if (bid is not > 0 || ask is not > 0)
                continue;

            var baseAsset = product.Str("base_currency_id");
            var quote = product.Str("quote_currency_id");
            if (string.IsNullOrEmpty(baseAsset) || string.IsNullOrEmpty(quote))
            {
                // "BTC-USD".
                var id = product.Str("product_id") ?? "";
                var dash = id.IndexOf('-');
                if (dash <= 0 || dash == id.Length - 1)
                    continue;
                baseAsset = id[..dash];
                quote = id[(dash + 1)..];
            }
            result.Add(new Ticker(baseAsset.ToUpperInvariant(), quote.ToUpperInvariant(), bid.Value, ask.Value));
        }
        return result;
    }
}
