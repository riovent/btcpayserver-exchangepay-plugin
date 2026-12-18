using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Payments;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Which networks a payer can choose for an asset, from what the store's accounts offer. Pure.</summary>
public static class NetworkOptions
{
    /// <summary>
    /// Lightning deposits are invoices that expire and carry an amount, not an address that can be set
    /// aside, so the network is never offered.
    /// </summary>
    public const string LightningNetworkId = "lightning";

    private static readonly Dictionary<string, int> CatalogOrder =
        NetworkCatalog.All.Select((n, i) => (n.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);

    /// <summary>
    /// The networks at least one account takes deposits on for the asset, limited to what the asset's
    /// configuration allows. Well-known networks come first, in the catalog's order.
    /// </summary>
    /// <param name="names">
    /// The store's names (<see cref="StoreNames"/>). Without them a network is called what the plugin's own
    /// list calls it, and what its exchange calls it where the list does not know it.
    /// </param>
    public static IReadOnlyList<PromptNetwork> List(
        IEnumerable<IReadOnlyList<AssetNetwork>> catalogues, string asset, ExchangePayAssetConfig config, NameBook? names = null)
    {
        ArgumentNullException.ThrowIfNull(catalogues);
        ArgumentNullException.ThrowIfNull(config);
        names ??= NameBook.BuiltIn;
        var result = new Dictionary<string, PromptNetwork>(StringComparer.Ordinal);
        var memoKnown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var catalogue in catalogues)
        {
            // One account counts once per network, even when it lists the network under two codes.
            foreach (var entry in catalogue.Where(n => Offers(n, asset) && config.Allows(n.NetworkId))
                         .GroupBy(n => n.NetworkId, StringComparer.Ordinal).Select(g => g.First()))
            {
                if (!result.TryGetValue(entry.NetworkId, out var option))
                {
                    option = new PromptNetwork
                    {
                        Id = entry.NetworkId,
                        Name = names.Network(entry.NetworkId, entry.ChainName ?? entry.Chain)
                    };
                    result.Add(entry.NetworkId, option);
                }
                // Which account takes the payment is not known yet: show the strictest minimum.
                if (entry.MinDeposit is { } min && (option.MinDeposit is null || min > option.MinDeposit))
                    option.MinDeposit = min;
                if (entry.MemoRequired is { } memo)
                {
                    memoKnown.Add(entry.NetworkId);
                    option.MemoRequired |= memo;
                }
            }
        }
        // An exchange that says whether a memo is needed is believed. Where none says, the store's owner
        // does, and the plugin's own list where the owner said nothing.
        foreach (var option in result.Values.Where(o => !memoKnown.Contains(o.Id)))
            option.MemoRequired = names.MemoWhenExchangeIsSilent(option.Id);
        return result.Values
            .OrderBy(o => CatalogOrder.GetValueOrDefault(o.Id, int.MaxValue))
            .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The catalogue entry an account takes deposits of the asset on the network with, if any.</summary>
    public static AssetNetwork? Find(IReadOnlyList<AssetNetwork> catalogue, string asset, string networkId) =>
        catalogue.FirstOrDefault(n => Offers(n, asset) && string.Equals(n.NetworkId, networkId, StringComparison.Ordinal));

    /// <summary>Where a network stands in a list that has the well-known networks first. The others share the last place.</summary>
    public static int CatalogPlace(string networkId) => CatalogOrder.GetValueOrDefault(networkId, int.MaxValue);

    /// <summary>
    /// True when a payer could be given an address from the entry: the exchange takes deposits on it, it
    /// names its network, and the network is not Lightning. The one rule for the checkout and for the pages
    /// that say what the checkout would do.
    /// </summary>
    public static bool CanBeOffered(AssetNetwork entry) =>
        entry.DepositEnabled && NamesItsNetwork(entry) && !IsLightning(entry);

    /// <summary>True when the entry has both the network's id and the exchange's own code for it: without them no address can be asked for.</summary>
    public static bool NamesItsNetwork(AssetNetwork entry) =>
        !string.IsNullOrEmpty(entry.NetworkId) && !string.IsNullOrEmpty(entry.Chain);

    public static bool IsLightning(AssetNetwork entry) =>
        string.Equals(entry.NetworkId, LightningNetworkId, StringComparison.Ordinal);

    private static bool Offers(AssetNetwork entry, string asset) =>
        CanBeOffered(entry) && string.Equals(entry.Asset, asset, StringComparison.OrdinalIgnoreCase);
}
