using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The pages for the values an exchange or one account has in place of the store's: the list of the
/// exchanges and the store's accounts with what narrows it, and the page of one exchange or one account
/// with a field for every setting, what it says about each, and what "Save" and "Remove" store.
/// </summary>
public sealed class OwnSettingsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-own-pages";
    private const string Other = "store-own-pages-other";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string Root = $"/plugins/{Store}/exchangepay";
    private const string ListPath = Root + "/settings/own";
    private const string ExchangePath = ListPath + "/exchange/";
    private const string AccountPath = ListPath + "/account/";

    private const string Next = "#OwnSettingsPages a.page-link:contains('Next')";
    private const string Prev = "#OwnSettingsPages a.page-link:contains('Prev')";
    private const string View = "/Views/ExchangePay/EditOwnSettings.cshtml";

    private const string SettlementOff = "Settlement is switched off for the store, so nothing is sold or sent now, whatever is set here.";

    private static UIExchangePayOwnSettingsController Controller(TestHost host, string store = Store) =>
        Pages.Arm(new UIExchangePayOwnSettingsController(host.Settings, host.Accounts, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), store);

    // ---- Opening and sending pages as a browser would ----------------------------------------------

    /// <summary>Opens the list at an address as a browser would, and renders the page it gets.</summary>
    private static async Task<(OwnSettingsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, string query = "")
    {
        var controller = Controller(host);
        controller.Request.Path = ListPath;
        controller.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var values = QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.OwnSettings(Number("skip", 0), Number("count", OwnSettingsViewModel.CountDefault), Text("searchText"),
            Text("kind"), Text("state"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOwnSettingsController.OwnSettings), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<OwnSettingsViewModel>(result), page);
    }

    private static string QueryOf(ListAddresses.Address address) =>
        string.Join("&", address.Query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Task<(OwnSettingsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, ListAddresses.Address address)
    {
        Assert.Equal(ListPath, address.Path);
        return BrowseAsync(host, QueryOf(address));
    }

    private static ListAddresses.Address LinkOf(RenderedView page, string selector)
    {
        var address = ListAddresses.Of(page.Attribute(selector, "href"));
        Assert.Equal(ListPath, address.Path);
        return address;
    }

    private static string[] Ids(OwnSettingsViewModel model) => model.Rows.Select(row => row.Id).ToArray();

    private static string[] Ids(RenderedView page) =>
        page.Parts("#OwnSettingsRows tr").Select(row => row.Attribute("data-id")!).ToArray();

    private static RenderedView ExchangeRow(RenderedView page, string exchange) =>
        page.Part($"#OwnSettingsRows tr[data-kind='{OwnSettingKinds.Exchanges}'][data-id='{exchange}']");

    private static RenderedView AccountRow(RenderedView page, string accountId) =>
        page.Part($"#OwnSettingsRows tr[data-kind='{OwnSettingKinds.Accounts}'][data-id='{accountId}']");

    /// <summary>Opens the page of one exchange or one account by the address a link of another page printed.</summary>
    private static async Task<(OwnSettingsEditViewModel Model, RenderedView Page)> OpenAsync(TestHost host, string path)
    {
        var controller = Controller(host);
        controller.Request.Path = path;
        IActionResult result;
        string action;
        if (path.StartsWith(ExchangePath, StringComparison.Ordinal))
        {
            action = nameof(UIExchangePayOwnSettingsController.ExchangeSettings);
            result = await controller.ExchangeSettings(Uri.UnescapeDataString(path[ExchangePath.Length..]));
        }
        else
        {
            Assert.StartsWith(AccountPath, path);
            action = nameof(UIExchangePayOwnSettingsController.AccountSettings);
            result = await controller.AccountSettings(Uri.UnescapeDataString(path[AccountPath.Length..]));
        }
        Assert.Equal(View, Pages.ViewName(result));
        var page = await ViewRenderer.Default.RenderAsync(controller, action, result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<OwnSettingsEditViewModel>(result), page);
    }

    private static Task<(OwnSettingsEditViewModel Model, RenderedView Page)> ExchangeAsync(TestHost host, string exchange) =>
        OpenAsync(host, ExchangePath + exchange);

    private static Task<(OwnSettingsEditViewModel Model, RenderedView Page)> AccountAsync(TestHost host, TestAccount account) =>
        OpenAsync(host, AccountPath + account.Id);

    private static RenderedView Field(RenderedView page, string key) => page.Part($"#OwnSettingsForm [data-setting='{key}']");

    private static string FieldId(string key) => "Own_" + key.Replace('.', '_');

    /// <summary>
    /// What the form sends when it is sent as the page rendered it: for every setting its key and what
    /// stands in its field. The fields are numbered from 0 without a gap, as a list of a form must be.
    /// </summary>
    private static OwnSettingsInput Typed(RenderedView page)
    {
        var input = new OwnSettingsInput();
        var rows = page.Parts("#OwnSettingsForm [data-setting]");
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            Assert.Equal($"Values[{i}].Key", row.Attribute("input[type=hidden]", "name"));
            var key = row.Attribute("input[type=hidden]", "value");
            Assert.Equal(row.Attribute("data-setting"), key);
            string? value;
            if (row.Has("select"))
            {
                Assert.Equal($"Values[{i}].Value", row.Attribute("select", "name"));
                // A browser sends the one option that is chosen.
                value = Assert.Single(row.Parts("select option[selected]")).Attribute("value");
            }
            else
            {
                Assert.Equal($"Values[{i}].Value", row.Attribute("input:not([type=hidden])", "name"));
                value = row.Attribute("input:not([type=hidden])", "value");
            }
            input.Values.Add(new OwnSettingValueInput { Key = key, Value = value });
        }
        return input;
    }

    private static void Type(OwnSettingsInput input, string key, string? value) =>
        Assert.Single(input.Values, field => field.Key == key).Value = value;

    private static OwnSettingsInput Hand(params (string? Key, string? Value)[] fields) =>
        new() { Values = fields.Select(field => new OwnSettingValueInput { Key = field.Key, Value = field.Value }).ToList() };

    private static Task<IActionResult> PostAsync(UIExchangePayOwnSettingsController controller, string path, OwnSettingsInput? input)
    {
        controller.Request.Path = path;
        if (path.StartsWith(ExchangePath, StringComparison.Ordinal))
            return controller.ExchangeSettings(Uri.UnescapeDataString(path[ExchangePath.Length..]), input);
        Assert.StartsWith(AccountPath, path);
        return controller.AccountSettings(Uri.UnescapeDataString(path[AccountPath.Length..]), input);
    }

    /// <summary>Sends the form that saves as the page rendered it, after a person changed some of its fields.</summary>
    private static async Task<(IActionResult Result, UIExchangePayOwnSettingsController Controller)> SendAsync(TestHost host, RenderedView page,
        Action<OwnSettingsInput>? change = null)
    {
        var form = page.Part("#OwnSettingsForm");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        var action = ListAddresses.Of(form.Attribute("action"));
        Assert.Empty(action.Query);
        var input = Typed(page);
        change?.Invoke(input);
        var controller = Controller(host);
        return (await PostAsync(controller, action.Path, input), controller);
    }

    /// <summary>Sends a form that was not made by the page: only the fields it is given.</summary>
    private static async Task<(IActionResult Result, UIExchangePayOwnSettingsController Controller)> SendByHandAsync(TestHost host, string path,
        OwnSettingsInput? input)
    {
        var controller = Controller(host);
        return (await PostAsync(controller, path, input), controller);
    }

    /// <summary>Presses "Remove all values of its own" on a page that has the button.</summary>
    private static async Task<(IActionResult Result, UIExchangePayOwnSettingsController Controller)> RemoveAsync(TestHost host, RenderedView page)
    {
        var form = page.Part("#ClearForm");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        Assert.True(form.Has("button#ClearOwnSettings[type=submit]"));
        var path = ListAddresses.Of(form.Attribute("action")).Path;
        Assert.EndsWith("/clear", path);
        var target = path[..^"/clear".Length];
        var controller = Controller(host);
        controller.Request.Path = path;
        var result = target.StartsWith(ExchangePath, StringComparison.Ordinal)
            ? await controller.ClearExchangeSettings(Uri.UnescapeDataString(target[ExchangePath.Length..]))
            : await controller.ClearAccountSettings(Uri.UnescapeDataString(target[AccountPath.Length..]));
        return (result, controller);
    }

    /// <summary>A save or a removal that went through leads back to the page it was sent from.</summary>
    private static void AssertBackAt((IActionResult Result, UIExchangePayOwnSettingsController Controller) sent, SettingLayer layer, string id)
    {
        var redirect = Pages.Redirect(sent.Result, layer == SettingLayer.Exchange
            ? nameof(UIExchangePayOwnSettingsController.ExchangeSettings)
            : nameof(UIExchangePayOwnSettingsController.AccountSettings));
        Assert.Equal(Store, redirect.RouteValues!["storeId"]);
        Assert.Equal(id, redirect.RouteValues[layer == SettingLayer.Exchange ? "exchange" : "accountId"]);
        Assert.Null(redirect.ControllerName);
    }

    private static void AssertSaved((IActionResult Result, UIExchangePayOwnSettingsController Controller) sent, SettingLayer layer, string id)
    {
        AssertBackAt(sent, layer, id);
        Assert.Equal("The values were saved and hold from now on. An invoice that is open keeps the address and the amount it was given.",
            Pages.StatusText(sent.Controller));
    }

    /// <summary>A save that was refused shows the page again, with what was typed.</summary>
    private static async Task<(OwnSettingsEditViewModel Model, RenderedView Page)> RefusedAsync(
        (IActionResult Result, UIExchangePayOwnSettingsController Controller) sent)
    {
        Assert.Equal(View, Pages.ViewName(sent.Result));
        Assert.Equal("", Pages.StatusText(sent.Controller));
        var model = Pages.Model<OwnSettingsEditViewModel>(sent.Result);
        var action = model.ForExchange ? nameof(UIExchangePayOwnSettingsController.ExchangeSettings) : nameof(UIExchangePayOwnSettingsController.AccountSettings);
        var page = await ViewRenderer.Default.RenderAsync(sent.Controller, action, sent.Result);
        Assert.Empty(page.DeadEnds);
        return (model, page);
    }

    private static string[] Summary(UIExchangePayOwnSettingsController controller) =>
        controller.ModelState.TryGetValue("", out var entry) ? entry.Errors.Select(error => error.ErrorMessage).ToArray() : [];

    // ---- What is stored ------------------------------------------------------------------------------

    /// <summary>The values as the row of the store holds them, read by a process that never saw them before.</summary>
    private static async Task<SettingOverrides> StoredAsync(TestHost host) => (await host.Fork().Settings.GetAsync(Store)).Overrides;

    private static async Task<SortedDictionary<string, string>> StoredAsync(TestHost host, SettingLayer layer, string id) =>
        new((await StoredAsync(host)).Of(layer, id).ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.Ordinal);

    private static SortedDictionary<string, string> Values(params (string Key, string Value)[] values) =>
        new(values.ToDictionary(value => value.Key, value => value.Value), StringComparer.Ordinal);

    private static async Task OwnAsync(TestHost host, SettingLayer layer, string id, string key, string value) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value)));

    /// <summary>Stores a value as an earlier or a later version could have left it: nothing judges it.</summary>
    private static async Task LeftBehindAsync(TestHost host, SettingLayer layer, string id, string key, string value) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value), _ => []));

    private Task AllowAsync(TestAccount account, string column) =>
        database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"{column}\" = true WHERE \"Id\" = '{account.Id}'");

    private static async Task SettleAsync(TestHost host, Action<SettlementSettings> change)
    {
        var settings = new SettlementSettings { Enabled = true };
        change(settings);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, Pages.UserId));
    }

    private static Task<TestAccount> MainAsync(TestHost host, string exchange = "kraken", string? label = null) =>
        host.AddAccountAsync(Store, exchange, "900", role: Data.AccountRole.Main, label: label, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", minDeposit: 1m);
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
        });

    // ---- The list --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_an_account_lists_the_exchanges_and_says_what_a_value_there_does()
    {
        await using var host = await TestHost.CreateAsync(database);

        var (model, page) = await BrowseAsync(host);

        var exchanges = ExchangeRegistry.All.Select(d => d.Id).ToArray();
        Assert.Equal(11, exchanges.Length);
        Assert.Equal(exchanges, Ids(model));
        Assert.Equal(exchanges, Ids(page));
        Assert.Equal((11, 11, 0, 50, 0), (model.All, model.Total, model.Skip, model.Count, model.Accounts));
        Assert.False(model.Filtered);
        Assert.Equal("Settings per exchange and account", page.TextOf("h2"));
        Assert.Contains("An account's value comes first, then its exchange's, then the store's.", page.TextOf("#OwnSettingsMeaning"));
        foreach (var descriptor in ExchangeRegistry.All)
        {
            var row = ExchangeRow(page, descriptor.Id);
            Assert.Equal(descriptor.DisplayName, row.TextOf("[data-name]"));
            Assert.Equal("The store has no account there.", row.TextOf("[data-accounts]"));
            Assert.Equal("None", row.TextOf("[data-no-values]"));
            Assert.False(row.Has("[data-values]"));
            Assert.Equal(ExchangePath + descriptor.Id, ListAddresses.Of(row.Attribute($"#Edit_exchange_{descriptor.Id}", "href")).Path);
        }
        // The whole list is on the page, so nothing is said about a part of it and there is nothing to clear.
        Assert.False(page.Has("#ShownOfAll"));
        Assert.False(page.Has("#ClearFilters"));
        Assert.False(page.Has("#NoOwnSettingsMatches"));
        Assert.False(page.Has(Next));
        Assert.False(page.Has(Prev));
        Assert.Contains("What you set for an exchange holds for the accounts you connect there later.", page.TextOf("#NoAccountsYet"));
        Assert.Equal(Root + "/accounts", ListAddresses.Of(page.Attribute("#NoAccountsYet a", "href")).Path);
        Assert.Equal(Root + "/settings", ListAddresses.Of(page.Attribute("#BackToSettings", "href")).Path);
    }

    [Fact]
    public async Task The_list_names_every_account_after_the_exchanges_with_the_values_each_has_in_use()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "101", label: "Shop till");
        var office = await host.AddAccountAsync(Store, "okx", "102", label: "Back office", enabled: false);
        var treasury = await MainAsync(host, label: "Treasury");
        // An account of another store is not this store's.
        await host.AddAccountAsync(Other, "binance", "103", label: "Elsewhere");

        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.LockScope, "Network");
        await OwnAsync(host, SettingLayer.Exchange, "gate", SettingCatalog.OwnSaleValuePerDay, "250.5");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.Convert, "false");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ForwardApproval, "Manual");
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.CatalogueMaxAgeMinutes, "60");
        // Stored, and nothing for the list: a value that does nothing for a main account, one that can't be
        // used, and one for a setting this version does not know.
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.ReleaseGraceMinutes, "30");
        await LeftBehindAsync(host, SettingLayer.Account, office.Id, SettingCatalog.PollSeconds, "often");
        await LeftBehindAsync(host, SettingLayer.Exchange, "kraken", "SettingOfALaterVersion", "7");

        var (model, page) = await BrowseAsync(host);

        var accounts = (await host.Accounts.ListAsync(Store)).Select(a => a.Id).ToArray();
        Assert.Equal(new[] { till.Id, office.Id, treasury.Id }.Order(StringComparer.Ordinal), accounts.Order(StringComparer.Ordinal));
        Assert.Equal(ExchangeRegistry.All.Select(d => d.Id).Concat(accounts), Ids(page));
        Assert.Equal((14, 14, 3), (model.All, model.Total, model.Accounts));
        Assert.False(page.Has("#NoAccountsYet"));

        // An exchange: how many of the store's accounts are there, and its values in the order of its page.
        var binance = ExchangeRow(page, "binance");
        Assert.Equal("1 account(s) of the store", binance.TextOf("[data-accounts]"));
        Assert.Equal(new[] { SettingCatalog.LockScope, SettingCatalog.PollSeconds }, binance.Parts("[data-values] li").Select(li => li.Attribute("data-key")));
        Assert.Equal(new[]
        {
            "What one invoice holds: The asset on one network",
            "Time between two reads of an account while an invoice waits: 20 seconds"
        }, binance.TextsOf("[data-values] li"));
        Assert.Equal("Largest total of an account's own sales in 24 hours: 250.5", ExchangeRow(page, "gate").TextOf("[data-values] li"));
        Assert.Equal("The store has no account there.", ExchangeRow(page, "gate").TextOf("[data-accounts]"));
        // The main account is one of the store's accounts at Kraken, and the value of a later version is not shown.
        Assert.Equal("1 account(s) of the store", ExchangeRow(page, "kraken").TextOf("[data-accounts]"));
        Assert.Equal("None", ExchangeRow(page, "kraken").TextOf("[data-no-values]"));

        // An account: its label, its exchange, what it is, and its values with a choice by its name.
        var tillRow = AccountRow(page, till.Id);
        Assert.Equal("Shop till", tillRow.TextOf("[data-name]"));
        Assert.Equal("Binance", tillRow.TextOf("[data-exchange]"));
        Assert.Equal(new[] { "Account" }, tillRow.TextsOf(".badge"));
        Assert.Equal(new[]
        {
            "Keep the account after an invoice expired: 45 minutes",
            "Sell what was received: No",
            "Approving transfers: Ask me before each transfer"
        }, tillRow.TextsOf("[data-values] li"));
        Assert.Equal(AccountPath + till.Id, ListAddresses.Of(tillRow.Attribute($"#Edit_account_{till.Id}", "href")).Path);

        var officeRow = AccountRow(page, office.Id);
        Assert.Equal(new[] { "Account", "Disabled" }, officeRow.TextsOf(".badge"));
        Assert.Equal("OKX", officeRow.TextOf("[data-exchange]"));
        Assert.Equal("None", officeRow.TextOf("[data-no-values]"));

        var treasuryRow = AccountRow(page, treasury.Id);
        Assert.Equal(new[] { "Account", "Main account" }, treasuryRow.TextsOf(".badge"));
        Assert.Equal("Read the account's assets and networks again after: 60 minutes", treasuryRow.TextOf("[data-values] li"));
    }

    [Fact]
    public async Task The_list_is_narrowed_by_a_text_by_what_a_row_is_and_by_whether_it_has_values()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "201", label: "Shop till");
        var office = await host.AddAccountAsync(Store, "okx", "202", label: "Back office");
        var treasury = await MainAsync(host, label: "Treasury");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Exchange, "gate", SettingCatalog.MaxSaleValue, "250");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.CatalogueMaxAgeMinutes, "60");
        var exchanges = ExchangeRegistry.All.Select(d => d.Id).ToArray();
        var accounts = (await host.Accounts.ListAsync(Store)).Select(a => a.Id).ToArray();

        async Task<string[]> ShownAsync(string query)
        {
            var (model, page) = await BrowseAsync(host, query);
            Assert.Equal(Ids(model), Ids(page));
            Assert.Equal(14, model.All);
            Assert.Equal(model.Rows.Count, model.Total);
            return Ids(model);
        }

        // A text: a part of a name, of an exchange's id, of the name of an account's exchange, or of the
        // name of a setting the row has a value for. Capitals make no difference.
        Assert.Equal(new[] { till.Id }, await ShownAsync("searchText=shop"));
        Assert.Equal(new[] { "okx", office.Id }, await ShownAsync("searchText=OKX"));
        Assert.Equal(new[] { "binance", till.Id }, await ShownAsync("searchText=binance"));
        Assert.Equal(new[] { "cryptocom" }, await ShownAsync("searchText=Crypto.com"));
        Assert.Equal(new[] { "cryptocom" }, await ShownAsync("searchText=cryptocom"));
        Assert.Equal(new[] { "gate" }, await ShownAsync("searchText=largest%20sale"));
        Assert.Equal(new[] { till.Id }, await ShownAsync("searchText=invoice%20expired"));
        // What a row is.
        Assert.Equal(exchanges, await ShownAsync("kind=exchanges"));
        Assert.Equal(accounts, await ShownAsync("kind=accounts"));
        Assert.Equal(accounts, await ShownAsync("kind=ACCOUNTS"));
        // Whether it has a value of its own.
        Assert.Equal(new[] { "binance", "gate" }.Concat(accounts.Where(id => id != office.Id)), await ShownAsync("state=set"));
        Assert.Equal(exchanges.Where(id => id is not ("binance" or "gate")).Append(office.Id), await ShownAsync("state=unset"));
        // Together they narrow further.
        Assert.Equal(new[] { "binance", "gate" }, await ShownAsync("kind=exchanges&state=set"));
        Assert.Equal(new[] { till.Id }, await ShownAsync("searchText=binance&kind=accounts"));
        Assert.Equal(new[] { office.Id }, await ShownAsync("kind=accounts&state=unset"));
        Assert.Empty(await ShownAsync("searchText=binance&kind=accounts&state=unset"));

        // A value the page does not know narrows nothing, and neither does a text of spaces.
        var (unknown, unknownPage) = await BrowseAsync(host, "kind=everything&state=maybe&searchText=%20%20");
        Assert.Equal(14, unknown.Rows.Count);
        Assert.False(unknown.Filtered);
        Assert.Equal((null, null, null), (unknown.Kind, unknown.State, unknown.SearchText));
        Assert.False(unknownPage.Has("#ClearFilters"));
        // No name is longer than the text the list is searched for, so a longer one is cut.
        var (cut, _) = await BrowseAsync(host, "searchText=" + new string('a', 150));
        Assert.Equal(new string('a', UIExchangePayOwnSettingsController.MaxSearchLength), cut.SearchText);
    }

    [Fact]
    public async Task The_filter_form_leads_to_the_narrowed_list_and_the_page_shows_what_narrows_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "301", label: "Shop till");
        await host.AddAccountAsync(Store, "okx", "302", label: "Back office");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");

        var (_, whole) = await BrowseAsync(host);
        var form = whole.Part("#OwnSettingsFilter");
        Assert.Equal(new[] { "", OwnSettingKinds.Exchanges, OwnSettingKinds.Accounts }, form.Parts("#FilterKind option").Select(o => o.Attribute("value")));
        Assert.Equal(new[] { "", OwnSettingStates.WithValues, OwnSettingStates.WithoutValues }, form.Parts("#FilterState option").Select(o => o.Attribute("value")));
        Assert.Equal("100", form.Attribute("#FilterSearch", "maxlength"));

        // Sent as a person filled it in.
        var sent = ListAddresses.Sent(form, ("searchText", "shop"), ("kind", OwnSettingKinds.Accounts), ("state", OwnSettingStates.WithValues));
        var (model, page) = await BrowseAsync(host, sent);
        Assert.Equal(new[] { till.Id }, Ids(model));
        Assert.True(model.Filtered);
        Assert.Equal(("shop", OwnSettingKinds.Accounts, OwnSettingStates.WithValues), (model.SearchText, model.Kind, model.State));
        // The form of the narrowed page holds what narrows it, so sending it again changes nothing.
        Assert.Equal("shop", page.Attribute("#FilterSearch", "value"));
        Assert.Equal(OwnSettingKinds.Accounts, page.Attribute("#FilterKind option[selected]", "value"));
        Assert.Equal(OwnSettingStates.WithValues, page.Attribute("#FilterState option[selected]", "value"));
        Assert.Equal(new[] { till.Id }, Ids((await BrowseAsync(host, ListAddresses.Sent(page.Part("#OwnSettingsFilter")))).Model));
        Assert.Equal("Shown here: 1 of 13.", page.TextOf("#ShownOfAll"));
        // "Clear filters" leads back to the whole list.
        var cleared = LinkOf(page, "#ClearFilters");
        Assert.Empty(cleared.Query);
        Assert.Equal(13, (await BrowseAsync(host, cleared)).Model.Rows.Count);

        // Nothing matches: the page says so and offers the way back, and has no table.
        var (none, nonePage) = await BrowseAsync(host, ListAddresses.Sent(form, ("searchText", "no such name")));
        Assert.Empty(none.Rows);
        Assert.Equal(0, none.Total);
        Assert.Contains("Nothing matches the filters.", nonePage.TextOf("#NoOwnSettingsMatches"));
        Assert.Empty(LinkOf(nonePage, "#ClearFiltersEmpty").Query);
        Assert.False(nonePage.Has("#OwnSettingsRows"));
        Assert.False(nonePage.Has("#ShownOfAll"));
        Assert.Equal("no such name", nonePage.Attribute("#FilterSearch", "value"));
    }

    [Fact]
    public async Task A_list_longer_than_a_page_is_paged_and_the_pages_keep_what_narrows_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        for (var i = 0; i < 45; i++)
            await host.AddAccountAsync(Store, i % 2 == 0 ? "binance" : "okx", $"4{i:D3}", label: $"Till {i:D2}");
        var all = ExchangeRegistry.All.Select(d => d.Id).Concat((await host.Accounts.ListAsync(Store)).Select(a => a.Id)).ToArray();
        Assert.Equal(56, all.Length);

        var (first, firstPage) = await BrowseAsync(host);
        Assert.Equal(all[..50], Ids(first));
        Assert.Equal((56, 56, 0, 50), (first.All, first.Total, first.Skip, first.Count));
        Assert.Equal(50, firstPage.Count("#OwnSettingsRows tr"));
        Assert.Equal("Shown here: 50 of 56.", firstPage.TextOf("#ShownOfAll"));
        Assert.False(firstPage.Has(Prev));
        var next = LinkOf(firstPage, Next);
        Assert.Equal((50, "50"), (next.Number("skip"), next.Text("count")));

        var (second, secondPage) = await BrowseAsync(host, next);
        Assert.Equal(all[50..], Ids(second));
        Assert.Equal(50, second.Skip);
        Assert.Equal("Shown here: 6 of 56.", secondPage.TextOf("#ShownOfAll"));
        Assert.False(secondPage.Has(Next));
        Assert.Equal(0, LinkOf(secondPage, Prev).Number("skip"));

        // A page behind the end shows the last one, and a start before the list its first.
        Assert.Equal(all[50..], Ids((await BrowseAsync(host, "skip=5000")).Model));
        Assert.Equal(all[..50], Ids((await BrowseAsync(host, "skip=-7")).Model));
        // A larger page holds the whole list. A size the pager does not offer counts as the first.
        var (whole, wholePage) = await BrowseAsync(host, "count=100");
        Assert.Equal(all, Ids(whole));
        Assert.False(wholePage.Has("#ShownOfAll"));
        Assert.False(wholePage.Has(Next));
        Assert.Equal(50, (await BrowseAsync(host, "count=7")).Model.Count);
        // The filter form of a page with another size keeps the size.
        Assert.Equal("100", ListAddresses.Sent(wholePage.Part("#OwnSettingsFilter")).Text("count"));
        Assert.False(firstPage.Has("#OwnSettingsFilter input[name=count]"));

        // What narrows the list goes along to its next page, and the narrowed list starts at its first.
        // Every account's label has an "i", and so have seven of the exchanges' names.
        var (narrowed, narrowedPage) = await BrowseAsync(host, "state=unset&searchText=i");
        Assert.Equal(52, narrowed.Total);
        Assert.Equal("Shown here: 50 of 56.", narrowedPage.TextOf("#ShownOfAll"));
        var onward = LinkOf(narrowedPage, Next);
        Assert.Equal((50, "unset", "i"), (onward.Number("skip"), onward.Text("state"), onward.Text("searchText")));
        var (rest, restPage) = await BrowseAsync(host, onward);
        Assert.Equal(2, rest.Rows.Count);
        Assert.Equal((52, 50), (rest.Total, rest.Skip));
        Assert.Equal("unset", LinkOf(restPage, Prev).Text("state"));
        Assert.Null(ListAddresses.Sent(restPage.Part("#OwnSettingsFilter")).Text("skip"));
        Assert.Null(LinkOf(restPage, "#ClearFilters").Text("skip"));
    }

    // ---- The page of an exchange or an account ---------------------------------------------------------

    /// <summary>What the store's value of each setting reads like on a page while the store never saved anything.</summary>
    public static TheoryData<string, string, string> Defaults => new()
    {
        { SettingCatalog.LockScope, "Asset", "The asset on every network" },
        { SettingCatalog.MaxAmountSlots, "50", "50" },
        { SettingCatalog.ReleaseGraceMinutes, "10", "10 minutes" },
        { SettingCatalog.PaidCooldownMinutes, "2", "2 minutes" },
        { SettingCatalog.PollSeconds, "15", "15 seconds" },
        { SettingCatalog.PushedPollSeconds, "60", "60 seconds" },
        { SettingCatalog.LatePollSeconds, "180", "180 seconds" },
        { SettingCatalog.CatalogueMaxAgeMinutes, "30", "30 minutes" },
        { SettingCatalog.AddressMaxAgeMinutes, "360", "360 minutes" },
        { SettingCatalog.Convert, "false", "No" },
        { SettingCatalog.TargetAsset, "USDT", "USDT" },
        { SettingCatalog.MinSaleValue, "0", "0" },
        { SettingCatalog.MaxSaleValue, "1000", "1000" },
        { SettingCatalog.OwnSaleValuePerDay, "", "No limit of its own" },
        { SettingCatalog.MaxPriceGapPercent, "2", "2 percent" },
        { SettingCatalog.Forward, "false", "No" },
        { SettingCatalog.ForwardMinAmount, "0", "0" },
        { SettingCatalog.ForwardMaxFeePercent, "1", "1 percent" },
        { SettingCatalog.ForwardApproval, "Automatic", "Send without asking" },
        { SettingCatalog.ForwardUnconverted, "false", "No" }
    };

    [Fact]
    public void Every_setting_an_exchange_can_have_a_value_for_is_among_the_ones_the_pages_are_tested_with() =>
        Assert.Equal(SettingCatalog.All.Select(d => d.Key), Defaults.Select(row => row.Data.Item1));

    [Theory]
    [MemberData(nameof(Defaults))]
    public async Task An_exchange_s_page_has_a_field_for_the_setting_that_names_the_store_s_value(string key, string stored, string shown)
    {
        await using var host = await TestHost.CreateAsync(database);
        var definition = SettingCatalog.Find(key)!;

        var (model, page) = await ExchangeAsync(host, "binance");

        var setting = Assert.Single(model.Groups.SelectMany(group => group.Rows), row => row.Key == key);
        Assert.Equal((definition.Label, "", stored, shown, SettingLayer.Store, null), (setting.Label, setting.Own, setting.Above, setting.AboveShown, setting.AboveFrom, setting.Error));
        var field = Field(page, key);
        Assert.Equal(definition.Label, field.TextOf("label"));
        Assert.Equal(FieldId(key), field.Attribute("label", "for"));
        if (definition.Kind is SettingKind.YesNo or SettingKind.Choice)
        {
            // The first entry of the list stands for "no value of its own" and names what holds then.
            var options = field.Parts($"select#{FieldId(key)} option");
            Assert.Equal("", options[0].Attribute("value"));
            Assert.Equal($"No value of its own ({shown})", options[0].Text);
            Assert.NotNull(options[0].Attribute("selected"));
            Assert.Single(field.Parts("select option[selected]"));
            var offered = options.Skip(1).Select(option => (option.Attribute("value"), option.Text)).ToArray();
            if (key == SettingCatalog.TargetAsset)
            {
                // The assets are this server's, by their codes.
                var codes = host.Assets.All.Select(a => a.Code).Order(StringComparer.Ordinal).ToArray();
                Assert.Contains("USDC", codes);
                Assert.Equal(codes.Select(code => ((string?)code, code)), offered);
            }
            else
            {
                Assert.Equal(definition.Choices.Select(choice => ((string?)choice.Value, choice.Label)), offered);
            }
        }
        else
        {
            // An empty field shows the value that holds while it stays empty.
            var input = field.Part($"input#{FieldId(key)}");
            Assert.Equal("", input.Attribute("value"));
            Assert.Equal(stored, input.Attribute("placeholder"));
            Assert.Equal(definition.Kind == SettingKind.Whole ? "numeric" : "decimal", input.Attribute("inputmode"));
            Assert.Equal("64", input.Attribute("maxlength"));
            Assert.Equal(definition.Unit, field.Has(".input-group-text") ? field.TextOf(".input-group-text") : null);
        }
        Assert.Equal($"Without a value of its own: {shown}, the store's value.", field.TextOf("[data-above]"));
        Assert.EndsWith(definition.Help, field.TextOf("[data-help]"));
        if (definition.Range is { } range)
            Assert.Equal(range + ".", field.TextOf("[data-range]"));
        else
            Assert.False(field.Has("[data-range]"));
        Assert.False(field.Has("[data-error]"));
    }

    [Fact]
    public async Task An_exchange_s_page_is_laid_out_in_four_parts_and_says_what_holds_for_the_whole_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "501", label: "Shop till");
        var spare = await host.AddAccountAsync(Store, "okx", "502", label: "Spare");
        await host.AddAccountAsync(Store, "binance", "503", label: "Not at OKX");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.Convert, "true");

        var (model, page) = await ExchangeAsync(host, "okx");

        Assert.Equal((SettingLayer.Exchange, "okx", "OKX", "okx", "OKX", false, false, 0), (model.Layer, model.Id, model.Name, model.ExchangeId, model.ExchangeName, model.MainAccount, model.HasOwn, model.ExchangeOwn));
        Assert.Equal("Settings of OKX accounts", page.TextOf("h2"));
        Assert.Equal("What is set here holds for every account of this store at OKX, but for an account that has a value of its own.", page.TextOf("#OwnSettingsScope"));
        Assert.Contains("Leave a field empty, or choose the first entry of a list, to have no value of its own there", page.TextOf("#OwnSettingsHow"));
        Assert.Equal(new[] { "Receiving", "Reading", "Conversion", "Forwarding" }, page.Parts("#OwnSettingsForm [data-group]").Select(g => g.Attribute("data-group")));
        Assert.Equal(new[] { "Taking payments", "Reading the account", "Selling what was received", "Sending to the main account" },
            page.TextsOf("#OwnSettingsForm h3"));
        Assert.Equal(SettingCatalog.All.Count, model.Fields);
        Assert.Equal(SettingCatalog.All.Select(d => d.Key), page.Parts("#OwnSettingsForm [data-setting]").Select(f => f.Attribute("data-setting")));
        Assert.Equal(SettingCatalog.All.Count, Typed(page).Values.Count);
        Assert.Equal(new[] { 4, 5, 6, 5 }, page.Parts("#OwnSettingsForm [data-group]").Select(g => g.Count("[data-setting]")));
        Assert.True(page.Has("#OwnSettingsForm button#page-primary[type=submit]"));
        Assert.Equal(ListPath, ListAddresses.Of(page.Attribute("#BackToList", "href")).Path);

        // Nothing is stored for OKX, so there is nothing to take away, and the page is not an account's.
        Assert.False(page.Has("#ClearSection"));
        Assert.False(page.Has("#MainAccountNote"));
        Assert.False(page.Has("#ExchangeOwnNote"));

        // The store's accounts there, each with a way to its own page.
        Assert.Equal(new[] { till.Id, spare.Id }.Order(StringComparer.Ordinal), model.AccountsThere.Select(a => a.Id).Order(StringComparer.Ordinal));
        Assert.Equal("Shop till: 2 value(s) of its own", page.TextOf($"#AccountsThere li[data-account='{till.Id}']"));
        Assert.Equal("Spare: no value of its own", page.TextOf($"#AccountsThere li[data-account='{spare.Id}']"));
        Assert.Equal(AccountPath + till.Id, ListAddresses.Of(page.Attribute($"#AccountsThere li[data-account='{till.Id}'] a", "href")).Path);
        Assert.False(page.Has("#NoAccountsThere"));

        // What no exchange and no account has its own of, with the reason.
        Assert.Equal(SettingCatalog.StoreWide.Select(setting => $"{setting.Label}: {setting.Why}"), page.TextsOf("#StoreWide li"));
        Assert.Equal(5, page.Count("#StoreWide li"));
        Assert.Equal(Root + "/settings", ListAddresses.Of(page.Attribute("#ToStoreSettings", "href")).Path);

        // An exchange where the store has no account says what a value there is for.
        var (_, empty) = await ExchangeAsync(host, "gate");
        Assert.Equal("The store has no account there yet. What is set here holds for the accounts you connect there later.", empty.TextOf("#NoAccountsThere"));
        Assert.False(empty.Has("#AccountsThere li"));
    }

    [Fact]
    public async Task An_account_s_page_leaves_out_what_only_an_exchange_has_and_names_whose_value_holds_without_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "601", label: "Shop till");
        var settings = await host.Settings.GetAsync(Store);
        settings.ReleaseGraceMinutes = 25;
        Assert.Empty(await host.Settings.SaveAsync(Store, settings));
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.Convert, "true");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.TargetAsset, "USDC");
        // Another exchange's values are nothing to this account.
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.LatePollSeconds, "90");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PaidCooldownMinutes, "7");

        var (model, page) = await AccountAsync(host, till);

        Assert.Equal((SettingLayer.Account, till.Id, "Shop till", "binance", "Binance", false, true, 3), (model.Layer, model.Id, model.Name, model.ExchangeId, model.ExchangeName, model.MainAccount, model.HasOwn, model.ExchangeOwn));
        Assert.Equal("Settings of the account \"Shop till\"", page.TextOf("h2"));
        Assert.Equal("What is set here holds for this Binance account alone, before the values of its exchange and of the store.", page.TextOf("#OwnSettingsScope"));
        // What an account sells for is chosen on the account's own page, so this page has no field for it.
        var keys = SettingCatalog.All.Where(d => d.PerAccount).Select(d => d.Key).ToArray();
        Assert.Equal(SettingCatalog.All.Count - 1, keys.Length);
        Assert.DoesNotContain(SettingCatalog.TargetAsset, keys);
        Assert.Equal(keys, page.Parts("#OwnSettingsForm [data-setting]").Select(f => f.Attribute("data-setting")));

        // Its exchange's value, where the exchange has one, is what holds without a value of its own.
        var poll = Field(page, SettingCatalog.PollSeconds);
        Assert.Equal("Without a value of its own: 20 seconds, the value of Binance accounts.", poll.TextOf("[data-above]"));
        Assert.Equal("20", poll.Attribute("input:not([type=hidden])", "placeholder"));
        var sell = Field(page, SettingCatalog.Convert);
        Assert.Equal("Without a value of its own: Yes, the value of Binance accounts.", sell.TextOf("[data-above]"));
        Assert.Equal("No value of its own (Yes)", sell.TextOf("select option[selected]"));
        // Elsewhere the store's, as it is saved.
        Assert.Equal("Without a value of its own: 25 minutes, the store's value.", Field(page, SettingCatalog.ReleaseGraceMinutes).TextOf("[data-above]"));
        Assert.Equal("Without a value of its own: 180 seconds, the store's value.", Field(page, SettingCatalog.LatePollSeconds).TextOf("[data-above]"));
        // Its own value stands in the field, and what would hold without it is still named.
        var cooldown = Field(page, SettingCatalog.PaidCooldownMinutes);
        Assert.Equal("7", cooldown.Attribute("input:not([type=hidden])", "value"));
        Assert.Equal("Without a value of its own: 2 minutes, the store's value.", cooldown.TextOf("[data-above]"));

        Assert.Equal("Binance has 3 value(s) of its own in this store. They hold for this account where it has none. Settings of Binance accounts", page.TextOf("#ExchangeOwnNote"));
        Assert.Equal(ExchangePath + "binance", ListAddresses.Of(page.Attribute("#ToExchangeSettings", "href")).Path);
        Assert.True(page.Has("#ClearSection"));
        Assert.False(page.Has("#AccountsThere"));
        Assert.False(page.Has("#MainAccountNote"));
        Assert.Equal(5, page.Count("#StoreWide li"));

        // Without a value at its exchange, nothing is said about the exchange.
        var other = await host.AddAccountAsync(Store, "kraken", "602");
        var (otherModel, otherPage) = await AccountAsync(host, other);
        Assert.Equal((false, 0), (otherModel.HasOwn, otherModel.ExchangeOwn));
        Assert.False(otherPage.Has("#ExchangeOwnNote"));
        Assert.False(otherPage.Has("#ClearSection"));
    }

    [Fact]
    public async Task A_main_account_s_page_has_only_the_setting_that_does_something_for_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var treasury = await MainAsync(host, label: "Treasury");
        // Left from the time it was a receiving account, say: it does nothing for a main account.
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.PollSeconds, "20");

        var (model, page) = await AccountAsync(host, treasury);

        Assert.True(model.MainAccount);
        Assert.Equal(new[] { SettingCatalog.CatalogueMaxAgeMinutes }, page.Parts("#OwnSettingsForm [data-setting]").Select(f => f.Attribute("data-setting")));
        Assert.Equal(new[] { "Reading the account" }, page.TextsOf("#OwnSettingsForm h3"));
        Assert.Contains("A main account takes no payments and sells nothing.", page.TextOf("#MainAccountNote"));
        // What is stored for it can still be taken away.
        Assert.True(page.Has("#ClearSection"));

        // The field saves, and a form that was not made by the page writes nothing else for a main account.
        AssertSaved(await SendAsync(host, page, input => Type(input, SettingCatalog.CatalogueMaxAgeMinutes, "60")), SettingLayer.Account, treasury.Id);
        AssertSaved(await SendByHandAsync(host, AccountPath + treasury.Id, Hand((SettingCatalog.ReleaseGraceMinutes, "30"), (SettingCatalog.Convert, "true"),
            (SettingCatalog.PollSeconds, ""))), SettingLayer.Account, treasury.Id);
        Assert.Equal(Values((SettingCatalog.CatalogueMaxAgeMinutes, "60"), (SettingCatalog.PollSeconds, "20")),
            await StoredAsync(host, SettingLayer.Account, treasury.Id));
        Assert.Equal(60, (await host.Settings.GetForAccountAsync(Store, "kraken", treasury.Id)).CatalogueMaxAgeMinutes);
    }

    [Theory]
    [InlineData("binance", "Binance", false, true, 5, false)]
    [InlineData("okx", "OKX", true, false, 5, false)]
    [InlineData("bybit", "Bybit", true, false, 5, true)]
    [InlineData("gate", "Gate", true, false, 5, false)]
    [InlineData("kucoin", "KuCoin", true, false, 10, false)]
    [InlineData("kraken", "Kraken", true, false, 10, false)]
    [InlineData("coinbase", "Coinbase", true, false, 15, true)]
    [InlineData("cryptocom", "Crypto.com Exchange", true, false, 5, false)]
    [InlineData("whitebit", "WhiteBIT", true, false, 5, true)]
    [InlineData("bitstamp", "Bitstamp", true, false, 10, true)]
    [InlineData("bitget", "Bitget", true, false, 5, false)]
    public async Task What_a_page_says_about_a_setting_fits_the_exchange(string exchange, string name, bool holdsEveryNetwork, bool advised,
        int fastestRead, bool readOnATimerOnly)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange, "701");

        var (_, ofExchange) = await ExchangeAsync(host, exchange);
        var (_, ofAccount) = await AccountAsync(host, account);

        foreach (var page in new[] { ofExchange, ofAccount })
        {
            // Per network only works where the exchange names the network of every deposit; there it is advised.
            var scope = Field(page, SettingCatalog.LockScope);
            Assert.Equal(holdsEveryNetwork
                ? [$"{name} does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever is chosen here."]
                : Array.Empty<string>(), scope.TextsOf("[data-note]"));
            Assert.Equal(advised
                ? [$"Suggested for {name}: the asset on one network. {name} says on which network every deposit arrived, so more invoices can wait on one account at the same time."]
                : Array.Empty<string>(), scope.TextsOf("[data-advice]"));
            // No value makes the server read an account more often than its exchange allows.
            Assert.Equal($"{name} is never read more often than every {fastestRead} seconds, whatever is set here.",
                Field(page, SettingCatalog.PollSeconds).TextOf("[data-note]"));
            Assert.Equal(readOnATimerOnly ? [$"{name} does not report deposits by itself, so this changes nothing there."] : Array.Empty<string>(),
                Field(page, SettingCatalog.PushedPollSeconds).TextsOf("[data-note]"));
            // The store takes one invoice per account, so the number of amount steps changes nothing yet.
            Assert.Equal("The store takes one invoice per account now, so this changes nothing until payments are told apart by the amount.",
                Field(page, SettingCatalog.MaxAmountSlots).TextOf("[data-note]"));
            // The other settings have nothing to add.
            Assert.Equal(readOnATimerOnly ? 3 : 2, page.Count("#OwnSettingsForm [data-note]") - (holdsEveryNetwork ? 1 : 0));
            Assert.Equal(advised ? 1 : 0, page.Count("#OwnSettingsForm [data-advice]"));
        }
        Assert.Equal((!holdsEveryNetwork, TimeSpan.FromSeconds(fastestRead), readOnATimerOnly),
            (ExchangeRegistry.Find(exchange)!.NetworkKnownForEveryDeposit, ExchangeRegistry.Find(exchange)!.MinPollInterval, ExchangeRegistry.Find(exchange)!.Push == PushSupport.None));

        // Once the store tells payments apart by the amount, the number of steps does something.
        var settings = await host.Settings.GetAsync(Store);
        settings.Mode = MatchMode.ExactAmount;
        Assert.Empty(await host.Settings.SaveAsync(Store, settings));
        Assert.False(Field((await ExchangeAsync(host, exchange)).Page, SettingCatalog.MaxAmountSlots).Has("[data-note]"));
        Assert.False(Field((await AccountAsync(host, account)).Page, SettingCatalog.MaxAmountSlots).Has("[data-note]"));
    }

    [Fact]
    public async Task A_part_of_the_page_says_when_nothing_in_it_has_an_effect_right_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "801", label: "Shop till");
        var treasury = await MainAsync(host);

        static string[] Notes(RenderedView page, string group) => page.Part($"#Group_{group}").TextsOf("[data-group-note]").ToArray();
        async Task<RenderedView> TillAsync() => (await AccountAsync(host, till)).Page;

        // Settlement is off for the store: nothing is sold and nothing is sent, whatever stands here.
        var page = await TillAsync();
        Assert.Equal([SettlementOff], Notes(page, "Conversion"));
        Assert.Equal([SettlementOff], Notes(page, "Forwarding"));
        Assert.Empty(Notes(page, "Receiving"));
        Assert.Empty(Notes(page, "Reading"));
        var exchange = (await ExchangeAsync(host, "binance")).Page;
        Assert.Equal([SettlementOff], Notes(exchange, "Conversion"));
        Assert.Equal([SettlementOff], Notes(exchange, "Forwarding"));

        // Settlement is on, without a main account: the account is not allowed to sell yet, and nothing can be sent.
        await SettleAsync(host, s => s.Convert = true);
        page = await TillAsync();
        Assert.Equal(["This account is not allowed to sell, so these values change nothing until it is. The switch is on the account's page."], Notes(page, "Conversion"));
        Assert.Equal(["The store has no main account chosen, so nothing is sent now, whatever is set here."], Notes(page, "Forwarding"));
        // An exchange's page speaks of the exchange, not of one account's switches.
        exchange = (await ExchangeAsync(host, "binance")).Page;
        Assert.Empty(Notes(exchange, "Conversion"));
        Assert.Equal(["The store has no main account chosen, so nothing is sent now, whatever is set here."], Notes(exchange, "Forwarding"));
        // An exchange that sells nothing through its API says so, on its page and on its accounts'.
        var stamp = await host.AddAccountAsync(Store, "bitstamp", "802");
        Assert.Equal(["Bitstamp does not sell through its API, so these values change nothing there."], Notes((await ExchangeAsync(host, "bitstamp")).Page, "Conversion"));
        Assert.Equal(["Bitstamp does not sell through its API, so these values change nothing there."], Notes((await AccountAsync(host, stamp)).Page, "Conversion"));

        // Allowed to sell: the part for selling has nothing to add any more.
        await AllowAsync(till, "MayTrade");
        Assert.Empty(Notes(await TillAsync(), "Conversion"));

        // A main account is chosen: now it is the account's own switch that keeps it from sending.
        await SettleAsync(host, s =>
        {
            s.Convert = true;
            s.Forward = true;
            s.MainAccountId = treasury.Id;
        });
        page = await TillAsync();
        Assert.Empty(Notes(page, "Conversion"));
        Assert.Equal(["This account is not allowed to send funds out, so these values change nothing until it is. The switch is on the account's page."], Notes(page, "Forwarding"));
        Assert.Empty(Notes((await ExchangeAsync(host, "binance")).Page, "Forwarding"));
        await AllowAsync(till, "MayWithdraw");
        page = await TillAsync();
        Assert.Empty(Notes(page, "Forwarding"));
        Assert.False(page.Has("[data-group-note]"));
    }

    // ---- Saving ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Saving_an_exchange_s_page_stores_each_value_in_its_one_spelling_and_it_holds_for_the_accounts_there()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "901");
        var elsewhere = await host.AddAccountAsync(Store, "binance", "902");
        var (_, page) = await ExchangeAsync(host, "okx");

        var sent = await SendAsync(host, page, input =>
        {
            Type(input, SettingCatalog.LockScope, "Network");
            Type(input, SettingCatalog.ReleaseGraceMinutes, " 020 ");
            Type(input, SettingCatalog.PollSeconds, "30");
            Type(input, SettingCatalog.Convert, "true");
            Type(input, SettingCatalog.TargetAsset, "usdc");
            Type(input, SettingCatalog.MinSaleValue, "5.50");
            Type(input, SettingCatalog.OwnSaleValuePerDay, "0.10");
            Type(input, SettingCatalog.MaxPriceGapPercent, "20");
            Type(input, SettingCatalog.ForwardMinAmount, "0");
            Type(input, SettingCatalog.ForwardApproval, "Manual");
            Type(input, SettingCatalog.ForwardUnconverted, "false");
        });

        AssertSaved(sent, SettingLayer.Exchange, "okx");
        var expected = Values(
            (SettingCatalog.LockScope, "Network"), (SettingCatalog.ReleaseGraceMinutes, "20"), (SettingCatalog.PollSeconds, "30"),
            (SettingCatalog.Convert, "true"), (SettingCatalog.TargetAsset, "USDC"), (SettingCatalog.MinSaleValue, "5.5"),
            (SettingCatalog.OwnSaleValuePerDay, "0.1"), (SettingCatalog.MaxPriceGapPercent, "20"), (SettingCatalog.ForwardMinAmount, "0"),
            (SettingCatalog.ForwardApproval, "Manual"), (SettingCatalog.ForwardUnconverted, "false"));
        Assert.Equal(expected, await StoredAsync(host, SettingLayer.Exchange, "okx"));
        Assert.Empty((await StoredAsync(host)).Accounts);
        Assert.Equal(new[] { "okx" }, (await StoredAsync(host)).Exchanges.Keys);

        // They hold for the account there, and not for an account at another exchange.
        var there = await host.Settings.GetForAccountAsync(Store, "okx", till.Id);
        Assert.Equal((LockScope.Network, 20, 30, true, "USDC", 5.5m, 0.1m, 20m, ForwardApproval.Manual),
            (there.LockScope, there.ReleaseGraceMinutes, there.PollSeconds, there.Settlement.Convert, there.Settlement.TargetAsset,
                there.Settlement.MinSaleValue, there.Settlement.OwnMaxSaleValuePerDay, there.Settlement.MaxPriceGapPercent, there.Settlement.ForwardApproval));
        var away = await host.Settings.GetForAccountAsync(Store, "binance", elsewhere.Id);
        Assert.Equal((LockScope.Asset, 10, 15, false, "USDT"), (away.LockScope, away.ReleaseGraceMinutes, away.PollSeconds, away.Settlement.Convert, away.Settlement.TargetAsset));
        // The store's own values are what they were.
        var store = await host.Settings.GetAsync(Store);
        Assert.Equal((LockScope.Asset, 10, 15, false), (store.LockScope, store.ReleaseGraceMinutes, store.PollSeconds, store.Settlement.Convert));

        // The page shows them in its fields, and sent again as it is rendered it changes nothing.
        var (model, again) = await ExchangeAsync(host, "okx");
        Assert.True(model.HasOwn);
        Assert.Equal(expected, new SortedDictionary<string, string>(Typed(again).Values.Where(v => v.Value is { Length: > 0 }).ToDictionary(v => v.Key!, v => v.Value!), StringComparer.Ordinal));
        Assert.Equal("20", Field(again, SettingCatalog.ReleaseGraceMinutes).Attribute("input:not([type=hidden])", "value"));
        Assert.Equal("Ask me before each transfer", Field(again, SettingCatalog.ForwardApproval).TextOf("select option[selected]"));
        Assert.Equal("USDC", Field(again, SettingCatalog.TargetAsset).TextOf("select option[selected]"));
        Assert.True(again.Has("#ClearSection"));
        AssertSaved(await SendAsync(host, again), SettingLayer.Exchange, "okx");
        Assert.Equal(expected, await StoredAsync(host, SettingLayer.Exchange, "okx"));

        // The account's page names them as the values of its exchange.
        var (_, accountPage) = await AccountAsync(host, till);
        Assert.Equal("Without a value of its own: 30 seconds, the value of OKX accounts.", Field(accountPage, SettingCatalog.PollSeconds).TextOf("[data-above]"));
        Assert.Equal("Without a value of its own: 0.1, the value of OKX accounts.", Field(accountPage, SettingCatalog.OwnSaleValuePerDay).TextOf("[data-above]"));
        Assert.Contains("OKX has 11 value(s) of its own in this store.", accountPage.TextOf("#ExchangeOwnNote"));
    }

    [Fact]
    public async Task Saving_an_account_s_page_stores_its_values_and_they_come_before_its_exchange_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1001", label: "Shop till");
        var spare = await host.AddAccountAsync(Store, "binance", "1002", label: "Spare");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "30");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.LatePollSeconds, "90");
        var (_, page) = await AccountAsync(host, till);

        var sent = await SendAsync(host, page, input =>
        {
            Type(input, SettingCatalog.PollSeconds, "8");
            Type(input, SettingCatalog.MaxAmountSlots, "200");
            Type(input, SettingCatalog.Forward, "true");
            Type(input, SettingCatalog.ForwardMaxFeePercent, "2.5");
        });

        AssertSaved(sent, SettingLayer.Account, till.Id);
        Assert.Equal(Values((SettingCatalog.PollSeconds, "8"), (SettingCatalog.MaxAmountSlots, "200"), (SettingCatalog.Forward, "true"),
            (SettingCatalog.ForwardMaxFeePercent, "2.5")), await StoredAsync(host, SettingLayer.Account, till.Id));
        // The exchange's values are as they were.
        Assert.Equal(Values((SettingCatalog.PollSeconds, "30"), (SettingCatalog.LatePollSeconds, "90")), await StoredAsync(host, SettingLayer.Exchange, "binance"));

        var own = await host.Settings.GetForAccountAsync(Store, "binance", till.Id);
        Assert.Equal((8, 90, 200, true, 2.5m), (own.PollSeconds, own.LatePollSeconds, own.MaxAmountSlots, own.Settlement.Forward, own.Settlement.ForwardMaxFeePercent));
        Assert.Equal((SettingLayer.Account, SettingLayer.Exchange, SettingLayer.Store),
            (own.SourceOf(SettingCatalog.PollSeconds), own.SourceOf(SettingCatalog.LatePollSeconds), own.SourceOf(SettingCatalog.ReleaseGraceMinutes)));
        var other = await host.Settings.GetForAccountAsync(Store, "binance", spare.Id);
        Assert.Equal((30, 90, 50, false, 1m), (other.PollSeconds, other.LatePollSeconds, other.MaxAmountSlots, other.Settlement.Forward, other.Settlement.ForwardMaxFeePercent));

        // The list shows the account with its values, and the exchange's page counts them.
        var (_, list) = await BrowseAsync(host, "state=set");
        Assert.Equal(new[] { "binance", till.Id }, Ids(list));
        Assert.Equal(4, AccountRow(list, till.Id).Count("[data-values] li"));
        var (_, exchange) = await ExchangeAsync(host, "binance");
        Assert.Equal("Shop till: 4 value(s) of its own", exchange.TextOf($"#AccountsThere li[data-account='{till.Id}']"));
    }

    [Fact]
    public async Task An_empty_field_takes_the_value_away_and_a_setting_the_form_did_not_send_keeps_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1101");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.Convert, "true");
        var path = AccountPath + till.Id;

        // Emptied on the page: a number field, and a list set back to its first entry.
        var (_, page) = await AccountAsync(host, till);
        AssertSaved(await SendAsync(host, page, input =>
        {
            Type(input, SettingCatalog.ReleaseGraceMinutes, "   ");
            Type(input, SettingCatalog.Convert, "");
        }), SettingLayer.Account, till.Id);
        Assert.Equal(Values((SettingCatalog.PollSeconds, "20")), await StoredAsync(host, SettingLayer.Account, till.Id));
        Assert.Equal(10, (await host.Settings.GetForAccountAsync(Store, "binance", till.Id)).ReleaseGraceMinutes);

        // A form with one field writes that one. Of a setting sent twice the first counts.
        AssertSaved(await SendByHandAsync(host, path, Hand((SettingCatalog.PaidCooldownMinutes, "7"), (SettingCatalog.PaidCooldownMinutes, "9"))), SettingLayer.Account, till.Id);
        Assert.Equal(Values((SettingCatalog.PollSeconds, "20"), (SettingCatalog.PaidCooldownMinutes, "7")), await StoredAsync(host, SettingLayer.Account, till.Id));

        // What the page has no field for is not written: a setting of the whole store, one only an exchange
        // has, a key nobody knows, a field without a key, and nothing at all.
        var before = await StoredAsync(host, SettingLayer.Account, till.Id);
        AssertSaved(await SendByHandAsync(host, path, Hand(("Mode", "ExactAmount"), ("Settlement.Enabled", "true"), ("Settlement.MaxSaleValuePerDay", "5"),
            (SettingCatalog.TargetAsset, "USDC"), ("NoSuchSetting", "1"), (null, "5"), ("  ", "5"))), SettingLayer.Account, till.Id);
        AssertSaved(await SendByHandAsync(host, path, new OwnSettingsInput { Values = [null!, new OwnSettingValueInput()] }), SettingLayer.Account, till.Id);
        AssertSaved(await SendByHandAsync(host, path, new OwnSettingsInput { Values = null! }), SettingLayer.Account, till.Id);
        AssertSaved(await SendByHandAsync(host, path, null), SettingLayer.Account, till.Id);
        Assert.Equal(before, await StoredAsync(host, SettingLayer.Account, till.Id));
        var store = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal((MatchMode.ReservedAddress, false, 10000m, "USDT"), (store.Mode, store.Settlement.Enabled, store.Settlement.MaxSaleValuePerDay, store.Settlement.TargetAsset));

        // The page sends one field per setting. Of a form that sends more, what comes after the 64th is not read.
        var many = Enumerable.Range(0, UIExchangePayOwnSettingsController.MaxFields).Select(i => ((string?)$"Padding{i}", (string?)"1"))
            .Append((SettingCatalog.LatePollSeconds, "90")).ToArray();
        AssertSaved(await SendByHandAsync(host, path, Hand(many)), SettingLayer.Account, till.Id);
        Assert.Equal(before, await StoredAsync(host, SettingLayer.Account, till.Id));
        AssertSaved(await SendByHandAsync(host, path, Hand(many[1..])), SettingLayer.Account, till.Id);
        Assert.Equal("90", (await StoredAsync(host, SettingLayer.Account, till.Id))[SettingCatalog.LatePollSeconds]);

        // Emptying the last values leaves nothing behind for the account.
        AssertSaved(await SendByHandAsync(host, path, Hand((SettingCatalog.PollSeconds, ""), (SettingCatalog.PaidCooldownMinutes, ""), (SettingCatalog.LatePollSeconds, ""))),
            SettingLayer.Account, till.Id);
        Assert.True((await StoredAsync(host)).IsEmpty);
        Assert.False((await AccountAsync(host, till)).Page.Has("#ClearSection"));
    }

    [Fact]
    public async Task Values_that_cannot_be_used_save_nothing_and_each_field_says_what_is_wrong_with_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PaidCooldownMinutes, "7");
        var (_, page) = await ExchangeAsync(host, "okx");
        var tooLong = new string('7', SettingOverrides.MaxValueLength + 1);

        var sent = await SendAsync(host, page, input =>
        {
            Type(input, SettingCatalog.LockScope, "Everything");
            Type(input, SettingCatalog.ReleaseGraceMinutes, tooLong);
            // Good by itself, and still not saved: a page is saved whole or not at all.
            Type(input, SettingCatalog.PaidCooldownMinutes, "9");
            Type(input, SettingCatalog.PollSeconds, "2");
            Type(input, SettingCatalog.LatePollSeconds, "90.5");
            Type(input, SettingCatalog.Convert, "yes");
            Type(input, SettingCatalog.TargetAsset, "ZZZZ");
            Type(input, SettingCatalog.MinSaleValue, "1,5");
            Type(input, SettingCatalog.MaxSaleValue, "0");
            Type(input, SettingCatalog.MaxPriceGapPercent, "25");
            Type(input, SettingCatalog.ForwardMinAmount, "-1");
        });

        var (model, shown) = await RefusedAsync(sent);
        var wrong = new (string Key, string Typed, string Error)[]
        {
            (SettingCatalog.LockScope, "Everything", "Choose one of the values offered."),
            (SettingCatalog.ReleaseGraceMinutes, tooLong, "The value is too long."),
            (SettingCatalog.PollSeconds, "2", "Enter a whole number from 5 to 600."),
            (SettingCatalog.LatePollSeconds, "90.5", "Enter a whole number from 30 to 3600."),
            (SettingCatalog.Convert, "yes", "Choose yes or no."),
            (SettingCatalog.TargetAsset, "ZZZZ", "ZZZZ is not an asset this server knows."),
            (SettingCatalog.MinSaleValue, "1,5", "Enter a number, 0 or more, with a point for decimals."),
            (SettingCatalog.MaxSaleValue, "0", "Enter a number, more than 0, with a point for decimals."),
            (SettingCatalog.MaxPriceGapPercent, "25", "Enter a number, 0.1 to 20, with a point for decimals."),
            (SettingCatalog.ForwardMinAmount, "-1", "Enter a number, 0 or more, with a point for decimals.")
        };
        // On top of the page every one of them, by the name of its field, in the order of the page.
        Assert.Equal(wrong.Select(w => $"{SettingCatalog.Find(w.Key)!.Label}: {w.Error}"), Summary(sent.Controller));
        Assert.Equal(Summary(sent.Controller), shown.TextsOf(".validation-summary-errors li"));
        // At each field what is wrong with it, and the field holds what was typed.
        foreach (var (key, typed, error) in wrong)
        {
            var field = Field(shown, key);
            Assert.Equal(error, field.TextOf("[data-error]"));
            Assert.Contains("is-invalid", field.Attribute($"#{FieldId(key)}", "class"));
            Assert.Equal(typed, Assert.Single(Typed(shown).Values, v => v.Key == key).Value);
        }
        Assert.Equal(wrong.Length, shown.Count("[data-error]"));
        Assert.Equal("9", Assert.Single(Typed(shown).Values, v => v.Key == SettingCatalog.PaidCooldownMinutes).Value);
        Assert.DoesNotContain("is-invalid", Field(shown, SettingCatalog.PaidCooldownMinutes).Attribute($"#{FieldId(SettingCatalog.PaidCooldownMinutes)}", "class"));
        // A choice the list does not have is shown as it was sent, so that it can be seen.
        Assert.Equal("Everything", Field(shown, SettingCatalog.LockScope).TextOf("select option[selected]"));
        Assert.True(model.HasOwn);

        // Nothing was stored, not even the value that was good.
        Assert.Equal(Values((SettingCatalog.PaidCooldownMinutes, "7")), await StoredAsync(host, SettingLayer.Exchange, "okx"));

        // Sent again as it stands, it is refused the same way; corrected, it saves.
        var again = await SendAsync(host, shown);
        Assert.Equal(wrong.Length, Summary(again.Controller).Length);
        var corrected = await SendAsync(host, shown, input =>
        {
            foreach (var (key, _, _) in wrong)
                Type(input, key, "");
            Type(input, SettingCatalog.PollSeconds, "5");
            Type(input, SettingCatalog.MaxSaleValue, "0.01");
            Type(input, SettingCatalog.MaxPriceGapPercent, "0.1");
        });
        AssertSaved(corrected, SettingLayer.Exchange, "okx");
        Assert.Equal(Values((SettingCatalog.PaidCooldownMinutes, "9"), (SettingCatalog.PollSeconds, "5"), (SettingCatalog.MaxSaleValue, "0.01"),
            (SettingCatalog.MaxPriceGapPercent, "0.1")), await StoredAsync(host, SettingLayer.Exchange, "okx"));
    }

    [Theory]
    [InlineData(SettingCatalog.MaxAmountSlots, "0", "Enter a whole number from 1 to 1000.")]
    [InlineData(SettingCatalog.MaxAmountSlots, "1001", "Enter a whole number from 1 to 1000.")]
    [InlineData(SettingCatalog.MaxAmountSlots, "+5", "Enter a whole number from 1 to 1000.")]
    [InlineData(SettingCatalog.ReleaseGraceMinutes, "1441", "Enter a whole number from 0 to 1440.")]
    [InlineData(SettingCatalog.ReleaseGraceMinutes, "-1", "Enter a whole number from 0 to 1440.")]
    [InlineData(SettingCatalog.PaidCooldownMinutes, "1441", "Enter a whole number from 0 to 1440.")]
    [InlineData(SettingCatalog.PollSeconds, "4", "Enter a whole number from 5 to 600.")]
    [InlineData(SettingCatalog.PollSeconds, "601", "Enter a whole number from 5 to 600.")]
    [InlineData(SettingCatalog.PollSeconds, "1e1", "Enter a whole number from 5 to 600.")]
    [InlineData(SettingCatalog.PushedPollSeconds, "14", "Enter a whole number from 15 to 3600.")]
    [InlineData(SettingCatalog.PushedPollSeconds, "3601", "Enter a whole number from 15 to 3600.")]
    [InlineData(SettingCatalog.LatePollSeconds, "29", "Enter a whole number from 30 to 3600.")]
    [InlineData(SettingCatalog.CatalogueMaxAgeMinutes, "4", "Enter a whole number from 5 to 1440.")]
    [InlineData(SettingCatalog.CatalogueMaxAgeMinutes, "1441", "Enter a whole number from 5 to 1440.")]
    [InlineData(SettingCatalog.AddressMaxAgeMinutes, "10081", "Enter a whole number from 0 to 10080.")]
    [InlineData(SettingCatalog.LockScope, "network", "Choose one of the values offered.")]
    [InlineData(SettingCatalog.LockScope, "1", "Choose one of the values offered.")]
    [InlineData(SettingCatalog.Convert, "True", "Choose yes or no.")]
    [InlineData(SettingCatalog.Forward, "1", "Choose yes or no.")]
    [InlineData(SettingCatalog.ForwardUnconverted, "on", "Choose yes or no.")]
    [InlineData(SettingCatalog.ForwardApproval, "Always", "Choose one of the values offered.")]
    [InlineData(SettingCatalog.ForwardApproval, "0", "Choose one of the values offered.")]
    [InlineData(SettingCatalog.MinSaleValue, "-0.01", "Enter a number, 0 or more, with a point for decimals.")]
    [InlineData(SettingCatalog.MinSaleValue, "1 000", "Enter a number, 0 or more, with a point for decimals.")]
    [InlineData(SettingCatalog.MaxSaleValue, "-5", "Enter a number, more than 0, with a point for decimals.")]
    [InlineData(SettingCatalog.MaxSaleValue, "1e3", "Enter a number, more than 0, with a point for decimals.")]
    [InlineData(SettingCatalog.OwnSaleValuePerDay, "0", "Enter a number, more than 0, with a point for decimals.")]
    [InlineData(SettingCatalog.OwnSaleValuePerDay, "ten", "Enter a number, more than 0, with a point for decimals.")]
    [InlineData(SettingCatalog.MaxPriceGapPercent, "0.09", "Enter a number, 0.1 to 20, with a point for decimals.")]
    [InlineData(SettingCatalog.MaxPriceGapPercent, "20.01", "Enter a number, 0.1 to 20, with a point for decimals.")]
    [InlineData(SettingCatalog.ForwardMaxFeePercent, "-1", "Enter a number, 0 or more, with a point for decimals.")]
    [InlineData(SettingCatalog.ForwardMaxFeePercent, "5%", "Enter a number, 0 or more, with a point for decimals.")]
    public async Task A_value_outside_what_a_setting_takes_is_refused_on_an_account_s_page_with_the_setting_s_own_words(string key, string typed, string error)
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1201");
        var (_, page) = await AccountAsync(host, till);

        var sent = await SendAsync(host, page, input => Type(input, key, typed));

        var (_, shown) = await RefusedAsync(sent);
        Assert.Equal([$"{SettingCatalog.Find(key)!.Label}: {error}"], Summary(sent.Controller));
        Assert.Equal(error, Field(shown, key).TextOf("[data-error]"));
        Assert.Equal(1, shown.Count("[data-error]"));
        Assert.True((await StoredAsync(host)).IsEmpty);
    }

    [Theory]
    [InlineData(SettingCatalog.MaxAmountSlots, "1", "1")]
    [InlineData(SettingCatalog.MaxAmountSlots, "1000", "1000")]
    [InlineData(SettingCatalog.ReleaseGraceMinutes, "0", "0")]
    [InlineData(SettingCatalog.ReleaseGraceMinutes, "1440", "1440")]
    [InlineData(SettingCatalog.PaidCooldownMinutes, "0", "0")]
    [InlineData(SettingCatalog.PollSeconds, "5", "5")]
    [InlineData(SettingCatalog.PollSeconds, "600", "600")]
    [InlineData(SettingCatalog.PushedPollSeconds, "15", "15")]
    [InlineData(SettingCatalog.PushedPollSeconds, "3600", "3600")]
    [InlineData(SettingCatalog.LatePollSeconds, "30", "30")]
    [InlineData(SettingCatalog.CatalogueMaxAgeMinutes, "5", "5")]
    [InlineData(SettingCatalog.CatalogueMaxAgeMinutes, "1440", "1440")]
    [InlineData(SettingCatalog.AddressMaxAgeMinutes, "0", "0")]
    [InlineData(SettingCatalog.AddressMaxAgeMinutes, "10080", "10080")]
    [InlineData(SettingCatalog.LockScope, "Asset", "Asset")]
    [InlineData(SettingCatalog.Convert, "false", "false")]
    [InlineData(SettingCatalog.MinSaleValue, "0", "0")]
    [InlineData(SettingCatalog.MinSaleValue, "0.00", "0")]
    [InlineData(SettingCatalog.MaxSaleValue, "0.00000001", "0.00000001")]
    [InlineData(SettingCatalog.MaxSaleValue, "1500.", "1500")]
    [InlineData(SettingCatalog.OwnSaleValuePerDay, "007.50", "7.5")]
    [InlineData(SettingCatalog.MaxPriceGapPercent, "0.1", "0.1")]
    [InlineData(SettingCatalog.MaxPriceGapPercent, "20.0", "20")]
    [InlineData(SettingCatalog.ForwardMinAmount, ".5", "0.5")]
    [InlineData(SettingCatalog.ForwardMaxFeePercent, "0", "0")]
    [InlineData(SettingCatalog.ForwardApproval, "Automatic", "Automatic")]
    [InlineData(SettingCatalog.ForwardUnconverted, "true", "true")]
    public async Task A_value_at_the_edge_of_what_a_setting_takes_is_saved_on_an_account_s_page_in_its_one_spelling(string key, string typed, string stored)
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1301");
        var (_, page) = await AccountAsync(host, till);

        AssertSaved(await SendAsync(host, page, input => Type(input, key, typed)), SettingLayer.Account, till.Id);

        Assert.Equal(Values((key, stored)), await StoredAsync(host, SettingLayer.Account, till.Id));
        var definition = SettingCatalog.Find(key)!;
        // It is the value that holds for the account, and the page shows it as it is stored.
        Assert.Equal(stored, definition.Read(await host.Settings.GetForAccountAsync(Store, "binance", till.Id)));
        Assert.Equal(stored, Assert.Single(Typed((await AccountAsync(host, till)).Page).Values, v => v.Key == key).Value);
    }

    [Fact]
    public async Task The_asset_an_exchange_s_accounts_sell_for_has_to_be_one_this_server_knows()
    {
        await using var host = await TestHost.CreateAsync(database);
        const string path = ExchangePath + "kraken";

        foreach (var (typed, error) in new[]
                 {
                     ("NOSUCHCOIN", "NOSUCHCOIN is not an asset this server knows."),
                     ("nosuchcoin", "NOSUCHCOIN is not an asset this server knows."),
                     ("US DC", "Choose the asset to sell for."),
                     ("USDC;DROP", "Choose the asset to sell for."),
                     (new string('A', SettingCatalog.MaxAssetCodeLength + 1), "Choose the asset to sell for.")
                 })
        {
            var sent = await SendByHandAsync(host, path, Hand((SettingCatalog.TargetAsset, typed)));
            var (_, shown) = await RefusedAsync(sent);
            Assert.Equal([$"Sell for: {error}"], Summary(sent.Controller));
            Assert.Equal(error, Field(shown, SettingCatalog.TargetAsset).TextOf("[data-error]"));
            // What was sent is in the list, chosen, so that the page shows what it refused.
            Assert.Equal(typed, Field(shown, SettingCatalog.TargetAsset).Attribute("select option[selected]", "value"));
        }
        Assert.True((await StoredAsync(host)).IsEmpty);

        // A code in small letters is the asset in capitals.
        AssertSaved(await SendByHandAsync(host, path, Hand((SettingCatalog.TargetAsset, " dai "))), SettingLayer.Exchange, "kraken");
        Assert.Equal(Values((SettingCatalog.TargetAsset, "DAI")), await StoredAsync(host, SettingLayer.Exchange, "kraken"));
        Assert.Equal("DAI", (await host.Settings.GetForAccountAsync(Store, "kraken", null)).Settlement.TargetAsset);
    }

    [Fact]
    public async Task A_stored_value_that_cannot_be_used_is_shown_with_what_to_do_and_a_value_of_a_later_version_is_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1401");
        await LeftBehindAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PollSeconds, "often");
        await LeftBehindAsync(host, SettingLayer.Account, till.Id, SettingCatalog.LockScope, "Everything");
        await LeftBehindAsync(host, SettingLayer.Account, till.Id, "SettingOfALaterVersion", "7");
        const string unusable = "This stored value can't be used, so the value above holds. Correct it or empty the field.";

        var (model, page) = await AccountAsync(host, till);

        // The value above holds for the account, and the page shows what is stored so that it can be corrected.
        Assert.Equal((15, LockScope.Asset), ((await host.Settings.GetForAccountAsync(Store, "binance", till.Id)).PollSeconds,
            (await host.Settings.GetForAccountAsync(Store, "binance", till.Id)).LockScope));
        Assert.True(model.HasOwn);
        Assert.Equal(unusable, Field(page, SettingCatalog.PollSeconds).TextOf("[data-error]"));
        Assert.Equal("often", Field(page, SettingCatalog.PollSeconds).Attribute("input:not([type=hidden])", "value"));
        Assert.Equal(unusable, Field(page, SettingCatalog.LockScope).TextOf("[data-error]"));
        Assert.Equal("Everything", Field(page, SettingCatalog.LockScope).Attribute("select option[selected]", "value"));
        Assert.Equal(2, page.Count("[data-error]"));
        Assert.True(page.Has("#ClearSection"));
        // Nothing was sent yet, so nothing is listed on top of the page.
        Assert.False(page.Has(".validation-summary-errors"));

        // Sent as it stands it is refused, with the words for what was typed.
        var sent = await SendAsync(host, page);
        var (_, shown) = await RefusedAsync(sent);
        Assert.Equal(new[] { "What one invoice holds: Choose one of the values offered.", "Time between two reads of an account while an invoice waits: Enter a whole number from 5 to 600." },
            Summary(sent.Controller));
        Assert.Equal("Enter a whole number from 5 to 600.", Field(shown, SettingCatalog.PollSeconds).TextOf("[data-error]"));

        // A form that leaves the two alone saves its own field: only what was sent is judged.
        AssertSaved(await SendByHandAsync(host, AccountPath + till.Id, Hand((SettingCatalog.PaidCooldownMinutes, "7"))), SettingLayer.Account, till.Id);
        // One corrected and one emptied, the page saves, and what a later version stored is still there.
        AssertSaved(await SendAsync(host, page, input =>
        {
            Type(input, SettingCatalog.PollSeconds, "20");
            Type(input, SettingCatalog.LockScope, "");
        }), SettingLayer.Account, till.Id);
        Assert.Equal(Values((SettingCatalog.PollSeconds, "20"), ("SettingOfALaterVersion", "7")), await StoredAsync(host, SettingLayer.Account, till.Id));
        // The page of that moment had no value for the cooldown, so sending it took the one saved in between away.
        Assert.False((await AccountAsync(host, till)).Page.Has("[data-error]"));
    }

    // ---- Taking all values away ------------------------------------------------------------------------

    [Fact]
    public async Task Removing_all_values_takes_away_the_ones_of_that_exchange_or_account_and_of_nothing_else()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "1501", label: "Shop till");
        var spare = await host.AddAccountAsync(Store, "binance", "1502", label: "Spare");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "30");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.Convert, "true");
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "40");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PollSeconds, "8");
        await OwnAsync(host, SettingLayer.Account, spare.Id, SettingCatalog.LatePollSeconds, "90");

        // The exchange's.
        var (_, exchangePage) = await ExchangeAsync(host, "binance");
        Assert.Contains("Takes away every value Binance has of its own in this store. The store's values then hold for its accounts.", exchangePage.TextOf("#ClearSection"));
        var removed = await RemoveAsync(host, exchangePage);
        AssertBackAt(removed, SettingLayer.Exchange, "binance");
        Assert.Equal("Binance has no values of its own any more. The store's values hold for its accounts, but for accounts that have their own.", Pages.StatusText(removed.Controller));
        var stored = await StoredAsync(host);
        Assert.Equal(new[] { "okx" }, stored.Exchanges.Keys);
        Assert.Equal(new[] { till.Id, spare.Id }.Order(StringComparer.Ordinal), stored.Accounts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((8, false), ((await host.Settings.GetForAccountAsync(Store, "binance", till.Id)).PollSeconds, (await host.Settings.GetForAccountAsync(Store, "binance", till.Id)).Settlement.Convert));
        Assert.Equal(15, (await host.Settings.GetForAccountAsync(Store, "binance", spare.Id)).PollSeconds);
        var (afterModel, after) = await ExchangeAsync(host, "binance");
        Assert.False(afterModel.HasOwn);
        Assert.False(after.Has("#ClearSection"));
        Assert.All(Typed(after).Values, field => Assert.Equal("", field.Value));

        // One account's.
        var (_, accountPage) = await AccountAsync(host, till);
        Assert.Contains("Takes away every value this account has of its own. The values of its exchange and of the store then hold for it.", accountPage.TextOf("#ClearSection"));
        removed = await RemoveAsync(host, accountPage);
        AssertBackAt(removed, SettingLayer.Account, till.Id);
        Assert.Equal("The account \"Shop till\" has no values of its own any more. The values of its exchange and of the store hold for it.", Pages.StatusText(removed.Controller));
        stored = await StoredAsync(host);
        Assert.Equal(new[] { "okx" }, stored.Exchanges.Keys);
        Assert.Equal(new[] { spare.Id }, stored.Accounts.Keys);
        Assert.Equal(Values((SettingCatalog.LatePollSeconds, "90")), await StoredAsync(host, SettingLayer.Account, spare.Id));

        // Asked for once more, by a page that was open all the while, it changes nothing and still answers.
        removed = await RemoveAsync(host, accountPage);
        AssertBackAt(removed, SettingLayer.Account, till.Id);
        Assert.Equal(new[] { spare.Id }, (await StoredAsync(host)).Accounts.Keys);
    }

    // ---- What is not there -----------------------------------------------------------------------------

    [Theory]
    [InlineData("nowhere")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("binance/../okx")]
    public async Task An_exchange_this_version_does_not_know_has_no_page(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);

        Assert.IsType<NotFoundResult>(await Controller(host).ExchangeSettings(exchange));
        Assert.IsType<NotFoundResult>(await Controller(host).ExchangeSettings(exchange, Hand((SettingCatalog.PollSeconds, "20"))));
        Assert.IsType<NotFoundResult>(await Controller(host).ClearExchangeSettings(exchange));
        Assert.True((await StoredAsync(host)).IsEmpty);
    }

    [Fact]
    public async Task An_exchange_is_found_by_its_id_in_any_spelling_and_its_values_are_stored_under_the_one()
    {
        await using var host = await TestHost.CreateAsync(database);

        var result = await Controller(host).ExchangeSettings(" Binance ");
        Assert.Equal("binance", Pages.Model<OwnSettingsEditViewModel>(result).Id);
        var controller = Controller(host);
        AssertSaved((await controller.ExchangeSettings("BINANCE", Hand((SettingCatalog.PollSeconds, "20"))), controller), SettingLayer.Exchange, "binance");
        Assert.Equal(new[] { "binance" }, (await StoredAsync(host)).Exchanges.Keys);
    }

    [Fact]
    public async Task An_account_that_is_not_this_store_s_has_no_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var theirs = await host.AddAccountAsync(Other, "binance", "1601");
        await host.AddAccountAsync(Store, "binance", "1602");

        foreach (var id in new[] { theirs.Id, "no-such-account", "", "  " })
        {
            Assert.IsType<NotFoundResult>(await Controller(host).AccountSettings(id));
            Assert.IsType<NotFoundResult>(await Controller(host).AccountSettings(id, Hand((SettingCatalog.PollSeconds, "20"))));
            Assert.IsType<NotFoundResult>(await Controller(host).ClearAccountSettings(id));
        }
        Assert.True((await StoredAsync(host)).IsEmpty);
        Assert.True((await host.Fork().Settings.GetAsync(Other)).Overrides.IsEmpty);

        // In its own store it has one, and what is saved there stays there.
        var own = Controller(host, Other);
        Assert.Equal(View, Pages.ViewName(await own.AccountSettings(theirs.Id)));
        Pages.Redirect(await own.AccountSettings(theirs.Id, Hand((SettingCatalog.PollSeconds, "20"))), nameof(UIExchangePayOwnSettingsController.AccountSettings));
        Assert.Equal(new[] { theirs.Id }, (await host.Fork().Settings.GetAsync(Other)).Overrides.Accounts.Keys);
        Assert.True((await StoredAsync(host)).IsEmpty);
    }
}
