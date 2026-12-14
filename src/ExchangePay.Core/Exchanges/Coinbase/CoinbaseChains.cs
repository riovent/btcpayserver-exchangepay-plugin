namespace ExchangePay.Core.Exchanges.Coinbase;

/// <summary>
/// Coinbase names networks in lower case ("ethereum", "polygon", "base"). Most of them already read like
/// the canonical id; only the ones that do not are listed.
/// </summary>
internal static class CoinbaseChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        // Coinbase's own names for these ids are "Avalanche C-Chain" and "HyperEVM".
        ["avacchain"] = "avalanche-c",
        ["hyperliquid"] = "hyperevm",
        ["ethereumclassic"] = "ethereum-classic",
    });
}
