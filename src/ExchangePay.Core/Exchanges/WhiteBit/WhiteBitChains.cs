namespace ExchangePay.Core.Exchanges.WhiteBit;

/// <summary>
/// WhiteBIT's network codes. ERC20, TRC20, BEP20, ARBITRUM, OPTIMISM, BASE and the like are names the
/// network catalog already knows. Listed here are coins whose own ticker is the code of their one network;
/// a code nobody knows still gets a stable id of its own.
/// </summary>
internal static class WhiteBitChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["BTC"] = "bitcoin",
        ["LTC"] = "litecoin",
        ["DOGE"] = "dogecoin",
        ["ETH"] = "ethereum",
        ["TRX"] = "tron",
        ["SOL"] = "solana",
        ["XRP"] = "xrp",
        ["XLM"] = "stellar",
        ["BCH"] = "bitcoin-cash",
        ["ETC"] = "ethereum-classic",
        ["ADA"] = "cardano",
        ["ALGO"] = "algorand",
        ["XTZ"] = "tezos",
        ["ATOM"] = "cosmos",
        ["HBAR"] = "hedera",
        ["ZEC"] = "zcash",
        ["XMR"] = "monero",
        ["KAS"] = "kaspa",
        ["FIL"] = "filecoin",
        ["ICP"] = "internet-computer",
        ["VET"] = "vechain",
        ["APT"] = "aptos",
        ["EOS"] = "vaulta",
    });
}
