using System.Globalization;
using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>The two lists of the page "Names".</summary>
public static class NameKinds
{
    public const string Assets = "assets";
    public const string Networks = "networks";

    public static readonly IReadOnlyList<string> All = [Assets, Networks];

    /// <summary>The list an address names. An address that names none, or one the page does not know, means the assets.</summary>
    public static string Find(string? value) => ListWords.Named(All, value) ?? Assets;
}

/// <summary>What the lists of names can be narrowed to: where the name that is shown comes from.</summary>
public static class NameSources
{
    public const string Owner = "yours";
    public const string Exchange = "exchange";
    public const string BuiltIn = "plugin";
    public const string Code = "code";

    public static readonly IReadOnlyList<string> All = [Owner, Exchange, BuiltIn, Code];

    /// <summary>The source an address names, or null when it names none.</summary>
    public static string? Find(string? value) => ListWords.Named(All, value);

    public static string Of(NameSource source) => source switch
    {
        NameSource.Owner => Owner,
        NameSource.Exchange => Exchange,
        NameSource.BuiltIn => BuiltIn,
        _ => Code
    };
}

/// <summary>How the form says whether a network needs a memo.</summary>
public static class MemoChoices
{
    /// <summary>The owner says nothing: the plugin's list decides.</summary>
    public const string Unset = "";
    public const string Needed = "yes";
    public const string NotNeeded = "no";

    public static string Of(bool? memo) => memo switch { true => Needed, false => NotNeeded, null => Unset };

    /// <summary>What a posted value means. A value the form does not have means that the owner says nothing.</summary>
    public static bool? Read(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Needed => true,
        NotNeeded => false,
        _ => null
    };
}

/// <summary>One asset or one network on the page "Names".</summary>
public sealed class NameRowViewModel
{
    /// <summary>The asset's code or the network's canonical id.</summary>
    public required string Key { get; init; }
    /// <summary>The name the store shows now.</summary>
    public required string Name { get; init; }
    public required NameSource Source { get; init; }
    /// <summary>What the first exchange account that names it calls it. Null when none does.</summary>
    public string? ExchangeName { get; init; }
    /// <summary>Its name in the list that comes with the plugin. Null when the list has none.</summary>
    public string? BuiltInName { get; init; }
    /// <summary>The name without the owner's: what an emptied field falls back to.</summary>
    public required string Fallback { get; init; }
    /// <summary>What stands in the field for the owner's name: what was typed, or what is stored.</summary>
    public string? OwnerName { get; init; }

    // ---- Networks only ---------------------------------------------------------------------------

    /// <summary>One of the store's exchange accounts lists the network.</summary>
    public bool Listed { get; init; }
    /// <summary>What stands in the field for the explorer address.</summary>
    public string? OwnerTxUrl { get; init; }
    /// <summary>The explorer address of the plugin's list. Null when the list has none.</summary>
    public string? BuiltInTxUrl { get; init; }
    /// <summary>One of <see cref="MemoChoices"/>: what the owner chose.</summary>
    public string OwnerMemo { get; init; } = MemoChoices.Unset;
    /// <summary>What the plugin's list says about a memo.</summary>
    public bool BuiltInMemo { get; init; }

