using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Okx;

/// <summary>Best bid and ask of every OKX spot market, from the public market-data call.</summary>
public sealed class OkxTickerSource : ITickerSource
{
    public string Id => "okx";
    public string DisplayName => "OKX";
    public string Url => "https://openapi.okx.com/api/v5/market/tickers?instType=SPOT";

    public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(Url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;
        // OKX reports failures with HTTP 200 and a non-zero code; an empty list must not pass for "no markets".
        if (root.Str("code") is { } code && code != "0")
            throw new ExchangeApiException(ExchangeKind.Okx, response.StatusCode, code, root.Str("msg") is { Length: > 0 } msg ? msg : "The ticker request failed.");
        return Parse(root);
    }

    internal static IReadOnlyList<Ticker> Parse(JsonElement root)
    {
        var result = new List<Ticker>();
        foreach (var item in root.Arr("data"))
        {
            // Spot instruments are named BASE-QUOTE.
            var parts = item.Str("instId")?.Split('-');
            var bid = item.Dec("bidPx");
            var ask = item.Dec("askPx");
            // Markets without a quote on one side report an empty price.
            if (parts is not { Length: 2 } || parts[0].Length == 0 || parts[1].Length == 0 || bid is not > 0 || ask is not > 0)
                continue;
            result.Add(new Ticker(parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), bid.Value, ask.Value));
        }
        return result;
    }
}
