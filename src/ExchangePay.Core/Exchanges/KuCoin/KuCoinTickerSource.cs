using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.KuCoin;

/// <summary>Best bid and ask of every KuCoin spot market, from the public "all tickers" call.</summary>
public sealed class KuCoinTickerSource : ITickerSource
{
    public string Id => "kucoin";
    public string DisplayName => "KuCoin";
    public string Url => "https://api.kucoin.com/api/v1/market/allTickers";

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
        // KuCoin reports its errors with HTTP 200 and a code other than 200000.
        if (root.Str("code") is { } code && code != "200000")
            throw new HttpRequestException($"KuCoin answered the ticker request with code {code}.");
        var result = new List<Ticker>();
        foreach (var item in (root.Obj("data") ?? default).Arr("ticker"))
        {
            // "symbol" is the market's fixed code (BTC-USDT); "symbolName" follows renames and is only a label.
            var parts = item.Str("symbol")?.Split('-');
            var bid = item.Dec("buy");
            var ask = item.Dec("sell");
            // A market without orders on one side reports null or zero there.
            if (parts is not { Length: 2 } || parts[0].Length == 0 || parts[1].Length == 0 || bid is not > 0 || ask is not > 0)
                continue;
            result.Add(new Ticker(parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), bid.Value, ask.Value));
        }
        return result;
    }
}
