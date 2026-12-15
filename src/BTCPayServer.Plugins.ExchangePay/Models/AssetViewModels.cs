using System.Globalization;
using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>What the list of assets can be narrowed to by the state of an asset.</summary>
public static class AssetStates
{
    public const string Accepted = "accepted";
    public const string NotAccepted = "off";
    /// <summary>Accepted without a network a payer can pay on, or with settings that cannot be read.</summary>
    public const string Attention = "attention";

    public static readonly IReadOnlyList<string> All = [Accepted, NotAccepted, Attention];

    /// <summary>The state an address names, or null when it names none.</summary>
    public static string? Find(string? value) =>
        All.FirstOrDefault(state => string.Equals(state, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool Matches(string state, AssetRowViewModel asset) => state switch
    {
        Accepted => asset.Accepted,
        NotAccepted => !asset.Accepted,
        Attention => asset.NeedsAttention,
        _ => true
    };
}

/// <summary>
/// The list of assets a store can accept: one page of it, narrowed to what the address asks for. The page
/// and its size are BTCPay Server's own (<see cref="BasePagingViewModel"/>), so its pager moves through the list.
/// </summary>
public sealed class AssetsViewModel : BasePagingViewModel
{
    public required string StoreId { get; init; }
    /// <summary>The assets of the page that is shown.</summary>
    public List<AssetRowViewModel> Assets { get; init; } = [];
    /// <summary>How many assets the list holds, whatever it is narrowed to.</summary>
    public int All { get; init; }
    /// <summary>One of <see cref="AssetStates"/>, or null.</summary>
    public string? State { get; init; }
    /// <summary>Every account connected to the store.</summary>
    public int Accounts { get; init; }
    /// <summary>The accounts payers can be sent to right now.</summary>
    public int ReceivingAccounts { get; init; }
    /// <summary>
    /// The exchanges among the receiving accounts that are asked about one asset at a time, so that the
    /// list cannot hold every asset they take. Empty when the list is complete.
    /// </summary>
    public List<string> AskedOneByOne { get; init; } = [];
    /// <summary>The assets that are not on the list and can be asked about. Empty when the list is complete.</summary>
    public List<OtherAssetViewModel> OtherAssets { get; init; } = [];

    public override int CurrentPageCount => Assets.Count;

    public bool Filtered => !string.IsNullOrEmpty(SearchText) || State is not null;

    /// <summary>
    /// The address values of the list as it is shown. Without <paramref name="page"/> it starts at the
    /// first page, and without <paramref name="filters"/> nothing narrows it; the page size stays.
    /// </summary>
    public Dictionary<string, string> Route(bool filters = true, bool page = true)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (page && Skip > 0)
            route["skip"] = Skip.ToString(CultureInfo.InvariantCulture);
        if (Count != CountDefault)
            route["count"] = Count.ToString(CultureInfo.InvariantCulture);
        if (!filters)
            return route;
        if (!string.IsNullOrEmpty(SearchText))
            route["searchText"] = SearchText;
        if (State is not null)
            route["state"] = State;
        return route;
    }
}

/// <summary>An asset of this server that the store's list does not hold.</summary>
public sealed record OtherAssetViewModel(string Code, string Name);

public sealed class AssetRowViewModel
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public bool Accepted { get; init; }
    public bool Unreadable { get; init; }
    /// <summary>False when the store keeps payers to networks it chose.</summary>
    public bool EveryNetwork { get; init; }
    /// <summary>
    /// The names of the networks a payer gets: for an accepted asset the ones that can be paid now, for
    /// another one the ones accepting it would offer.
    /// </summary>
    public List<string> Networks { get; init; } = [];

    /// <summary>
    /// True when a payer who picks the asset gets no address: it is accepted and no account takes it on a
    /// network the store allows, or its settings cannot be read.
    /// </summary>
    public bool NeedsAttention => Unreadable || (Accepted && Networks.Count == 0);

    public static AssetRowViewModel From(StoreAsset asset) => new()
    {
        Code = asset.Asset.Code,
        Name = asset.Asset.Name,
        Accepted = asset.Accepted,
        Unreadable = asset.Unreadable,
        EveryNetwork = asset.Limit is null,
        // An asset that is switched off keeps its chosen networks, so they say what switching it on gives.
        Networks = (asset.Configured && !asset.Unreadable ? asset.Payable : asset.Offered).Select(n => n.Name).ToList()
    };
}

/// <summary>What the page of one asset posts.</summary>
public sealed class AssetInput
{
    public const string Every = "every";
    public const string Chosen = "chosen";

    public bool Accepted { get; set; }
    /// <summary><see cref="Every"/> or <see cref="Chosen"/>.</summary>
    public string? Scope { get; set; }
    /// <summary>The ticked networks. Only read when the scope is <see cref="Chosen"/>.</summary>
    public List<string>? Networks { get; set; }

