using System.Globalization;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Gate;

/// <summary>Best bid and ask of every Gate spot market, from the public ticker list.</summary>
public sealed class GateTickerSource : ITickerSource
{
    public string Id => "gate";
    public string DisplayName => "Gate";
    public string Url => "https://api.gateio.ws/api/v4/spot/tickers";

    public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Add("Accept", "application/json");
        return await PublicAnswer.ReadAsync(http, request, (root, _) => Parse(root), cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<Ticker> Parse(JsonElement root)
    {
        var result = new List<Ticker>();
        foreach (var item in root.Items())
        {
            var pair = item.Str("currency_pair");
            // Markets are written BASE_QUOTE. A quote never holds an underscore, so the last one separates the two.
            var split = pair?.LastIndexOf('_') ?? -1;
            if (pair is null || split <= 0 || split == pair.Length - 1)
                continue;
            // A market without orders on one side reports an empty text or zero there.
            if (Price(item.Str("highest_bid")) is not { } bid || Price(item.Str("lowest_ask")) is not { } ask)
                continue;
            result.Add(new Ticker(pair[..split].ToUpperInvariant(), pair[(split + 1)..].ToUpperInvariant(), bid, ask));
        }
        return result;
    }

    private static decimal? Price(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
}
