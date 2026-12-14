using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.WhiteBit;

/// <summary>
/// The last price of every WhiteBIT market, from the public ticker. WhiteBIT has no call that returns the
/// best bid and ask of all markets at once, so the last trade stands in for both.
/// </summary>
public sealed class WhiteBitTickerSource : ITickerSource
{
    public string Id => "whitebit";
    public string DisplayName => "WhiteBIT";
    public string Url => "https://whitebit.com/api/v4/public/ticker";

    public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(Url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;
        // The public API reports its own failures as {"success":false,"message":...}.
        if (root.Bool("success") == false)
            throw new ExchangeApiException(ExchangeKind.WhiteBit, response.StatusCode, null, root.Str("message") is { Length: > 0 } message ? message : "The ticker request failed.");
        return Parse(root);
    }

    internal static IReadOnlyList<Ticker> Parse(JsonElement root)
    {
        var result = new List<Ticker>();
        if (root.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var market in root.EnumerateObject())
        {
            // Markets are named BASE_QUOTE. Perpetual futures share the list as BASE_PERP and are not spot.
            var parts = market.Name.Split('_');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0 || parts[1].Equals("PERP", StringComparison.OrdinalIgnoreCase))
                continue;
            var last = market.Value.Dec("last_price");
            // A market where trading is switched off keeps its old price.
            if (last is not > 0 || market.Value.Bool("isFrozen") == true)
                continue;
            result.Add(new Ticker(parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), last.Value, last.Value));
        }
        return result;
    }
}