    public static AssetInput From(StoreAsset asset) => new()
    {
        Accepted = asset.Accepted,
        Scope = asset.Limit is null ? Every : Chosen,
        Networks = asset.Limit?.ToList()
    };

    /// <summary>
    /// The networks to keep payers to, or null for every network. Only networks the page showed are taken:
    /// the ones an account offers and the ones the store had chosen before.
    /// </summary>
    /// <param name="errors">One sentence for everything that is wrong, with its values apart for translation.</param>
    public IReadOnlyList<string>? Read(StoreAsset asset, List<(string Text, object[] Values)> errors)
    {
        if (string.Equals(Scope, Every, StringComparison.Ordinal))
            return null;
        if (!string.Equals(Scope, Chosen, StringComparison.Ordinal))
        {
            errors.Add(("Choose whether payers may use every network or only the ones you tick.", []));
            return null;
        }

        var known = asset.Offered.Select(n => n.Id).Concat(asset.Limit ?? []).ToHashSet(StringComparer.Ordinal);
        var chosen = new List<string>();
        foreach (var typed in (Networks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            var id = ExchangePayAssetConfig.NormalizeNetworkId(typed);
            if (id is null || !known.Contains(id))
            {
                errors.Add(("\"{0}\" is not a network this store's accounts offer for {1}.", [Shorten(typed), asset.Asset.Code]));
                continue;
            }
            if (!chosen.Contains(id, StringComparer.Ordinal))
                chosen.Add(id);
        }
        if (errors.Count > 0)
            return null;
        if (chosen.Count == 0)
            errors.Add(("Tick at least one network, or let payers use every network.", []));
        else if (chosen.Count > ExchangePayAssetConfig.MaxNetworks)
            errors.Add(("At most {0} networks can be chosen.", [ExchangePayAssetConfig.MaxNetworks]));
        return errors.Count > 0 ? null : chosen;
    }

    private static string Shorten(string value)
    {
        var text = value.Trim();
        return text.Length <= 32 ? text : text[..32] + "...";
    }
}

/// <summary>A network on the page of one asset.</summary>
public sealed class AssetNetworkViewModel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>The labels of the accounts that take the asset on this network. Empty when none does right now.</summary>
    public IReadOnlyList<string> Accounts { get; init; } = [];
    /// <summary>The smallest deposit the accounts credit, as plain digits. Null when they name none.</summary>
    public string? MinDeposit { get; init; }
    public bool MemoRequired { get; init; }
    public bool Ticked { get; init; }
}

/// <summary>The page of one asset: accept it or not, and on which networks.</summary>
public sealed class AssetViewModel
{
    /// <summary>What removing an asset does, asked before it happens. {0} is the asset's code.</summary>
    public const string RemoveQuestion =
        "This store's settings for {0} will be removed and new invoices will not offer it. An open invoice that offers {0} and has not shown an address yet can no longer be paid with it. Payments to an address already shown are still counted.";

    public required string StoreId { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    /// <summary>The store has settings for the asset, so there is something to remove.</summary>
    public bool Configured { get; init; }
    public bool Unreadable { get; init; }
    public required AssetInput Input { get; init; }
    public List<AssetNetworkViewModel> Networks { get; init; } = [];
    public int ReceivingAccounts { get; init; }

    public static AssetViewModel From(string storeId, StoreAsset asset, AssetInput input, int receivingAccounts)
    {
        // With "every network" all boxes start ticked, so switching to "only these" starts from what payers get now.
        var every = !string.Equals(input.Scope, AssetInput.Chosen, StringComparison.Ordinal);
        var ticked = (input.Networks ?? [])
            .Select(ExchangePayAssetConfig.NormalizeNetworkId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var networks = asset.Offered.Select(n => new AssetNetworkViewModel
        {
            Id = n.Id,
            Name = n.Name,
            Accounts = n.Accounts,
            MinDeposit = n.MinDeposit is { } min ? Plain(min) : null,
            MemoRequired = n.MemoRequired,
            Ticked = every || ticked.Contains(n.Id)
        }).ToList();
        // A network the store chose earlier stays on the page while no account offers it, so saving the
        // page does not silently drop it.
        foreach (var id in (asset.Limit ?? []).Where(id => networks.All(n => n.Id != id)))
        {
            networks.Add(new AssetNetworkViewModel
            {
                Id = id,
                Name = NetworkCatalog.DisplayName(id),
                MemoRequired = NetworkCatalog.Find(id)?.HasMemo ?? false,
                Ticked = every || ticked.Contains(id)
            });
        }
        return new AssetViewModel
        {
            StoreId = storeId,
            Code = asset.Asset.Code,
            Name = asset.Asset.Name,
            Configured = asset.Configured,
            Unreadable = asset.Unreadable,
            Input = input,
            Networks = networks,
            ReceivingAccounts = receivingAccounts
        };
    }

    private static string Plain(decimal value) => value.ToString("0.##################", CultureInfo.InvariantCulture);
}
