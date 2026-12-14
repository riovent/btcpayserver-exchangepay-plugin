using System.Globalization;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>Best bid and ask of every Kraken spot market, from the public ticker without a pair filter.</summary>
public sealed class KrakenTickerSource : ITickerSource
{
    public string Id => "kraken";
    public string DisplayName => "Kraken";
    // assetVersion=1 makes Kraken name the markets "BTC/USD". The default names (XXBTZUSD, ETHUSDT) have no
    // separator and no fixed length, so base and quote could not be told apart.
    public string Url => "https://api.kraken.com/0/public/Ticker?assetVersion=1";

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
        // Kraken answers HTTP 200 with its errors in the body.
        if (KrakenClient.FirstError(root) is { } error)
            throw new ExchangeApiException(ExchangeKind.Kraken, null, error, "The public ticker request failed.");

        var result = new List<Ticker>();
        if (root.Obj("result") is not { ValueKind: JsonValueKind.Object } markets)
            return result;
        foreach (var market in markets.EnumerateObject())
        {
            if (SplitPair(market.Name) is not var (baseAsset, quote))
                continue;
            // "a" and "b" are [price, whole lot volume, lot volume].
            var bid = FirstNumber(market.Value, "b");
            var ask = FirstNumber(market.Value, "a");
            if (bid is not > 0 || ask is not > 0)
                continue;
            result.Add(new Ticker(baseAsset, quote, bid.Value, ask.Value));
        }
        return result;
    }

    /// <summary>Base and quote of a market name, in canonical codes. Null when the name cannot be split safely.</summary>
    internal static (string Base, string Quote)? SplitPair(string name)
    {
        // Names with a dot are markets of staked or tokenized variants, not of the asset itself.
        if (name.Contains('.'))
            return null;
        var slash = name.IndexOf('/');
        if (slash > 0 && slash < name.Length - 1)
            return (KrakenAssets.ToCanonical(name[..slash]), KrakenAssets.ToCanonical(name[(slash + 1)..]));

        // An answer in the old naming after all: only the eight-letter names made of two prefixed codes
        // (XXBTZUSD) can be split without guessing.
        if (name.Length == 8 && KrakenAssets.IsLegacyCode(name[..4]) && KrakenAssets.IsLegacyCode(name[4..]))
            return (KrakenAssets.ToCanonical(name[..4]), KrakenAssets.ToCanonical(name[4..]));
        return null;
    }

    private static decimal? FirstNumber(JsonElement market, string name)
    {
        var first = market.Arr(name).FirstOrDefault();
        var text = first.ValueKind switch
        {
            JsonValueKind.String => first.GetString(),
            JsonValueKind.Number => first.GetRawText(),
            _ => null
        };
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