    /// <summary>True when a search text is part of the key or of one of the names.</summary>
    public bool Holds(string text) =>
        Key.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        (ExchangeName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (BuiltInName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>An asset as the store's names have it.</summary>
    public static NameRowViewModel Asset(NameBook book, string code, NameRowInput? typed = null)
    {
        var exchange = book.ExchangeAssetName(code);
        var builtIn = book.BuiltInAssetName(code);
        var shown = book.AssetName(code);
        return new NameRowViewModel
        {
            Key = code,
            Name = shown.Text,
            Source = shown.Source,
            ExchangeName = exchange,
            BuiltInName = builtIn,
            Fallback = WithoutOwner(book, exchange, builtIn) ?? code,
            OwnerName = typed is null ? book.OwnerAssetName(code) : typed.Name
        };
    }

    /// <summary>A network as the store's names have it.</summary>
    public static NameRowViewModel Network(NameBook book, string id, NameRowInput? typed = null)
    {
        var exchange = book.ExchangeNetworkName(id);
        var builtIn = NameBook.BuiltInNetworkName(id);
        var shown = book.NetworkName(id);
        var own = book.OwnerNetwork(id);
        return new NameRowViewModel
        {
            Key = id,
            Name = shown.Text,
            Source = shown.Source,
            ExchangeName = exchange,
            BuiltInName = builtIn,
            Fallback = WithoutOwner(book, exchange, builtIn) ?? NetworkCatalog.DisplayName(id),
            OwnerName = typed is null ? own?.Name : typed.Name,
            Listed = book.ListedNetworkIds.Contains(id),
            OwnerTxUrl = typed is null ? own?.TxUrl : typed.TxUrl,
            BuiltInTxUrl = NameBook.BuiltInTxUrl(id),
            OwnerMemo = typed is null ? MemoChoices.Of(own?.Memo) : MemoChoices.Of(MemoChoices.Read(typed.Memo)),
            BuiltInMemo = NameBook.BuiltInMemo(id)
        };
    }

    private static string? WithoutOwner(NameBook book, string? exchange, string? builtIn) =>
        book.PreferBuiltIn ? builtIn ?? exchange : exchange ?? builtIn;
}

/// <summary>
/// The page "Names": one page of the store's assets or of its networks, narrowed to what the address asks
/// for, with what each is called and by whom. The page and its size are BTCPay Server's own
/// (<see cref="BasePagingViewModel"/>), so its pager moves through the list.
/// </summary>
public sealed class NamesViewModel : BasePagingViewModel
{
    public required string StoreId { get; init; }
    /// <summary>One of <see cref="NameKinds"/>.</summary>
    public string Kind { get; init; } = NameKinds.Assets;
    /// <summary>The rows of the page that is shown.</summary>
    public List<NameRowViewModel> Rows { get; init; } = [];
    /// <summary>How many rows the list holds, whatever it is narrowed to.</summary>
    public int All { get; init; }
    /// <summary>One of <see cref="NameSources"/>, or null.</summary>
    public string? Source { get; init; }
    /// <summary>The plugin's own names come before the names the exchanges give.</summary>
    public bool PreferBuiltIn { get; init; }
    /// <summary>How many exchange accounts the store has: without one, no exchange names anything.</summary>
    public int Accounts { get; init; }

    public bool ShowsNetworks => Kind == NameKinds.Networks;

    public override int CurrentPageCount => Rows.Count;

    public bool Filtered => !string.IsNullOrEmpty(SearchText) || Source is not null;

    /// <summary>
    /// The address values of the list as it is shown. Without <paramref name="page"/> it starts at the
    /// first page, and without <paramref name="filters"/> nothing narrows it; the list and the page size stay.
    /// </summary>
    public Dictionary<string, string> Route(bool filters = true, bool page = true)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Kind != NameKinds.Assets)
            route["show"] = Kind;
        if (page && Skip > 0)
            route["skip"] = Skip.ToString(CultureInfo.InvariantCulture);
        if (Count != CountDefault)
            route["count"] = Count.ToString(CultureInfo.InvariantCulture);
        if (!filters)
            return route;
        if (!string.IsNullOrEmpty(SearchText))
            route["searchText"] = SearchText;
        if (Source is not null)
            route["source"] = Source;
        return route;
    }

    /// <summary>The address values of the other list, from its first page and with nothing narrowing it.</summary>
    public Dictionary<string, string> RouteOf(string kind)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kind != NameKinds.Assets)
            route["show"] = kind;
        if (Count != CountDefault)
            route["count"] = Count.ToString(CultureInfo.InvariantCulture);
        return route;
    }
}

/// <summary>What the form of the page "Names" sends: the switch and the rows the page showed.</summary>
public sealed class NamesInput
{
    public bool PreferBuiltIn { get; set; }
    /// <summary>The rows the page had fields for. An asset or network that is not among them keeps what it has.</summary>
    public List<NameRowInput> Rows { get; set; } = [];
}

/// <summary>The fields of one row, as text: what they mean is read by the page, with sentences for what is wrong.</summary>
public sealed class NameRowInput
{
    public string? Key { get; set; }
    public string? Name { get; set; }
    public string? TxUrl { get; set; }
    public string? Memo { get; set; }

    /// <summary>
    /// The name as it is kept: empty means that the owner names nothing. A name that is too long is left
    /// as typed, so that the check can say so instead of cutting it.
    /// </summary>
    public string? NameToKeep()
    {
        var typed = Name?.Trim();
        if (string.IsNullOrEmpty(typed))
            return null;
        return typed.Length > NameBook.MaxNameLength ? typed : NameBook.Clean(typed);
    }

    public string? TxUrlToKeep() => string.IsNullOrWhiteSpace(TxUrl) ? null : TxUrl.Trim();

    /// <summary>Writes the row into a store's names; a row whose key is no code or id of its list changes nothing.</summary>
    public void Apply(NameSettings names, string kind)
    {
        if (kind == NameKinds.Networks)
        {
            if (NameSettings.NetworkId(Key) is not { } id)
                return;
            // Parts a newer version wrote for the network stay with it.
            var network = names.Networks.GetValueOrDefault(id) ?? new NetworkNameSettings();
            network.Name = NameToKeep();
            network.TxUrl = TxUrlToKeep();
            network.Memo = MemoChoices.Read(Memo);
            if (network.IsEmpty)
                names.Networks.Remove(id);
            else
                names.Networks[id] = network;
            return;
        }
        if (NameSettings.AssetCode(Key) is not { } code)
            return;
        if (NameToKeep() is { } name)
            names.Assets[code] = name;
        else
            names.Assets.Remove(code);
    }
}
