using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Bitstamp;

/// <summary>Best bid and ask of every Bitstamp spot market, from the public list of all tickers.</summary>
public sealed class BitstampTickerSource : ITickerSource
{
    public string Id => "bitstamp";
    public string DisplayName => "Bitstamp";
    public string Url => "https://www.bitstamp.net/api/v2/ticker/";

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
            // Pairs are written with a slash (BTC/USD).
            var pair = item.Str("pair") ?? item.Str("market");
            var bid = item.Dec("bid");
            var ask = item.Dec("ask");
            if (string.IsNullOrEmpty(pair) || bid is not > 0 || ask is not > 0)
                continue;
            // Bitstamp also lists perpetual contracts; only spot prices convert an invoice amount.
            if (item.Str("market_type") is { Length: > 0 } type && !type.Equals("SPOT", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = pair.Split('/');
            if (parts.Length != 2 || !IsCode(parts[0]) || !IsCode(parts[1]))
                continue;
            result.Add(new Ticker(parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), bid.Value, ask.Value));
        }
        return result;
    }

    // A code with anything but letters and digits is not a spot asset (BTC/USD-PERP).
    private static bool IsCode(string s) => s.Length > 0 && s.All(char.IsAsciiLetterOrDigit);
}
