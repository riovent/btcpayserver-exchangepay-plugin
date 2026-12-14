using System.Globalization;

namespace ExchangePay.Core.Catalog;

/// <summary>An asset customers can pay with.</summary>
/// <param name="Code">Canonical code in upper case.</param>
/// <param name="Name">Full name.</param>
/// <param name="Decimals">Decimals kept when amounts are computed and shown.</param>
/// <param name="ExactDecimals">
/// Decimals of the amount asked from a customer when payments are told apart by their amount. Coarse on
/// purpose: every wallet and exchange must be able to send exactly that amount.
/// </param>
/// <param name="UsdPegged">True for stablecoins meant to be worth one US dollar.</param>
public sealed record AssetDefinition(string Code, string Name, int Decimals, int ExactDecimals, bool UsdPegged = false);

/// <summary>
/// Assets that get a payment method. BTCPay Server learns its payment methods when it starts, so the list is
/// fixed at start-up: the built-in assets plus the ones the server owner adds in the configuration.
/// </summary>
public sealed class AssetCatalog
{
    public const int MaxCodeLength = 10;

    public static IReadOnlyList<AssetDefinition> BuiltIn { get; } =
    [
        new("USDT", "Tether USD", 6, 2, UsdPegged: true),
        new("USDC", "USD Coin", 6, 2, UsdPegged: true),
        new("FDUSD", "First Digital USD", 6, 2, UsdPegged: true),
        new("DAI", "Dai", 6, 2, UsdPegged: true),
        new("TUSD", "TrueUSD", 6, 2, UsdPegged: true),
        new("PYUSD", "PayPal USD", 6, 2, UsdPegged: true),
        new("USDE", "Ethena USDe", 6, 2, UsdPegged: true),
        new("USD1", "World Liberty Financial USD", 6, 2, UsdPegged: true),
        new("RLUSD", "Ripple USD", 6, 2, UsdPegged: true),
        new("USDD", "USDD", 6, 2, UsdPegged: true),
        new("USDG", "Global Dollar", 6, 2, UsdPegged: true),
        new("EURC", "Euro Coin", 6, 2),
        new("EURI", "Eurite", 6, 2),
        new("BTC", "Bitcoin", 8, 7),
        new("ETH", "Ether", 8, 5),
        new("BNB", "BNB", 8, 5),
        new("SOL", "Solana", 8, 4),
        new("XRP", "XRP", 6, 2),
        new("TRX", "TRON", 6, 2),
        new("DOGE", "Dogecoin", 8, 2),
        new("ADA", "Cardano", 6, 2),
        new("TON", "Toncoin", 8, 3),
        new("LTC", "Litecoin", 8, 4),
        new("BCH", "Bitcoin Cash", 8, 5),
        new("AVAX", "Avalanche", 8, 3),
        new("DOT", "Polkadot", 8, 3),
        new("LINK", "Chainlink", 8, 3),
        new("POL", "Polygon", 8, 2),
        new("XLM", "Stellar Lumens", 7, 2),
        new("ATOM", "Cosmos", 6, 3),
        new("NEAR", "NEAR Protocol", 8, 3),
        new("APT", "Aptos", 8, 3),
        new("SUI", "Sui", 8, 3),
        new("ARB", "Arbitrum", 8, 2),
        new("OP", "Optimism", 8, 2),
        new("SHIB", "Shiba Inu", 2, 0),
        new("PEPE", "Pepe", 2, 0),
        new("UNI", "Uniswap", 8, 3),
        new("AAVE", "Aave", 8, 4),
        new("ETC", "Ethereum Classic", 8, 3),
        new("FIL", "Filecoin", 8, 3),
        new("HBAR", "Hedera", 8, 2),
        new("ICP", "Internet Computer", 8, 3),
        new("ALGO", "Algorand", 6, 2),
        new("VET", "VeChain", 8, 1),
        new("XTZ", "Tezos", 6, 2),
        new("EOS", "EOS", 4, 2),
        new("SEI", "Sei", 6, 2),
        new("INJ", "Injective", 8, 3),
        new("TIA", "Celestia", 6, 3),
        new("KAS", "Kaspa", 8, 2),
        new("XMR", "Monero", 8, 5),
        new("ZEC", "Zcash", 8, 4),
        new("DASH", "Dash", 8, 4),
        new("WLD", "Worldcoin", 8, 2),
        new("ENA", "Ethena", 8, 2),
        new("ONDO", "Ondo", 8, 2),
        new("HYPE", "Hyperliquid", 8, 3),
        new("MNT", "Mantle", 8, 2),
        new("CRO", "Cronos", 8, 2),
        new("OKB", "OKB", 8, 4),
        new("KCS", "KuCoin Token", 8, 3),
        new("GT", "GateToken", 8, 3),
        new("BGB", "Bitget Token", 8, 3),
        new("WBT", "WhiteBIT Coin", 8, 4),
        new("S", "Sonic", 8, 2),
        new("XPL", "Plasma", 8, 2),
        new("WBTC", "Wrapped Bitcoin", 8, 7),
        new("WETH", "Wrapped Ether", 8, 5),
        new("PAXG", "PAX Gold", 8, 5),
        new("XAUT", "Tether Gold", 6, 5),
        new("JUP", "Jupiter", 6, 2),
        new("BONK", "Bonk", 2, 0),
        new("WIF", "dogwifhat", 6, 2),
        new("FLOKI", "Floki", 2, 0),
        new("RENDER", "Render", 8, 3),
        new("FET", "Artificial Superintelligence Alliance", 8, 2),
        new("GRT", "The Graph", 8, 1),
        new("STX", "Stacks", 6, 2),
        new("IMX", "Immutable", 8, 2),
        new("SAND", "The Sandbox", 8, 1),
        new("MANA", "Decentraland", 8, 1),
        new("AXS", "Axie Infinity", 8, 2),
        new("CAKE", "PancakeSwap", 8, 2),
        new("LDO", "Lido DAO", 8, 2),
        new("CRV", "Curve DAO", 8, 2),
        new("MKR", "Maker", 8, 5),
        new("COMP", "Compound", 8, 4),
        new("SNX", "Synthetix", 8, 2),
        new("TWT", "Trust Wallet Token", 8, 2),
    ];

