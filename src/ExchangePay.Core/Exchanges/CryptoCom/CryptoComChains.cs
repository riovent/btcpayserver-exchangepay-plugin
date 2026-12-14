namespace ExchangePay.Core.Exchanges.CryptoCom;

/// <summary>
/// Crypto.com Exchange network codes (network_id). Only codes that differ from the common names in the
/// network catalog are listed. Crypto.com publishes no list of its codes, so only codes whose meaning is
/// beyond doubt are here; anything else keeps the exchange's own name under a derived id.
/// </summary>
internal static class CryptoComChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["ETH"] = "ethereum",
        // CRO is the coin's own chain (addresses with a memo); the EVM chain is CRONOS, which the catalog knows.
        ["CRO"] = "cronos-pos",
        ["SOL"] = "solana",
        ["ARB"] = "arbitrum",
        ["OP"] = "optimism",
        ["MATIC"] = "polygon",
        ["POL"] = "polygon",
        ["APT"] = "aptos",
        ["LTC"] = "litecoin",
        ["DOGE"] = "dogecoin",
        ["BCH"] = "bitcoin-cash",
        ["ETC"] = "ethereum-classic",
        ["XRP"] = "xrp",
        ["XLM"] = "stellar",
        ["ADA"] = "cardano",
        ["ALGO"] = "algorand",
        ["XTZ"] = "tezos",
        ["HBAR"] = "hedera",
        ["ATOM"] = "cosmos",
    });
}
