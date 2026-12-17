using BTCPayServer.Abstractions.Models;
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
/// Which assets a store accepts and on which networks. The choice is kept where BTCPay Server keeps the
/// settings of every payment method, so invoices, the checkout and the API all see the same thing.
/// </summary>
public sealed class UIExchangePayAssetsController(
    ExchangePayAssets assets,
    AccountService accounts,
    IStoreGateway stores,
    StoreNames names,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    /// <summary>The longest text the list is searched for. A longer one is cut: no code or name is that long.</summary>
    public const int MaxSearchLength = 100;

    /// <summary>
    /// The assets the store can accept, one page of them, narrowed to what the address asks for. A server
    /// has some dozens of assets, so the list is narrowed here and not by a database. A value the page does
    /// not know narrows nothing.
    /// </summary>
    [HttpGet("assets")]
    public async Task<IActionResult> Assets(int skip = 0, int count = BasePagingViewModel.CountDefault, string? searchText = null,
        string? state = null)
    {
        var all = await accounts.ListAsync(StoreId, HttpContext.RequestAborted);
        var receiving = all.Where(a => a.CanReceive).ToList();
        var book = await NamesAsync();
        var rows = StoreAssets.Describe(CurrentStore, assets.All, receiving, book).Select(AssetRowViewModel.From).ToList();
        var askable = Askable(receiving);
        var listed = rows.Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = Read(skip, count, searchText, state);
        var shown = list.Of(rows);
        skip = ListPaging.Start(list.Skip, list.Count, shown.Count);
        var model = new AssetsViewModel
        {
            StoreId = StoreId,
            Assets = shown.Skip(skip).Take(list.Count).ToList(),
            All = rows.Count,
            Skip = skip,
            Count = list.Count,
            Total = shown.Count,
            SearchText = list.Text,
            State = list.State,
            Accounts = all.Count,
            ReceivingAccounts = receiving.Count,
            AskedOneByOne = askable.Select(a => a.ExchangeName).Distinct(StringComparer.Ordinal).ToList(),
            // An asset on the list was asked about already, so only the others can be asked for.
            OtherAssets = askable.Count == 0
                ? []
                : assets.All.Where(a => !listed.Contains(a.Code)).Select(a => new OtherAssetViewModel(a.Code, book.Asset(a.Code))).ToList()
        };
        // The pager makes its links from the address of the request; what the page made of it goes over it.
        model.PaginationQuery = model.Route(page: false).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return Page("Assets", model);
    }

    /// <summary>What an address says about the list: what narrows it, and which page of it is shown.</summary>
    private sealed record Shown(int Skip, int Count, string? Text, string? State)
    {
        public List<AssetRowViewModel> Of(IReadOnlyList<AssetRowViewModel> all) =>
            all.Where(a => (Text is null || a.Code.Contains(Text, StringComparison.OrdinalIgnoreCase) ||
                            a.Name.Contains(Text, StringComparison.OrdinalIgnoreCase)) &&
                           (State is null || AssetStates.Matches(State, a)))
                .ToList();
    }

    private static Shown Read(int skip, int count, string? searchText, string? state)
    {
        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
            text = text[..MaxSearchLength];
        return new Shown(Math.Max(0, skip), ListPaging.SizeOf(count), string.IsNullOrEmpty(text) ? null : text, AssetStates.Find(state));
    }

    /// <summary>Back to the list as the form that was sent showed it: the same filters, the same page.</summary>
    private RedirectToActionResult BackToList(Shown list)
    {
        var route = new RouteValueDictionary { ["storeId"] = StoreId };
        var model = new AssetsViewModel { StoreId = StoreId, Skip = list.Skip, Count = list.Count, SearchText = list.Text, State = list.State };
        foreach (var (name, value) in model.Route())
            route[name] = value;
        return RedirectToAction(nameof(Assets), route);
    }

    /// <summary>
    /// Asks the accounts whose exchange describes assets one at a time about an asset the list does not
    /// hold, and accepts the asset when one of them takes it.
    /// </summary>
    [HttpPost("ask-about-asset")]
    public async Task<IActionResult> AskAboutAsset(string? asset)
    {
        var back = RedirectToAction(nameof(Assets), new { storeId = StoreId });
        if (string.IsNullOrWhiteSpace(asset))
        {
            Failure(StringLocalizer["Choose the asset to ask about."].Value);
            return back;
        }
        if (assets.Catalog.Find(asset) is not { } definition)
            return NotFound();
        var store = CurrentStore;
        var askable = Askable(await ReceivingAsync());
        if (askable.Count == 0)
        {
            Warn(StringLocalizer["Nothing was asked: the list already holds every asset this store's accounts reported."].Value, []);
            return back;
        }

        var failed = new List<string>();
        try
        {
            using var deadline = ExchangeDeadline();
            foreach (var account in askable)
            {
                if (await accounts.AskAboutAssetAsync(StoreId, account.Id, definition.Code, deadline.Token) is { } error)
                    failed.Add(StringLocalizer["\"{0}\" could not be asked: {1}", account.Label, error].Value);
            }
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            // The question was not taken back: the answer is stored when it comes, and the list then shows it.
            Warn(StringLocalizer["The exchange is still being asked about {0}, and nothing was changed yet. If an account takes it, it appears on this list in a moment: tick it there and save.", definition.Code].Value, []);
            return back;
        }

        var book = await NamesAsync();
        var state = StoreAssets.DescribeOne(store, definition, await ReceivingAsync(), book);
        if (state.Offered.Count == 0)
        {
            if (failed.Count > 0)
                Failure(StringLocalizer["Nothing was changed for {0}.", definition.Code].Value, failed);
            else
                Warn(StringLocalizer["No account that can receive takes {0}, so nothing was changed.", definition.Code].Value, []);
            return back;
        }
        if (state.Unreadable)
        {
            // Its settings have to be written again first, which the asset's own page does.
            Warn(StringLocalizer["An account takes {0}, but this store's settings for it can't be read. Save them again here.", definition.Code].Value, failed);
            return RedirectToAction(nameof(EditAsset), new { storeId = StoreId, asset = definition.Code });
        }

        if (StoreAssets.SetAccepted(store, definition.Code, true))
            await stores.SaveAsync(store, HttpContext.RequestAborted);
        var now = StoreAssets.DescribeOne(store, definition, await ReceivingAsync(), book);
        if (now.Payable.Count == 0)
        {
            // Only possible when the store kept networks chosen for the asset from an earlier time.
            Warn(StringLocalizer["{0} is accepted now.", definition.Code].Value, failed.Prepend(NotPayable(now)));
            return back;
        }
        var accepted = StringLocalizer["{0} is accepted now. Payers can choose: {1}.", definition.Code, string.Join(", ", now.Payable.Select(n => n.Name))].Value;
        if (failed.Count > 0)
            Warn(accepted, failed);
        else
            Success(accepted);
        return back;
    }

    /// <param name="shown">The assets the page had a box for. An asset that is not named keeps its state.</param>
    /// <param name="accepted">The ticked ones among them.</param>
    /// <remarks>The address of the form says which list it was sent from, so that the same list comes back.</remarks>
    [HttpPost("assets")]
    public async Task<IActionResult> Assets(string[]? shown, string[]? accepted, [FromQuery] int skip = 0,
        [FromQuery] int count = BasePagingViewModel.CountDefault, [FromQuery] string? searchText = null, [FromQuery] string? state = null)
    {
        var store = CurrentStore;
        var receiving = await ReceivingAsync();
        var ticked = new HashSet<string>(accepted ?? [], StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var code in (shown ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (assets.Catalog.Find(code) is not { } asset)
                continue;
            // Settings that can't be read are not switched on from here: the asset's own page rewrites them.
            if (StoreAssets.DescribeOne(store, asset, receiving).Unreadable)
                continue;
            changed |= StoreAssets.SetAccepted(store, asset.Code, ticked.Contains(asset.Code));
        }
        if (changed)
            await stores.SaveAsync(store, HttpContext.RequestAborted);

        var now = StoreAssets.Describe(store, assets.All, receiving);
        // What is counted can get an address. An invoice shows an accepted asset no account takes as well, so
        // nothing is said here about what invoices show.
        var payable = now.Where(a => a is { Accepted: true, Payable.Count: > 0 }).ToList();
        var saved = payable.Count switch
        {
            0 => StringLocalizer["The assets were saved. No new invoice can be paid through ExchangePay."].Value,
            1 => StringLocalizer["The assets were saved. New invoices can be paid with {0} through ExchangePay.", payable[0].Asset.Code].Value,
            _ => StringLocalizer["The assets were saved. New invoices can be paid with {0} assets through ExchangePay.", payable.Count].Value
        };
        var unpaid = now.Where(a => a is { Accepted: true, Payable.Count: 0 }).Select(a => NotPayable(a)).ToList();
        if (unpaid.Count > 0)
            Warn(saved, unpaid);
        else
            Success(saved);
        return BackToList(Read(skip, count, searchText, state));
    }

    [HttpGet("assets/{asset}")]
    public async Task<IActionResult> EditAsset(string asset)
    {
        if (assets.Catalog.Find(asset) is not { } definition)
            return NotFound();
        var receiving = await ReceivingAsync();
        var book = await NamesAsync();
        var state = StoreAssets.DescribeOne(CurrentStore, definition, receiving, book);
        return Page("EditAsset", AssetViewModel.From(StoreId, state, AssetInput.From(state), receiving.Count, book));
    }

    [HttpPost("assets/{asset}")]
    public async Task<IActionResult> EditAsset(string asset, AssetInput input)
    {
        if (assets.Catalog.Find(asset) is not { } definition)
            return NotFound();
        var store = CurrentStore;
        var receiving = await ReceivingAsync();
        var book = await NamesAsync();
        var state = StoreAssets.DescribeOne(store, definition, receiving, book);

        var errors = new List<(string Text, object[] Values)>();
        var networks = input.Read(state, errors);
        // Saving an asset the store neither has nor wants would only leave settings behind that do nothing.
        if (errors.Count == 0 && !state.Configured && !input.Accepted)
            errors.Add(("Nothing was saved: tick \"Accept {0}\" to take payments in it.", [definition.Code]));
        if (errors.Count > 0)
        {
            ModelState.Clear();
            foreach (var (text, values) in errors)
                ModelState.AddModelError(string.Empty, StringLocalizer[text, values].Value);
            return Page("EditAsset", AssetViewModel.From(StoreId, state, input, receiving.Count, book));
        }

        // The settings first: accepting needs them, and settings that could not be read are replaced.
        var changed = state.Unreadable | StoreAssets.SetNetworks(store, definition.Code, networks);
        changed |= StoreAssets.SetAccepted(store, definition.Code, input.Accepted);
        if (changed)
            await stores.SaveAsync(store, HttpContext.RequestAborted);

        var now = StoreAssets.DescribeOne(store, definition, receiving, book);
        if (now is { Accepted: true, Payable.Count: 0 })
            Warn(StringLocalizer["{0} was saved.", definition.Code].Value, [NotPayable(now)]);
        else if (now.Accepted)
            Success(StringLocalizer["{0} was saved. New invoices offer it.", definition.Code].Value);
        else
            Success(StringLocalizer["{0} was saved. New invoices do not offer it.", definition.Code].Value);
        return RedirectToAction(nameof(EditAsset), new { storeId = StoreId, asset = definition.Code });
    }

    [HttpGet("assets/{asset}/remove")]
    public IActionResult RemoveAsset(string asset)
    {
        if (assets.Catalog.Find(asset) is not { } definition)
            return NotFound();
        return View("Confirm", new ConfirmModel(
            StringLocalizer["Remove {0}", definition.Code].Value,
            StringLocalizer[AssetViewModel.RemoveQuestion, definition.Code].Value,
            StringLocalizer["Remove"].Value));
    }

    [HttpPost("assets/{asset}/remove")]
    public async Task<IActionResult> RemoveAssetPost(string asset)
    {
        if (assets.Catalog.Find(asset) is not { } definition)
            return NotFound();
        var store = CurrentStore;
        if (StoreAssets.Remove(store, definition.Code))
        {
            await stores.SaveAsync(store, HttpContext.RequestAborted);
            Success(StringLocalizer["{0} was removed from this store.", definition.Code].Value);
        }
        else
        {
            // Asked twice, or for an asset the store never had: say what is true and write nothing.
            Warn(StringLocalizer["This store has no settings for {0}, so there was nothing to remove.", definition.Code].Value, []);
        }
        return RedirectToAction(nameof(Assets), new { storeId = StoreId });
    }

    /// <summary>
    /// An accepted asset is on every new invoice, with or without an account for it: the account is looked for
    /// when a payer picks the asset. So this says what the payer gets, not that the invoice leaves the asset out.
    /// </summary>
    private string NotPayable(StoreAsset asset) => asset.Offered.Count == 0
        ? StringLocalizer["No account that can receive takes {0} right now. A new invoice can still show {0} in its checkout, but a payer who picks it there gets no address to pay to until one does.", asset.Asset.Code].Value
        : StringLocalizer["No account that can receive takes {0} on a network you chose. A new invoice can still show {0} in its checkout, but a payer who picks it there gets no address to pay to until one does.", asset.Asset.Code].Value;

    /// <summary>What the store calls its assets and networks.</summary>
    private Task<NameBook> NamesAsync() => names.GetAsync(StoreId, HttpContext.RequestAborted);

    private async Task<List<AccountView>> ReceivingAsync() =>
        (await accounts.ListAsync(StoreId, HttpContext.RequestAborted)).Where(a => a.CanReceive).ToList();

    /// <summary>
    /// The receiving accounts whose stored list cannot hold every asset, because their exchange has to be
    /// asked about each asset on its own.
    /// </summary>
    private static List<AccountView> Askable(IEnumerable<AccountView> receiving) =>
        receiving.Where(a => CatalogueReader.DescribesAssetsOneByOne(a.Exchange)).ToList();
}
