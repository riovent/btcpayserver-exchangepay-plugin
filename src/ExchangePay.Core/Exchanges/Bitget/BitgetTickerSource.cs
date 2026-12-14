using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Bitget;

/// <summary>Best bid and ask of every Bitget spot market, from the public market-data call.</summary>
public sealed class BitgetTickerSource : ITickerSource
{
    // Symbols come without a separator (ETHUSDT), so the quote is cut off the end. A market quoted in
    // anything else is left out rather than split at a guess.
    private static readonly string[] Quotes = ["USDT", "USDC", "USDE", "EUR", "BRL", "TRY", "GBP", "BTC", "ETH"];

    public string Id => "bitget";
    public string DisplayName => "Bitget";
    public string Url => "https://api.bitget.com/api/v2/spot/market/tickers";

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
        // An error can come with HTTP 200 and a code. Without this check it would read as "no markets".
        if (root.Str("code") is { } code && code != "00000")
            throw new ExchangeApiException(ExchangeKind.Bitget, null, code, root.Str("msg") ?? "The ticker request failed.");
        var result = new List<Ticker>();
        foreach (var item in root.Arr("data"))
        {
            var symbol = item.Str("symbol");
            var bid = item.Dec("bidPr");
            var ask = item.Dec("askPr");
            // A market without orders on one side reports zero there.
            if (string.IsNullOrEmpty(symbol) || bid is not > 0 || ask is not > 0)
                continue;
            symbol = symbol.ToUpperInvariant();
            var quote = Quotes.FirstOrDefault(q => symbol.Length > q.Length && symbol.EndsWith(q, StringComparison.Ordinal));
            if (quote is null)
                continue;
            result.Add(new Ticker(symbol[..^quote.Length], quote, bid.Value, ask.Value));
        }
        return result;
    }
}
