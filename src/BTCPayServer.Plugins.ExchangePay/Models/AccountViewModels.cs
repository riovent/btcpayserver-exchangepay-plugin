using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>What the list says about an account in its "Status" column.</summary>
public static class AccountStates
{
    public const string Enabled = "enabled";
    public const string Disabled = "disabled";
    /// <summary>Enabled, and the exchange refused the key.</summary>
    public const string KeyRefused = "refused";

    public static readonly IReadOnlyList<string> All = [Enabled, KeyRefused, Disabled];

    public static string Of(AccountView account) =>
        !account.Enabled ? Disabled : account.AuthFailedAt is not null ? KeyRefused : Enabled;

    /// <summary>The state an address names, or null when it names none.</summary>
    public static string? Find(string? value) => ListWords.Named(All, value);
}

/// <summary>
/// One page of the store's accounts, narrowed to what the address asks for. The page and its size are
/// BTCPay Server's own (<see cref="BasePagingViewModel"/>), so its pager moves through the list.
/// </summary>
public sealed class AccountsViewModel : BasePagingViewModel
{
    public required string StoreId { get; init; }
    /// <summary>The accounts of the page that is shown.</summary>
    public IReadOnlyList<AccountRowViewModel> Accounts { get; init; } = [];
    /// <summary>How many accounts the store has, whatever the list is narrowed to.</summary>
    public int All { get; init; }
    public AccountRole? Role { get; init; }
    /// <summary>One of <see cref="AccountStates"/>, or null.</summary>
    public string? State { get; init; }

    public override int CurrentPageCount => Accounts.Count;

    public bool Filtered => !string.IsNullOrEmpty(SearchText) || Role is not null || State is not null;

    /// <summary>How the address and the form name a role.</summary>
    public static string RoleValue(AccountRole role) => role.ToString().ToLowerInvariant();

    /// <summary>
    /// The address values of the list as it is shown. Without <paramref name="page"/> it starts at the
    /// first page, and without <paramref name="filters"/> nothing narrows it; the page size stays.
    /// </summary>
    public Dictionary<string, string> Route(bool filters = true, bool page = true)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (page && Skip > 0)
            route["skip"] = Skip.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Count != CountDefault)
            route["count"] = Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!filters)
            return route;
        if (!string.IsNullOrEmpty(SearchText))
            route["searchText"] = SearchText;
        if (Role is { } role)
            route["role"] = RoleValue(role);
        if (State is not null)
            route["state"] = State;
        return route;
    }
}

public sealed class AccountRowViewModel
{
    public required string Id { get; init; }
    public required string ExchangeName { get; init; }
    public required string Label { get; init; }
    public AccountRole Role { get; init; }
    public bool Enabled { get; init; }
    /// <summary>The first characters of the API key and stars.</summary>
    public string? KeyHint { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>The exchange refused the key; the account is not read until it is saved again.</summary>
    public bool KeyRejected { get; init; }
    public int AssetCount { get; init; }
    public DateTimeOffset? CatalogueAt { get; init; }
    /// <summary>The place among all accounts of the store, from 1: the order invoices are given accounts in.</summary>
    public int Position { get; init; }
    /// <summary>The first of the list as it is narrowed, over all its pages: nothing is above it to change places with.</summary>
    public bool First { get; init; }
    /// <summary>The last of the list as it is narrowed, over all its pages.</summary>
    public bool Last { get; init; }

    public static AccountRowViewModel From(AccountView account, int position = 0, bool first = false, bool last = false) => new()
    {
        Id = account.Id,
        ExchangeName = account.ExchangeName,
        Label = account.Label,
        Role = account.Role,
        Enabled = account.Enabled,
        KeyHint = account.ApiKeyHint,
        LastReadAt = account.LastReadAt,
        LastError = account.LastError,
        LastErrorAt = account.LastErrorAt,
        KeyRejected = account.AuthFailedAt is not null,
        AssetCount = account.Catalogue.Where(n => n.DepositEnabled).Select(n => n.Asset).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        CatalogueAt = account.CatalogueAt,
        Position = position,
        First = first,
        Last = last
    };
}

public sealed class ExchangeChoiceViewModel
{
    public required string StoreId { get; init; }
    public IReadOnlyList<ExchangeOption> Exchanges { get; init; } = [];
}

public sealed record ExchangeOption(string Id, string Name);

/// <summary>
/// What the browser sends for an account. It is only ever read: nothing of it is handed to a view, so a
/// typed key can't travel back.
/// </summary>
public sealed class AccountFormInput
{
    public string? Id { get; set; }
    public string? Exchange { get; set; }
    public string? Region { get; set; }
    public string? Label { get; set; }
    public bool Enabled { get; set; }
    public string? Country { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public string? Passphrase { get; set; }
    public string? WebhookSecret { get; set; }
    public bool RemoveWebhookSecret { get; set; }
    /// <summary>Set by the form when it showed the selling fields, so that a form without them changes nothing about selling.</summary>
    public bool SellingShown { get; set; }
    public bool MayTrade { get; set; }
    /// <summary>Empty: the store's choice.</summary>
    public string? SettlementTarget { get; set; }
    /// <summary>Null when the form did not show the role choice: the role stays as it is.</summary>
    public AccountRole? Role { get; set; }
    /// <summary>Set by the form when it showed the fields for sending funds, so that a form without them changes nothing about them.</summary>
    public bool ForwardingShown { get; set; }
    public bool MayWithdraw { get; set; }
    /// <summary>Set by the form when it showed the switch for paying payouts, so that a form without it changes nothing about it.</summary>
    public bool PayingShown { get; set; }
    public bool PayPayouts { get; set; }
    /// <summary>Set by the form when it showed the switch for gift cards, so that a form without it changes nothing about it.</summary>
    public bool GiftCardsShown { get; set; }
    public bool TakeGiftCards { get; set; }
    /// <summary>The networks for transfers, first choice first; empty entries are skipped.</summary>
    public List<string?> ForwardNetworks { get; set; } = [];

    public static readonly string[] SecretFields = [nameof(ApiKey), nameof(ApiSecret), nameof(Passphrase), nameof(WebhookSecret)];

    public bool HasTypedKey => !string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(ApiSecret);

    // Never print what was typed into the form.
    public override string ToString() => $"AccountFormInput {{ Exchange = {Exchange}, Label = {Label} }}";
}

/// <summary>The add and edit form of an account. It has no member that could hold a key, secret or token.</summary>
public sealed class AccountFormViewModel
{
    public required string StoreId { get; init; }
    public string? Id { get; init; }
    public bool IsNew => Id is null;
    public required string Exchange { get; init; }
    public required string ExchangeName { get; init; }

