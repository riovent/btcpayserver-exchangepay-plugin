using System.Globalization;
using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>What the store does with one asset on one network of an account, and why.</summary>
public enum AccountAssetUse
{
    /// <summary>Payers of the store can be sent to the account on it.</summary>
    Payable,
    /// <summary>Payers are never sent to the account: it is a main account, switched off, or its key was refused.</summary>
    AccountDoesNotReceive,
    /// <summary>The exchange gave no code for the network, so no address can be asked for.</summary>
    NoNetworkCode,
    /// <summary>A Lightning deposit is an invoice that expires, not an address, so it is never offered.</summary>
    Lightning,
    /// <summary>The exchange takes no deposits on it now.</summary>
    DepositsClosed,
    /// <summary>The account lists the network under another code as well, and that one comes first and is used.</summary>
    OtherCodeUsed,
    /// <summary>The store does not accept the asset.</summary>
    AssetNotAccepted,
    /// <summary>The store's settings of the asset cannot be read, so no invoice can use it.</summary>
    SettingsUnreadable,
    /// <summary>The store accepts the asset on other networks only.</summary>
    NetworkNotChosen
}

/// <summary>What the list of an account's assets and networks can be narrowed to by the state of a line.</summary>
public static class AccountAssetStates
{
    public const string Payable = "payable";
    public const string NotPayable = "notpayable";
    public const string DepositsOpen = "deposits";
    public const string DepositsClosed = "nodeposits";
    public const string WithdrawalsOpen = "withdrawals";
    public const string WithdrawalsClosed = "nowithdrawals";
    public const string Memo = "memo";

    public static readonly IReadOnlyList<string> All =
        [Payable, NotPayable, DepositsOpen, DepositsClosed, WithdrawalsOpen, WithdrawalsClosed, Memo];

    /// <summary>The state an address names, or null when it names none.</summary>
    public static string? Find(string? value) => ListWords.Named(All, value);

    public static bool Matches(string state, AccountAssetRowViewModel row) => state switch
    {
        Payable => row.Use == AccountAssetUse.Payable,
        NotPayable => row.Use != AccountAssetUse.Payable,
        DepositsOpen => row.DepositEnabled,
        DepositsClosed => !row.DepositEnabled,
        WithdrawalsOpen => row.WithdrawEnabled,
        WithdrawalsClosed => !row.WithdrawEnabled,
        Memo => row.MemoRequired,
        _ => true
    };
}

/// <summary>The orders the list of an account's assets and networks can be shown in.</summary>
public static class AccountAssetOrders
{
    /// <summary>By asset, and the networks of one asset in the order the checkout offers them.</summary>
    public const string Asset = "asset";
    /// <summary>By network, and the assets of one network by their code.</summary>
    public const string Network = "network";

    /// <summary>The order an address names. A value the page does not know is the first order.</summary>
    public static string Find(string? value) =>
        string.Equals(value?.Trim(), Network, StringComparison.OrdinalIgnoreCase) ? Network : Asset;
}

/// <summary>One asset on one network as an exchange account lists it: what the exchange reported, and what the store does with it.</summary>
public sealed class AccountAssetRowViewModel
{
    /// <summary>The longest contract address the page shows. The longest in use are well under it.</summary>
    public const int MaxContractLength = 200;

