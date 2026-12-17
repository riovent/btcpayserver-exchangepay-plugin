using System.Globalization;
using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>What the list of exchanges and accounts can be narrowed to: which of the two a row is.</summary>
public static class OwnSettingKinds
{
    public const string Exchanges = "exchanges";
    public const string Accounts = "accounts";

    public static readonly IReadOnlyList<string> All = [Exchanges, Accounts];

    /// <summary>The kind an address names, or null when it names none.</summary>
    public static string? Find(string? value) => ListWords.Named(All, value);

    public static string Of(SettingLayer layer) => layer == SettingLayer.Exchange ? Exchanges : Accounts;
}

/// <summary>What the list can be narrowed to: whether a row has values of its own.</summary>
public static class OwnSettingStates
{
    public const string WithValues = "set";
    public const string WithoutValues = "unset";

    public static readonly IReadOnlyList<string> All = [WithValues, WithoutValues];

    /// <summary>The state an address names, or null when it names none.</summary>
    public static string? Find(string? value) => ListWords.Named(All, value);
}

/// <summary>One value an exchange or an account has of its own, as the list shows it.</summary>
public sealed record OwnValueViewModel(string Key, string Label, string Value);

/// <summary>One exchange or one account of the store on the list of values per exchange and account.</summary>
public sealed class OwnSettingsRowViewModel
{
    public required SettingLayer Layer { get; init; }
    /// <summary>The exchange's id or the account's id.</summary>
    public required string Id { get; init; }
    /// <summary>The exchange's name or the account's label.</summary>
    public required string Name { get; init; }
    /// <summary>For an account: the name of its exchange.</summary>
    public string? ExchangeName { get; init; }
    /// <summary>For an account: what it is used for.</summary>
    public AccountRole? Role { get; init; }
    /// <summary>For an account: whether it is switched on.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>For an exchange: how many accounts the store has there.</summary>
    public int Accounts { get; init; }
    /// <summary>The values it has of its own that are in use.</summary>
    public IReadOnlyList<OwnValueViewModel> Values { get; init; } = [];

    /// <summary>True when a search text is part of a name, of the exchange's id or of the name of a setting it has a value for.</summary>
    public bool Holds(string text) =>
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        (Layer == SettingLayer.Exchange && Id.Contains(text, StringComparison.OrdinalIgnoreCase)) ||
        (ExchangeName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
        Values.Any(value => value.Label.Contains(text, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The list of the exchanges and of the store's accounts, with the values each has of its own: one page
/// of it, narrowed to what the address asks for. The page and its size are BTCPay Server's own
/// (<see cref="BasePagingViewModel"/>), so its pager moves through the list.
/// </summary>
public sealed class OwnSettingsViewModel : BasePagingViewModel
{
    public required string StoreId { get; init; }
    public List<OwnSettingsRowViewModel> Rows { get; init; } = [];
    /// <summary>How many rows the list holds, whatever it is narrowed to.</summary>
    public int All { get; init; }
    /// <summary>One of <see cref="OwnSettingKinds"/>, or null.</summary>
    public string? Kind { get; init; }
    /// <summary>One of <see cref="OwnSettingStates"/>, or null.</summary>
    public string? State { get; init; }
    /// <summary>How many accounts the store has: without one, only exchanges are listed.</summary>
    public int Accounts { get; init; }

    public override int CurrentPageCount => Rows.Count;

    public bool Filtered => !string.IsNullOrEmpty(SearchText) || Kind is not null || State is not null;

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
        if (Kind is not null)
            route["kind"] = Kind;
        if (State is not null)
            route["state"] = State;
        return route;
    }
}

/// <summary>One setting on the page of an exchange's or an account's own values.</summary>
public sealed class OwnSettingViewModel
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Help { get; init; }
    public required SettingKind Kind { get; init; }
    /// <summary>What a number counts, in the page's language. Null where there is nothing to say.</summary>
    public string? Unit { get; init; }
    /// <summary>The range of a number, in words.</summary>
    public string? Range { get; init; }
    /// <summary>The values to choose from, with their names in the page's language.</summary>
    public IReadOnlyList<SettingChoice> Choices { get; init; } = [];
    /// <summary>What stands in the field: what was typed, or the stored value. Empty: no value of its own.</summary>
    public string Own { get; init; } = "";
    /// <summary>The value that holds without one of its own, as it is stored: what a number field shows while it is empty.</summary>
    public string Above { get; init; } = "";
    /// <summary>The value that holds without one of its own, in words.</summary>
    public required string AboveShown { get; init; }
    /// <summary>Whose value that is: the store's, or the one of the account's exchange.</summary>
    public SettingLayer AboveFrom { get; init; }
    /// <summary>Why a value here changes nothing right now, or what bounds it. Null when there is nothing to say.</summary>
    public string? Note { get; init; }
    /// <summary>What the plugin would choose here, with the reason. Null when it has no advice.</summary>
    public string? Advice { get; init; }
    /// <summary>What is wrong with what was typed, or with a stored value that can't be used.</summary>
    public string? Error { get; init; }

    public bool HasOwn => Own.Length > 0;
}

/// <summary>The settings of one part of the page, with what holds for all of them.</summary>
public sealed class OwnSettingGroupViewModel
{
    public required SettingGroup Group { get; init; }
    public required string Title { get; init; }
    /// <summary>Why nothing in this part has an effect right now. Null when it has.</summary>
    public string? Note { get; init; }
    public List<OwnSettingViewModel> Rows { get; init; } = [];
}

/// <summary>An account of the store at the exchange a page is about.</summary>
public sealed record OwnSettingsAccountLink(string Id, string Label, int Own);

/// <summary>The page of the values one exchange or one account has of its own.</summary>
public sealed class OwnSettingsEditViewModel
{
    public required string StoreId { get; init; }
    public required SettingLayer Layer { get; init; }
    /// <summary>The exchange's id or the account's id.</summary>
    public required string Id { get; init; }
    /// <summary>The exchange's name or the account's label.</summary>
    public required string Name { get; init; }
    /// <summary>The exchange the page is about, or the exchange of the account it is about.</summary>
    public required string ExchangeId { get; init; }
    public required string ExchangeName { get; init; }
    /// <summary>True for a main account: it takes no payments, so most settings do nothing for it.</summary>
    public bool MainAccount { get; init; }
    public List<OwnSettingGroupViewModel> Groups { get; init; } = [];
    /// <summary>It has at least one value stored, usable or not.</summary>
    public bool HasOwn { get; init; }
    /// <summary>On an account's page: how many values its exchange has of its own.</summary>
    public int ExchangeOwn { get; init; }
    /// <summary>On an exchange's page: the store's accounts there.</summary>
    public IReadOnlyList<OwnSettingsAccountLink> AccountsThere { get; init; } = [];
    /// <summary>What holds for the whole store, and why.</summary>
    public IReadOnlyList<StoreWideSetting> StoreWide { get; init; } = [];

    public bool ForExchange => Layer == SettingLayer.Exchange;

    public int Fields => Groups.Sum(group => group.Rows.Count);
}

/// <summary>What the page of an exchange's or an account's own values posts.</summary>
public sealed class OwnSettingsInput
{
    public List<OwnSettingValueInput> Values { get; set; } = [];
}

/// <summary>One field of that page. An empty value means: no value of its own.</summary>
public sealed class OwnSettingValueInput
{
    public string? Key { get; set; }
    public string? Value { get; set; }
}
