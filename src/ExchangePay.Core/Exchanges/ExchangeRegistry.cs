using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Exchanges.Bitget;
using ExchangePay.Core.Exchanges.Bitstamp;
using ExchangePay.Core.Exchanges.Bybit;
using ExchangePay.Core.Exchanges.Coinbase;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Exchanges.Kraken;
using ExchangePay.Core.Exchanges.KuCoin;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Exchanges;

/// <summary>Every exchange the library can talk to.</summary>
public static class ExchangeRegistry
{
    public static IReadOnlyList<ExchangeDescriptor> All { get; } =
    [
        BinanceExchange.Descriptor,
        OkxExchange.Descriptor,
        BybitExchange.Descriptor,
        GateExchange.Descriptor,
        KuCoinExchange.Descriptor,
        KrakenExchange.Descriptor,
        CoinbaseExchange.Descriptor,
        CryptoComExchange.Descriptor,
        WhiteBitExchange.Descriptor,
        BitstampExchange.Descriptor,
        BitgetExchange.Descriptor,
    ];

    private static readonly Dictionary<string, ExchangeDescriptor> ById =
        All.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

    public static ExchangeDescriptor Get(ExchangeKind kind) =>
        All.FirstOrDefault(d => d.Kind == kind) ?? throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported exchange.");

    public static ExchangeDescriptor? Find(string? id) =>
        id is not null && ById.TryGetValue(id.Trim(), out var descriptor) ? descriptor : null;

    public static IExchangeClient CreateClient(HttpClient http, ExchangeConnectionOptions options, TimeProvider? time = null) =>
        Get(options.Exchange).CreateClient(http, options, time ?? TimeProvider.System);
}
