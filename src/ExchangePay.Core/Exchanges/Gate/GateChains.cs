namespace ExchangePay.Core.Exchanges.Gate;

/// <summary>
/// Gate's network codes (the upper-case "chain" of the wallet calls). Only codes that differ from the common
/// names in the network catalog are listed; the rest resolve there, and a code nobody knows still gets a
/// stable id of its own.
/// </summary>
internal static class GateChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["BTC"] = "bitcoin",
        ["ETH"] = "ethereum",
        ["TRX"] = "tron",
        ["BSC"] = "bsc",
        ["OPBNB"] = "opbnb",
        ["MATIC"] = "polygon",
        ["ARBEVM"] = "arbitrum",
        ["OPETH"] = "optimism",
        ["BASEEVM"] = "base",
        ["AVAX_C"] = "avalanche-c",
        ["LINEAETH"] = "linea",
        ["ZKSERA"] = "zksync-era",
        ["KAVAEVM"] = "kava-evm",
        ["SOL"] = "solana",
        // Gate's code for The Open Network. A second code, "TON", is the same network and resolves by name.
        ["GRAM"] = "ton",
        ["XPL"] = "plasma",
        ["APT"] = "aptos",
        ["BERA"] = "berachain",
        ["LTC"] = "litecoin",
        ["DOGE"] = "dogecoin",
        ["BCH"] = "bitcoin-cash",
        ["ETC"] = "ethereum-classic",
        ["XRP"] = "xrp",
        ["XLM"] = "stellar",
        ["ADA"] = "cardano",
        ["DOT"] = "polkadot",
        ["KSM"] = "kusama",
        ["ATOM"] = "cosmos",
        ["ALGO"] = "algorand",
        ["XTZ"] = "tezos",
        ["HBAR"] = "hedera",
        ["EOS"] = "vaulta",
        ["ZEC"] = "zcash",
        ["DASH"] = "dash",
        ["XMR"] = "monero",
        ["FIL"] = "filecoin",
        ["ICP"] = "internet-computer",
        ["KAS"] = "kaspa",
        ["VET"] = "vechain",
        ["EGLD"] = "multiversx",
        ["STX"] = "stacks",
        ["INJ"] = "injective",
        ["TIA"] = "celestia",
        ["OSMO"] = "osmosis",
        // Left to the fallback on purpose: "AVAX" and "CRO" each name one of two networks, and which one is
        // not documented.
    });
}
