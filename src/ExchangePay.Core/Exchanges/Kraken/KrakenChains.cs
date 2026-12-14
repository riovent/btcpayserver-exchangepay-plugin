using ExchangePay.Core.Catalog;

namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>
/// Kraken has no network codes. A network is named by its funding method, free text such as
/// "USDT - Ethereum (Unified)" or "Tether USD (TRC20)", and that text is what the address call takes back.
/// The network is read out of the name where the name says it; every other name keeps a stable id of its own.
/// </summary>
internal static class KrakenChains
{
    private const string UnifiedSuffix = "(Unified)";

    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        // Names from Kraken's own examples and from its article on the Unified EVM methods.
        ["Bitcoin Lightning"] = "lightning",
        ["Ether (Hex)"] = "ethereum",
        ["Arbitrum One Network"] = "arbitrum",
        ["Ripple XRP"] = "xrp",
        // Network names as the withdrawal methods and Kraken's help pages spell them.
        ["Avalanche C Chain"] = "avalanche-c",
        ["The Open Network"] = "ton",
    }, Normalize);

    /// <summary>True for a method of the Unified EVM family, Kraken's current names for EVM networks.</summary>
    public static bool IsUnified(string method) =>
        method.TrimEnd().EndsWith(UnifiedSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Pulls the network out of a method name when the name carries it.</summary>
    internal static string Normalize(string asset, string method)
    {
        var name = method.Trim();

        // "USDT - Ethereum (Unified)": the network stands between the asset and the suffix.
        if (IsUnified(name))
        {
            name = name[..^UnifiedSuffix.Length].TrimEnd();
            var dash = name.LastIndexOf(" - ", StringComparison.Ordinal);
            return dash < 0 ? name : name[(dash + 3)..].Trim();
        }

        // Before the Unified names the method for USDC on Ethereum was plainly called "USDC".
        if (name.Equals("USDC", StringComparison.OrdinalIgnoreCase) && asset.Equals("USDC", StringComparison.OrdinalIgnoreCase))
            return "Ethereum";

        // "Tether USD (TRC20)", "Tether USD (Polygon)": the older names put the network in brackets. Only
        // brackets that hold a network every exchange calls the same are trusted ("Ether (Hex)" does not).
        if (name.EndsWith(')'))
        {
            var open = name.LastIndexOf('(');
            if (open > 0)
            {
                var inner = name[(open + 1)..^1].Trim();
                if (NetworkCatalog.Find(inner) is not null)
                    return inner;
            }
        }
        return name;
    }
}
