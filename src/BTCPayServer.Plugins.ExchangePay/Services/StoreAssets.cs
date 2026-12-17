using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>A network an asset can be paid on, and the accounts that take it there.</summary>
public sealed record OfferedNetwork(string Id, string Name, IReadOnlyList<string> Accounts, decimal? MinDeposit, bool MemoRequired);

/// <summary>How one asset stands in a store.</summary>
public sealed record StoreAsset
{
    public required AssetDefinition Asset { get; init; }

    /// <summary>
    /// What the store calls the asset: its owner's name, else what its exchange accounts call it, else the
    /// name that comes with the plugin.
    /// </summary>
    public string Name { get => field ?? Asset.Name; init; }

    /// <summary>The store has settings for the asset. They are kept while the asset is merely not accepted.</summary>
    public bool Configured { get; init; }

    /// <summary>New invoices offer the asset: it has settings that can be read and is not switched off.</summary>
    public bool Accepted { get; init; }

    /// <summary>The saved settings can't be read, so no invoice can use the asset until they are saved again.</summary>
    public bool Unreadable { get; init; }

    /// <summary>The networks the store keeps payers to. Null means every network the accounts offer.</summary>
    public IReadOnlyList<string>? Limit { get; init; }

    /// <summary>Every network at least one receiving account takes the asset on.</summary>
    public IReadOnlyList<OfferedNetwork> Offered { get; init; } = [];

    /// <summary>The networks a payer can choose right now: what is offered, inside the store's limit.</summary>
    public IReadOnlyList<OfferedNetwork> Payable { get; init; } = [];
}

/// <summary>
/// The store's choice of assets and networks, read from and written to the place BTCPay Server keeps the
/// settings of every payment method: one configuration per method, and a list of the methods switched off.
/// Nothing here saves; the caller does, once.
/// </summary>
public static class StoreAssets
{
    /// <summary>
    /// The assets a store page has something to say about: the ones the store has settings for and the ones
    /// an account that can receive offers. In the order of <paramref name="assets"/>.
    /// </summary>
    /// <param name="receiving">The accounts payers can be sent to, as the checkout would see them.</param>
    /// <param name="names">The store's names, so that a network is called here what the checkout calls it.</param>
    public static IReadOnlyList<StoreAsset> Describe(StoreData store, IEnumerable<AssetDefinition> assets, IReadOnlyList<AccountView> receiving,
        NameBook? names = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(receiving);
        var configs = store.GetPaymentMethodConfigs();
        var blob = store.GetStoreBlob();
        var result = new List<StoreAsset>();
        foreach (var asset in assets)
        {
            var paymentMethodId = ExchangePayAssets.GetPaymentMethodId(asset.Code);
            // Any entry counts, as it does for BTCPay Server and the checkout: an empty one means every network.
            var configured = configs.TryGetValue(paymentMethodId, out var token);
            var offered = Offered(asset.Code, receiving, names);
            if (!configured && offered.Count == 0)
                continue;

            ExchangePayAssetConfig? config = null;
            if (configured)
            {
                try
                {
                    config = ExchangePayAssetConfig.Parse(token);
                }
                catch (FormatException)
                {
                    // Shown as unreadable; saving the asset's page writes readable settings.
                }
            }
            result.Add(new StoreAsset
            {
                Asset = asset,
                // Without the store's names an asset is called what the server's list calls it.
                Name = names?.Asset(asset.Code) ?? asset.Name,
                Configured = configured,
                Unreadable = configured && config is null,
                Accepted = config is not null && !blob.IsExcluded(paymentMethodId),
                Limit = config?.Networks,
                Offered = offered,
                Payable = config is null ? [] : offered.Where(n => config.Allows(n.Id)).ToArray()
            });
        }
        return result;
    }

