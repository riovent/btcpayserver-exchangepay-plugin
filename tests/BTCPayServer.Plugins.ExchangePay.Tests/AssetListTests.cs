using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The list of assets as a long list: its pages, what narrows it, and what "Save" saves from a part of it.</summary>
public sealed class AssetListTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-asset-list";
    private const string Path = $"/plugins/{Store}/exchangepay/assets";

    private const string Next = "#AssetPages a.page-link:contains('Next')";
    private const string Prev = "#AssetPages a.page-link:contains('Prev')";
    private static string Size(int size) => $"#AssetPages ul.pagination.ms-auto a.page-link:contains('{size}')";

    private static StoreData NewStore(TestHost host) => host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });

    private static UIExchangePayAssetsController Controller(TestHost host, StoreData store) =>
        Pages.Arm(new UIExchangePayAssetsController(host.Assets, host.Accounts, host.Stores, host.Names, new PlainLocalizer()), store.Id, store);

    /// <summary>An account that takes every asset of the server, so that the list is longer than a page.</summary>
    private static Task<TestAccount> AddAccountWithEverythingAsync(TestHost host) =>
        host.AddAccountAsync(Store, configure: e =>
        {
            foreach (var asset in host.Assets.All)
                e.Offer(asset.Code, "ethereum");
        });

    /// <summary>Opens the list at an address as a browser would, and renders the page it gets.</summary>
    private static async Task<(AssetsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData store, string query = "")
    {
        var controller = Controller(host, store);
        controller.Request.Path = Path;
        controller.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var values = QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.Assets(Number("skip", 0), Number("count", AssetsViewModel.CountDefault), Text("searchText"), Text("state"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAssetsController.Assets), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<AssetsViewModel>(result), page);
    }

    private static Task<(AssetsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, StoreData store, ListAddresses.Address address)
    {
        Assert.Equal(Path, address.Path);
        return BrowseAsync(host, store, string.Join("&", address.Query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}")));
    }

    private static ListAddresses.Address LinkOf(RenderedView page, string selector)
    {
        var address = ListAddresses.Of(page.Attribute(selector, "href"));
        Assert.Equal(Path, address.Path);
        return address;
    }

    private static string[] Codes(AssetsViewModel model) => model.Assets.Select(a => a.Code).ToArray();

    /// <summary>The form that saves, sent with these boxes ticked among the ones the page showed.</summary>
    private static async Task<ListAddresses.Address> SaveAsync(TestHost host, StoreData store, RenderedView page, params string[] ticked)
    {
        var form = page.Part("#AssetsForm");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        var action = ListAddresses.Of(form.Attribute("action"));
        Assert.Equal(Path, action.Path);
        var shown = form.Parts("input[name=shown]").Select(input => input.Attribute("value")!).ToArray();
        Assert.All(ticked, code => Assert.Contains(code, shown));
        var result = await Controller(host, store).Assets(shown, ticked, action.Number("skip"),
            action.Text("count") is null ? AssetsViewModel.CountDefault : action.Number("count"), action.Text("searchText"), action.Text("state"));
        var redirect = Pages.Redirect(result, "Assets");
        Assert.Equal(Store, redirect.RouteValues!["storeId"]);
        return new ListAddresses.Address(Path,
            redirect.RouteValues.Where(pair => pair.Key != "storeId").ToDictionary(pair => pair.Key, pair => pair.Value!.ToString()!, StringComparer.Ordinal), "");
    }

    // ---- Pages -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_short_list_has_no_pager_and_says_nothing_about_a_part()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin").Offer("ETH", "ethereum"));

        var (model, page) = await BrowseAsync(host, store);

        Assert.Equal((3, 3, 3, 0, 50), (model.Assets.Count, model.All, model.Total, model.Skip, model.Count));
        Assert.False(model.Filtered);
        Assert.Equal(3, page.Count("#AssetRows tr"));
        Assert.False(page.Has("#ShownOfAll"));
        Assert.False(page.Has("#AssetPages a.page-link"));
        Assert.False(page.Has("#ClearFilters"));
        Assert.False(page.Has("#NoAssetMatches"));
        // The fields that narrow the list are there all the same.
        Assert.True(page.Has("#FilterSearch"));
        Assert.True(page.Has("#FilterState"));
    }

    [Fact]
    public async Task A_long_list_is_shown_a_page_at_a_time_in_the_server_s_order()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);
        var all = host.Assets.All.Select(a => a.Code).ToArray();
        Assert.True(all.Length is > 50 and < 100, "This test expects a list of two pages.");

        var (first, firstPage) = await BrowseAsync(host, store);
        Assert.Equal(all[..50], Codes(first));
        Assert.Equal((all.Length, all.Length, 0, 50), (first.All, first.Total, first.Skip, first.Count));
        Assert.Equal(50, firstPage.Count("#AssetRows tr"));
        Assert.Contains($"Assets shown here: 50 of {all.Length}.", firstPage.TextOf("#ShownOfAll"));
        Assert.Contains($"1 – 50, Total: {all.Length}", firstPage.TextOf("#AssetPages"));
        Assert.False(firstPage.Has(Prev));
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, "50"), (next.Number("skip"), next.Text("count")));

        var (second, secondPage) = await BrowseAsync(host, store, next);
        Assert.Equal(all[50..], Codes(second));
        Assert.Equal(50, second.Skip);
        Assert.Contains($"Assets shown here: {all.Length - 50} of {all.Length}.", secondPage.TextOf("#ShownOfAll"));
        Assert.False(secondPage.Has(Next));
        Assert.Equal(0, LinkOf(secondPage, Prev).Number("skip"));

        // The pager offers only the sizes the list fills. A larger page, asked for by its address, holds the
        // whole list, and then nothing is said about a part.
        Assert.True(firstPage.Has(Size(50)));
        Assert.False(firstPage.Has(Size(100)));
        var (whole, wholePage) = await BrowseAsync(host, store, "count=100");
        Assert.Equal(all, Codes(whole));
        Assert.Equal(100, whole.Count);
        Assert.False(wholePage.Has("#ShownOfAll"));
        Assert.False(wholePage.Has(Next));
        Assert.False(wholePage.Has(Prev));
    }

    [Fact]
    public async Task A_page_behind_the_end_is_the_last_page_and_a_size_the_pager_does_not_offer_is_the_first_size()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);
        var all = host.Assets.All.Select(a => a.Code).ToArray();

        foreach (var behind in new[] { all.Length, all.Length + 1, 5000, int.MaxValue })
        {
            var (model, _) = await BrowseAsync(host, store, $"skip={behind}");
            Assert.Equal(50, model.Skip);
            Assert.Equal(all[50..], Codes(model));
        }
        var (negative, _) = await BrowseAsync(host, store, "skip=-20");
        Assert.Equal((0, all[0]), (negative.Skip, Codes(negative)[0]));

        foreach (var size in ListPaging.Sizes)
        {
            var (model, _) = await BrowseAsync(host, store, $"count={size}");
            Assert.Equal((size, Math.Min(size, all.Length)), (model.Count, model.Assets.Count));
        }
        foreach (var other in new[] { "0", "-50", "7", "51", "501", "100000", "many", "" })
        {
            var (model, _) = await BrowseAsync(host, store, $"count={other}");
            Assert.Equal((50, 50), (model.Count, model.Assets.Count));
        }
    }

    // ---- What narrows the list ---------------------------------------------------------------------

    [Fact]
    public async Task The_search_finds_a_part_of_the_code_or_of_the_name_whatever_its_case()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);

        var (byName, byNamePage) = await BrowseAsync(host, store, "searchText=eTHer");
        // "Tether USD", "Ether", "Ethereum Classic", "Wrapped Ether" and "Tether Gold", in the server's order.
        Assert.Equal(["USDT", "ETH", "ETC", "WETH", "XAUT"], Codes(byName));
        Assert.Equal((5, host.Assets.All.Count), (byName.Total, byName.All));
        Assert.True(byName.Filtered);
        Assert.Equal("eTHer", byNamePage.Attribute("#FilterSearch", "value"));
        Assert.Contains($"Assets shown here: 5 of {host.Assets.All.Count}.", byNamePage.TextOf("#ShownOfAll"));
        Assert.False(byNamePage.Has("#AssetPages a.page-link"));

        var (byCode, _) = await BrowseAsync(host, store, "searchText=usdc");
        Assert.Equal(["USDC"], Codes(byCode));

        // Blanks around the text are not part of it, and a text of blanks narrows nothing.
        var (trimmed, _) = await BrowseAsync(host, store, "searchText=%20%20doge%20");
        Assert.Equal(["DOGE"], Codes(trimmed));
        Assert.Equal("doge", trimmed.SearchText);
        var (blank, blankPage) = await BrowseAsync(host, store, "searchText=%20%20");
        Assert.Equal((host.Assets.All.Count, (string?)null, false), (blank.Total, blank.SearchText, blank.Filtered));
        Assert.False(blankPage.Has("#ClearFilters"));
    }

    [Fact]
    public async Task A_search_text_is_cut_at_its_longest_and_is_printed_as_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);

        var (longest, _) = await BrowseAsync(host, store, "searchText=" + new string('x', 150));
        Assert.Equal(UIExchangePayAssetsController.MaxSearchLength, longest.SearchText!.Length);
        Assert.Empty(longest.Assets);

        const string markup = "<script>alert(1)</script>\"'&";
        var (model, page) = await BrowseAsync(host, store, "searchText=" + Uri.EscapeDataString(markup));
        Assert.Equal(markup, model.SearchText);
        Assert.Equal(markup, page.Attribute("#FilterSearch", "value"));
        Assert.False(page.Has("#AssetFilterFields script"));
        Assert.Null(LinkOf(page, "#ClearFiltersEmpty").Text("searchText"));
        Assert.Equal(UIExchangePayAssetsController.MaxSearchLength.ToString(), page.Attribute("#FilterSearch", "maxlength"));
    }

    [Fact]
    public async Task The_list_can_be_narrowed_to_the_accepted_the_others_and_the_ones_that_cannot_be_paid()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin").Offer("ETH", "ethereum").Offer("DOGE", "dogecoin"));
        var gone = await host.AddAccountAsync(Store, "okx", configure: e => e.Offer("XRP", "ripple"));
        Pages.Redirect(await Controller(host, store).Assets(["USDT", "BTC", "ETH", "DOGE", "XRP"], ["USDT", "ETH", "XRP"]), "Assets");
        // The only account that took XRP cannot receive any more: XRP stays accepted and nobody can pay with it.
        await host.AccountMarks.MarkErrorAsync(gone.Id, "The key was refused.", true);

        var (every, _) = await BrowseAsync(host, store);
        Assert.Equal(["USDT", "BTC", "ETH", "XRP", "DOGE"], Codes(every));

        var (accepted, acceptedPage) = await BrowseAsync(host, store, "state=accepted");
        Assert.Equal(["USDT", "ETH", "XRP"], Codes(accepted));
        Assert.Equal(AssetStates.Accepted, acceptedPage.Attribute("#FilterState option[selected]", "value"));

        var (off, _) = await BrowseAsync(host, store, "state=off");
        Assert.Equal(["BTC", "DOGE"], Codes(off));

        var (attention, attentionPage) = await BrowseAsync(host, store, "state=attention");
        Assert.Equal(["XRP"], Codes(attention));
        Assert.True(attention.Assets[0].NeedsAttention);
        Assert.Contains("Not payable", attentionPage.TextOf("#AssetRows"));

        // Both at once, and a state in another case.
        var (both, _) = await BrowseAsync(host, store, "state=ACCEPTED&searchText=e");
        Assert.Equal(["USDT", "ETH"], Codes(both));
        var (none, nonePage) = await BrowseAsync(host, store, "state=off&searchText=tether");
        Assert.Empty(none.Assets);
        Assert.Equal("No asset matches the filters. Clear filters", nonePage.TextOf("#NoAssetMatches"));
    }

    [Fact]
    public async Task A_state_the_page_does_not_know_narrows_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));

        foreach (var unknown in new[] { "everything", "on", "1", "accepted,off", "<b>", "" })
        {
            var (model, page) = await BrowseAsync(host, store, "state=" + Uri.EscapeDataString(unknown));
            Assert.Equal((2, (string?)null, false), (model.Assets.Count, model.State, model.Filtered));
            Assert.False(page.Has("#FilterState option[selected]"));
            Assert.False(page.Has("#ClearFilters"));
        }
    }

    [Fact]
    public async Task When_nothing_matches_the_page_says_so_and_leads_back_to_the_whole_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);

        var (model, page) = await BrowseAsync(host, store, "searchText=nothing-like-this&state=accepted&count=100&skip=200");

        Assert.Empty(model.Assets);
        Assert.Equal((0, 0, 100), (model.Total, model.Skip, model.Count));
        Assert.True(page.Has("#NoAssetMatches"));
        Assert.False(page.Has("#AssetRows"));
        Assert.False(page.Has("#ShownOfAll"));
        // Nothing is shown, so there is nothing to save.
        Assert.False(page.Has("#page-primary"));
        Assert.False(page.Has("#NothingOffered"));
        // Both ways back drop what narrows the list and keep the size of its pages.
        foreach (var selector in new[] { "#ClearFilters", "#ClearFiltersEmpty" })
        {
            var back = LinkOf(page, selector);
            Assert.Equal(["count"], back.Query.Keys);
            Assert.Equal("100", back.Text("count"));
        }
        var (whole, _) = await BrowseAsync(host, store, LinkOf(page, "#ClearFilters"));
        Assert.Equal(host.Assets.All.Count, whole.Assets.Count);
    }

    [Fact]
    public async Task The_fields_that_narrow_the_list_are_sent_by_a_form_that_only_reads()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);

        var (_, page) = await BrowseAsync(host, store, "skip=50&count=50&searchText=u&state=off");

        // The fields stand above the list, inside the form that saves, and belong to the other form.
        var fields = page.Part("#AssetFilterFields");
        Assert.Equal("AssetFilter", fields.Attribute("#FilterSearch", "form"));
        Assert.Equal("AssetFilter", fields.Attribute("#FilterState", "form"));
        Assert.Equal("AssetFilter", fields.Attribute("#FilterSubmit", "form"));
        Assert.Equal("submit", fields.Attribute("#FilterSubmit", "type"));
        Assert.Equal(("searchText", "state"), (fields.Attribute("#FilterSearch", "name"), fields.Attribute("#FilterState", "name")));
        Assert.Equal([AssetStates.NotAccepted], fields.Parts("#FilterState option[selected]").Select(o => o.Attribute("value")));
        Assert.Equal(["", AssetStates.Accepted, AssetStates.NotAccepted, AssetStates.Attention],
            fields.Parts("#FilterState option").Select(o => o.Attribute("value") ?? ""));

        var form = page.Part("#AssetFilter");
        var sent = ListAddresses.Sent(form);
        Assert.Equal(Path, sent.Path);
        // A narrowed list starts at its first page: the form carries no place in the list.
        Assert.Empty(sent.Query);

        // A page size that is not the first one is kept.
        var (_, larger) = await BrowseAsync(host, store, "count=100&searchText=u");
        Assert.Equal(new Dictionary<string, string> { ["count"] = "100" }, ListAddresses.Sent(larger.Part("#AssetFilter")).Query);
        // No field of the form that saves is named like one of the list's address.
        Assert.Empty(page.Parts("#AssetsForm [name]").Where(field => field.Attribute("form") is null)
            .Select(field => field.Attribute("name")).Intersect(["skip", "count", "searchText", "state"]));
    }

    [Fact]
    public async Task The_pager_keeps_what_narrows_the_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);
        var notAccepted = host.Assets.All.Select(a => a.Code).Where(code => code != "USDT").ToArray();
        Pages.Redirect(await Controller(host, store).Assets(["USDT"], ["USDT"]), "Assets");

        var (first, firstPage) = await BrowseAsync(host, store, "state=off");
        Assert.Equal(notAccepted[..50], Codes(first));
        Assert.Equal(notAccepted.Length, first.Total);
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, AssetStates.NotAccepted), (next.Number("skip"), next.Text("state")));

        var (second, secondPage) = await BrowseAsync(host, store, next);
        Assert.Equal(notAccepted[50..], Codes(second));
        Assert.Equal(AssetStates.NotAccepted, LinkOf(secondPage, Prev).Text("state"));
        var size = LinkOf(secondPage, Size(50));
        Assert.Equal((AssetStates.NotAccepted, 50), (size.Text("state"), size.Number("skip")));
        // An address that names the state in another way is printed the way the page names it.
        var (_, other) = await BrowseAsync(host, store, "state=%20OFF%20&count=7");
        var link = LinkOf(other, Next);
        Assert.Equal((AssetStates.NotAccepted, "50"), (link.Text("state"), link.Text("count")));
    }

    // ---- Saving a part of the list -----------------------------------------------------------------

    [Fact]
    public async Task Save_saves_the_assets_the_page_showed_and_leaves_every_other_asset_as_it_is()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);
        var all = host.Assets.All.Select(a => a.Code).ToArray();

        // Two assets of the first page.
        var (_, firstPage) = await BrowseAsync(host, store);
        var back = await SaveAsync(host, store, firstPage, all[0], all[3]);
        Assert.Empty(back.Query);

        // One of the second page: the first page's stay accepted, and the same page comes back.
        var (_, secondPage) = await BrowseAsync(host, store, "skip=50");
        Assert.DoesNotContain(all[0], secondPage.Parts("#AssetsForm input[name=shown]").Select(i => i.Attribute("value")));
        back = await SaveAsync(host, store, secondPage, all[52]);
        Assert.Equal(new Dictionary<string, string> { ["skip"] = "50" }, back.Query);
        var (again, againPage) = await BrowseAsync(host, store, back);
        Assert.Equal(all[50..], Codes(again));
        Assert.True(again.Assets.Single(a => a.Code == all[52]).Accepted);
        Assert.NotNull(againPage.Attribute($"#Accept_{all[52]}", "checked"));

        var (accepted, acceptedPage) = await BrowseAsync(host, store, "state=accepted");
        Assert.Equal([all[0], all[3], all[52]], Codes(accepted));

        // Unticking one in the narrowed list takes that one off, and the narrowed list comes back.
        back = await SaveAsync(host, store, acceptedPage, all[0], all[52]);
        Assert.Equal(new Dictionary<string, string> { ["state"] = AssetStates.Accepted }, back.Query);
        var (now, _) = await BrowseAsync(host, store, back);
        Assert.Equal([all[0], all[52]], Codes(now));
        Assert.Equal(new[] { all[0], all[52] }.Select(ExchangePayAssets.IdOf).Order(StringComparer.Ordinal),
            store.GetPaymentMethodConfigs(onlyEnabled: true).Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_form_that_saves_says_which_list_it_was_sent_from()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await AddAccountWithEverythingAsync(host);

        var (_, page) = await BrowseAsync(host, store, "count=100&searchText=coin&state=off");
        var action = ListAddresses.Of(page.Attribute("#AssetsForm", "action"));
        Assert.Equal(Path, action.Path);
        Assert.Equal(new Dictionary<string, string> { ["count"] = "100", ["searchText"] = "coin", ["state"] = "off" }, action.Query);

        var back = await SaveAsync(host, store, page, "DOGE");
        Assert.Equal(action.Query, back.Query);
        // DOGE is accepted now, so the list of the ones that are not does not hold it any more.
        var (model, _) = await BrowseAsync(host, store, back);
        Assert.DoesNotContain("DOGE", Codes(model));
        Assert.True((await BrowseAsync(host, store, "searchText=doge")).Model.Assets.Single().Accepted);
    }

    [Fact]
    public async Task What_a_browser_sends_with_the_form_is_read_as_the_list_reads_its_address()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = NewStore(host);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));

        var redirect = Pages.Redirect(await Controller(host, store).Assets(["USDT", "BTC"], ["BTC"], skip: -30, count: 7,
            searchText: "  " + new string('y', 150) + " ", state: "nothing"), "Assets");

        Assert.Equal(["searchText", "storeId"], redirect.RouteValues!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new string('y', UIExchangePayAssetsController.MaxSearchLength), redirect.RouteValues["searchText"]);
        var (model, _) = await BrowseAsync(host, store);
        Assert.Equal([false, true], model.Assets.Select(a => a.Accepted));

        // An asset the form does not name keeps its state, whatever is ticked.
        Pages.Redirect(await Controller(host, store).Assets(["USDT"], ["USDT", "ETH", "unknown"], skip: 100, count: 250, state: " Attention "), "Assets");
        var (after, _) = await BrowseAsync(host, store);
        Assert.Equal([true, true], after.Assets.Select(a => a.Accepted));
        Assert.Equal(["USDT", "BTC"], Codes(after));
    }
}
