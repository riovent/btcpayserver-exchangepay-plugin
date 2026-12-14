namespace ExchangePay.Core.Exchanges.KuCoin;

/// <summary>
/// KuCoin's network codes (the lower-case "chainId", not the display name). Only codes that differ from the
/// common names in the network catalog are listed; the rest resolve there, and a code nobody knows still
/// gets a stable id of its own.
/// </summary>
internal static class KuCoinChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["btc"] = "bitcoin",
        // The same network with a native SegWit address; KuCoin only accepts deposits on this code.
        ["bech32"] = "bitcoin",
        ["btcln"] = "lightning",
        ["eth"] = "ethereum",
        ["trx"] = "tron",
        ["bsc"] = "bsc",
        ["matic"] = "polygon",
        ["arbitrum"] = "arbitrum",
        ["optimism"] = "optimism",
        ["base"] = "base",
        ["avaxc"] = "avalanche-c",
        ["sol"] = "solana",
        ["ton"] = "ton",
        // TON without a memo, deposits only.
        ["ton2"] = "ton",
        ["plasma"] = "plasma",
        ["aptos"] = "aptos",
        ["near"] = "near",
        ["kavaevm"] = "kava-evm",
        ["statemint"] = "polkadot-asset-hub",
        ["ltc"] = "litecoin",
        ["doge"] = "dogecoin",
        ["bch"] = "bitcoin-cash",
        ["etc"] = "ethereum-classic",
        ["xrp"] = "xrp",
        ["xlm"] = "stellar",
        ["ada"] = "cardano",
        ["dot"] = "polkadot",
        ["ksm"] = "kusama",
        ["atom"] = "cosmos",
        ["algo"] = "algorand",
        ["xtz"] = "tezos",
        ["hbar"] = "hedera",
        ["eos"] = "vaulta",
        ["zec"] = "zcash",
        ["dash"] = "dash",
        ["xmr"] = "monero",
        ["fil"] = "filecoin",
        ["icp"] = "internet-computer",
        ["kas"] = "kaspa",
        ["vet"] = "vechain",
        ["egld"] = "multiversx",
        ["stx"] = "stacks",
        ["inj"] = "injective",
        ["tia"] = "celestia",
        ["osmo"] = "osmosis",
        // Left to the fallback on purpose: "bnb" is the retired BEP2 chain, not BNB Smart Chain, and "kcc",
        // "stable" and "cfx" are networks the catalog does not know.
    });
}