    public IReadOnlyList<ExchangeOption> Regions { get; init; } = [];
    public string? Region { get; init; }
    public string? Label { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Country { get; init; }

    public bool NeedsPassphrase { get; init; }
    public bool WantsCountry { get; init; }
    public bool HasWebhook { get; init; }
    public IReadOnlyList<string> KeyHints { get; init; } = [];
    public IReadOnlyList<string> WebhookHints { get; init; } = [];

    /// <summary>The first characters of the saved API key and stars; null while nothing is saved.</summary>
    public string? SavedKeyHint { get; init; }
    public bool HasSavedKey { get; init; }
    public bool HasSavedPassphrase { get; init; }
    public bool HasSavedWebhookSecret { get; init; }
    public bool KeyRejected { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public DateTimeOffset? CatalogueAt { get; init; }
    public int AssetCount { get; init; }

    public AccountRole Role { get; init; } = AccountRole.Receive;

    /// <summary>How many settings the account has a value of its own for.</summary>
    public int OwnValues { get; set; }
    /// <summary>How many settings the account's exchange has a value of its own for in this store.</summary>
    public int ExchangeOwnValues { get; set; }

    /// <summary>What the form says about selling; null for a new account, which has not been read yet.</summary>
    public SellingViewModel? Selling { get; set; }
    /// <summary>What the form says about sending funds to the main account; null for a new account.</summary>
    public ForwardingViewModel? Forwarding { get; set; }
    /// <summary>Null on the form of a new account: an account pays payouts only after it was saved and allowed to.</summary>
    public PayingViewModel? Paying { get; set; }
    /// <summary>Null where the exchange redeems no gift cards through its API, and on the form of a new account.</summary>
    public GiftCardsViewModel? GiftCards { get; set; }

    public KeyTestViewModel? KeyTest { get; set; }

    /// <summary>
    /// How the saved account stands, as the "Wallets" part of the menu shows it: the light and the words
    /// are the menu's own. Null for an account that is not saved yet, and when the menu has nothing to say.
    /// </summary>
    public MenuAccount? Standing { get; set; }
    /// <summary>The webhook address with its last part left out, to show where the exchange has to call.</summary>
    public string? WebhookAddressWithoutToken { get; init; }
    public WebhookAddressViewModel? NewWebhookAddress { get; set; }
}

/// <summary>The part of the account form about selling.</summary>
public sealed class SellingViewModel
{
    /// <summary>The account may sell at its exchange, so the switch is shown.</summary>
    public bool CanSell { get; init; }
    /// <summary>Why the switch is not shown, when it is not.</summary>
    public string? WhyNot { get; init; }
    public bool MayTrade { get; init; }
    /// <summary>Empty: the store's choice.</summary>
    public string SettlementTarget { get; init; } = "";
    /// <summary>The asset the account sells for without a choice of its own, shown with the first choice of the list.</summary>
    public required string StoreTarget { get; init; }
    /// <summary>True when <see cref="StoreTarget"/> is the choice the store made for the account's exchange, not the store's own.</summary>
    public bool TargetFromExchange { get; init; }
    public IReadOnlyList<string> Targets { get; init; } = [];
    /// <summary>The exchange may ask for a second factor for a sale (the descriptor's <c>SecondFactorMayBeAsked</c>).</summary>
    public bool SecondFactorMayBeAsked { get; init; }
    /// <summary>What the exchange's key and account need for selling (the descriptor's <c>SellingKeyHints</c>).</summary>
    public IReadOnlyList<string> Hints { get; init; } = [];
    /// <summary>What the stored key report says against selling with this key, while the switch is on.</summary>
    public IReadOnlyList<string> KeyErrors { get; init; } = [];
}

/// <summary>The part of the account form about sending funds to the main account.</summary>
public sealed class ForwardingViewModel
{
    /// <summary>The account may withdraw at its exchange, so the switch is shown.</summary>
    public bool CanWithdraw { get; init; }
    /// <summary>Why the switch is not shown, when it is not.</summary>
    public string? WhyNot { get; init; }
    public bool MayWithdraw { get; init; }
    /// <summary>The networks this account can withdraw on, to choose from.</summary>
    public IReadOnlyList<ExchangeOption> Networks { get; init; } = [];
    /// <summary>The networks chosen for transfers, first choice first; empty means any.</summary>
    public IReadOnlyList<string> Chosen { get; init; } = [];
    /// <summary>What the exchange's key and account need for sending funds out (the descriptor's <c>SettlementKeyHints</c>).</summary>
    public IReadOnlyList<string> Hints { get; init; } = [];
    /// <summary>What the stored key report says against withdrawing with this key, while the switch is on.</summary>
    public IReadOnlyList<string> KeyErrors { get; init; } = [];

    /// <summary>How many choices the form offers: one per network, at most six.</summary>
    public int Slots => Math.Min(Networks.Count, 6);
}

/// <summary>The part of the account form about paying BTCPay payouts from the account.</summary>
public sealed class PayingViewModel
{
    /// <summary>The account can pay payouts at its exchange, so the switch is shown.</summary>
    public bool CanPay { get; init; }
    /// <summary>Why the switch is not shown, when it is not.</summary>
    public string? WhyNot { get; init; }
    public bool PayPayouts { get; init; }
}

/// <summary>The part of the account form about taking the exchange's gift cards as payment for invoices.</summary>
public sealed class GiftCardsViewModel
{
    /// <summary>Payers pay to the account, so the switch is shown.</summary>
    public bool CanTake { get; init; }
    /// <summary>Why the switch is not shown, when it is not.</summary>
    public string? WhyNot { get; init; }
    public bool TakeGiftCards { get; init; }
    /// <summary>What the exchange calls its gift card.</summary>
    public string ProductName { get; init; } = "";
    /// <summary>The word the exchange has for what a payer types to redeem a card.</summary>
    public string CodeLabel { get; init; } = "";
    /// <summary>What a merchant has to know before taking the cards, in the exchange's own terms.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>What the API key needs for redeeming, as far as the exchange says.</summary>
    public IReadOnlyList<string> KeyHints { get; init; } = [];
}

/// <summary>A webhook address that was made a moment ago. It is shown once and not kept by the page.</summary>
public sealed record WebhookAddressViewModel(string Address);

/// <summary>What testing a key found, in the words shown to the merchant.</summary>
public sealed class KeyTestViewModel
{
    public bool Ok { get; init; }
    /// <summary>True when the key saved with the account was tested, false when the typed one was.</summary>
    public bool TestedSavedKey { get; init; }
    /// <summary>No key was typed and none is saved, so the exchange was not asked anything.</summary>
    public bool NothingToTest { get; init; }
    public string? AccountUid { get; init; }
    public bool HasReport { get; init; }
    public bool? CanRead { get; init; }
    public bool? CanTrade { get; init; }
    public bool? CanWithdraw { get; init; }
    public bool? IpRestricted { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>The key may trade or withdraw, which receiving payments never needs.</summary>
    public bool MoreRightsThanNeeded => CanTrade == true || CanWithdraw == true;

    public static KeyTestViewModel From(KeyTestResult result, bool testedSavedKey, bool nothingToTest = false) => new()
    {
        Ok = result.Ok,
        TestedSavedKey = testedSavedKey,
        NothingToTest = nothingToTest,
        AccountUid = result.AccountUid,
        HasReport = result.Permissions is not null,
        CanRead = result.Permissions?.CanRead,
        CanTrade = result.Permissions?.CanTrade,
        CanWithdraw = result.Permissions?.CanWithdraw,
        IpRestricted = result.Permissions?.IpRestricted,
        Errors = result.Errors,
        Warnings = result.Warnings
    };
}
