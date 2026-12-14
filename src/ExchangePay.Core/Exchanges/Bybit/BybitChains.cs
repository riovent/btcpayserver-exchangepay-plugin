namespace ExchangePay.Core.Exchanges.Bybit;

/// <summary>
/// Bybit's network codes (the "chain" value of its coin list, not the "chainType" label). Only codes that
/// differ from the common names in the network catalog are listed; the rest resolve there, and a code
/// nobody knows still gets a stable id of its own.
/// </summary>
internal static class BybitChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["ETH"] = "ethereum",
        ["TRX"] = "tron",
        ["ARBI"] = "arbitrum",
        ["OP"] = "optimism",
        ["MATIC"] = "polygon",
        ["POL"] = "polygon",
        ["XAVAX"] = "avalanche-x",
        ["SOL"] = "solana",
        ["XPL"] = "plasma",
        ["KLAY"] = "kaia",
        ["KAVAEVM"] = "kava-evm",
        ["FTM"] = "fantom",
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
        ["GLMR"] = "moonbeam",
        ["EGLD"] = "multiversx",
        ["MINA"] = "mina",
    });
}
