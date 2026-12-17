using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

// What one account lists at its exchange: every asset on every network, with the exchange's own figures.
public sealed partial class UIExchangePayAccountsController
{
    /// <summary>
    /// The assets and networks of one account, one page of them, narrowed to what the address asks for.
    /// The lines are the ones the account's last read stored: opening the page asks the exchange nothing.
    /// An account lists some hundreds of lines at most, so the list is narrowed here and not by the
    /// database. A value the page does not know narrows nothing.
    /// </summary>
    [HttpGet("accounts/{accountId}/assets")]
    public async Task<IActionResult> AccountAssets(string accountId, int skip = 0, int count = BasePagingViewModel.CountDefault,
        string? searchText = null, string? asset = null, string? network = null, string? state = null, string? order = null)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account)
            return NotFound();
        var book = await names.GetAsync(StoreId, HttpContext.RequestAborted);
        // Only what the store has settings for decides here; what other accounts offer changes nothing for this one.
        var all = AccountAssetRowViewModel.Of(account, StoreAssets.Describe(CurrentStore, assets.All, [], book), book);
        var list = ReadAssets(skip, count, searchText, asset, network, state, order, all);
        var shown = AccountAssetRowViewModel.InOrder(list.Of(all), list.Order);
        skip = ListPaging.Start(list.Skip, list.Count, shown.Count);
        var model = list.Model(StoreId, account, skip, shown.Skip(skip).Take(list.Count).ToList(), all, shown.Count);
        // The pager makes its links from the address of the request; what the page made of it goes over it.
        model.PaginationQuery = model.Route(page: false).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return Page("AccountAssets", model);
    }

    /// <summary>
    /// Reads the account's assets and networks from the exchange again, from its list. The address of the
    /// form says how the list was shown, so that the same list comes back.
    /// </summary>
    [HttpPost("accounts/{accountId}/assets/refresh")]
    public async Task<IActionResult> RefreshAccountAssets(string accountId, [FromQuery] int skip = 0,
        [FromQuery] int count = BasePagingViewModel.CountDefault, [FromQuery] string? searchText = null, [FromQuery] string? asset = null,
        [FromQuery] string? network = null, [FromQuery] string? state = null, [FromQuery] string? order = null)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account)
            return NotFound();
        await RefreshAsync(account);
        // The filters come back as the address had them: what they name may be on the list again after the read.
        var list = ReadAssets(skip, count, searchText, asset, network, state, order, null);
        var route = new RouteValueDictionary { ["storeId"] = StoreId, ["accountId"] = accountId };
        foreach (var (name, value) in list.Model(StoreId, account, list.Skip, [], [], null).Route())
            route[name] = value;
        return RedirectToAction(nameof(AccountAssets), route);
    }

    /// <summary>What an address says about the list of an account's assets: what narrows it, its order, and which page of it is shown.</summary>
    private sealed record ShownAssets(int Skip, int Count, string? Text, string? Asset, string? Network, string? State, string Order)
    {
        public IEnumerable<AccountAssetRowViewModel> Of(IEnumerable<AccountAssetRowViewModel> all) =>
            all.Where(row => (Text is null || row.Holds(Text)) &&
                             (Asset is null || string.Equals(row.Asset, Asset, StringComparison.OrdinalIgnoreCase)) &&
                             (Network is null || string.Equals(row.NetworkId, Network, StringComparison.Ordinal)) &&
                             (State is null || AccountAssetStates.Matches(State, row)));

        /// <param name="all">Every line of the account, whatever narrows the list.</param>
        /// <param name="total">How many lines the narrowed list has; null where only the address is wanted.</param>
        public AccountAssetsViewModel Model(string storeId, AccountView account, int skip, List<AccountAssetRowViewModel> rows,
            IReadOnlyList<AccountAssetRowViewModel> all, int? total) => new()
        {
            StoreId = storeId,
            AccountId = account.Id,
            Label = account.Label,
            ExchangeName = account.ExchangeName,
            Role = account.Role,
            Enabled = account.Enabled,
            KeyRejected = account.AuthFailedAt is not null,
            CatalogueAt = account.CatalogueAt,
            LastError = account.LastError,
            LastErrorAt = account.LastErrorAt,
            AskedOneByOne = CatalogueReader.DescribesAssetsOneByOne(account.Exchange),
            Rows = rows,
            All = all.Count,
            AssetCount = all.Select(r => r.Asset).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            NetworkCount = all.Select(r => r.NetworkId).Distinct(StringComparer.Ordinal).Count(),
            PayableCount = all.Count(r => r.Use == AccountAssetUse.Payable),
            AssetChoices = all.GroupBy(r => r.Asset, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ExchangeOption(g.First().Asset,
                    string.Equals(g.First().AssetName, g.First().Asset, StringComparison.OrdinalIgnoreCase)
                        ? g.First().Asset
                        : g.First().Asset + " - " + g.First().AssetName))
                .ToList(),
            NetworkChoices = all.GroupBy(r => r.NetworkId, StringComparer.Ordinal)
                .Select(g => new ExchangeOption(g.Key, g.First().NetworkName))
                .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Id, StringComparer.Ordinal)
                .ToList(),
            Skip = skip,
            Count = Count,
            Total = total,
            SearchText = Text,
            Asset = Asset,
            Network = Network,
            State = State,
            Order = Order
        };
    }

    /// <param name="all">
    /// The lines of the account. An asset or a network none of them has narrows nothing. Null where the
    /// address is only read to be written again: then what it names is kept as it is.
    /// </param>
    private static ShownAssets ReadAssets(int skip, int count, string? searchText, string? asset, string? network, string? state,
        string? order, IReadOnlyList<AccountAssetRowViewModel>? all)
    {
        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
            text = text[..MaxSearchLength];
        asset = Named(asset);
        network = Named(network);
        if (all is not null)
        {
            // The spelling of the list, so that the field that chose it shows it chosen again.
            asset = asset is null ? null : all.FirstOrDefault(r => string.Equals(r.Asset, asset, StringComparison.OrdinalIgnoreCase))?.Asset;
            network = network is null ? null : all.FirstOrDefault(r => string.Equals(r.NetworkId, network, StringComparison.OrdinalIgnoreCase))?.NetworkId;
        }
        return new ShownAssets(Math.Max(0, skip), ListPaging.SizeOf(count), string.IsNullOrEmpty(text) ? null : text, asset, network,
            AccountAssetStates.Find(state), AccountAssetOrders.Find(order));
    }

    /// <summary>What an address names in a field of codes: trimmed, and nothing when it is empty or longer than any code.</summary>
    private static string? Named(string? value)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > MaxSearchLength ? null : text;
    }
}
