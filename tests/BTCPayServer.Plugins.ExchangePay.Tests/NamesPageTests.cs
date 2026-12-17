using System.Reflection;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The page "Names": the store's assets and its networks as two long lists, what narrows them, what a row
/// says about where its name comes from, and what "Save" saves from the part of a list that is shown.
/// </summary>
public sealed class NamesPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-names-page";
    private const string Path = $"/plugins/{Store}/exchangepay/names";
    private const string TxId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";

    private const string Next = "#NamePages a.page-link:contains('Next')";
    private const string Prev = "#NamePages a.page-link:contains('Prev')";

    private static StoreData NewStore(TestHost host) => host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });

    private static UIExchangePayNamesController Controller(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayNamesController(host.Names, host.Settings, host.Accounts, host.Assets, new PlainLocalizer()), store.Id, store);

    private static NameSettings Names(Action<NameSettings> fill)
    {
        var names = new NameSettings();
        fill(names);
        return names;
    }

    private static Dictionary<string, string> Query(params (string Name, string Value)[] values) =>
        values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    /// <summary>Opens a list at an address as a browser would, and renders the page it gets.</summary>
    private static async Task<(NamesViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData store, string query = "")
    {
        var controller = Controller(host, store);
        controller.Request.Path = Path;
        controller.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var values = QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.Names(Text("show"), Number("skip", 0), Number("count", NamesViewModel.CountDefault), Text("searchText"), Text("source"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayNamesController.Names), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<NamesViewModel>(result), page);
    }

    private static string QueryOf(ListAddresses.Address address) =>
        string.Join("&", address.Query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Task<(NamesViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData store, ListAddresses.Address address)
    {
        Assert.Equal(Path, address.Path);
        return BrowseAsync(host, store, QueryOf(address));
    }

    private static ListAddresses.Address LinkOf(RenderedView page, string selector)
    {
        var address = ListAddresses.Of(page.Attribute(selector, "href"));
        Assert.Equal(Path, address.Path);
        return address;
    }

    private static string[] Keys(NamesViewModel model) => model.Rows.Select(row => row.Key).ToArray();

    private static RenderedView Row(RenderedView page, string key) => page.Part($"#NameRows tr[data-key='{key}']");

    private static NameRowInput Row(NamesInput input, string key) => Assert.Single(input.Rows, row => row.Key == key);

    private static string?[] Chosen(RenderedView page, string select) =>
        page.Parts(select + " option[selected]").Select(option => option.Attribute("value")).ToArray();

    /// <summary>
    /// What the form that saves sends when it is sent as the page rendered it: the switch and, for every
    /// row, the fields the row has. The rows are numbered from 0 without a gap, as a list of a form must be.
    /// </summary>
    private static NamesInput Typed(RenderedView page)
    {
        var form = page.Part("#NamesForm");
        var input = new NamesInput { PreferBuiltIn = bool.Parse(Assert.Single(Chosen(form, "#PreferBuiltIn"))!) };
        var rows = form.Parts("#NameRows tr");
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            Assert.Equal($"Rows[{i}].Key", row.Attribute("input[type=hidden]", "name"));
            Assert.Equal($"Rows[{i}].Name", row.Attribute("input[type=text]", "name"));
            var typed = new NameRowInput { Key = row.Attribute("input[type=hidden]", "value"), Name = row.Attribute("input[type=text]", "value") };
            Assert.Equal(row.Attribute("data-key"), typed.Key);
            if (row.Has("input[type=url]"))
            {
                Assert.Equal($"Rows[{i}].TxUrl", row.Attribute("input[type=url]", "name"));
                Assert.Equal($"Rows[{i}].Memo", row.Attribute("select", "name"));
                typed.TxUrl = row.Attribute("input[type=url]", "value");
                typed.Memo = Assert.Single(Chosen(row, "select")) ?? "";
            }
            input.Rows.Add(typed);
        }
        return input;
    }

    /// <summary>Sends the form that saves as the page rendered it, after a person changed some of its fields.</summary>
    private static async Task<(IActionResult Result, UIExchangePayNamesController Controller)> SendAsync(TestHost host, StoreData store,
        RenderedView page, Action<NamesInput>? change = null)
    {
        var form = page.Part("#NamesForm");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        var action = ListAddresses.Of(form.Attribute("action"));
        Assert.Equal(Path, action.Path);
        var input = Typed(page);
        change?.Invoke(input);
        var controller = Controller(host, store);
        controller.Request.Path = Path;
        controller.Request.QueryString = new QueryString(action.Query.Count == 0 ? "" : "?" + QueryOf(action));
        var result = await controller.Names(input, action.Text("show"), action.Number("skip"),
            action.Text("count") is null ? NamesViewModel.CountDefault : action.Number("count"), action.Text("searchText"), action.Text("source"));
        return (result, controller);
    }

    /// <summary>The address the page goes to after a save that went through.</summary>
    private static ListAddresses.Address Saved((IActionResult Result, UIExchangePayNamesController Controller) sent)
    {
        var redirect = Pages.Redirect(sent.Result, "Names");
        Assert.Equal(Store, redirect.RouteValues!["storeId"]);
        Assert.Contains("The names were saved.", Pages.StatusText(sent.Controller));
        return new ListAddresses.Address(Path,
            redirect.RouteValues.Where(pair => pair.Key != "storeId").ToDictionary(pair => pair.Key, pair => pair.Value!.ToString()!, StringComparer.Ordinal), "");
    }

    private static async Task<NameSettings> StoredAsync(TestHost host) => (await host.Fork().Settings.GetAsync(Store)).Names;

    // ---- The two lists -------------------------------------------------------------------------------

    [Fact]
    public async Task The_page_opens_on_the_assets_in_the_server_s_order_a_page_at_a_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        var all = host.Assets.All.Select(a => a.Code).ToArray();
        Assert.True(all.Length is > 50 and <= 100, "This test expects a list of two pages.");

        var (first, firstPage) = await BrowseAsync(host, store);
        Assert.Equal(NameKinds.Assets, first.Kind);
        Assert.False(first.ShowsNetworks);
        Assert.Equal(all[..50], Keys(first));
        Assert.Equal((all.Length, all.Length, 0, 50), (first.All, first.Total, first.Skip, first.Count));
        Assert.False(first.Filtered);
        Assert.Equal(50, firstPage.Count("#NameRows tr"));
        Assert.Contains($"Shown here: 50 of {all.Length}.", firstPage.TextOf("#ShownOfAll"));
        Assert.Contains("btn-primary", firstPage.Attribute("#ListAssets", "class"));
        Assert.Contains("btn-outline-secondary", firstPage.Attribute("#ListNetworks", "class"));
        // An asset has a name and nothing else to set.
        Assert.False(firstPage.Has("#NameRows input[type=url]"));
        Assert.False(firstPage.Has("#NameRows select"));
        Assert.False(firstPage.Has("#NoAccounts"));
        Assert.False(firstPage.Has("#ClearFilters"));
        Assert.False(firstPage.Has(Prev));
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, "50", null), (next.Number("skip"), next.Text("count"), next.Text("show")));

        var (second, secondPage) = await BrowseAsync(host, store, next);
        Assert.Equal(all[50..], Keys(second));
        Assert.Equal(50, second.Skip);
        Assert.Contains($"Shown here: {all.Length - 50} of {all.Length}.", secondPage.TextOf("#ShownOfAll"));
        Assert.False(secondPage.Has(Next));
        Assert.Equal(0, LinkOf(secondPage, Prev).Number("skip"));

        // A larger page, asked for by its address, holds the whole list, and then nothing is said about a part.
        var (whole, wholePage) = await BrowseAsync(host, store, "count=100");
        Assert.Equal(all, Keys(whole));
        Assert.Equal(100, whole.Count);
        Assert.False(wholePage.Has("#ShownOfAll"));
        Assert.False(wholePage.Has(Next));
    }

    [Fact]
    public async Task The_networks_are_listed_with_the_ones_the_store_s_accounts_list_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX")
            .Offer("USDT", "x-somechain", "SOMECHAIN", chainName: "Some Chain"));

        var (model, page) = await BrowseAsync(host, store, "show=networks&count=250");

        Assert.True(model.ShowsNetworks);
        Assert.Equal(NetworkCatalog.All.Count + 1, model.All);
        Assert.Equal(model.All, model.Rows.Count);
        Assert.Equal(["x-somechain", "tron"], model.Rows.TakeWhile(row => row.Listed).Select(row => row.Key));
        var others = model.Rows.Skip(2).ToArray();
        Assert.DoesNotContain(others, row => row.Listed);
        Assert.Equal(others.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Key, StringComparer.Ordinal).Select(row => row.Key),
            others.Select(row => row.Key));
        Assert.Equal(NetworkCatalog.All.Select(n => n.Id).Where(id => id != "tron").Order(), others.Select(row => row.Key).Order());

        Assert.Contains("btn-primary", page.Attribute("#ListNetworks", "class"));
        Assert.Contains("btn-outline-secondary", page.Attribute("#ListAssets", "class"));
        Assert.DoesNotContain("None of your accounts lists it now.", Row(page, "tron").Text);
        Assert.Contains("None of your accounts lists it now.", Row(page, "bitcoin").Text);
        // A network the plugin's list has no word on: the exchange's is all there is.
        var some = Row(page, "x-somechain");
        Assert.Equal(("Some Chain", NameSources.Exchange), (some.TextOf("[data-shown-name]"), some.Attribute("[data-source]", "data-source")));
        Assert.False(some.Has("[data-built-in-name]"));
        Assert.Equal("https://example.com/tx/{0}", page.Attribute("#TxUrl_x-somechain", "placeholder"));
        // What the plugin's list has stands in the empty fields, as what an empty field means.
        Assert.Equal("https://tronscan.org/#/transaction/{0}", page.Attribute("#TxUrl_tron", "placeholder"));
        Assert.Equal("Tron (TRC20)", page.Attribute("#Name_tron", "placeholder"));
        Assert.Equal(NameBook.MaxTxUrlLength.ToString(), page.Attribute("#TxUrl_tron", "maxlength"));
        Assert.Equal(["", MemoChoices.Needed, MemoChoices.NotNeeded], page.Parts("#Memo_tron option").Select(option => option.Attribute("value") ?? ""));
        Assert.Equal("As the plugin's list says: not needed", page.Parts("#Memo_tron option")[0].Text);
        Assert.Equal("As the plugin's list says: needed", page.Parts("#Memo_xrp option")[0].Text);
        Assert.Equal([""], Chosen(page, "#Memo_xrp").Select(value => value ?? ""));
    }

    [Fact]
    public async Task Without_an_account_the_page_says_so_and_no_name_is_an_exchange_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);

        var (model, page) = await BrowseAsync(host, store, "count=250");

        Assert.Equal(0, model.Accounts);
        Assert.Contains("No exchange account is connected yet", page.TextOf("#NoAccounts"));
        Assert.Equal($"/plugins/{Store}/exchangepay/accounts", ListAddresses.Of(page.Attribute("#NoAccounts a", "href")).Path);
        Assert.Equal([NameSources.Code, NameSources.BuiltIn],
            page.Parts("#NameRows [data-source]").Select(badge => badge.Attribute("data-source")).Distinct().Order());
        Assert.False(page.Has("[data-exchange-name]"));
        // Every asset is shown as the server's list writes it. One that the list has under its code alone
        // is told apart, so that it can be found and named.
        Assert.Equal(host.Assets.All.Select(a => a.Name), model.Rows.Select(row => row.Name));
        Assert.All(host.Assets.All.Zip(model.Rows), pair =>
            Assert.Equal(pair.First.Name == pair.First.Code ? NameSource.Code : NameSource.BuiltIn, pair.Second.Source));
        Assert.Equal(("Pepe", NameSources.BuiltIn), (Row(page, "PEPE").TextOf("[data-shown-name]"), Row(page, "PEPE").Attribute("[data-source]", "data-source")));
        Assert.Equal(("XRP", "No name, so its code"), (Row(page, "XRP").TextOf("[data-shown-name]"), Row(page, "XRP").TextOf("[data-source]")));
        Assert.False(Row(page, "XRP").Has("[data-built-in-name]"));

        await host.AddAccountAsync(Store);
        var (with, withPage) = await BrowseAsync(host, store);
        Assert.Equal(1, with.Accounts);
        Assert.False(withPage.Has("#NoAccounts"));
    }

    [Fact]
    public async Task A_row_says_what_is_shown_where_it_comes_from_and_what_stands_behind_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX", assetName: "TetherUS"));
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["ETH"] = "Our Ether")));
        var builtInEther = host.Assets.Catalog.Find("ETH")!.Name;
        var builtInLitecoin = host.Assets.Catalog.Find("LTC")!.Name;

        var (_, page) = await BrowseAsync(host, store, "count=100");

        var usdt = Row(page, "USDT");
        Assert.Equal("TetherUS", usdt.TextOf("[data-shown-name]"));
        Assert.Equal((NameSources.Exchange, "From an exchange account"), (usdt.Attribute("[data-source]", "data-source"), usdt.TextOf("[data-source]")));
        Assert.Equal("Exchange account: TetherUS", usdt.TextOf("[data-exchange-name]"));
        Assert.Equal("Plugin's list: Tether USD", usdt.TextOf("[data-built-in-name]"));
        // The field is empty; what an empty field means stands in it.
        Assert.Equal(("", "TetherUS", NameBook.MaxNameLength.ToString()),
            (page.Attribute("#Name_USDT", "value") ?? "", page.Attribute("#Name_USDT", "placeholder"), page.Attribute("#Name_USDT", "maxlength")));

        var eth = Row(page, "ETH");
        Assert.Equal("Our Ether", eth.TextOf("[data-shown-name]"));
        Assert.Equal((NameSources.Owner, "Your name"), (eth.Attribute("[data-source]", "data-source"), eth.TextOf("[data-source]")));
        Assert.False(eth.Has("[data-exchange-name]"));
        Assert.Equal("Plugin's list: " + builtInEther, eth.TextOf("[data-built-in-name]"));
        Assert.Equal(("Our Ether", builtInEther), (page.Attribute("#Name_ETH", "value"), page.Attribute("#Name_ETH", "placeholder")));

        var ltc = Row(page, "LTC");
        Assert.Equal(builtInLitecoin, ltc.TextOf("[data-shown-name]"));
        Assert.Equal((NameSources.BuiltIn, "From the plugin's list"), (ltc.Attribute("[data-source]", "data-source"), ltc.TextOf("[data-source]")));
        Assert.False(ltc.Has("[data-exchange-name]"));
    }

    [Fact]
    public async Task What_an_exchange_or_the_owner_wrote_is_printed_as_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX", chainName: "<i>Tron</i>", assetName: "<b>Tether</b>"));
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets["BTC"] = "<script>alert(1)</script>";
            n.Networks["bitcoin"] = new NetworkNameSettings { Name = "\"><img src=x onerror=alert(2)>" };
        })));

        var (_, assets) = await BrowseAsync(host, store, "count=100&searchText=" + Uri.EscapeDataString("<b>t"));
        var (_, networks) = await BrowseAsync(host, store, "show=networks&count=250");

        Assert.Equal("<b>Tether</b>", Row(assets, "USDT").TextOf("[data-shown-name]"));
        Assert.Equal("<b>t", assets.Attribute("#FilterSearch", "value"));
        Assert.DoesNotContain("<b>Tether", assets.Html);
        Assert.DoesNotContain("<b>t\"", assets.Html);

        var (_, named) = await BrowseAsync(host, store, "count=100");
        Assert.Equal("<script>alert(1)</script>", Row(named, "BTC").TextOf("[data-shown-name]"));
        Assert.Equal("<script>alert(1)</script>", named.Attribute("#Name_BTC", "value"));
        Assert.DoesNotContain("<script>alert(1)", named.Html);

        Assert.Equal("<i>Tron</i>", Row(networks, "tron").TextOf("[data-shown-name]"));
        Assert.Equal("\"><img src=x onerror=alert(2)>", Row(networks, "bitcoin").TextOf("[data-shown-name]"));
        Assert.Equal("\"><img src=x onerror=alert(2)>", networks.Attribute("#Name_bitcoin", "value"));
        Assert.DoesNotContain("<i>Tron", networks.Html);
        Assert.DoesNotContain("<img src=x", networks.Html);
        Assert.False(networks.Has("#NameRows img"));
    }

    // ---- What narrows a list -------------------------------------------------------------------------

    [Fact]
    public async Task A_search_finds_a_part_of_the_code_or_of_any_of_the_names()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX", assetName: "TetherUS"));
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["USDT"] = "Dollar")));
        var (everything, _) = await BrowseAsync(host, store, "count=100");

        string[] Holding(string text) => everything.Rows
            .Where(row => new[] { row.Key, row.Name, row.ExchangeName, row.BuiltInName }.Any(part => part?.Contains(text, StringComparison.OrdinalIgnoreCase) == true))
            .Select(row => row.Key).ToArray();

        // The name that is shown, the exchange's behind it, the plugin's behind that, and the code.
        foreach (var text in new[] { "dollar", "tetherus", "Tether USD", "usdt", "  TETHERUS  ", "bit" })
        {
            var (model, page) = await BrowseAsync(host, store, "count=100&searchText=" + Uri.EscapeDataString(text));
            Assert.Equal(Holding(text.Trim()), Keys(model));
            Assert.NotEmpty(model.Rows);
            Assert.True(model.Filtered);
            Assert.Equal((model.Rows.Count, everything.All), (model.Total, model.All));
            Assert.Equal(text.Trim(), page.Attribute("#FilterSearch", "value"));
            Assert.True(page.Has("#ClearFilters"));
        }
        Assert.Equal(["USDT"], Keys((await BrowseAsync(host, store, "count=100&searchText=tetherus")).Model));

        // Blanks narrow nothing.
        var (blank, blankPage) = await BrowseAsync(host, store, "count=100&searchText=%20%20");
        Assert.Equal((everything.All, false, null), (blank.Rows.Count, blank.Filtered, blank.SearchText));
        Assert.False(blankPage.Has("#ClearFilters"));

        // No name is as long as the longest search; a longer one is cut and not refused.
        var (longest, longestPage) = await BrowseAsync(host, store, "searchText=" + new string('q', UIExchangePayNamesController.MaxSearchLength + 50));
        Assert.Equal(new string('q', UIExchangePayNamesController.MaxSearchLength), longest.SearchText);
        Assert.Equal(UIExchangePayNamesController.MaxSearchLength.ToString(), longestPage.Attribute("#FilterSearch", "maxlength"));
        Assert.Empty(longest.Rows);
    }

    [Fact]
    public async Task A_list_can_be_narrowed_to_where_the_names_come_from()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX", chainName: "TRON Network"));
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Networks["ethereum"] = new NetworkNameSettings { Name = "Mainnet" };
            // Something is set for a network nobody has a name for: it is shown under its code.
            n.Networks["x-oddchain"] = new NetworkNameSettings { Memo = true };
        })));
        var plugin = NetworkCatalog.All.Select(n => n.Id).Where(id => id is not ("tron" or "ethereum")).Order().ToArray();

        async Task<(string[] Keys, NamesViewModel Model, RenderedView Page)> ShowAsync(string source)
        {
            var (model, page) = await BrowseAsync(host, store, "show=networks&count=250&source=" + source);
            return (Keys(model).Order().ToArray(), model, page);
        }

        var yours = await ShowAsync("yours");
        Assert.Equal(["ethereum"], yours.Keys);
        Assert.Equal([NameSources.Owner], Chosen(yours.Page, "#FilterSource"));
        Assert.True(yours.Model.Filtered);
        Assert.Equal((1, plugin.Length + 3), (yours.Model.Total, yours.Model.All));
        Assert.Equal(["tron"], (await ShowAsync("exchange")).Keys);
        Assert.Equal(plugin, (await ShowAsync("plugin")).Keys);
        var code = await ShowAsync("code");
        Assert.Equal(["x-oddchain"], code.Keys);
        Assert.Equal(("ODDCHAIN", "No name, so its code"),
            (Row(code.Page, "x-oddchain").TextOf("[data-shown-name]"), Row(code.Page, "x-oddchain").TextOf("[data-source]")));
        // Upper case or not, it is the same filter.
        Assert.Equal(["ethereum"], (await ShowAsync("YOURS")).Keys);

        // A value the page does not know narrows nothing.
        var unknown = await ShowAsync("zzz");
        Assert.Equal((plugin.Length + 3, false, null), (unknown.Keys.Length, unknown.Model.Filtered, unknown.Model.Source));
        Assert.Empty(Chosen(unknown.Page, "#FilterSource"));
        Assert.False(unknown.Page.Has("#ClearFilters"));

        // Both filters narrow together.
        var (both, _) = await BrowseAsync(host, store, "show=networks&count=250&source=plugin&searchText=bit");
        Assert.NotEmpty(both.Rows);
        Assert.All(both.Rows, row =>
        {
            Assert.Equal(NameSource.BuiltIn, row.Source);
            Assert.True(row.Holds("bit"));
        });
        Assert.Contains("bitcoin", Keys(both));
    }

    [Fact]
    public async Task The_fields_that_narrow_a_list_are_sent_by_a_form_that_only_reads()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (_, page) = await BrowseAsync(host, store, "show=networks&skip=50&count=50&searchText=a&source=plugin");

        // The fields stand above the list, inside the form that saves, and belong to the other form.
        var fields = page.Part("#NameFilterFields");
        Assert.Equal("NameFilter", fields.Attribute("#FilterSearch", "form"));
        Assert.Equal("NameFilter", fields.Attribute("#FilterSource", "form"));
        Assert.Equal("NameFilter", fields.Attribute("#FilterSubmit", "form"));
        Assert.Equal("submit", fields.Attribute("#FilterSubmit", "type"));
        Assert.Equal(("searchText", "source"), (fields.Attribute("#FilterSearch", "name"), fields.Attribute("#FilterSource", "name")));
        Assert.Equal([NameSources.BuiltIn], Chosen(fields, "#FilterSource"));
        Assert.Equal(["", NameSources.Owner, NameSources.Exchange, NameSources.BuiltIn, NameSources.Code],
            fields.Parts("#FilterSource option").Select(option => option.Attribute("value") ?? ""));
        Assert.False(page.Has("#NameFilterFields script"));

        // A narrowed list starts at its first page: the form carries the list and no place in it.
        var sent = ListAddresses.Sent(page.Part("#NameFilter"));
        Assert.Equal(Path, sent.Path);
        Assert.Equal(Query(("show", "networks")), sent.Query);

        // A page size that is not the first one is kept, and the assets need no word for which list it is.
        var (_, larger) = await BrowseAsync(host, store, "count=100&searchText=u");
        Assert.Equal(Query(("count", "100")), ListAddresses.Sent(larger.Part("#NameFilter")).Query);
        // No field of the form that saves is named like one of the list's address.
        Assert.Empty(page.Parts("#NamesForm [name]").Where(field => field.Attribute("form") is null)
            .Select(field => field.Attribute("name")).Intersect(["show", "skip", "count", "searchText", "source"]));
    }

    [Fact]
    public async Task The_way_out_of_the_filters_and_to_the_other_list_keeps_the_page_size_and_nothing_else()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (model, page) = await BrowseAsync(host, store, "show=networks&count=100&searchText=tron&source=plugin");
        Assert.True(model.Filtered);
        Assert.Equal(["tron"], Keys(model));
        Assert.Equal(Query(("show", "networks"), ("count", "100")), LinkOf(page, "#ClearFilters").Query);
        Assert.Equal(Query(("count", "100")), LinkOf(page, "#ListAssets").Query);
        Assert.Equal(Query(("show", "networks"), ("count", "100")), LinkOf(page, "#ListNetworks").Query);

        // Nothing matches: the page says so and still offers the way out.
        var (none, nonePage) = await BrowseAsync(host, store, "searchText=no-such-thing");
        Assert.Empty(none.Rows);
        Assert.Equal(0, none.Total);
        Assert.Contains("Nothing matches the filters.", nonePage.TextOf("#NoNameMatches"));
        Assert.Empty(LinkOf(nonePage, "#ClearFiltersEmpty").Query);
        Assert.False(nonePage.Has("#NameRows"));
        Assert.False(nonePage.Has("#NamePages"));
        // The switch can still be saved from there, and the lists reached.
        Assert.True(nonePage.Has("#PreferBuiltIn"));
        Assert.Equal(Query(("show", "networks")), LinkOf(nonePage, "#ListNetworks").Query);

        var (_, plain) = await BrowseAsync(host, store);
        Assert.False(plain.Has("#ClearFilters"));
        Assert.False(plain.Has("#NoNameMatches"));
    }

    [Theory]
    [InlineData("show=whatever&count=7&skip=-5&source=zzz")]
    [InlineData("show=&count=0&skip=x&source=&searchText=")]
    [InlineData("show=NETWORKS%20s&count=51")]
    public async Task An_address_the_page_did_not_make_opens_the_assets_from_the_start(string query)
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (model, _) = await BrowseAsync(host, store, query);

        Assert.Equal((NameKinds.Assets, 0, 50, false), (model.Kind, model.Skip, model.Count, model.Filtered));
        Assert.Equal(host.Assets.All.Select(a => a.Code).Take(50), Keys(model));
    }

    [Fact]
    public async Task A_place_behind_the_end_of_a_list_shows_its_last_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        var all = host.Assets.All.Select(a => a.Code).ToArray();

        var (model, page) = await BrowseAsync(host, store, "skip=5000");

        Assert.Equal(50, model.Skip);
        Assert.Equal(all[50..], Keys(model));
        Assert.True(page.Has(Prev));
        // The list is named in upper case, or with blanks around it: it is the same list.
        var (networks, _) = await BrowseAsync(host, store, "show=%20Networks%20&skip=5000&count=500");
        Assert.Equal((NameKinds.Networks, 0, 500), (networks.Kind, networks.Skip, networks.Count));
    }

    // ---- Saving --------------------------------------------------------------------------------------

    [Fact]
    public async Task Save_writes_the_names_of_the_rows_shown_and_comes_back_to_the_same_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (_, page) = await BrowseAsync(host, store, "count=100&searchText=usd&source=plugin");
        var saved = Saved(await SendAsync(host, store, page, input => Row(input, "USDT").Name = "  Dollar   (Tether) "));

        // The same list, narrowed as it was.
        Assert.Equal(Query(("count", "100"), ("searchText", "usd"), ("source", "plugin")), saved.Query);
        var stored = await StoredAsync(host);
        Assert.Equal(new Dictionary<string, string> { ["USDT"] = "Dollar (Tether)" }, stored.Assets);
        Assert.Empty(stored.Networks);
        Assert.False(stored.PreferBuiltIn);

        // It is the owner's name now, so the list of the plugin's names does not hold it any more.
        var (after, _) = await BrowseAsync(host, store, saved);
        Assert.DoesNotContain("USDT", Keys(after));
        var (mine, minePage) = await BrowseAsync(host, store, "source=yours");
        Assert.Equal(["USDT"], Keys(mine));
        Assert.Equal("Dollar (Tether)", Row(minePage, "USDT").TextOf("[data-shown-name]"));
        Assert.Equal(("Dollar (Tether)", "Tether USD"), (minePage.Attribute("#Name_USDT", "value"), minePage.Attribute("#Name_USDT", "placeholder")));
        // The store's pages show it at once.
        Assert.Equal("Dollar (Tether)", (await host.Names.GetAsync(Store)).Asset("USDT"));
    }

    [Fact]
    public async Task A_save_from_a_later_page_comes_back_to_that_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        var last = host.Assets.All[^1].Code;

        var (_, page) = await BrowseAsync(host, store, "skip=50");
        var saved = Saved(await SendAsync(host, store, page, input => Row(input, last).Name = "The last one"));

        Assert.Equal(Query(("skip", "50")), saved.Query);
        var (model, again) = await BrowseAsync(host, store, saved);
        Assert.Equal(50, model.Skip);
        Assert.Equal("The last one", Row(again, last).TextOf("[data-shown-name]"));
    }

    [Fact]
    public async Task An_emptied_field_takes_the_owner_s_name_away()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets["USDT"] = "Dollar";
            n.Assets["BTC"] = "Our Bitcoin";
        })));

        var (_, page) = await BrowseAsync(host, store);
        Saved(await SendAsync(host, store, page, input => Row(input, "USDT").Name = "   "));

        var stored = await StoredAsync(host);
        Assert.Equal(new Dictionary<string, string> { ["BTC"] = "Our Bitcoin" }, stored.Assets);
        var (_, again) = await BrowseAsync(host, store);
        Assert.Equal(("Tether USD", NameSources.BuiltIn), (Row(again, "USDT").TextOf("[data-shown-name]"), Row(again, "USDT").Attribute("[data-source]", "data-source")));
        Assert.Equal("", again.Attribute("#Name_USDT", "value") ?? "");
    }

    [Fact]
    public async Task What_the_page_did_not_show_keeps_what_it_has()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        var last = host.Assets.All[^1].Code;
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.Assets[last] = "On the second page";
            n.Assets["USDT"] = "Dollar";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}", Memo = false };
        })));

        // The first page of the assets, narrowed to one row.
        var (model, page) = await BrowseAsync(host, store, "searchText=bitcoin");
        Assert.DoesNotContain("USDT", Keys(model));
        Saved(await SendAsync(host, store, page, input => Row(input, "BTC").Name = "Our Bitcoin"));

        var stored = await StoredAsync(host);
        Assert.Equal(new[] { "BTC", "USDT", last }.Order(), stored.Assets.Keys.Order());
        Assert.Equal(("Our Bitcoin", "Dollar", "On the second page"), (stored.Assets["BTC"], stored.Assets["USDT"], stored.Assets[last]));
        Assert.Equal(("My Tron", "https://explorer.example/tx/{0}", false), (stored.Networks["tron"].Name, stored.Networks["tron"].TxUrl, stored.Networks["tron"].Memo));

        // And the other way round: a save from the networks leaves the assets alone.
        var (_, networks) = await BrowseAsync(host, store, "show=networks&searchText=ethereum");
        Saved(await SendAsync(host, store, networks, input => Row(input, "ethereum").Name = "Mainnet"));

        stored = await StoredAsync(host);
        Assert.Equal(3, stored.Assets.Count);
        Assert.Equal(["ethereum", "tron"], stored.Networks.Keys.Order());
        Assert.Equal(("Mainnet", "My Tron"), (stored.Networks["ethereum"].Name, stored.Networks["tron"].Name));
    }

    [Fact]
    public async Task A_network_s_name_its_explorer_address_and_its_memo_are_saved_and_taken_away_together()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (_, page) = await BrowseAsync(host, store, "show=networks&count=250");
        var saved = Saved(await SendAsync(host, store, page, input =>
        {
            var tron = Row(input, "tron");
            tron.Name = "Tron, cheap";
            tron.TxUrl = "  https://explorer.example/tx/{0} ";
            tron.Memo = MemoChoices.Needed;
            Row(input, "xrp").Memo = MemoChoices.NotNeeded;
        }));

        Assert.Equal(Query(("show", "networks"), ("count", "250")), saved.Query);
        var stored = (await StoredAsync(host)).Networks;
        Assert.Equal(["tron", "xrp"], stored.Keys.Order());
        Assert.Equal(("Tron, cheap", "https://explorer.example/tx/{0}", true), (stored["tron"].Name, stored["tron"].TxUrl, stored["tron"].Memo));
        Assert.Equal((null, null, false), (stored["xrp"].Name, stored["xrp"].TxUrl, stored["xrp"].Memo));
        var book = await host.Names.GetAsync(Store);
        Assert.Equal("Tron, cheap", book.Network("tron"));
        Assert.Equal("https://explorer.example/tx/" + TxId, book.TxLink("tron", TxId));
        Assert.True(book.MemoWhenExchangeIsSilent("tron"));
        Assert.False(book.MemoWhenExchangeIsSilent("xrp"));

        // The page shows what is stored in the fields.
        var (_, again) = await BrowseAsync(host, store, saved);
        Assert.Equal(("Tron, cheap", "https://explorer.example/tx/{0}"), (again.Attribute("#Name_tron", "value"), again.Attribute("#TxUrl_tron", "value")));
        Assert.Equal([MemoChoices.Needed], Chosen(again, "#Memo_tron"));
        Assert.Equal([MemoChoices.NotNeeded], Chosen(again, "#Memo_xrp"));
        Assert.Equal((NameSources.Owner, NameSources.BuiltIn),
            (Row(again, "tron").Attribute("[data-source]", "data-source"), Row(again, "xrp").Attribute("[data-source]", "data-source")));

        // With all three fields empty nothing is kept of a network. A memo value the form does not have says nothing.
        Saved(await SendAsync(host, store, again, input =>
        {
            var tron = Row(input, "tron");
            tron.Name = " ";
            tron.TxUrl = "";
            tron.Memo = MemoChoices.Unset;
            Row(input, "xrp").Memo = "whatever";
        }));
        Assert.Empty((await StoredAsync(host)).Networks);
        book = await host.Names.GetAsync(Store);
        Assert.Equal("Tron (TRC20)", book.Network("tron"));
        Assert.Equal("https://tronscan.org/#/transaction/" + TxId, book.TxLink("tron", TxId));
        Assert.False(book.MemoWhenExchangeIsSilent("tron"));
        Assert.True(book.MemoWhenExchangeIsSilent("xrp"));
    }

    [Fact]
    public async Task The_switch_is_the_store_s_and_is_saved_from_either_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX", chainName: "TRON Network", assetName: "TetherUS"));

        var (before, page) = await BrowseAsync(host, store);
        Assert.False(before.PreferBuiltIn);
        Assert.Equal(["false"], Chosen(page, "#PreferBuiltIn"));
        Assert.Equal(["false", "true"], page.Parts("#PreferBuiltIn option").Select(option => option.Attribute("value")));
        Assert.Equal("TetherUS", Row(page, "USDT").TextOf("[data-shown-name]"));

        Saved(await SendAsync(host, store, page, input => input.PreferBuiltIn = true));

        Assert.True((await StoredAsync(host)).PreferBuiltIn);
        var (after, afterPage) = await BrowseAsync(host, store);
        Assert.True(after.PreferBuiltIn);
        Assert.Equal(["true"], Chosen(afterPage, "#PreferBuiltIn"));
        var usdt = Row(afterPage, "USDT");
        Assert.Equal(("Tether USD", NameSources.BuiltIn), (usdt.TextOf("[data-shown-name]"), usdt.Attribute("[data-source]", "data-source")));
        // The exchange's name is still told, and an empty field now means the plugin's.
        Assert.Equal("Exchange account: TetherUS", usdt.TextOf("[data-exchange-name]"));
        Assert.Equal("Tether USD", afterPage.Attribute("#Name_USDT", "placeholder"));

        var (_, networks) = await BrowseAsync(host, store, "show=networks");
        Assert.Equal(["true"], Chosen(networks, "#PreferBuiltIn"));
        Assert.Equal(("Tron (TRC20)", NameSources.BuiltIn), (Row(networks, "tron").TextOf("[data-shown-name]"), Row(networks, "tron").Attribute("[data-source]", "data-source")));
        Saved(await SendAsync(host, store, networks, input => input.PreferBuiltIn = false));

        Assert.False((await StoredAsync(host)).PreferBuiltIn);
        Assert.Equal("TRON Network", (await host.Names.GetAsync(Store)).Network("tron"));
    }

    [Fact]
    public async Task What_is_wrong_is_said_the_fields_stay_as_they_were_typed_and_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" })));
        var tooLong = new string('n', NameBook.MaxNameLength + 1);

        var (_, page) = await BrowseAsync(host, store, "show=networks&count=250&searchText=o");
        var sent = await SendAsync(host, store, page, input =>
        {
            input.PreferBuiltIn = true;
            var tron = Row(input, "tron");
            tron.Name = "Typed Tron";
            tron.TxUrl = "http://explorer.example/tx/{0}";
            Row(input, "bitcoin").Name = tooLong;
            Row(input, "solana").Memo = MemoChoices.Needed;
        });

        Assert.EndsWith("/Names.cshtml", Pages.ViewName(sent.Result));
        var errors = sent.Controller.ModelState[string.Empty]!.Errors.Select(error => error.ErrorMessage).Order().ToArray();
        Assert.Equal(["A block explorer address must start with https://.", "A name can have at most 60 characters."], errors);
        Assert.DoesNotContain("saved", Pages.StatusText(sent.Controller));
        var rendered = await ViewRenderer.Default.RenderAsync(sent.Controller, nameof(UIExchangePayNamesController.Names), sent.Result);
        Assert.Empty(rendered.DeadEnds);
        Assert.Contains("A block explorer address must start with https://.", rendered.Text);
        Assert.Contains("A name can have at most 60 characters.", rendered.Text);

        // The fields hold what was typed, so that it can be put right.
        Assert.Equal(("Typed Tron", "http://explorer.example/tx/{0}"), (rendered.Attribute("#Name_tron", "value"), rendered.Attribute("#TxUrl_tron", "value")));
        Assert.Equal(tooLong, rendered.Attribute("#Name_bitcoin", "value"));
        Assert.Equal([MemoChoices.Needed], Chosen(rendered, "#Memo_solana"));
        Assert.Equal(["true"], Chosen(rendered, "#PreferBuiltIn"));
        // What is shown as the name is still what is stored.
        Assert.Equal("My Tron", Row(rendered, "tron").TextOf("[data-shown-name]"));
        // The list is the one the form was sent from, and a second try goes back to it.
        var model = Pages.Model<NamesViewModel>(sent.Result);
        Assert.Equal((NameKinds.Networks, 250, "o"), (model.Kind, model.Count, model.SearchText));
        Assert.Equal(Query(("show", "networks"), ("count", "250"), ("searchText", "o")), ListAddresses.Of(rendered.Attribute("#NamesForm", "action")).Query);

        var stored = await StoredAsync(host);
        Assert.False(stored.PreferBuiltIn);
        var kept = Assert.Single(stored.Networks);
        Assert.Equal(("tron", "My Tron", null, null), (kept.Key, kept.Value.Name, kept.Value.TxUrl, kept.Value.Memo));

        // Put right, the same form goes through.
        Saved(await SendAsync(host, store, rendered, input =>
        {
            Row(input, "tron").TxUrl = "https://explorer.example/tx/{0}";
            Row(input, "bitcoin").Name = "Our Bitcoin";
        }));
        stored = await StoredAsync(host);
        Assert.True(stored.PreferBuiltIn);
        Assert.Equal(["bitcoin", "solana", "tron"], stored.Networks.Keys.Order());
        Assert.Equal(("Typed Tron", "https://explorer.example/tx/{0}", "Our Bitcoin", true),
            (stored.Networks["tron"].Name, stored.Networks["tron"].TxUrl, stored.Networks["bitcoin"].Name, stored.Networks["solana"].Memo));
    }

    [Fact]
    public async Task A_name_for_a_code_this_server_has_no_asset_for_is_shown_at_the_end_where_it_can_be_taken_away()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        // An asset the server took once and does not take any more.
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n => n.Assets["ZZZCOIN"] = "A coin of old")));
        var server = host.Assets.All.Select(a => a.Code).ToArray();

        var (model, page) = await BrowseAsync(host, store, "count=250");
        Assert.Equal([.. server, "ZZZCOIN"], Keys(model));
        Assert.Equal(("A coin of old", NameSources.Owner), (Row(page, "ZZZCOIN").TextOf("[data-shown-name]"), Row(page, "ZZZCOIN").Attribute("[data-source]", "data-source")));
        Assert.Equal("ZZZCOIN", page.Attribute("#Name_ZZZCOIN", "placeholder"));

        Saved(await SendAsync(host, store, page, input => Row(input, "ZZZCOIN").Name = ""));

        Assert.Empty((await StoredAsync(host)).Assets);
        Assert.Equal(server, Keys((await BrowseAsync(host, store, "count=250")).Model));
    }

    [Fact]
    public async Task A_form_the_page_did_not_make_changes_only_what_it_names_properly()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            n.PreferBuiltIn = true;
            n.Assets["BTC"] = "Our Bitcoin";
        })));

        // No fields at all: the switch is where a form without it leaves it, and no name is touched.
        var empty = Controller(host, store);
        Saved((await empty.Names((NamesInput?)null), empty));
        var stored = await StoredAsync(host);
        Assert.False(stored.PreferBuiltIn);
        Assert.Equal(new Dictionary<string, string> { ["BTC"] = "Our Bitcoin" }, stored.Assets);

        // Rows without a key, with a key that is no code, and one in another spelling.
        var odd = Controller(host, store);
        var input = new NamesInput
        {
            Rows =
            [
                null!,
                new NameRowInput { Key = null, Name = "No key" },
                new NameRowInput { Key = "", Name = "An empty key" },
                new NameRowInput { Key = "<script>", Name = "Markup" },
                new NameRowInput { Key = "not a code!", Name = "Words" },
                new NameRowInput { Key = "x-somechain", Name = "A network among the assets" },
                new NameRowInput { Key = " usdt ", Name = "Dollar" }
            ]
        };
        Saved((await odd.Names(input), odd));
        stored = await StoredAsync(host);
        Assert.Equal(new Dictionary<string, string> { ["BTC"] = "Our Bitcoin", ["USDT"] = "Dollar" }, stored.Assets);
        Assert.Empty(stored.Networks);

        // The same for the networks: an id is lower case, and an asset's fields mean nothing there.
        var networks = Controller(host, store);
        var typed = new NamesInput
        {
            Rows =
            [
                new NameRowInput { Key = "-tron", Name = "A dash first" },
                new NameRowInput { Key = "tron network", Name = "Words" },
                new NameRowInput { Key = " Tron ", Name = "My Tron", Memo = "YES" }
            ]
        };
        Saved((await networks.Names(typed, show: "networks"), networks));
        stored = await StoredAsync(host);
        var tron = Assert.Single(stored.Networks);
        Assert.Equal(("tron", "My Tron", true), (tron.Key, tron.Value.Name, tron.Value.Memo));
        Assert.Equal(2, stored.Assets.Count);
    }

    [Fact]
    public async Task A_form_with_more_rows_than_the_largest_page_is_read_as_far_as_the_largest_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        var controller = Controller(host, store);
        var input = new NamesInput
        {
            Rows = Enumerable.Range(0, UIExchangePayNamesController.MaxRows + 25)
                .Select(i => new NameRowInput { Key = "C" + i, Name = "Coin " + i }).ToList()
        };

        Saved((await controller.Names(input), controller));

        var stored = (await StoredAsync(host)).Assets;
        Assert.Equal(UIExchangePayNamesController.MaxRows, stored.Count);
        Assert.Equal("Coin 0", stored["C0"]);
        Assert.Equal("Coin " + (UIExchangePayNamesController.MaxRows - 1), stored["C" + (UIExchangePayNamesController.MaxRows - 1)]);
        Assert.False(stored.ContainsKey("C" + UIExchangePayNamesController.MaxRows));
    }

    [Fact]
    public async Task More_names_than_a_store_can_have_are_refused_with_a_sentence()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Names(n =>
        {
            for (var i = 0; i < NameSettings.MaxEntries; i++)
                n.Assets["C" + i] = "Coin " + i;
        })));

        var controller = Controller(host, store);
        var result = await controller.Names(new NamesInput { Rows = [new NameRowInput { Key = "USDT", Name = "One too many" }] });

        Assert.EndsWith("/Names.cshtml", Pages.ViewName(result));
        Assert.Equal(["A store can name at most 500 assets by hand."], controller.ModelState[string.Empty]!.Errors.Select(error => error.ErrorMessage));
        Assert.False((await StoredAsync(host)).Assets.ContainsKey("USDT"));

        // Taking one away makes room.
        var making = Controller(host, store);
        Saved((await making.Names(new NamesInput
        {
            Rows = [new NameRowInput { Key = "C0", Name = "" }, new NameRowInput { Key = "USDT", Name = "Dollar" }]
        }), making));
        var stored = (await StoredAsync(host)).Assets;
        Assert.Equal((NameSettings.MaxEntries, "Dollar", false), (stored.Count, stored["USDT"], stored.ContainsKey("C0")));
    }

    [Fact]
    public void The_largest_page_of_networks_fits_into_what_the_form_may_send()
    {
        var post = Assert.Single(typeof(UIExchangePayNamesController).GetMethods(),
            method => method.Name == nameof(UIExchangePayNamesController.Names) && method.GetCustomAttribute<HttpPostAttribute>() is not null);
        var limits = post.GetCustomAttribute<RequestFormLimitsAttribute>();

        Assert.NotNull(limits);
        Assert.Equal(ListPaging.Sizes.Max(), UIExchangePayNamesController.MaxRows);
        // Four fields a row, the switch, and the token against forged requests.
        Assert.True(UIExchangePayNamesController.MaxRows * 4 + 2 <= limits.ValueCountLimit);
        // The page's own address is read from the address, never from the form's fields.
        foreach (var name in new[] { "show", "skip", "count", "searchText", "source" })
            Assert.NotNull(Assert.Single(post.GetParameters(), parameter => parameter.Name == name).GetCustomAttribute<FromQueryAttribute>());
    }

    [Fact]
    public async Task The_largest_page_is_rendered_and_sent_whole()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store);

        var (model, page) = await BrowseAsync(host, store, "show=networks&count=500");
        Assert.Equal(NetworkCatalog.All.Count, model.Rows.Count);
        var typed = Typed(page);
        Assert.Equal(Keys(model), typed.Rows.Select(row => row.Key));

        // Sent as it is, nothing is stored: every field was empty.
        Saved(await SendAsync(host, store, page));
        var stored = await StoredAsync(host);
        Assert.Empty(stored.Assets);
        Assert.Empty(stored.Networks);
    }
}
