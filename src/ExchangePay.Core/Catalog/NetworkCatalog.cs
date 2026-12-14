using System.Text;

namespace ExchangePay.Core.Catalog;

/// <summary>A blockchain network, named the same way whatever an exchange calls it.</summary>
/// <param name="Id">Canonical id: lower case letters, digits and dashes.</param>
/// <param name="Name">Full name shown to people.</param>
/// <param name="Label">Short name most senders know the network by (TRC20, ERC20...). Null when the name says it all.</param>
/// <param name="HasMemo">True when deposits to an exchange on this network usually need a memo or tag.</param>
/// <param name="TxUrl">Address of a block explorer's transaction page, with {0} for the transaction id.</param>
public sealed record NetworkDefinition(string Id, string Name, string? Label = null, bool HasMemo = false, string? TxUrl = null)
{
    /// <summary>For example "Tron (TRC20)".</summary>
    public string DisplayName => Label is null ? Name : $"{Name} ({Label})";
}

/// <summary>The networks the plugin knows by name. Networks outside this list still work, under a derived id.</summary>
public static class NetworkCatalog
{
    public const string FallbackPrefix = "x-";

    public static IReadOnlyList<NetworkDefinition> All { get; } =
    [
        new("bitcoin", "Bitcoin", TxUrl: "https://mempool.space/tx/{0}"),
        new("lightning", "Lightning Network"),
        new("liquid", "Liquid Network", TxUrl: "https://liquid.network/tx/{0}"),
        new("ethereum", "Ethereum", "ERC20", TxUrl: "https://etherscan.io/tx/{0}"),
        new("tron", "Tron", "TRC20", TxUrl: "https://tronscan.org/#/transaction/{0}"),
        new("bsc", "BNB Smart Chain", "BEP20", TxUrl: "https://bscscan.com/tx/{0}"),
        new("opbnb", "opBNB", TxUrl: "https://opbnbscan.com/tx/{0}"),
        new("arbitrum", "Arbitrum One", TxUrl: "https://arbiscan.io/tx/{0}"),
        new("arbitrum-nova", "Arbitrum Nova", TxUrl: "https://nova.arbiscan.io/tx/{0}"),
        new("optimism", "Optimism", "OP Mainnet", TxUrl: "https://optimistic.etherscan.io/tx/{0}"),
        new("base", "Base", TxUrl: "https://basescan.org/tx/{0}"),
        new("polygon", "Polygon", "PoS", TxUrl: "https://polygonscan.com/tx/{0}"),
        new("polygon-zkevm", "Polygon zkEVM", TxUrl: "https://zkevm.polygonscan.com/tx/{0}"),
        new("avalanche-c", "Avalanche C-Chain", TxUrl: "https://snowtrace.io/tx/{0}"),
        new("avalanche-x", "Avalanche X-Chain"),
        new("solana", "Solana", TxUrl: "https://solscan.io/tx/{0}"),
        new("ton", "TON", HasMemo: true, TxUrl: "https://tonviewer.com/transaction/{0}"),
        new("aptos", "Aptos", TxUrl: "https://explorer.aptoslabs.com/txn/{0}"),
        new("sui", "Sui", TxUrl: "https://suiscan.xyz/mainnet/tx/{0}"),
        new("near", "NEAR Protocol", TxUrl: "https://nearblocks.io/txns/{0}"),
        new("plasma", "Plasma", TxUrl: "https://plasmascan.to/tx/{0}"),
        new("linea", "Linea", TxUrl: "https://lineascan.build/tx/{0}"),
        new("zksync-era", "zkSync Era", TxUrl: "https://explorer.zksync.io/tx/{0}"),
        new("scroll", "Scroll", TxUrl: "https://scrollscan.com/tx/{0}"),
        new("mantle", "Mantle", TxUrl: "https://mantlescan.xyz/tx/{0}"),
        new("celo", "Celo", TxUrl: "https://celoscan.io/tx/{0}"),
        new("kaia", "Kaia", TxUrl: "https://kaiascan.io/tx/{0}"),
        new("sei", "Sei"),
        new("sonic", "Sonic", TxUrl: "https://sonicscan.org/tx/{0}"),
        new("fantom", "Fantom Opera", TxUrl: "https://ftmscan.com/tx/{0}"),
        new("berachain", "Berachain", TxUrl: "https://berascan.com/tx/{0}"),
        new("unichain", "Unichain", TxUrl: "https://uniscan.xyz/tx/{0}"),
        new("xlayer", "X Layer"),
        new("gnosis", "Gnosis Chain", TxUrl: "https://gnosisscan.io/tx/{0}"),
        new("ronin", "Ronin"),
        new("world-chain", "World Chain", TxUrl: "https://worldscan.org/tx/{0}"),
        new("hyperevm", "HyperEVM"),
        new("hyperliquid", "Hyperliquid"),
        new("starknet", "Starknet", TxUrl: "https://starkscan.co/tx/{0}"),
        new("cronos", "Cronos", TxUrl: "https://cronoscan.com/tx/{0}"),
        new("cronos-pos", "Cronos POS Chain", HasMemo: true),
        new("kava-evm", "Kava EVM"),
        new("kava", "Kava", HasMemo: true),
        new("cosmos", "Cosmos Hub", HasMemo: true, TxUrl: "https://www.mintscan.io/cosmos/tx/{0}"),
        new("noble", "Noble", HasMemo: true, TxUrl: "https://www.mintscan.io/noble/tx/{0}"),
        new("injective", "Injective", HasMemo: true),
        new("osmosis", "Osmosis", HasMemo: true),
        new("celestia", "Celestia", HasMemo: true),
        new("litecoin", "Litecoin", TxUrl: "https://litecoinspace.org/tx/{0}"),
        new("dogecoin", "Dogecoin", TxUrl: "https://dogechain.info/tx/{0}"),
        new("bitcoin-cash", "Bitcoin Cash", TxUrl: "https://blockchair.com/bitcoin-cash/transaction/{0}"),
        new("ethereum-classic", "Ethereum Classic"),
        new("xrp", "XRP Ledger", HasMemo: true, TxUrl: "https://xrpscan.com/tx/{0}"),
        new("stellar", "Stellar", HasMemo: true, TxUrl: "https://stellar.expert/explorer/public/tx/{0}"),
        new("cardano", "Cardano", TxUrl: "https://cardanoscan.io/transaction/{0}"),
        new("polkadot", "Polkadot", TxUrl: "https://polkadot.subscan.io/extrinsic/{0}"),
        new("polkadot-asset-hub", "Polkadot Asset Hub", TxUrl: "https://assethub-polkadot.subscan.io/extrinsic/{0}"),
        new("kusama", "Kusama"),
        new("algorand", "Algorand"),
        new("tezos", "Tezos"),
        new("vaulta", "Vaulta", "EOS", HasMemo: true),
        new("hedera", "Hedera", HasMemo: true),
        new("monero", "Monero"),
        new("zcash", "Zcash"),
        new("dash", "Dash"),
        new("filecoin", "Filecoin"),
        new("internet-computer", "Internet Computer"),
        new("stacks", "Stacks", HasMemo: true),
        new("kaspa", "Kaspa"),
        new("vechain", "VeChain"),
        new("neo", "Neo N3"),
        new("iota", "IOTA"),
        new("zilliqa", "Zilliqa"),
        new("flare", "Flare"),
        new("moonbeam", "Moonbeam"),
        new("astar", "Astar"),
        new("multiversx", "MultiversX"),
        new("bittensor", "Bittensor"),
        new("mina", "Mina", HasMemo: true),
        new("ink", "Ink"),
        new("blast", "Blast"),
        new("manta-pacific", "Manta Pacific"),
        new("taiko", "Taiko"),
        new("monad", "Monad"),
        new("abstract", "Abstract"),
        new("story", "Story"),
        new("movement", "Movement"),
        new("merlin", "Merlin Chain"),
        new("core", "Core"),
    ];

