using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Binance;

/// <summary>Best bid and ask of every Binance spot market, from the public market-data host.</summary>
public sealed class BinanceTickerSource : ITickerSource
{
    // Symbols come without a separator (ETHUSDT). Longer quotes first so FDUSD is not read as USD.
    private static readonly string[] Quotes = ["FDUSD", "USDT", "USDC", "EUR", "TRY", "BTC", "ETH"];

    public string Id => "binance";
    public string DisplayName => "Binance";
    public string Url => "https://data-api.binance.vision/api/v3/ticker/bookTicker";

    public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(Url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Parse(doc.RootElement);
    }

    internal static IReadOnlyList<Ticker> Parse(JsonElement root)
    {
        var result = new List<Ticker>();
        foreach (var item in root.Items())
        {
            var symbol = item.Str("symbol");
            var bid = item.Dec("bidPrice");
            var ask = item.Dec("askPrice");
            // Halted markets report zero on both sides.
            if (string.IsNullOrEmpty(symbol) || bid is not > 0 || ask is not > 0)
                continue;
            var quote = Quotes.FirstOrDefault(q => symbol.Length > q.Length && symbol.EndsWith(q, StringComparison.Ordinal));
            if (quote is null)
                continue;
            result.Add(new Ticker(symbol[..^quote.Length], quote, bid.Value, ask.Value));
        }
        return result;
    }
}
