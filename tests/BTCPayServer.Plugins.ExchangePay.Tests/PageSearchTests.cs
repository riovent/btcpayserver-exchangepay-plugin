using System.Reflection;
using System.Security.Claims;
using BTCPayServer.Client;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Plugins.GlobalSearch;
using BTCPayServer.Plugins.GlobalSearch.Views;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The plugin's pages in BTCPay Server's search: which entries the search is given, for which store, and
/// that giving them never breaks the page that asks.
/// </summary>
public sealed class PageSearchTests
{
    private const string Store = "store-search";

    /// <summary>A page of the plugin as the search names it: its title, the controller and the action that show it, and what follows the store in its address.</summary>
    private sealed record Page(string Title, Type Controller, string Action, string Path, string Policy);

    private static readonly Page[] Expected =
    [
        new("ExchangePay overview", typeof(UIExchangePayOverviewController), "Overview", "", Policies.CanModifyStoreSettings),
        new("Exchange accounts", typeof(UIExchangePayAccountsController), "Accounts", "/accounts", Policies.CanModifyStoreSettings),
        new("Assets and networks", typeof(UIExchangePayAssetsController), "Assets", "/assets", Policies.CanModifyStoreSettings),
        new("Names", typeof(UIExchangePayNamesController), "Names", "/names", Policies.CanModifyStoreSettings),
        new("Deposits", typeof(UIExchangePayDepositsController), "Deposits", "/deposits", Policies.CanModifyStoreSettings),
        new("Gift cards", typeof(UIExchangePayGiftCardsController), "GiftCards", "/gift-cards", Policies.CanModifyStoreSettings),
        new("Settlement", typeof(UIExchangePaySettlementController), "Settlement", "/settlement", Policies.CanModifyStoreSettings),
        new("ExchangePay settings", typeof(UIExchangePaySettingsController), "Settings", "/settings", Policies.CanModifyStoreSettings),
        new("Payout withdrawals", typeof(UIExchangePayPayoutsController), "Withdrawals", "/payouts/withdrawals", Policies.CanManagePayouts)
    ];

    private readonly CapturedLogs _logs = new();
    private readonly RemovalState _removal = new();

    private PageSearch Search => new(_removal, _logs.For<PageSearch>());

