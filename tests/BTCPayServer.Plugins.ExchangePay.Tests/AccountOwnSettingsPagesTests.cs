using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What an account's page says about the values the account and its exchange have in place of the
/// store's, what it names as the asset the account sells for without a choice of its own, and what
/// becomes of an account's values when the account is deleted.
/// </summary>
public sealed class AccountOwnSettingsPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-account-own";
    private const string Own = $"/plugins/{Store}/exchangepay/settings/own";

    private static UIExchangePayAccountsController Controller(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    private static async Task<(AccountFormViewModel Model, RenderedView Page)> OpenAsync(TestHost host, TestAccount account)
    {
        var controller = Controller(host);
        var result = await controller.EditAccount(account.Id);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<AccountFormViewModel>(result), page);
    }

    private static void Sells(FakeExchange fake)
    {
        fake.Offer("USDT", "tron", "TRX");
        fake.SupportsTrading = true;
        fake.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = false, IpRestricted = true };
    }

    private static async Task OwnAsync(TestHost host, SettingLayer layer, string id, string key, string value, bool judged = true) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value), judged ? null : _ => []));

    private static async Task<SettingOverrides> StoredAsync(TestHost host) => (await host.Fork().Settings.GetAsync(Store)).Overrides;

    [Fact]
    public async Task An_account_s_page_says_how_many_values_the_account_and_its_exchange_have_and_leads_to_both()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "101", label: "Shop till");

        var (model, page) = await OpenAsync(host, till);
        Assert.Equal((0, 0), (model.OwnValues, model.ExchangeOwnValues));
        Assert.Equal("This account has no value of its own.", page.TextOf("#OwnSettingsState"));
        Assert.False(page.Has("#OwnValuesCount"));
        Assert.False(page.Has("#ExchangeOwnValuesCount"));
        Assert.Contains("This account, and all accounts at its exchange, can have other values", page.TextOf("#OwnSettings"));
        Assert.Equal($"{Own}/account/{till.Id}", ListAddresses.Of(page.Attribute("#EditOwnSettings", "href")).Path);
        Assert.Equal("Settings of this account", page.TextOf("#EditOwnSettings"));
        Assert.Equal($"{Own}/exchange/okx", ListAddresses.Of(page.Attribute("#EditExchangeSettings", "href")).Path);
        Assert.Equal("Settings of all OKX accounts", page.TextOf("#EditExchangeSettings"));

        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.Convert, "true");
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "20");
        // Values of another exchange and of another account are nothing to this page.
        var other = await host.AddAccountAsync(Store, "binance", "102");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "25");
        await OwnAsync(host, SettingLayer.Account, other.Id, SettingCatalog.LatePollSeconds, "90");
        // What is only kept is not counted: a value that cannot be used, and one of a setting this version does not know.
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.PollSeconds, "often", judged: false);
        await OwnAsync(host, SettingLayer.Exchange, "okx", "SettingOfALaterVersion", "7", judged: false);

        (model, page) = await OpenAsync(host, till);
        Assert.Equal((2, 1), (model.OwnValues, model.ExchangeOwnValues));
        Assert.Equal("This account has 2 value(s) of its own.", page.TextOf("#OwnValuesCount"));
        Assert.Equal("OKX has 1 value(s) of its own in this store, which hold for this account where it has none.", page.TextOf("#ExchangeOwnValuesCount"));
        Assert.False(page.Has("#NoOwnValues"));

        // The page it leads to shows the same values.
        var controller = Pages.Arm(new UIExchangePayOwnSettingsController(host.Settings, host.Accounts, host.Get<SettlementLedger>(), host.Assets,
            new PlainLocalizer()), Store);
        var own = Pages.Model<OwnSettingsEditViewModel>(await controller.AccountSettings(till.Id));
        Assert.Equal(("Shop till", 1), (own.Name, own.ExchangeOwn));
        Assert.Equal(new[] { SettingCatalog.ReleaseGraceMinutes, SettingCatalog.PollSeconds, SettingCatalog.Convert },
            own.Groups.SelectMany(group => group.Rows).Where(row => row.Own.Length > 0).Select(row => row.Key));
    }

    [Fact]
    public async Task A_main_account_s_page_counts_only_the_values_that_do_something_for_a_main_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var treasury = await host.AddAccountAsync(Store, "kraken", "201", role: Data.AccountRole.Main, label: "Treasury");
        // It takes no payments and sells nothing: how long it is kept and what it sells change nothing for it.
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Exchange, "kraken", SettingCatalog.Convert, "true");

        var (model, page) = await OpenAsync(host, treasury);
        Assert.Equal((0, 0), (model.OwnValues, model.ExchangeOwnValues));
        Assert.Equal("This account has no value of its own.", page.TextOf("#OwnSettingsState"));

        // How old its list of assets and networks may get does.
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.CatalogueMaxAgeMinutes, "60");
        await OwnAsync(host, SettingLayer.Exchange, "kraken", SettingCatalog.CatalogueMaxAgeMinutes, "90");
        (model, page) = await OpenAsync(host, treasury);
        Assert.Equal((1, 1), (model.OwnValues, model.ExchangeOwnValues));
        Assert.Equal("This account has 1 value(s) of its own.", page.TextOf("#OwnValuesCount"));
        Assert.Equal("Kraken has 1 value(s) of its own in this store, which hold for this account where it has none.", page.TextOf("#ExchangeOwnValuesCount"));
        Assert.Equal($"{Own}/account/{treasury.Id}", ListAddresses.Of(page.Attribute("#EditOwnSettings", "href")).Path);

        // The page of its values says the same of its exchange.
        var controller = Pages.Arm(new UIExchangePayOwnSettingsController(host.Settings, host.Accounts, host.Get<SettlementLedger>(), host.Assets,
            new PlainLocalizer()), Store);
        Assert.Equal(1, Pages.Model<OwnSettingsEditViewModel>(await controller.AccountSettings(treasury.Id)).ExchangeOwn);
        // A receiving account at the same exchange goes by both of the exchange's values.
        var till = await host.AddAccountAsync(Store, "kraken", "202");
        Assert.Equal(2, (await OpenAsync(host, till)).Model.ExchangeOwnValues);
    }

    [Fact]
    public async Task A_new_account_s_form_has_no_part_for_values_of_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = controller.NewAccount("okx");

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), result);
        Assert.False(page.Has("#OwnSettings"));
        Assert.False(page.Has("#EditOwnSettings"));
    }

    [Fact]
    public async Task The_help_under_Test_key_speaks_of_a_saved_key_only_where_one_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var fresh = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), controller.NewAccount("okx"));
        var saved = (await OpenAsync(host, await host.AddAccountAsync(Store, "okx", "909"))).Page;

        // On a new account empty fields are answered with "There is no key to test yet."
        Assert.Equal("Asks the exchange what the key may do. Nothing is saved.", fresh.TextOf("#TestKeyHelp"));
        Assert.Equal("Asks the exchange what the key may do. Nothing is saved. With empty fields the saved key is tested.", saved.TextOf("#TestKeyHelp"));
    }

    [Fact]
    public async Task The_first_entry_of_the_assets_to_sell_for_names_whose_choice_holds_without_the_account_s_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "301", configure: Sells);
        var elsewhere = await host.AddAccountAsync(Store, "binance", "302", configure: Sells);
        static string First(RenderedView page) => page.TextOf("#SettlementTarget option[value='']");

        // Nothing chosen anywhere: the store's default.
        var (model, page) = await OpenAsync(host, till);
        Assert.Equal(("USDT", false, ""), (model.Selling!.StoreTarget, model.Selling.TargetFromExchange, model.Selling.SettlementTarget));
        Assert.Equal("The store's choice (USDT)", First(page));
        Assert.NotNull(page.Attribute("#SettlementTarget option[value='']", "selected"));

        // The store chose another asset.
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "DAI" }, Pages.UserId));
        Assert.Equal("The store's choice (DAI)", First((await OpenAsync(host, till)).Page));

        // The store gave OKX a choice of its own: that is what an OKX account sells for, and the entry says whose it is.
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.TargetAsset, "USDC");
        (model, page) = await OpenAsync(host, till);
        Assert.Equal(("USDC", true), (model.Selling!.StoreTarget, model.Selling.TargetFromExchange));
        Assert.Equal("The choice for OKX (USDC)", First(page));
        // An account elsewhere still goes by the store's.
        Assert.Equal("The store's choice (DAI)", First((await OpenAsync(host, elsewhere)).Page));

        // The account's own choice is the entry that is chosen; the first one still names what would hold without it.
        Assert.Empty((await host.Accounts.UpdateAsync(Store, till.Id, new AccountUpdate { SettlementTarget = "USDT" })).Errors);
        (model, page) = await OpenAsync(host, till);
        Assert.Equal("USDT", model.Selling!.SettlementTarget);
        Assert.Equal("USDT", page.Attribute("#SettlementTarget option[selected]", "value"));
        Assert.Equal("The choice for OKX (USDC)", First(page));

        // The exchange's choice is taken away again: back to the store's.
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Clear(SettingLayer.Exchange, "okx")));
        Assert.Equal("The store's choice (DAI)", First((await OpenAsync(host, till)).Page));
    }

    [Fact]
    public async Task Deleting_an_account_takes_the_values_it_had_of_its_own_with_it_and_no_others()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "401", label: "Shop till");
        var spare = await host.AddAccountAsync(Store, "okx", "402", label: "Spare");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.Convert, "true");
        await OwnAsync(host, SettingLayer.Account, spare.Id, SettingCatalog.LatePollSeconds, "90");
        await OwnAsync(host, SettingLayer.Exchange, "okx", SettingCatalog.PollSeconds, "20");
        // Left by a later version at another place: it must not keep the account's values from going.
        await OwnAsync(host, SettingLayer.Exchange, "gate", SettingCatalog.PollSeconds, "often", judged: false);

        var controller = Controller(host);
        Pages.Redirect(await controller.DeleteAccountPost(till.Id), nameof(UIExchangePayAccountsController.Accounts));

        Assert.Equal("The account was deleted.", Pages.StatusText(controller));
        Assert.Null(await host.Accounts.GetAsync(Store, till.Id));
        var stored = await StoredAsync(host);
        Assert.Equal(new[] { spare.Id }, stored.Accounts.Keys);
        Assert.Equal("90", stored.Of(SettingLayer.Account, spare.Id)[SettingCatalog.LatePollSeconds]);
        Assert.Equal("20", stored.Of(SettingLayer.Exchange, "okx")[SettingCatalog.PollSeconds]);
        Assert.Equal("often", stored.Of(SettingLayer.Exchange, "gate")[SettingCatalog.PollSeconds]);
        // The exchange's value holds for the account that is left.
        Assert.Equal((20, 90), ((await host.Settings.GetForAccountAsync(Store, "okx", spare.Id)).PollSeconds,
            (await host.Settings.GetForAccountAsync(Store, "okx", spare.Id)).LatePollSeconds));
    }

    [Fact]
    public async Task An_account_that_cannot_be_deleted_keeps_its_values()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "okx", "501");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        // An invoice holds the account, so it is not deleted.
        await host.ReserveAsync(Store, "inv-holds");

        var controller = Controller(host);
        Pages.Redirect(await controller.DeleteAccountPost(till.Id), nameof(UIExchangePayAccountsController.Accounts));

        Assert.Contains("An invoice still holds this account.", Pages.StatusText(controller));
        Assert.NotNull(await host.Accounts.GetAsync(Store, till.Id));
        Assert.Equal("45", (await StoredAsync(host)).Of(SettingLayer.Account, till.Id)[SettingCatalog.ReleaseGraceMinutes]);
        Assert.Equal(45, (await host.Settings.GetForAccountAsync(Store, "okx", till.Id)).ReleaseGraceMinutes);
    }
}
