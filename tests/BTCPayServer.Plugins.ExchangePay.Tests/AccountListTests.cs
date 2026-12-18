using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The list of accounts as a long list: its pages, what narrows it, and how an account moves in a part of it.</summary>
public sealed class AccountListTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-account-list";
    private const string Other = "store-account-list-other";
    private const string Path = $"/plugins/{Store}/exchangepay/accounts";

    private const string Next = "#AccountPages a.page-link:contains('Next')";
    private const string Prev = "#AccountPages a.page-link:contains('Prev')";
    private static string Size(int size) => $"#AccountPages ul.pagination.ms-auto a.page-link:contains('{size}')";

    private static UIExchangePayAccountsController Controller(TestHost host, string store = Store) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), store);

    /// <summary>Opens the list at an address as a browser would, and renders the page it gets.</summary>
    private static async Task<(AccountsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, string query = "")
    {
        var controller = Controller(host);
        controller.Request.Path = Path;
        controller.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var values = QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.Accounts(Number("skip", 0), Number("count", AccountsViewModel.CountDefault), Text("searchText"),
            Text("role"), Text("state"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.Accounts), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<AccountsViewModel>(result), page);
    }

    private static string QueryOf(ListAddresses.Address address) =>
        string.Join("&", address.Query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Task<(AccountsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, ListAddresses.Address address)
    {
        Assert.Equal(Path, address.Path);
        return BrowseAsync(host, QueryOf(address));
    }

    private static ListAddresses.Address LinkOf(RenderedView page, string selector)
    {
        var address = ListAddresses.Of(page.Attribute(selector, "href"));
        Assert.Equal(Path, address.Path);
        return address;
    }

    /// <summary>Where a form that changes the order leads back to: the list, with what the answer carries.</summary>
    private static ListAddresses.Address Back(IActionResult result)
    {
        var redirect = Pages.Redirect(result, "Accounts");
        Assert.Equal(Store, redirect.RouteValues!["storeId"]);
        return new ListAddresses.Address(Path,
            redirect.RouteValues.Where(pair => pair.Key != "storeId").ToDictionary(pair => pair.Key, pair => pair.Value!.ToString()!, StringComparer.Ordinal), "");
    }

    private static string[] Labels(AccountsViewModel model) => model.Accounts.Select(a => a.Label).ToArray();

    private static async Task<string[]> OrderAsync(TestHost host, string store = Store) =>
        (await host.Accounts.ListAsync(store)).Select(a => a.Label).ToArray();

    /// <summary>
    /// Accounts named "Till 01", "Till 02", … in that order, at two exchanges in turn. A person can connect
    /// only so many (<see cref="AccountService.MaxAccountsPerStore"/>), so the first two are connected and
    /// the others are written as copies of them: the list has to stay whole whatever that limit becomes.
    /// </summary>
    /// <returns>The ids, in the order of the list.</returns>
    private static async Task<List<string>> AddManyAsync(TestHost host, int count)
    {
        var first = await host.AddAccountAsync(Store, "binance", label: "Till 01");
        var second = await host.AddAccountAsync(Store, "okx", label: "Till 02");
        var ids = new List<string> { first.Id, second.Id };
        await using var db = host.Database.CreateContext();
        var last = (await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == second.Id)).Priority;
        for (var i = 3; i <= count; i++)
        {
            var copy = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == (i % 2 == 0 ? second.Id : first.Id));
            copy.Id = Guid.NewGuid().ToString("N");
            copy.Label = $"Till {i:D2}";
            copy.Priority = last + i;
            copy.AccountUid = "copy-" + copy.Id;
            copy.AccountKey = "copy-" + copy.Id;
            copy.WebhookToken = copy.WebhookToken is null ? null : Guid.NewGuid().ToString("N");
            db.Accounts.Add(copy);
            ids.Add(copy.Id);
        }
        await db.SaveChangesAsync();
        return ids;
    }

    /// <summary>The five accounts most tests here narrow: three at Binance, two at OKX, one of them the main account.</summary>
    private static async Task<Dictionary<string, TestAccount>> AddFiveAsync(TestHost host) => new()
    {
        ["A"] = await host.AddAccountAsync(Store, "binance", label: "A front desk"),
        ["B"] = await host.AddAccountAsync(Store, "okx", label: "B back office", role: AccountRole.Main),
        ["C"] = await host.AddAccountAsync(Store, "binance", label: "C front desk", enabled: false),
        ["D"] = await host.AddAccountAsync(Store, "okx", label: "D kiosk"),
        ["E"] = await host.AddAccountAsync(Store, "binance", label: "E kiosk")
    };

    // ---- Pages -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_one_dialog_of_the_list_is_sent_to_the_address_of_the_account_it_was_opened_for()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "Till 1");
        var second = await host.AddAccountAsync(Store, label: "Till 2");

        var (_, page) = await BrowseAsync(host);

        // One dialog for the list, and a link to it for each account, each with the account's own address.
        var links = page.Parts("a[data-bs-target='#ConfirmModal']");
        Assert.Equal(new[] { first.Id, second.Id }.Select(id => $"{Path}/{id}/delete").Order(), links.Select(link => link.Attribute("href")).Order());
        Assert.Equal(1, page.Count("#ConfirmModal"));
        // BTCPay Server's dialog takes the address of the link it was opened from only while its form has
        // none. The form starts without one, and the page's script takes the address away again when the
        // dialog closes, so that the next account's "Delete" is not sent to the address of the one before.
        Assert.Null(page.Attribute("#ConfirmModal #ConfirmForm", "action"));
        Assert.Equal(1, page.Count("script#ConfirmForEachAccount"));
        var script = page.Html[page.Html.IndexOf("id=\"ConfirmForEachAccount\"", StringComparison.Ordinal)..];
        script = script[..script.IndexOf("</script>", StringComparison.Ordinal)];
        Assert.Contains("getElementById('ConfirmModal').addEventListener('hidden.bs.modal'", script);
        Assert.Contains("getElementById('ConfirmForm')", script);
        Assert.Contains("removeAttribute('action')", script);
        // The dialog is on the page before the script that looks for it.
        Assert.True(page.Html.IndexOf("id=\"ConfirmModal\"", StringComparison.Ordinal) < page.Html.IndexOf("id=\"ConfirmForEachAccount\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_store_without_accounts_has_nothing_to_narrow()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Other, label: "Foreign");

        var (model, page) = await BrowseAsync(host, "searchText=foreign&role=main&state=enabled&skip=50");

        Assert.Empty(model.Accounts);
        Assert.Equal((0, 0), (model.All, model.Skip));
        Assert.True(page.Has("#NoAccounts"));
        Assert.False(page.Has("#AccountFilter"));
        Assert.False(page.Has("#NoAccountMatches"));
        Assert.False(page.Has("#AccountPages"));
        // No account, no dialog to delete one, and no script that looks for the dialog.
        Assert.Equal((0, 0), (page.Count("#ConfirmModal"), page.Count("script#ConfirmForEachAccount")));
    }

    [Fact]
    public async Task A_short_list_has_no_pager_and_numbers_its_accounts()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddFiveAsync(host);
        await host.AddAccountAsync(Other, label: "Foreign");

        var (model, page) = await BrowseAsync(host);

        Assert.Equal(["A front desk", "B back office", "C front desk", "D kiosk", "E kiosk"], Labels(model));
        Assert.Equal((5, 5, 0, 50, false), (model.All, model.Total, model.Skip, model.Count, model.Filtered));
        Assert.Equal([1, 2, 3, 4, 5], model.Accounts.Select(a => a.Position));
        Assert.Equal(["1", "2", "3", "4", "5"], page.TextsOf("#AccountRows [data-position]"));
        Assert.Equal([true, false, false, false, false], model.Accounts.Select(a => a.First));
        Assert.Equal([false, false, false, false, true], model.Accounts.Select(a => a.Last));
        Assert.False(page.Has("#ShownOfAll"));
        Assert.False(page.Has("#AccountPages a.page-link"));
        Assert.False(page.Has("#ClearFilters"));
        // Nothing is above the first and nothing below the last to change places with.
        var rows = page.Parts("#AccountRows tr");
        Assert.NotNull(rows[0].Attribute("button[value=up]", "disabled"));
        Assert.Null(rows[0].Attribute("button[value=down]", "disabled"));
        Assert.Null(rows[2].Attribute("button[value=up]", "disabled"));
        Assert.Null(rows[2].Attribute("button[value=down]", "disabled"));
        Assert.Null(rows[4].Attribute("button[value=up]", "disabled"));
        Assert.NotNull(rows[4].Attribute("button[value=down]", "disabled"));
        Assert.Equal(["receive", "main", "receive", "receive", "receive"], rows.Select(r => r.Attribute("[data-role]", "data-role")));
    }

    [Fact]
    public async Task Every_account_a_store_can_have_fits_the_first_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        for (var i = 1; i <= AccountService.MaxAccountsPerStore; i++)
            await host.AddAccountAsync(Store, i % 2 == 0 ? "okx" : "binance", label: $"Till {i:D2}");
        Assert.True(AccountService.MaxAccountsPerStore <= AccountsViewModel.CountDefault,
            "A store can have more accounts than a page holds now: say so on the accounts page and in the README.");

        var (model, page) = await BrowseAsync(host);

        Assert.Equal((AccountService.MaxAccountsPerStore, AccountService.MaxAccountsPerStore), (model.Accounts.Count, model.Total));
        Assert.True(model.Accounts[^1].Last);
        Assert.False(page.Has("#ShownOfAll"));
        Assert.False(page.Has(Next));
        Assert.False(page.Has(Prev));
    }

    [Fact]
    public async Task A_long_list_is_shown_a_page_at_a_time_in_the_store_s_order()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddManyAsync(host, 57);
        var all = await OrderAsync(host);

        var (first, firstPage) = await BrowseAsync(host);
        Assert.Equal(all[..50], Labels(first));
        Assert.Equal((57, 57, 0, 50), (first.All, first.Total, first.Skip, first.Count));
        Assert.Equal(Enumerable.Range(1, 50), first.Accounts.Select(a => a.Position));
        Assert.Contains("Accounts shown here: 50 of 57.", firstPage.TextOf("#ShownOfAll"));
        Assert.Contains("1 – 50, Total: 57", firstPage.TextOf("#AccountPages"));
        Assert.False(firstPage.Has(Prev));
        // The last row of a page is not the last of the list: the next account is on the next page.
        Assert.True(first.Accounts[0].First);
        Assert.DoesNotContain(first.Accounts, a => a.Last);
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, "50"), (next.Number("skip"), next.Text("count")));

        var (second, secondPage) = await BrowseAsync(host, next);
        Assert.Equal(all[50..], Labels(second));
        Assert.Equal(Enumerable.Range(51, 7), second.Accounts.Select(a => a.Position));
        Assert.Equal(["51", "52", "53", "54", "55", "56", "57"], secondPage.TextsOf("#AccountRows [data-position]"));
        Assert.DoesNotContain(second.Accounts, a => a.First);
        Assert.Equal([false, false, false, false, false, false, true], second.Accounts.Select(a => a.Last));
        Assert.Contains("Accounts shown here: 7 of 57.", secondPage.TextOf("#ShownOfAll"));
        Assert.False(secondPage.Has(Next));
        Assert.Equal(0, LinkOf(secondPage, Prev).Number("skip"));

        // A larger page, asked for by its address, holds the whole list.
        var (whole, wholePage) = await BrowseAsync(host, "count=100");
        Assert.Equal(all, Labels(whole));
        Assert.False(wholePage.Has("#ShownOfAll"));
        Assert.False(wholePage.Has(Next));
    }

    [Fact]
    public async Task A_page_behind_the_end_is_the_last_page_and_a_size_the_pager_does_not_offer_is_the_first_size()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddManyAsync(host, 53);

        foreach (var behind in new[] { 53, 54, 5000, int.MaxValue })
        {
            var (model, _) = await BrowseAsync(host, $"skip={behind}");
            Assert.Equal((50, 3, "Till 51"), (model.Skip, model.Accounts.Count, model.Accounts[0].Label));
        }
        var (negative, _) = await BrowseAsync(host, "skip=-20");
        Assert.Equal((0, "Till 01"), (negative.Skip, negative.Accounts[0].Label));

        foreach (var size in ListPaging.Sizes)
        {
            var (model, _) = await BrowseAsync(host, $"count={size}");
            Assert.Equal((size, Math.Min(size, 53)), (model.Count, model.Accounts.Count));
        }
        foreach (var other in new[] { "0", "-50", "7", "51", "501", "100000", "many", "" })
        {
            var (model, _) = await BrowseAsync(host, $"count={other}");
            Assert.Equal((50, 50), (model.Count, model.Accounts.Count));
        }
    }

    // ---- What narrows the list ---------------------------------------------------------------------

    [Fact]
    public async Task The_search_finds_a_part_of_the_label_or_of_the_exchange_s_name_whatever_its_case()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddFiveAsync(host);
        await host.AddAccountAsync(Other, "binance", label: "Foreign front desk");

        var (byLabel, byLabelPage) = await BrowseAsync(host, "searchText=FRONT");
        Assert.Equal(["A front desk", "C front desk"], Labels(byLabel));
        Assert.Equal((2, 5, true), (byLabel.Total, byLabel.All, byLabel.Filtered));
        // The number in front of an account stays its place among all accounts of the store.
        Assert.Equal([1, 3], byLabel.Accounts.Select(a => a.Position));
        Assert.Equal([true, false], byLabel.Accounts.Select(a => a.First));
        Assert.Equal([false, true], byLabel.Accounts.Select(a => a.Last));
        Assert.Equal("FRONT", byLabelPage.Attribute("#FilterSearch", "value"));
        Assert.Contains("Accounts shown here: 2 of 5.", byLabelPage.TextOf("#ShownOfAll"));

        var (byExchange, _) = await BrowseAsync(host, "searchText=okx");
        Assert.Equal(["B back office", "D kiosk"], Labels(byExchange));

        var (trimmed, _) = await BrowseAsync(host, "searchText=%20%20kiosk%20");
        Assert.Equal(["D kiosk", "E kiosk"], Labels(trimmed));
        Assert.Equal("kiosk", trimmed.SearchText);
        var (blank, blankPage) = await BrowseAsync(host, "searchText=%20%20");
        Assert.Equal((5, (string?)null, false), (blank.Accounts.Count, blank.SearchText, blank.Filtered));
        Assert.False(blankPage.Has("#ClearFilters"));

        var (longest, _) = await BrowseAsync(host, "searchText=" + new string('x', 150));
        Assert.Equal(UIExchangePayAccountsController.MaxSearchLength, longest.SearchText!.Length);
        Assert.Empty(longest.Accounts);
    }

    [Fact]
    public async Task A_search_text_is_printed_as_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddFiveAsync(host);
        const string markup = "<script>alert(1)</script>\"'&";

        var (model, page) = await BrowseAsync(host, "searchText=" + Uri.EscapeDataString(markup));

        Assert.Equal(markup, model.SearchText);
        Assert.Equal(markup, page.Attribute("#FilterSearch", "value"));
        Assert.False(page.Has("#AccountFilter script"));
        Assert.Null(LinkOf(page, "#ClearFiltersEmpty").Text("searchText"));
    }

    [Fact]
    public async Task The_list_can_be_narrowed_to_a_role_and_to_a_status()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddFiveAsync(host);
        await host.AccountMarks.MarkErrorAsync(accounts["D"].Id, "The key was refused.", true);
        // An error that is not a refused key leaves the account enabled.
        await host.AccountMarks.MarkErrorAsync(accounts["E"].Id, "The exchange could not be reached.", false);

        var (main, mainPage) = await BrowseAsync(host, "role=main");
        Assert.Equal(["B back office"], Labels(main));
        Assert.Equal(AccountRole.Main, main.Role);
        Assert.Equal("main", mainPage.Attribute("#FilterRole option[selected]", "value"));

        var (receive, _) = await BrowseAsync(host, "role=RECEIVE");
        Assert.Equal(["A front desk", "C front desk", "D kiosk", "E kiosk"], Labels(receive));

        var (enabled, enabledPage) = await BrowseAsync(host, "state=enabled");
        Assert.Equal(["A front desk", "B back office", "E kiosk"], Labels(enabled));
        Assert.Equal(AccountStates.Enabled, enabledPage.Attribute("#FilterState option[selected]", "value"));

        var (disabled, _) = await BrowseAsync(host, "state=disabled");
        Assert.Equal(["C front desk"], Labels(disabled));

        var (refused, refusedPage) = await BrowseAsync(host, "state=refused");
        Assert.Equal(["D kiosk"], Labels(refused));
        Assert.Contains("Key refused", refusedPage.TextOf("#AccountRows"));

        // All three at once.
        var (several, _) = await BrowseAsync(host, "role=receive&state=enabled&searchText=binance");
        Assert.Equal(["A front desk", "E kiosk"], Labels(several));
        var (none, nonePage) = await BrowseAsync(host, "role=main&state=disabled");
        Assert.Empty(none.Accounts);
        Assert.Equal("No account matches the filters. Clear filters", nonePage.TextOf("#NoAccountMatches"));
        Assert.False(nonePage.Has("#AccountList"));
    }

    [Fact]
    public async Task A_role_or_a_status_the_page_does_not_know_narrows_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddFiveAsync(host);

        foreach (var unknown in new[] { "everything", "0", "1", "Main,Receive", "<b>", "" })
        {
            var (model, page) = await BrowseAsync(host, $"role={Uri.EscapeDataString(unknown)}&state={Uri.EscapeDataString(unknown)}");
            Assert.Equal((5, (AccountRole?)null, (string?)null, false), (model.Accounts.Count, model.Role, model.State, model.Filtered));
            Assert.False(page.Has("#FilterRole option[selected]"));
            Assert.False(page.Has("#FilterState option[selected]"));
            Assert.False(page.Has("#ClearFilters"));
        }
    }

    [Fact]
    public async Task The_filter_is_a_form_that_only_reads_and_starts_the_narrowed_list_at_its_first_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddManyAsync(host, 53);

        var (_, page) = await BrowseAsync(host, "skip=50");
        var form = page.Part("#AccountFilter");
        var plain = ListAddresses.Sent(form);
        Assert.Equal(Path, plain.Path);
        Assert.Equal(["role", "searchText", "state"], plain.Query.Keys.Order(StringComparer.Ordinal));
        Assert.All(plain.Query.Values, value => Assert.Equal("", value));
        Assert.Equal(["", "receive", "main"], form.Parts("#FilterRole option").Select(o => o.Attribute("value") ?? ""));
        Assert.Equal(["", AccountStates.Enabled, AccountStates.KeyRefused, AccountStates.Disabled],
            form.Parts("#FilterState option").Select(o => o.Attribute("value") ?? ""));

        // What a person chooses in the form is what the next page is narrowed to.
        var (narrowed, narrowedPage) = await BrowseAsync(host, ListAddresses.Sent(form, ("searchText", "okx"), ("role", "receive"), ("state", "enabled")));
        Assert.Equal((26, 0), (narrowed.Total, narrowed.Skip));
        Assert.All(narrowed.Accounts, a => Assert.Equal("OKX", a.ExchangeName));
        // The form of the narrowed page holds the same choice, and "Clear filters" drops it.
        var again = ListAddresses.Sent(narrowedPage.Part("#AccountFilter"));
        Assert.Equal(("okx", "receive", "enabled"), (again.Text("searchText"), again.Text("role"), again.Text("state")));
        Assert.Empty(LinkOf(narrowedPage, "#ClearFilters").Query);

        // A page size that is not the first one is kept by the form and by both ways back.
        var (_, larger) = await BrowseAsync(host, "count=100&searchText=nothing-like-this");
        Assert.Equal("100", ListAddresses.Sent(larger.Part("#AccountFilter")).Text("count"));
        foreach (var selector in new[] { "#ClearFilters", "#ClearFiltersEmpty" })
            Assert.Equal(new Dictionary<string, string> { ["count"] = "100" }, LinkOf(larger, selector).Query);
    }

    [Fact]
    public async Task The_pager_keeps_what_narrows_the_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AddManyAsync(host, 120);

        // The 60 accounts at Binance: the odd ones.
        var (first, firstPage) = await BrowseAsync(host, "searchText=binance&role=receive&state=enabled");
        Assert.Equal((60, 50, "Till 01", "Till 99"), (first.Total, first.Accounts.Count, first.Accounts[0].Label, first.Accounts[^1].Label));
        Assert.Equal(99, first.Accounts[^1].Position);
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, "binance", "receive", "enabled"), (next.Number("skip"), next.Text("searchText"), next.Text("role"), next.Text("state")));

        var (second, secondPage) = await BrowseAsync(host, next);
        Assert.Equal((10, "Till 101", "Till 119"), (second.Accounts.Count, second.Accounts[0].Label, second.Accounts[^1].Label));
        Assert.True(second.Accounts[^1].Last);
        var prev = LinkOf(secondPage, Prev);
        Assert.Equal((0, "binance", "receive", "enabled"), (prev.Number("skip"), prev.Text("searchText"), prev.Text("role"), prev.Text("state")));
        var size = LinkOf(secondPage, Size(50));
        Assert.Equal(("binance", "receive", "enabled"), (size.Text("searchText"), size.Text("role"), size.Text("state")));

        // An address that names a filter in another way is printed the way the page names it.
        var (_, other) = await BrowseAsync(host, "role=%20Receive%20&state=ENABLED&count=7");
        var link = LinkOf(other, Next);
        Assert.Equal(("receive", "enabled", "50"), (link.Text("role"), link.Text("state"), link.Text("count")));
    }

    // ---- The order in a part of the list -----------------------------------------------------------

    [Fact]
    public void The_accounts_a_page_showed_take_their_own_places_in_their_new_order()
    {
        string[] all = ["a", "b", "c", "d", "e", "f"];
        static List<string> Merge(string[] all, params string?[] shown) => UIExchangePayAccountsController.MergeOrder(all, shown);

        // The whole list, as before the list could be narrowed.
        Assert.Equal(["f", "e", "d", "c", "b", "a"], Merge(all, "f", "e", "d", "c", "b", "a"));
        // Three of them: the places 1, 3 and 5 are theirs, the others stay.
        Assert.Equal(["e", "b", "a", "d", "c", "f"], Merge(all, "e", "a", "c"));
        // A page of two that stand next to each other.
        Assert.Equal(["a", "b", "d", "c", "e", "f"], Merge(all, "d", "c"));
        // One account alone has nowhere to go, and nothing is nothing.
        Assert.Equal(all, Merge(all, "c"));
        Assert.Equal(all, Merge(all));
        // An id the store does not have, an empty one and one that comes twice do not move anything else.
        Assert.Equal(["e", "b", "c", "d", "a", "f"], Merge(all, "e", "unknown", null, "", "a", "e"));
        Assert.Equal(["B", "a", "b"], UIExchangePayAccountsController.MergeOrder(["a", "B", "b"], ["B", "a"]));
        Assert.Empty(UIExchangePayAccountsController.MergeOrder([], ["a"]));
    }

    [Fact]
    public async Task Dragging_in_a_narrowed_list_moves_only_the_accounts_it_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddFiveAsync(host);
        var foreign = await host.AddAccountAsync(Other, "binance", label: "Foreign");
        var (_, page) = await BrowseAsync(host, "searchText=binance");
        var action = ListAddresses.Of(page.Attribute("#ReorderForm", "action"));
        Assert.Equal(Path + "/reorder", action.Path);
        Assert.Equal(new Dictionary<string, string> { ["searchText"] = "binance" }, action.Query);
        Assert.Equal([accounts["A"].Id, accounts["C"].Id, accounts["E"].Id], page.Parts("#AccountRows tr").Select(r => r.Attribute("data-account-id")));

        // E was dragged to the top of the three; an account of another store is not moved by it.
        var back = Back(await Controller(host).Reorder([accounts["E"].Id, foreign.Id, accounts["A"].Id, accounts["C"].Id], searchText: action.Text("searchText")));

        Assert.Equal(action.Query, back.Query);
        Assert.Equal(["E kiosk", "B back office", "A front desk", "D kiosk", "C front desk"], await OrderAsync(host));
        Assert.Equal(["Foreign"], await OrderAsync(host, Other));
        var (now, _) = await BrowseAsync(host, back);
        Assert.Equal(["E kiosk", "A front desk", "C front desk"], Labels(now));
        Assert.Equal([1, 3, 5], now.Accounts.Select(a => a.Position));
    }

    [Fact]
    public async Task Dragging_on_a_later_page_moves_only_the_accounts_of_that_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddManyAsync(host, 54);
        var before = await OrderAsync(host);
        var (_, page) = await BrowseAsync(host, "skip=50");
        var action = ListAddresses.Of(page.Attribute("#ReorderForm", "action"));
        Assert.Equal(new Dictionary<string, string> { ["skip"] = "50" }, action.Query);
        var shown = page.Parts("#AccountRows tr").Select(r => r.Attribute("data-account-id")!).ToArray();
        Assert.Equal(accounts.Skip(50), shown);

        var back = Back(await Controller(host).Reorder(shown.Reverse().ToArray(), skip: action.Number("skip")));

        Assert.Equal(action.Query, back.Query);
        var after = await OrderAsync(host);
        Assert.Equal(before.Take(50).Concat(["Till 54", "Till 53", "Till 52", "Till 51"]), after);
        var (now, _) = await BrowseAsync(host, back);
        Assert.Equal(["Till 54", "Till 53", "Till 52", "Till 51"], Labels(now));
    }

    [Fact]
    public async Task A_step_in_a_narrowed_list_is_past_the_next_account_it_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddFiveAsync(host);
        var (_, page) = await BrowseAsync(host, "searchText=binance&count=100");
        // Every form that moves an account says which list it was sent from.
        var forms = page.Parts("#AccountRows form[action*='/move']");
        Assert.Equal(3, forms.Count);
        foreach (var form in forms)
        {
            Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
            Assert.Equal(new Dictionary<string, string> { ["count"] = "100", ["searchText"] = "binance" }, ListAddresses.Of(form.Attribute("action")).Query);
        }
        Assert.Equal(Path + "/" + accounts["C"].Id + "/move", ListAddresses.Of(forms[1].Attribute("action")).Path);

        // C goes up past A, the account above it in the narrowed list; B, between them, stays second.
        var back = Back(await Controller(host).Move(accounts["C"].Id, "up", count: 100, searchText: "binance"));
        Assert.Equal(new Dictionary<string, string> { ["count"] = "100", ["searchText"] = "binance" }, back.Query);
        Assert.Equal(["C front desk", "B back office", "A front desk", "D kiosk", "E kiosk"], await OrderAsync(host));

        // Down again, and once more: past E, the last one the list shows.
        await Controller(host).Move(accounts["C"].Id, "down", searchText: "binance");
        Assert.Equal(["A front desk", "B back office", "C front desk", "D kiosk", "E kiosk"], await OrderAsync(host));
        await Controller(host).Move(accounts["C"].Id, "DOWN", searchText: "binance");
        Assert.Equal(["A front desk", "B back office", "E kiosk", "D kiosk", "C front desk"], await OrderAsync(host));

        // The first of the narrowed list has nothing above it there, and the last nothing below it.
        Back(await Controller(host).Move(accounts["A"].Id, "up", searchText: "binance"));
        Back(await Controller(host).Move(accounts["C"].Id, "down", searchText: "binance"));
        Assert.Equal(["A front desk", "B back office", "E kiosk", "D kiosk", "C front desk"], await OrderAsync(host));
    }

    [Fact]
    public async Task An_account_the_filter_no_longer_leaves_moves_among_all_and_one_of_another_store_is_not_found()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddFiveAsync(host);
        var foreign = await host.AddAccountAsync(Other, "binance", label: "Foreign");

        // B is at OKX: the list narrowed to Binance does not hold it, as after a change in another window.
        var back = Back(await Controller(host).Move(accounts["B"].Id, "down", searchText: "binance"));
        Assert.Equal(new Dictionary<string, string> { ["searchText"] = "binance" }, back.Query);
        Assert.Equal(["A front desk", "C front desk", "B back office", "D kiosk", "E kiosk"], await OrderAsync(host));

        Assert.IsType<NotFoundResult>(await Controller(host).Move(foreign.Id, "up", searchText: "binance"));
        Assert.IsType<NotFoundResult>(await Controller(host).Move("no-such-account", "down"));
        Assert.Equal(["A front desk", "C front desk", "B back office", "D kiosk", "E kiosk"], await OrderAsync(host));
        Assert.Equal(["Foreign"], await OrderAsync(host, Other));
    }

    [Fact]
    public async Task What_a_browser_sends_with_a_form_is_read_as_the_list_reads_its_address()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await AddFiveAsync(host);

        var back = Back(await Controller(host).Reorder(null, skip: -30, count: 7, searchText: "  " + new string('y', 150) + " ",
            role: "nobody", state: " Disabled "));

        Assert.Equal(["searchText", "state"], back.Query.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((new string('y', UIExchangePayAccountsController.MaxSearchLength), AccountStates.Disabled), (back.Text("searchText"), back.Text("state")));
        Assert.Equal(["A front desk", "B back office", "C front desk", "D kiosk", "E kiosk"], await OrderAsync(host));

        back = Back(await Controller(host).Move(accounts["E"].Id, "up", skip: 100, count: 250, role: "MAIN"));
        Assert.Equal(new Dictionary<string, string> { ["skip"] = "100", ["count"] = "250", ["role"] = "main" }, back.Query);
        // E is not the main account, so it moved among all accounts.
        Assert.Equal(["A front desk", "B back office", "C front desk", "E kiosk", "D kiosk"], await OrderAsync(host));
        // The page the answer leads to is the last one the narrowed list has.
        var (model, _) = await BrowseAsync(host, back);
        Assert.Equal((0, 250), (model.Skip, model.Count));
        Assert.Equal(["B back office"], Labels(model));
    }
}