    private static DefaultHttpContext Request()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-search")], "Test"));
        return http;
    }

    private static SearchResultItemProviderContext Context(IUrlHelper url, string? store = Store, string? typed = null) =>
        new(new ClaimsPrincipal(), "user-search", url, new GrantedPermissions())
        {
            Store = store is null ? null : new StoreData { Id = store },
            UserQuery = typed
        };

    /// <summary>Asks the plugin for its entries from a page of BTCPay Server's, with the addresses that page would make.</summary>
    private Task<List<ResultItemViewModel>> AskFromAsync(Type controller, string action, string? store = Store, string? typed = null,
        Action<HttpContext>? at = null) =>
        ViewRenderer.Default.WithUrlsAsync(With(Request(), at), controller, action, async url =>
        {
            var context = Context(url, store, typed);
            await Search.ProvideAsync(context, CancellationToken.None);
            return context.ItemResults;
        });

    private static HttpContext With(HttpContext http, Action<HttpContext>? at)
    {
        at?.Invoke(http);
        return http;
    }

    private static string AddressOf(Page page, string store = Store) => $"/plugins/{store}/exchangepay{page.Path}";

    [Fact]
    public async Task The_search_is_given_every_page_of_the_plugin_in_the_store_at_hand()
    {
        // Asked from the store's dashboard, where the store is in the address already.
        var found = await AskFromAsync(typeof(UIStoresController), nameof(UIStoresController.Dashboard), at: http => http.Request.RouteValues["storeId"] = Store);

        Assert.Equal(Expected.Select(page => (page.Title, AddressOf(page), (string?)page.Policy)), found.Select(item => (item.Title, item.Url, item.RequiredPolicy)));
        // Every entry stands under the plugin's name, and is found by a word of its own beside its title.
        Assert.All(found, item =>
        {
            Assert.Equal("ExchangePay", item.Category);
            Assert.Equal("Exchange", item.Aliases![0]);
            Assert.True(item.Aliases.Length >= 2 && item.Aliases.All(alias => !string.IsNullOrWhiteSpace(alias)), item.Title);
            Assert.Equal(item.Aliases.Length, item.Aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        });
        Assert.Equal(found.Count, found.Select(item => item.Title).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task The_gift_cards_are_found_by_the_other_words_people_have_for_them()
    {
        var found = await AskFromAsync(typeof(UIStoresController), nameof(UIStoresController.Dashboard), at: http => http.Request.RouteValues["storeId"] = Store);

        // Somebody who types "codes" or "vouchers" means this page too.
        var entry = Assert.Single(found, item => item.Title == "Gift cards");
        Assert.Equal(["Exchange", "Gift card", "Codes", "Vouchers"], entry.Aliases);
    }

    [Fact]
    public void Each_entry_leads_to_a_page_that_is_read_and_asks_the_permission_its_page_asks()
    {
        Assert.All(Expected, page =>
        {
            // The page is shown by a request that only reads: an entry of the search is followed, not sent.
            var shows = page.Controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.Name == page.Action && method.GetCustomAttribute<HttpGetAttribute>() is not null)
                .ToArray();
            var template = Assert.Single(shows).GetCustomAttribute<HttpGetAttribute>()!.Template;
            Assert.Equal(page.Path.TrimStart('/'), template);
            // BTCPay Server leaves an entry out for those who lack its permission, so it names the one the page itself asks.
            var asked = page.Controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(a => a.Policy).Where(policy => policy is not null).Distinct();
            Assert.Equal([page.Policy], asked);
        });
        // Every page a store's menu of the plugin leads to is among them: the nine controllers with a page of their own.
        Assert.Equal(9, Expected.Select(page => page.Controller).Distinct().Count());
    }

    [Fact]
    public async Task The_entries_lead_to_the_plugin_s_pages_whichever_page_asks_for_them()
    {
        // BTCPay Server's own search page is in an area, and an area stays in an address that names none.
        var fromAnArea = await AskFromAsync(typeof(UISearchController), nameof(UISearchController.Global));
        // A page of another store: the entries are of the store the search is about, not of the address at hand.
        var fromAnotherStore = await AskFromAsync(typeof(UIStoresController), nameof(UIStoresController.Dashboard),
            at: http => http.Request.RouteValues["storeId"] = "another-store");
        // A page of the plugin's own.
        var fromThePlugin = await AskFromAsync(typeof(UIExchangePayDepositsController), nameof(UIExchangePayDepositsController.Deposits),
            at: http => http.Request.RouteValues["storeId"] = Store);

        Assert.All([fromAnArea, fromAnotherStore, fromThePlugin], found => Assert.Equal(Expected.Select(page => AddressOf(page)), found.Select(item => item.Url)));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task Nothing_is_added_without_a_store_for_what_was_typed_or_once_the_plugin_s_data_is_being_removed()
    {
        var dashboard = (typeof(UIStoresController), nameof(UIStoresController.Dashboard));

        // No store at hand: the plugin's pages are pages of a store.
        var withoutStore = await AskFromAsync(dashboard.Item1, dashboard.Item2, store: null);
        // Asked with what was typed, BTCPay Server looks for invoices and the like; the pages were handed over before.
        var typed = await AskFromAsync(dashboard.Item1, dashboard.Item2, typed: "deposits");
        var typedNothing = await AskFromAsync(dashboard.Item1, dashboard.Item2, typed: "");
        _removal.Begin();
        // The pages answer "not found" from here on, so nothing leads to them.
        var removed = await AskFromAsync(dashboard.Item1, dashboard.Item2);

        Assert.All([withoutStore, typed, typedNothing, removed], Assert.Empty);
        Assert.Empty(_logs.Lines);
    }

    /// <summary>What makes addresses, as a test tells it to: it fails, knows no address or gives an empty one, for the actions named.</summary>
    private sealed class Addresses(IUrlHelper real) : IUrlHelper
    {
        public const string Words = "The routes are not what they were.";

        public HashSet<string> Fails { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Empty { get; } = new(StringComparer.Ordinal);
        public List<UrlActionContext> Asked { get; } = [];

        public ActionContext ActionContext => real.ActionContext;

        public string? Action(UrlActionContext actionContext)
        {
            Asked.Add(actionContext);
            if (Fails.Contains(actionContext.Action!))
                throw new InvalidOperationException(Words);
            if (Empty.Contains(actionContext.Action!))
                return "";
            return Unknown.Contains(actionContext.Action!) ? null : real.Action(actionContext);
        }

        public string? Content(string? contentPath) => real.Content(contentPath);
        public bool IsLocalUrl(string? url) => real.IsLocalUrl(url);
        public string? Link(string? routeName, object? values) => real.Link(routeName, values);
        public string? RouteUrl(UrlRouteContext routeContext) => real.RouteUrl(routeContext);
    }

    /// <summary>Asks with addresses a test bends, and with an entry of BTCPay Server's own already found.</summary>
    private Task<(List<ResultItemViewModel> Found, Addresses Addresses)> AskWithAsync(Action<Addresses> bend) =>
        ViewRenderer.Default.WithUrlsAsync(Request(), typeof(UIStoresController), nameof(UIStoresController.Dashboard), async url =>
        {
            var addresses = new Addresses(url);
            bend(addresses);
            var context = Context(addresses);
            context.ItemResults.Add(new ResultItemViewModel { Title = "Dashboard", Category = "Store", Url = "/stores/" + Store });
            await Search.ProvideAsync(context, CancellationToken.None);
            return (context.ItemResults, addresses);
        });

    [Fact]
    public async Task The_entries_are_added_after_what_was_found_before_and_each_address_names_the_store_and_no_area()
    {
        var (found, addresses) = await AskWithAsync(_ => { });

        Assert.Equal(["Dashboard", .. Expected.Select(page => page.Title)], found.Select(item => item.Title));
        Assert.Equal(Expected.Select(page => (page.Action, page.Controller.Name[..^"Controller".Length])), addresses.Asked.Select(a => (a.Action!, a.Controller!)));
        Assert.All(addresses.Asked, asked =>
        {
            var values = new Microsoft.AspNetCore.Routing.RouteValueDictionary(asked.Values);
            Assert.Equal(["area", "storeId"], values.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(("", Store), (values["area"], values["storeId"]));
        });
    }

    [Fact]
    public async Task An_address_that_cannot_be_made_costs_the_search_the_plugin_s_entries_and_nothing_else()
    {
        // The fourth address fails. BTCPay Server asks while it draws the top of every page of its own, and it
        // takes an exception that leaves a page with a plugin in its stack as the plugin's crash.
        var (found, addresses) = await AskWithAsync(a => a.Fails.Add("Names"));

        // What the search held before stays, and none of the plugin's is added: not the three that were made either.
        Assert.Equal(["Dashboard"], found.Select(item => item.Title));
        Assert.Equal(4, addresses.Asked.Count);
        var line = Assert.Single(_logs.Lines);
        Assert.Equal((typeof(PageSearch).FullName, LogLevel.Warning), (line.Category, line.Level));
        Assert.Equal("The search was not given the plugin's pages (InvalidOperationException)", line.Message);
        Assert.Null(line.Exception);
        Assert.DoesNotContain(Addresses.Words, _logs.Everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_without_an_address_is_left_out_and_the_others_are_given()
    {
        // No address at all for one page, and an empty one for another: neither leads anywhere.
        var (found, _) = await AskWithAsync(a =>
        {
            a.Unknown.Add("Names");
            a.Empty.Add("Withdrawals");
        });

        Assert.Equal(["Dashboard", .. Expected.Where(page => page.Action is not ("Names" or "Withdrawals")).Select(page => page.Title)], found.Select(item => item.Title));
        Assert.All(found, item => Assert.False(string.IsNullOrEmpty(item.Url)));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task A_search_that_asks_about_nothing_gets_no_exception_either()
    {
        await Search.ProvideAsync(null!, CancellationToken.None);

        Assert.Empty(_logs.Lines);
    }
}
