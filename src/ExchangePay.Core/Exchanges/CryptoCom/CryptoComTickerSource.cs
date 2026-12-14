using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.CryptoCom;

/// <summary>Best bid and ask of every Crypto.com Exchange spot market, from the public ticker list.</summary>
public sealed class CryptoComTickerSource : ITickerSource
{
    public string Id => "cryptocom";
    public string DisplayName => "Crypto.com Exchange";
    public string Url => "https://api.crypto.com/exchange/v1/public/get-tickers";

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
        foreach (var item in (root.Obj("result") ?? default).Arr("data"))
        {
            // i instrument, b best bid, k best ask. Bid and ask are null on an empty book.
            var instrument = item.Str("i");
            var bid = item.Dec("b");
            var ask = item.Dec("k");
            if (string.IsNullOrEmpty(instrument) || bid is not > 0 || ask is not > 0)
                continue;
            // The list mixes spot (BTC_USDT) with perpetuals and futures (BTCUSD-PERP, BTCUSD-270326).
            if (instrument.Contains('-'))
                continue;
            var parts = instrument.Split('_');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                continue;
            result.Add(new Ticker(parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), bid.Value, ask.Value));
        }
        return result;
    }
}