    /// <summary>One asset, also when the store has no settings for it and no account offers it.</summary>
    public static StoreAsset DescribeOne(StoreData store, AssetDefinition asset, IReadOnlyList<AccountView> receiving, NameBook? names = null) =>
        Describe(store, [asset], receiving, names).FirstOrDefault()
        ?? new StoreAsset { Asset = asset, Name = names?.Asset(asset.Code) ?? asset.Name };

    /// <summary>The codes of the assets the store has settings for, accepted or not.</summary>
    public static IReadOnlyList<string> Configured(StoreData store, IEnumerable<AssetDefinition> assets)
    {
        var configs = store.GetPaymentMethodConfigs();
        return assets
            .Where(a => configs.ContainsKey(ExchangePayAssets.GetPaymentMethodId(a.Code)))
            .Select(a => a.Code).ToArray();
    }

    /// <summary>
    /// Accepts an asset or stops accepting it. Stopping keeps the settings: invoices that already offer the
    /// asset can still be paid with it, and accepting it again brings the chosen networks back.
    /// </summary>
    /// <returns>True when something changed.</returns>
    public static bool SetAccepted(StoreData store, string asset, bool accepted)
    {
        var paymentMethodId = ExchangePayAssets.GetPaymentMethodId(asset);
        var configured = store.GetPaymentMethodConfig(paymentMethodId) is not null;
        var blob = store.GetStoreBlob();
        var changed = false;
        if (accepted && !configured)
        {
            store.SetPaymentMethodConfig(paymentMethodId, new ExchangePayAssetConfig().ToJson());
            changed = true;
        }
        // An asset without settings is not accepted whatever the list of switched-off methods says.
        var exclude = !accepted && configured;
        if (blob.IsExcluded(paymentMethodId) != exclude)
        {
            blob.SetExcluded(paymentMethodId, exclude);
            store.SetStoreBlob(blob);
            changed = true;
        }
        return changed;
    }

    /// <summary>Writes the asset's settings: the networks payers are kept to, or null for every network.</summary>
    /// <returns>True when something changed.</returns>
    public static bool SetNetworks(StoreData store, string asset, IReadOnlyCollection<string>? networks)
    {
        var paymentMethodId = ExchangePayAssets.GetPaymentMethodId(asset);
        var config = new ExchangePayAssetConfig { Networks = networks?.Distinct(StringComparer.Ordinal).ToList() }.ToJson();
        if (store.GetPaymentMethodConfig(paymentMethodId) is { } current && JToken.DeepEquals(current, config))
            return false;
        store.SetPaymentMethodConfig(paymentMethodId, config);
        return true;
    }

    /// <summary>
    /// Takes the asset out of the store: its settings go, and so does its entry in the list of switched-off
    /// methods.
    /// </summary>
    /// <returns>True when something changed.</returns>
    public static bool Remove(StoreData store, string asset)
    {
        var paymentMethodId = ExchangePayAssets.GetPaymentMethodId(asset);
        var changed = false;
        if (store.GetPaymentMethodConfigs().ContainsKey(paymentMethodId))
        {
            store.SetPaymentMethodConfig(paymentMethodId, null);
            changed = true;
        }
        var blob = store.GetStoreBlob();
        if (blob.IsExcluded(paymentMethodId))
        {
            blob.SetExcluded(paymentMethodId, false);
            store.SetStoreBlob(blob);
            changed = true;
        }
        return changed;
    }

    private static readonly ExchangePayAssetConfig EveryNetwork = new();

    private static IReadOnlyList<OfferedNetwork> Offered(string asset, IReadOnlyList<AccountView> receiving, NameBook? names)
    {
        // The same list the checkout builds, so a page never promises a network a payer would not get.
        var networks = NetworkOptions.List(receiving.Select(a => a.Catalogue), asset, EveryNetwork, names);
        if (networks.Count == 0)
            return [];
        return networks.Select(n => new OfferedNetwork(n.Id, n.Name,
            receiving.Where(a => NetworkOptions.Find(a.Catalogue, asset, n.Id) is not null).Select(a => a.Label).ToArray(),
            n.MinDeposit, n.MemoRequired)).ToArray();
    }
}
