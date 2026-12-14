using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Bybit;

/// <summary>Best bid and ask of every Bybit spot market, from the public market-data call.</summary>
public sealed class BybitTickerSource : ITickerSource
{
    // Symbols come without a separator (ETHUSDT), so the quote is cut off the end. A market quoted in
    // anything else is left out rather than split at a guess.
    private static readonly string[] Quotes = ["USDT", "USDC", "USDE", "EUR", "BRL", "PLN", "TRY", "DAI", "BTC", "ETH"];

    public string Id => "bybit";
    public string DisplayName => "Bybit";
    public string Url => "https://api.bybit.com/v5/market/tickers?category=spot";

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
        // An error comes with HTTP 200 and a non-zero code. Without this check it would read as "no markets".
        if (root.Str("retCode") is { } code && code != "0")
            throw new ExchangeApiException(ExchangeKind.Bybit, null, code, root.Str("retMsg") ?? "The ticker request failed.");
        var result = new List<Ticker>();
        foreach (var item in root.Obj("result")?.Arr("list") ?? [])
        {
            var symbol = item.Str("symbol");
            var bid = item.Dec("bid1Price");
            var ask = item.Dec("ask1Price");
            // A market without orders on one side has no usable price.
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