    private static readonly Dictionary<string, NetworkDefinition> ById =
        All.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

    // Names used across exchanges for the same network. Exchange specific spellings live in each
    // exchange's own chain map; only names that mean the same thing everywhere belong here.
    private static readonly Dictionary<string, string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BTC"] = "bitcoin", ["BITCOIN"] = "bitcoin",
        ["LIGHTNING"] = "lightning", ["LN"] = "lightning", ["LNBTC"] = "lightning",
        ["LIQUID"] = "liquid",
        ["ERC20"] = "ethereum", ["ETHEREUM"] = "ethereum",
        ["TRC20"] = "tron", ["TRON"] = "tron",
        ["BEP20"] = "bsc", ["BSC"] = "bsc", ["BNB SMART CHAIN"] = "bsc",
        ["OPBNB"] = "opbnb",
        ["ARBITRUM ONE"] = "arbitrum", ["ARBITRUMONE"] = "arbitrum", ["ARBITRUM"] = "arbitrum",
        ["ARBITRUM NOVA"] = "arbitrum-nova", ["ARBITRUMNOVA"] = "arbitrum-nova",
        ["OPTIMISM"] = "optimism", ["OP MAINNET"] = "optimism",
        ["BASE"] = "base",
        ["POLYGON"] = "polygon", ["POLYGON POS"] = "polygon",
        ["AVALANCHE C-CHAIN"] = "avalanche-c", ["AVAXC"] = "avalanche-c", ["AVAX-C"] = "avalanche-c", ["CAVAX"] = "avalanche-c",
        ["AVALANCHE X-CHAIN"] = "avalanche-x", ["AVAXX"] = "avalanche-x", ["AVAX-X"] = "avalanche-x",
        ["SOLANA"] = "solana", ["SPL"] = "solana",
        ["TON"] = "ton", ["TONCOIN"] = "ton",
        ["APTOS"] = "aptos",
        ["SUI"] = "sui",
        ["NEAR"] = "near", ["NEAR PROTOCOL"] = "near",
        ["PLASMA"] = "plasma",
        ["LINEA"] = "linea",
        ["ZKSYNC ERA"] = "zksync-era", ["ZKSYNCERA"] = "zksync-era",
        ["SCROLL"] = "scroll",
        ["MANTLE"] = "mantle",
        ["CELO"] = "celo",
        ["KAIA"] = "kaia", ["KLAYTN"] = "kaia",
        ["SONIC"] = "sonic",
        ["BERACHAIN"] = "berachain",
        ["UNICHAIN"] = "unichain",
        ["X LAYER"] = "xlayer", ["XLAYER"] = "xlayer",
        ["STARKNET"] = "starknet",
        ["LITECOIN"] = "litecoin",
        ["DOGECOIN"] = "dogecoin",
        ["BITCOIN CASH"] = "bitcoin-cash", ["BITCOINCASH"] = "bitcoin-cash",
        ["ETHEREUM CLASSIC"] = "ethereum-classic",
        ["RIPPLE"] = "xrp", ["XRP LEDGER"] = "xrp", ["XRPL"] = "xrp",
        ["STELLAR"] = "stellar", ["STELLAR LUMENS"] = "stellar",
        ["CARDANO"] = "cardano",
        ["POLKADOT"] = "polkadot",
        ["KUSAMA"] = "kusama",
        ["ALGORAND"] = "algorand",
        ["TEZOS"] = "tezos",
        ["HEDERA"] = "hedera",
        ["MONERO"] = "monero",
        ["ZCASH"] = "zcash",
        ["FILECOIN"] = "filecoin",
        ["KASPA"] = "kaspa",
        ["VECHAIN"] = "vechain",
        ["COSMOS"] = "cosmos", ["COSMOS HUB"] = "cosmos",
        ["NOBLE"] = "noble",
        ["INJECTIVE"] = "injective",
        ["OSMOSIS"] = "osmosis",
        ["CELESTIA"] = "celestia",
        ["CRONOS"] = "cronos",
        ["HYPEREVM"] = "hyperevm",
        ["MONAD"] = "monad",
    };

    public static bool IsKnown(string id) => ById.ContainsKey(id);

    /// <summary>Looks a network up by canonical id or by a name every exchange uses for it.</summary>
    public static NetworkDefinition? Find(string? idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
            return null;
        var key = idOrName.Trim();
        if (ById.TryGetValue(key, out var byId))
            return byId;
        return CommonNames.TryGetValue(key, out var id) ? ById[id] : null;
    }

    /// <summary>A stable id for a network code the catalog does not know.</summary>
    public static string FallbackId(string chain)
    {
        var sb = new StringBuilder(FallbackPrefix, chain.Length + FallbackPrefix.Length);
        var lastDash = true;
        foreach (var c in chain.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(c);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        return sb.ToString().TrimEnd('-');
    }

    public static bool IsFallback(string id) => id.StartsWith(FallbackPrefix, StringComparison.Ordinal);

    /// <summary>The name to show for a network id; for unknown networks the exchange's own name is used.</summary>
    public static string DisplayName(string networkId, string? exchangeName = null)
    {
        if (ById.TryGetValue(networkId, out var known))
            return known.DisplayName;
        if (!string.IsNullOrWhiteSpace(exchangeName))
            return exchangeName.Trim();
        return IsFallback(networkId) ? networkId[FallbackPrefix.Length..].ToUpperInvariant() : networkId;
    }
}