    private static readonly Dictionary<string, int> CatalogOrder =
        NetworkCatalog.All.Select((n, i) => (n.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);

    /// <summary>The asset's code on this server.</summary>
    public required string Asset { get; init; }
    /// <summary>What the store calls the asset.</summary>
    public required string AssetName { get; init; }
    /// <summary>What the exchange calls the asset, when it gave a name.</summary>
    public string? ExchangeAssetName { get; init; }
    /// <summary>The exchange's own code for the asset, when it is another than this server's.</summary>
    public string? ExchangeAsset { get; init; }
    public required string NetworkId { get; init; }
    /// <summary>What the store calls the network.</summary>
    public required string NetworkName { get; init; }
    /// <summary>The exchange's own code for the network.</summary>
    public required string Chain { get; init; }
    /// <summary>What the exchange calls the network, when it gave a name.</summary>
    public string? ChainName { get; init; }
    public bool DepositEnabled { get; init; }
    public bool WithdrawEnabled { get; init; }
    /// <summary>As plain digits. Null when the exchange reported none.</summary>
    public string? MinDeposit { get; init; }
    public int? Confirmations { get; init; }
    /// <summary>A payer has to add a memo or tag to the transfer.</summary>
    public bool MemoRequired { get; init; }
    /// <summary>The exchange said whether a memo is needed. Where it did not, the store's names decide.</summary>
    public bool MemoFromExchange { get; init; }
    /// <summary>As plain digits, in units of the asset. Null when the exchange reported none.</summary>
    public string? WithdrawFee { get; init; }
    /// <summary>As plain digits. Null when the exchange reported none.</summary>
    public string? WithdrawMin { get; init; }
    /// <summary>The most one withdrawal takes, as plain digits. Null when the exchange names no limit.</summary>
    public string? WithdrawMax { get; init; }
    public int? WithdrawPrecision { get; init; }
    public string? ContractAddress { get; init; }
    public AccountAssetUse Use { get; init; }

    /// <summary>Names the line among the lines of its account: an account lists a network code once for an asset.</summary>
    public string Key => Asset + "/" + Chain;

    /// <summary>True when one of the names or codes of the line, or its contract address, holds the text.</summary>
    public bool Holds(string text) =>
        new[] { Asset, AssetName, ExchangeAssetName, ExchangeAsset, NetworkId, NetworkName, Chain, ChainName, ContractAddress }
            .Any(value => value is not null && value.Contains(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every line of the account's stored list, in the order it has there. Nothing is asked of the exchange:
    /// the figures are the ones of the last read.
    /// </summary>
    /// <param name="configured">The assets the store has settings for (<see cref="StoreAssets.Describe"/>).</param>
    /// <param name="names">The store's names, so that a line is called here what the checkout calls it.</param>
    public static List<AccountAssetRowViewModel> Of(AccountView account, IReadOnlyList<StoreAsset> configured, NameBook names)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(names);
        var settings = configured.ToDictionary(a => a.Asset.Code, StringComparer.OrdinalIgnoreCase);
        // Of the lines an account has for one asset on one network, the checkout takes the first a payer
        // could be given. Two lines can hold the same values, so they are told apart by what they are.
        var used = account.Catalogue.Where(NetworkOptions.CanBeOffered)
            .GroupBy(n => (Asset: n.Asset.ToUpperInvariant(), n.NetworkId))
            .Select(g => g.First())
            .ToHashSet<AssetNetwork>(ReferenceEqualityComparer.Instance);
        return account.Catalogue.Select(entry =>
        {
            // The same words the checkout uses for the network of this line.
            var networkName = names.Network(entry.NetworkId, entry.ChainName ?? entry.Chain);
            var exchangeAsset = NameBook.Printable(entry.ExchangeAsset, NameBook.MaxNameLength);
            var chainName = NameBook.Clean(entry.ChainName);
            return new AccountAssetRowViewModel
            {
                Asset = entry.Asset,
                AssetName = names.Asset(entry.Asset),
                // An exchange that only repeats the code in its name field has named nothing.
                ExchangeAssetName = NameBook.AssetNameOf(entry),
                ExchangeAsset = exchangeAsset is null || Same(exchangeAsset, entry.Asset) ? null : exchangeAsset,
                NetworkId = entry.NetworkId,
                NetworkName = networkName,
                Chain = entry.Chain,
                // Said once: not again where it is the code, or the name the line is shown under.
                ChainName = chainName is null || Same(chainName, entry.Chain) || Same(chainName, networkName) ? null : chainName,
                DepositEnabled = entry.DepositEnabled,
                WithdrawEnabled = entry.WithdrawEnabled,
                MinDeposit = Plain(entry.MinDeposit),
                Confirmations = entry.Confirmations,
                MemoRequired = entry.MemoRequired ?? names.MemoWhenExchangeIsSilent(entry.NetworkId),
                MemoFromExchange = entry.MemoRequired is not null,
                WithdrawFee = Plain(entry.WithdrawFee),
                WithdrawMin = Plain(entry.WithdrawMin),
                WithdrawMax = entry.WithdrawMax is > 0m ? Plain(entry.WithdrawMax) : null,
                WithdrawPrecision = entry.WithdrawPrecision,
                ContractAddress = NameBook.Printable(entry.ContractAddress, MaxContractLength),
                Use = UseOf(entry, account.CanReceive, used.Contains(entry), settings.GetValueOrDefault(entry.Asset))
            };
        }).ToList();
    }

    /// <summary>
    /// What the store does with a line. What stands in the way at the account and at the exchange comes
    /// before what the store chose: a choice of the store changes nothing while the exchange takes no deposit.
    /// </summary>
    private static AccountAssetUse UseOf(AssetNetwork entry, bool receives, bool first, StoreAsset? settings)
    {
        if (!receives)
            return AccountAssetUse.AccountDoesNotReceive;
        if (!NetworkOptions.NamesItsNetwork(entry))
            return AccountAssetUse.NoNetworkCode;
        if (NetworkOptions.IsLightning(entry))
            return AccountAssetUse.Lightning;
        if (!entry.DepositEnabled)
            return AccountAssetUse.DepositsClosed;
        if (!first)
            return AccountAssetUse.OtherCodeUsed;
        if (settings is null)
            return AccountAssetUse.AssetNotAccepted;
        if (settings.Unreadable)
            return AccountAssetUse.SettingsUnreadable;
        if (!settings.Accepted)
            return AccountAssetUse.AssetNotAccepted;
        if (settings.Limit is { } limit && !limit.Contains(entry.NetworkId, StringComparer.Ordinal))
            return AccountAssetUse.NetworkNotChosen;
        return AccountAssetUse.Payable;
    }

    /// <summary>The lines in one of <see cref="AccountAssetOrders"/>.</summary>
    public static List<AccountAssetRowViewModel> InOrder(IEnumerable<AccountAssetRowViewModel> rows, string order) =>
        (order == AccountAssetOrders.Network
            ? rows.OrderBy(r => r.NetworkName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.NetworkId, StringComparer.Ordinal)
                .ThenBy(r => r.Asset, StringComparer.OrdinalIgnoreCase)
            : rows.OrderBy(r => r.Asset, StringComparer.OrdinalIgnoreCase)
                // Well-known networks first, as the checkout lists them.
                .ThenBy(r => CatalogOrder.GetValueOrDefault(r.NetworkId, int.MaxValue))
                .ThenBy(r => r.NetworkName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.NetworkId, StringComparer.Ordinal))
        .ThenBy(r => r.Chain, StringComparer.Ordinal)
        .ToList();

    private static string? Plain(decimal? value) => value is { } number ? Digits.Plain(number) : null;

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The assets and networks of one exchange account: one page of its lines, narrowed to what the address
/// asks for. The page and its size are BTCPay Server's own (<see cref="BasePagingViewModel"/>), so its pager
/// moves through the list.
/// </summary>
public sealed class AccountAssetsViewModel : BasePagingViewModel
{
    public required string StoreId { get; init; }
    public required string AccountId { get; init; }
    public string Label { get; init; } = "";
    public string ExchangeName { get; init; } = "";
    public AccountRole Role { get; init; }
    public bool Enabled { get; init; } = true;
    /// <summary>The exchange refused the key; the account is not read until it is saved again.</summary>
    public bool KeyRejected { get; init; }
    /// <summary>When the list was last read from the exchange. Null when it never was.</summary>
    public DateTimeOffset? CatalogueAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>
    /// The exchange describes assets one at a time, so the list holds the assets it was asked about and not
    /// every asset the account takes.
    /// </summary>
    public bool AskedOneByOne { get; init; }
    /// <summary>The lines of the page that is shown.</summary>
    public List<AccountAssetRowViewModel> Rows { get; init; } = [];
    /// <summary>How many lines the account has, whatever the list is narrowed to.</summary>
    public int All { get; init; }
    /// <summary>How many assets the account lists, whatever the list is narrowed to.</summary>
    public int AssetCount { get; init; }
    /// <summary>How many networks the account lists, whatever the list is narrowed to.</summary>
    public int NetworkCount { get; init; }
    /// <summary>How many of the account's lines payers of the store can pay on now.</summary>
    public int PayableCount { get; init; }
    /// <summary>The assets the list can be narrowed to: every asset the account lists.</summary>
    public List<ExchangeOption> AssetChoices { get; init; } = [];
    /// <summary>The networks the list can be narrowed to: every network the account lists.</summary>
    public List<ExchangeOption> NetworkChoices { get; init; } = [];
    /// <summary>The code of the asset the list is narrowed to, or null.</summary>
    public string? Asset { get; init; }
    /// <summary>The id of the network the list is narrowed to, or null.</summary>
    public string? Network { get; init; }
    /// <summary>One of <see cref="AccountAssetStates"/>, or null.</summary>
    public string? State { get; init; }
    /// <summary>One of <see cref="AccountAssetOrders"/>.</summary>
    public string Order { get; init; } = AccountAssetOrders.Asset;

    /// <summary>Payers can be sent to the account at all.</summary>
    public bool Receives => Enabled && Role == AccountRole.Receive && !KeyRejected;

    public override int CurrentPageCount => Rows.Count;

    public bool Filtered => !string.IsNullOrEmpty(SearchText) || Asset is not null || Network is not null || State is not null;

    /// <summary>
    /// The address values of the list as it is shown. Without <paramref name="page"/> it starts at the
    /// first page, and without <paramref name="filters"/> nothing narrows it; the page size and the order stay.
    /// </summary>
    public Dictionary<string, string> Route(bool filters = true, bool page = true)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (page && Skip > 0)
            route["skip"] = Skip.ToString(CultureInfo.InvariantCulture);
        if (Count != CountDefault)
            route["count"] = Count.ToString(CultureInfo.InvariantCulture);
        if (Order != AccountAssetOrders.Asset)
            route["order"] = Order;
        if (!filters)
            return route;
        if (!string.IsNullOrEmpty(SearchText))
            route["searchText"] = SearchText;
        if (Asset is not null)
            route["asset"] = Asset;
        if (Network is not null)
            route["network"] = Network;
        if (State is not null)
            route["state"] = State;
        return route;
    }
}