    private readonly Dictionary<string, AssetDefinition> _byCode;

    /// <param name="extra">Assets added to the built-in ones. A built-in asset is never replaced.</param>
    /// <param name="excluded">
    /// Codes that must not become assets, built-in or extra: the host uses them for something else (BTCPay
    /// Server knows MNT as the Mongolian currency, for example, and would price the asset as that).
    /// </param>
    public AssetCatalog(IEnumerable<AssetDefinition>? extra = null, IEnumerable<string>? excluded = null)
    {
        var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        _byCode = new Dictionary<string, AssetDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in BuiltIn.Concat(extra ?? []))
        {
            Validate(asset);
            if (skip.Contains(asset.Code))
            {
                if (!skipped.Contains(asset.Code, StringComparer.OrdinalIgnoreCase))
                    skipped.Add(asset.Code);
                continue;
            }
            _byCode.TryAdd(asset.Code, asset);
        }
        All = _byCode.Values.ToArray();
        Excluded = skipped;
    }

    public IReadOnlyList<AssetDefinition> All { get; }

    /// <summary>The codes that were left out because the host asked for it.</summary>
    public IReadOnlyList<string> Excluded { get; }

    public AssetDefinition? Find(string? code) =>
        code is not null && _byCode.TryGetValue(code.Trim(), out var asset) ? asset : null;

    public bool Contains(string? code) => Find(code) is not null;

    /// <summary>
    /// Reads extra assets from a configuration value such as "ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin":
    /// code, then optionally decimals, decimals of the exact amount and a name.
    /// </summary>
    public static IReadOnlyList<AssetDefinition> ParseExtra(string? value)
    {
        var result = new List<AssetDefinition>();
        if (string.IsNullOrWhiteSpace(value))
            return result;
        foreach (var item in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(':', 4, StringSplitOptions.TrimEntries);
            var code = parts[0].ToUpperInvariant();
            var decimals = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 8;
            var exact = parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : Math.Min(decimals, 2);
            var name = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : code;
            var asset = new AssetDefinition(code, name, decimals, exact);
            Validate(asset);
            result.Add(asset);
        }
        return result;
    }

    private static void Validate(AssetDefinition asset)
    {
        // Codes are used as identifiers in BTCPay Server's rate rules, so they must start with a letter.
        if (asset.Code.Length is 0 or > MaxCodeLength
            || asset.Code[0] is not (>= 'A' and <= 'Z')
            || !asset.Code.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9'))
            throw new FormatException($"'{asset.Code}' is not a valid asset code: 1 to {MaxCodeLength} upper case letters or digits, starting with a letter.");
        // BTCPay Server's rate rules read X as "any currency".
        if (asset.Code == "X")
            throw new FormatException("'X' can't be an asset code: rate rules use it for \"any currency\".");
        if (asset.Decimals is < 0 or > 18)
            throw new FormatException($"{asset.Code}: decimals must be between 0 and 18.");
        if (asset.ExactDecimals < 0 || asset.ExactDecimals > asset.Decimals)
            throw new FormatException($"{asset.Code}: decimals of the exact amount must be between 0 and {asset.Decimals}.");
    }
}
