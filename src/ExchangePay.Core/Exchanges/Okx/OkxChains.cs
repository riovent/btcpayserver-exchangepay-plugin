namespace ExchangePay.Core.Exchanges.Okx;

/// <summary>
/// OKX names a network as the currency, a dash and its own label of the network: "USDT-TRC20",
/// "BTC-Bitcoin", "USDT-Arbitrum One". Most labels are names the network catalog already knows; only the
/// ones that differ are listed here, and a label nobody knows still gets a stable id of its own.
/// </summary>
internal static class OkxChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["Avalanche C"] = "avalanche-c",
        ["Avalanche X"] = "avalanche-x",
        ["Polygon zkEVM"] = "polygon-zkevm",
        ["World Chain"] = "world-chain",
        ["Manta Pacific"] = "manta-pacific",
        ["Merlin Chain"] = "merlin",
        ["Kava EVM"] = "kava-evm",
        ["Polkadot Asset Hub"] = "polkadot-asset-hub",
        ["Internet Computer"] = "internet-computer",
        ["Dfinity"] = "internet-computer",
        ["Elrond"] = "multiversx",
        ["MIOTA"] = "iota",
        ["Astar Network"] = "astar",
        ["l-Stacks"] = "stacks",
        ["Digital Cash"] = "dash",
        ["EOS"] = "vaulta",
        ["N3"] = "neo",
    }, Label);

    /// <summary>
    /// The network label of a chain code: "USDT-TRC20" gives "TRC20". Some calls already send the bare
    /// label ("ERC20"), which is returned as it is.
    /// </summary>
    public static string Label(string asset, string chain)
    {
        var code = chain.Trim();
        var prefix = asset.Trim();
        return prefix.Length > 0 && code.Length > prefix.Length + 1 && code[prefix.Length] == '-' &&
               code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? code[(prefix.Length + 1)..].Trim()
            : code;
    }
}
