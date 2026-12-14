namespace ExchangePay.Core.Exchanges.Bitget;

/// <summary>
/// Bitget's network codes. It names the big token networks by their standard (ERC20, TRC20, BEP20), a
/// coin's own network by the coin (ETH, TRX), and some networks in a spelling of its own (AVAXC-Chain).
/// Only codes that differ from the common names in the network catalog are listed; the rest resolve there,
/// whatever their case, and a code nobody knows still gets a stable id of its own.
/// </summary>
internal static class BitgetChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["ETH"] = "ethereum",
        ["TRX"] = "tron",
        ["SOL"] = "solana",
        ["AVAXC-Chain"] = "avalanche-c",
        ["C-Chain"] = "avalanche-c",
        ["ATOM"] = "cosmos",
        ["LTC"] = "litecoin",
        ["DOGE"] = "dogecoin",
        ["BCH"] = "bitcoin-cash",
        ["ETC"] = "ethereum-classic",
        ["XRP"] = "xrp",
        ["XLM"] = "stellar",
        ["ADA"] = "cardano",
        ["DOT"] = "polkadot",
        ["KSM"] = "kusama",
        ["ALGO"] = "algorand",
        ["XTZ"] = "tezos",
        ["HBAR"] = "hedera",
        ["EOS"] = "vaulta",
        ["ZEC"] = "zcash",
        ["DASH"] = "dash",
        ["FIL"] = "filecoin",
        ["ICP"] = "internet-computer",
        ["STX"] = "stacks",
        ["KAS"] = "kaspa",
        ["VET"] = "vechain",
        ["ZIL"] = "zilliqa",
        ["EGLD"] = "multiversx",
        ["MINA"] = "mina",
    });
}
