namespace ExchangePay.Core.Rates;

/// <summary>Best bid and ask of one spot market.</summary>
/// <param name="Base">Canonical code of the asset being priced, for example ETH.</param>
/// <param name="Quote">Canonical code of the asset the price is in, for example USDT.</param>
public sealed record Ticker(string Base, string Quote, decimal Bid, decimal Ask);

/// <summary>The public spot prices of an exchange. No API key involved.</summary>
public interface ITickerSource
{
    /// <summary>Lower-case id, the same as the exchange's <see cref="Exchanges.ExchangeDescriptor.Id"/>.</summary>
    string Id { get; }
    string DisplayName { get; }
    /// <summary>The address the prices come from, shown to the merchant.</summary>
    string Url { get; }

    /// <summary>Every spot market with a usable bid and ask, in one request.</summary>
    Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default);
}
