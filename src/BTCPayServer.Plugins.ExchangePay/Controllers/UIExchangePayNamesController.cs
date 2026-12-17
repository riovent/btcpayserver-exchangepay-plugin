using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// What a store calls its assets and networks. A name comes from the store's exchange accounts where they
/// give one and from the plugin's own list where they do not; here the owner sees which is which and can
/// put a name of their own in front of both. For a network the owner can also say where its transactions
/// are looked at, and whether a deposit needs a memo when no exchange says.
/// </summary>
public sealed class UIExchangePayNamesController(
    StoreNames names,
    StoreSettingsService storeSettings,
    AccountService accounts,
    ExchangePayAssets assets,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    /// <summary>The longest text the lists are searched for. A longer one is cut: no name is that long.</summary>
    public const int MaxSearchLength = 100;

    /// <summary>
    /// How many rows one save can carry: the largest page the pager offers. A form that sends more was not
    /// made by the page.
    /// </summary>
    public static readonly int MaxRows = ListPaging.Sizes.Max();

    /// <summary>
    /// How many values the form may send. A page of networks has four fields a row, and the largest page
    /// would not get through with the number a form is given unless it says otherwise.
    /// </summary>
    public const int MaxFormValues = 4096;

    /// <summary>
    /// The store's assets or its networks, one page of them, narrowed to what the address asks for. A
    /// server has some dozens of each, so the list is narrowed here and not by a database. A value the page
    /// does not know narrows nothing.
    /// </summary>
    [HttpGet("names")]
    public async Task<IActionResult> Names(string? show = null, int skip = 0, int count = BasePagingViewModel.CountDefault,
        string? searchText = null, string? source = null) =>
        Page("Names", await ModelAsync(Read(show, skip, count, searchText, source), null));

    /// <param name="input">The switch and the rows the page had fields for. Every other name stays as it is.</param>
    /// <remarks>The address of the form says which list it was sent from, so that the same list comes back.</remarks>
    [HttpPost("names")]
    [RequestFormLimits(ValueCountLimit = MaxFormValues)]
    public async Task<IActionResult> Names(NamesInput? input, [FromQuery] string? show = null, [FromQuery] int skip = 0,
        [FromQuery] int count = BasePagingViewModel.CountDefault, [FromQuery] string? searchText = null, [FromQuery] string? source = null)
    {
        var list = Read(show, skip, count, searchText, source);
        input ??= new NamesInput();
        input.Rows = (input.Rows ?? []).Where(row => row is not null).Take(MaxRows).ToList();

        var errors = await storeSettings.ChangeNamesAsync(StoreId, stored =>
        {
            stored.PreferBuiltIn = input.PreferBuiltIn;
            foreach (var row in input.Rows)
                row.Apply(stored, list.Kind);
        }, HttpContext.RequestAborted);
        if (errors.Count > 0)
        {
            ModelState.Clear();
            foreach (var error in errors)
                ModelState.AddModelError(string.Empty, StringLocalizer[error].Value);
            return Page("Names", await ModelAsync(list, input));
        }
        Success(StringLocalizer["The names were saved. The store's pages and new invoices show them from now on. An invoice that is open keeps the names its payer was shown."].Value);
        return BackToList(list);
    }

    /// <summary>What an address says about the list: which one it is, what narrows it, and which page of it is shown.</summary>
    private sealed record Shown(string Kind, int Skip, int Count, string? Text, string? Source)
    {
        public List<NameRowViewModel> Of(IEnumerable<NameRowViewModel> all) =>
            all.Where(row => (Text is null || row.Holds(Text)) && (Source is null || NameSources.Of(row.Source) == Source)).ToList();
    }

    private static Shown Read(string? show, int skip, int count, string? searchText, string? source)
    {
        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
            text = text[..MaxSearchLength];
        return new Shown(NameKinds.Find(show), Math.Max(0, skip), ListPaging.SizeOf(count), string.IsNullOrEmpty(text) ? null : text,
            NameSources.Find(source));
    }

    /// <param name="typed">What a form that could not be saved held: its rows are shown as they were typed.</param>
    private async Task<NamesViewModel> ModelAsync(Shown list, NamesInput? typed)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var book = await names.GetAsync(StoreId, cancellationToken);
        var all = list.Kind == NameKinds.Networks ? Networks(book) : Assets(book);
        var shown = list.Of(all);
        var skip = ListPaging.Start(list.Skip, list.Count, shown.Count);
        var rows = shown.Skip(skip).Take(list.Count).ToList();
        if (typed is not null)
        {
            // The fields come back as they were sent. A row the form did not send is shown as it is stored.
            var sent = new Dictionary<string, NameRowInput>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in typed.Rows)
            {
                if (!string.IsNullOrWhiteSpace(row.Key))
                    sent.TryAdd(row.Key.Trim(), row);
            }
            rows = rows.Select(row => !sent.TryGetValue(row.Key, out var input) ? row
                : list.Kind == NameKinds.Networks ? NameRowViewModel.Network(book, row.Key, input) : NameRowViewModel.Asset(book, row.Key, input)).ToList();
        }
        var model = new NamesViewModel
        {
            StoreId = StoreId,
            Kind = list.Kind,
            Rows = rows,
            All = all.Count,
            Skip = skip,
            Count = list.Count,
            Total = shown.Count,
            SearchText = list.Text,
            Source = list.Source,
            PreferBuiltIn = typed?.PreferBuiltIn ?? book.PreferBuiltIn,
            Accounts = (await accounts.ListAsync(StoreId, cancellationToken)).Count
        };
        // The pager makes its links from the address of the request; what the page made of it goes over it.
        model.PaginationQuery = model.Route(page: false).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return model;
    }

    /// <summary>
    /// Every asset of this server in the server's order, and after them what the owner named that the
    /// server has no payment method for any more: a name that is stored can be seen and taken away.
    /// </summary>
    private List<NameRowViewModel> Assets(NameBook book)
    {
        var codes = assets.All.Select(a => a.Code).ToList();
        var known = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        codes.AddRange(book.OwnerAssetCodes.Where(code => !known.Contains(code)).Order(StringComparer.OrdinalIgnoreCase));
        return codes.Select(code => NameRowViewModel.Asset(book, code)).ToList();
    }

    /// <summary>
    /// The networks the store's accounts list, the ones the plugin's list knows and the ones the owner set
    /// something for. The ones the accounts list come first: those are the ones a payer can meet.
    /// </summary>
    private static List<NameRowViewModel> Networks(NameBook book) =>
        book.ListedNetworkIds
            .Concat(NetworkCatalog.All.Select(n => n.Id))
            .Concat(book.OwnerNetworkIds)
            .Distinct(StringComparer.Ordinal)
            .Select(id => NameRowViewModel.Network(book, id))
            .OrderByDescending(row => row.Listed)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Key, StringComparer.Ordinal)
            .ToList();

    /// <summary>Back to the list as the form that was sent showed it: the same list, the same filters, the same page.</summary>
    private RedirectToActionResult BackToList(Shown list)
    {
        var route = new RouteValueDictionary { ["storeId"] = StoreId };
        var model = new NamesViewModel { StoreId = StoreId, Kind = list.Kind, Skip = list.Skip, Count = list.Count, SearchText = list.Text, Source = list.Source };
        foreach (var (name, value) in model.Route())
            route[name] = value;
        return RedirectToAction(nameof(Names), route);
    }
}
