using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class AssetsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-assets";
    private const string Other = "store-assets-other";

    private static readonly string Tron = NetworkCatalog.DisplayName("tron");
    private static readonly string Ethereum = NetworkCatalog.DisplayName("ethereum");

    /// <summary>A request for a store. <c>Saved</c> counts what the pages saved; the store is the one the request carries.</summary>
    private sealed record Page(UIExchangePayAssetsController Controller, StoreData Store, FakeStores Saved);

    private static Page Open(TestHost host, StoreData? store = null)
    {
        store = host.Stores.Put(store ?? new StoreData { Id = Store, StoreName = "Test store" });
        var controller = Pages.Arm(new UIExchangePayAssetsController(host.Assets, host.Accounts, host.Stores, host.Names, new PlainLocalizer()), store.Id, store);
        return new Page(controller, store, host.Stores);
    }

    /// <summary>A second request for the same store: a new controller, the store as the last request left it.</summary>
    private static Page Again(TestHost host, Page page) => Open(host, page.Store);

    private static JToken? Config(StoreData store, string asset) => store.GetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId(asset));

    private static bool SwitchedOff(StoreData store, string asset) => store.GetStoreBlob().IsExcluded(ExchangePayAssets.GetPaymentMethodId(asset));

    /// <summary>What BTCPay Server itself would make invoices from: the methods with settings that are not switched off.</summary>
    private static string[] OnNewInvoices(StoreData store) =>
        store.GetPaymentMethodConfigs(onlyEnabled: true).Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal).ToArray();

    private static async Task<List<AssetRowViewModel>> RowsAsync(TestHost host, Page page) =>
        Pages.Model<AssetsViewModel>(await Again(host, page).Controller.Assets()).Assets;

    // ---- The list ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_accounts_has_nothing_to_choose()
    {
        await using var host = await TestHost.CreateAsync(database);

        var result = await Open(host).Controller.Assets();

        Assert.Equal("/Views/ExchangePay/Assets.cshtml", Pages.ViewName(result));
        var model = Pages.Model<AssetsViewModel>(result);
        Assert.Empty(model.Assets);
        Assert.Equal(0, model.Accounts);
        Assert.Equal(0, model.ReceivingAccounts);
    }

    [Fact]
    public async Task The_list_holds_what_the_accounts_that_can_receive_offer()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, label: "First");
        await host.AddAccountAsync(Store, "okx", label: "Second",
            configure: e => e.Offer("BTC", "bitcoin").Offer("BTC", "lightning").Offer("USDT", "tron").Offer("SOL", "solana", depositEnabled: false));
        await host.AddAccountAsync(Store, "bybit", enabled: false, configure: e => e.Offer("ETH", "ethereum"));
        var refused = await host.AddAccountAsync(Store, "kucoin", configure: e => e.Offer("XRP", "ripple"));
        await host.AccountMarks.MarkErrorAsync(refused.Id, "The key was refused.", true);
        await host.AddAccountAsync(Other, configure: e => e.Offer("LTC", "litecoin"));

        var model = Pages.Model<AssetsViewModel>(await Open(host).Controller.Assets());

        Assert.Equal(4, model.Accounts);
        Assert.Equal(2, model.ReceivingAccounts);
        // In the order of the server's asset list; nothing from a disabled or refused account, a switched-off
        // deposit or another store, and never Lightning.
        Assert.Equal(["USDT", "BTC"], model.Assets.Select(a => a.Code));
        var usdt = model.Assets[0];
        Assert.Equal("Tether USD", usdt.Name);
        Assert.False(usdt.Accepted);
        Assert.True(usdt.EveryNetwork);
        Assert.Equal([Ethereum, Tron], usdt.Networks);
        Assert.Equal([NetworkCatalog.DisplayName("bitcoin")], model.Assets[1].Networks);
    }

    [Fact]
    public async Task Ticking_an_asset_accepts_it_on_every_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var page = Open(host);

        Pages.Redirect(await page.Controller.Assets(["USDT", "BTC"], ["USDT"]), "Assets");

        Assert.Equal(1, page.Saved.Saves);
        Assert.Contains("The assets were saved. New invoices can be paid with USDT through ExchangePay.", Pages.StatusText(page.Controller));
        Assert.Null(ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        Assert.False(SwitchedOff(page.Store, "USDT"));
        Assert.Null(Config(page.Store, "BTC"));
        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));

        var rows = await RowsAsync(host, page);
        Assert.True(rows.Single(r => r.Code == "USDT").Accepted);
        Assert.False(rows.Single(r => r.Code == "BTC").Accepted);
    }

    [Fact]
    public async Task Unticking_keeps_the_settings_and_takes_the_asset_off_new_invoices()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);
        Pages.Redirect(await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron"] }), "EditAsset");

        Pages.Redirect(await Again(host, page).Controller.Assets(["USDT"], []), "Assets");

        Assert.Equal(2, page.Saved.Saves);
        Assert.Empty(OnNewInvoices(page.Store));
        Assert.True(SwitchedOff(page.Store, "USDT"));
        // The checkout of an invoice that already offers the asset still finds the settings.
        Assert.Equal(["tron"], ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        var row = Assert.Single(await RowsAsync(host, page));
        Assert.False(row.Accepted);
        Assert.False(row.EveryNetwork);
        // What ticking it again would offer.
        Assert.Equal([Tron], row.Networks);

        Pages.Redirect(await Again(host, page).Controller.Assets(["USDT"], ["USDT"]), "Assets");

        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        Assert.Equal(["tron"], ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
    }

    [Fact]
    public async Task An_asset_the_form_did_not_show_keeps_its_state()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var page = Open(host);
        await page.Controller.Assets(["USDT"], ["USDT"]);

        // A form made before another tab accepted USDT, or cut short on its way.
        await Again(host, page).Controller.Assets(["BTC"], ["BTC"]);

        Assert.Equal(["BTC-EXCHANGEPAY", "USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
    }

    [Fact]
    public async Task Saving_what_is_already_so_writes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var page = Open(host);
        await page.Controller.Assets(["USDT", "BTC"], ["USDT"]);
        var strategies = page.Store.DerivationStrategies;
        var blob = page.Store.StoreBlob;

        var again = Again(host, page);
        Pages.Redirect(await again.Controller.Assets(["USDT", "BTC"], ["USDT"]), "Assets");
        Pages.Redirect(await Again(host, page).Controller.Assets(null, null), "Assets");

        Assert.Equal(1, page.Saved.Saves);
        Assert.Equal(strategies, page.Store.DerivationStrategies);
        Assert.Equal(blob, page.Store.StoreBlob);
        Assert.Contains("saved", Pages.StatusText(again.Controller));
    }

    [Fact]
    public async Task A_code_the_server_has_no_payment_method_for_is_ignored()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);

        Pages.Redirect(await page.Controller.Assets(["NOPE", "<script>", "", "USDT-EXCHANGEPAY"], ["NOPE", "<script>", "", "USDT-EXCHANGEPAY"]), "Assets");

        Assert.Equal(0, page.Saved.Saves);
        Assert.True(string.IsNullOrEmpty(page.Store.DerivationStrategies));
    }

    [Fact]
    public async Task Accepting_an_asset_no_account_takes_says_what_a_payer_who_picks_it_gets()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var page = Open(host);
        // The page was opened while the account could receive; it was disabled before the form came back.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Enabled = false })).Ok);

        Pages.Redirect(await page.Controller.Assets(["USDT", "BTC"], ["BTC"]), "Assets");

        Assert.Equal(1, page.Saved.Saves);
        var status = Pages.StatusText(page.Controller);
        Assert.Contains("The assets were saved. No new invoice can be paid through ExchangePay.", status);
        // An invoice has the asset all the same, so it is not said to leave it out.
        Assert.Contains("No account that can receive takes BTC right now. A new invoice can still show BTC in its checkout, but a payer " +
                        "who picks it there gets no address to pay to until one does.", status);
        Assert.DoesNotContain("offer", status);
        // Kept, and shown although nobody can pay with it, so the merchant can see and undo it.
        var row = Assert.Single(await RowsAsync(host, page));
        Assert.Equal("BTC", row.Code);
        Assert.True(row.Accepted);
        Assert.Empty(row.Networks);
    }

    // ---- One asset --------------------------------------------------------------------------------

    [Fact]
    public async Task The_asset_page_lists_each_network_with_its_accounts_and_the_strictest_minimum()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, label: "Main",
            configure: e => e.Offer("USDT", "tron", minDeposit: 1m).Offer("USDT", "ethereum").Offer("XRP", "ripple", memoRequired: true));
        await host.AddAccountAsync(Store, "okx", label: "Spare", configure: e => e.Offer("USDT", "tron", minDeposit: 5.5m));

        var result = await Open(host).Controller.EditAsset("usdt");

        Assert.Equal("/Views/ExchangePay/EditAsset.cshtml", Pages.ViewName(result));
        var model = Pages.Model<AssetViewModel>(result);
        Assert.Equal("USDT", model.Code);
        Assert.Equal("Tether USD", model.Name);
        Assert.False(model.Configured);
        Assert.False(model.Input.Accepted);
        Assert.Equal(AssetInput.Every, model.Input.Scope);
        Assert.Equal(2, model.ReceivingAccounts);
        // Well-known networks first, in the order of the server's network list.
        Assert.Equal(["ethereum", "tron"], model.Networks.Select(n => n.Id));
        var tron = model.Networks[1];
        Assert.Equal(Tron, tron.Name);
        Assert.Equal(["Main", "Spare"], tron.Accounts);
        Assert.Equal("5.5", tron.MinDeposit);
        Assert.False(tron.MemoRequired);
        // With "every network" each box starts ticked.
        Assert.All(model.Networks, n => Assert.True(n.Ticked));
        Assert.Equal(["Main"], model.Networks[0].Accounts);
        Assert.Null(model.Networks[0].MinDeposit);

        var xrp = Pages.Model<AssetViewModel>(await Open(host).Controller.EditAsset("XRP"));
        Assert.True(Assert.Single(xrp.Networks).MemoRequired);
    }

    [Fact]
    public async Task Choosing_networks_keeps_payers_to_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "ethereum").Offer("USDT", "solana"));
        var page = Open(host);

        // Names every exchange uses are understood, and a network ticked twice counts once.
        var result = await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["solana", "TRC20", "tron", " "] });

        var redirect = Pages.Redirect(result, "EditAsset");
        Assert.Equal("USDT", redirect.RouteValues!["asset"]);
        Assert.Equal(1, page.Saved.Saves);
        Assert.Contains("New invoices offer it", Pages.StatusText(page.Controller));
        var config = ExchangePayAssetConfig.Parse(Config(page.Store, "USDT"));
        Assert.Equal(["solana", "tron"], config.Networks);
        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        // What the checkout would let a payer pick with these settings.
        Assert.Equal(["tron", "solana"], NetworkOptions.List([account.Exchange.ListNetworks()], "USDT", config).Select(n => n.Id));

        var shown = Pages.Model<AssetViewModel>(await Again(host, page).Controller.EditAsset("USDT"));
        Assert.True(shown.Configured);
        Assert.True(shown.Input.Accepted);
        Assert.Equal(AssetInput.Chosen, shown.Input.Scope);
        Assert.Equal([("ethereum", false), ("tron", true), ("solana", true)], shown.Networks.Select(n => (n.Id, n.Ticked)));
        var row = Assert.Single(await RowsAsync(host, page));
        Assert.Equal([Tron, NetworkCatalog.DisplayName("solana")], row.Networks);
        Assert.False(row.EveryNetwork);
    }

    [Fact]
    public async Task Every_network_takes_an_earlier_choice_away()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);
        await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron"] });

        // The ticked boxes are not read with "every network": a browser without scripts sends them along.
        Pages.Redirect(await Again(host, page).Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Every, Networks = ["tron", "nonsense"] }), "EditAsset");

        Assert.Null(ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        Assert.Equal(new JObject().ToString(), Config(page.Store, "USDT")!.ToString());
        Assert.Equal([Ethereum, Tron], Assert.Single(await RowsAsync(host, page)).Networks);
    }

    [Theory]
    [InlineData(null, "every network or only the ones you tick")]
    [InlineData("some", "every network or only the ones you tick")]
    [InlineData(AssetInput.Chosen, "Tick at least one network")]
    public async Task A_form_that_does_not_say_which_networks_is_refused(string? scope, string expected)
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);

        var result = await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = scope, Networks = [" ", ""] });

        Assert.Equal("/Views/ExchangePay/EditAsset.cshtml", Pages.ViewName(result));
        Assert.Contains(expected, Pages.Everything(page.Controller, result));
        Assert.Equal(0, page.Saved.Saves);
        Assert.Null(Config(page.Store, "USDT"));
        // The form comes back as it was sent.
        Assert.True(Pages.Model<AssetViewModel>(result).Input.Accepted);
    }

    [Fact]
    public async Task A_network_the_accounts_do_not_offer_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);
        var typed = "<script>alert(1)</script>" + new string('x', 200);

        var result = await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron", "solana", typed] });

        var text = Pages.Everything(page.Controller, result);
        Assert.Contains("\"solana\" is not a network this store's accounts offer for USDT.", text);
        // Every mistake in one go, and what was typed only in a short piece.
        Assert.Equal(2, page.Controller.ModelState[string.Empty]!.Errors.Count);
        Assert.DoesNotContain(new string('x', 40), string.Join(" ", page.Controller.ModelState[string.Empty]!.Errors.Select(e => e.ErrorMessage)));
        Assert.Equal(0, page.Saved.Saves);
        Assert.Null(Config(page.Store, "USDT"));
        // The boxes come back as they were ticked.
        Assert.Equal([("ethereum", false), ("tron", true)], Pages.Model<AssetViewModel>(result).Networks.Select(n => (n.Id, n.Ticked)));
    }

    [Fact]
    public async Task A_network_chosen_earlier_stays_while_no_account_offers_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var both = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "solana"));
        var page = Open(host);
        await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron", "solana"] });
        // The exchange suspends Solana deposits, and the account is read again.
        both.Exchange.ClearNetworks();
        both.Exchange.Offer("USDT", "tron").Offer("USDT", "ethereum");
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, both.Id));

        var model = Pages.Model<AssetViewModel>(await Again(host, page).Controller.EditAsset("USDT"));

        Assert.Equal([("ethereum", false), ("tron", true), ("solana", true)], model.Networks.Select(n => (n.Id, n.Ticked)));
        var solana = model.Networks[2];
        Assert.Equal(NetworkCatalog.DisplayName("solana"), solana.Name);
        Assert.Empty(solana.Accounts);
        Assert.Equal([Tron], Assert.Single(await RowsAsync(host, page)).Networks);

        // Saving the page as it is shown keeps the choice for the day Solana is back.
        Pages.Redirect(await Again(host, page).Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron", "solana"] }), "EditAsset");
        Assert.Equal(["tron", "solana"], ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        Assert.Equal(1, page.Saved.Saves);
    }

    [Fact]
    public async Task Keeping_payers_to_a_network_nobody_offers_any_more_warns()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "solana"));
        var page = Open(host);
        await page.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron", "solana"] });
        account.Exchange.ClearNetworks();
        account.Exchange.Offer("USDT", "ethereum");
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));

        var again = Again(host, page);
        Pages.Redirect(await again.Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["solana"] }), "EditAsset");

        Assert.Contains("No account that can receive takes USDT on a network you chose. A new invoice can still show USDT in its checkout, " +
                        "but a payer who picks it there gets no address to pay to until one does.", Pages.StatusText(again.Controller));
        var row = Assert.Single(await RowsAsync(host, page));
        Assert.True(row.Accepted);
        Assert.Empty(row.Networks);
    }

    [Fact]
    public async Task Saving_an_asset_the_store_neither_has_nor_accepts_writes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);

        var result = await page.Controller.EditAsset("USDT", new AssetInput { Accepted = false, Scope = AssetInput.Every });

        Assert.Equal("/Views/ExchangePay/EditAsset.cshtml", Pages.ViewName(result));
        Assert.Contains("Nothing was saved", Pages.Everything(page.Controller, result));
        Assert.Equal(0, page.Saved.Saves);
        Assert.Null(Config(page.Store, "USDT"));
    }

    [Fact]
    public async Task An_accepted_asset_can_be_switched_off_on_its_own_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);
        await page.Controller.Assets(["USDT"], ["USDT"]);

        var again = Again(host, page);
        Pages.Redirect(await again.Controller.EditAsset("USDT", new AssetInput { Accepted = false, Scope = AssetInput.Chosen, Networks = ["ethereum"] }), "EditAsset");

        Assert.Contains("New invoices do not offer it", Pages.StatusText(again.Controller));
        Assert.Empty(OnNewInvoices(page.Store));
        Assert.Equal(["ethereum"], ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        var shown = Pages.Model<AssetViewModel>(await Again(host, page).Controller.EditAsset("USDT"));
        Assert.False(shown.Input.Accepted);
        Assert.True(shown.Configured);
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_are_shown_as_such_and_replaced_by_saving_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDT"), new JObject { ["networks"] = "tron" });
        var page = Open(host, store);

        var row = Assert.Single(await RowsAsync(host, page));
        Assert.True(row.Unreadable);
        Assert.False(row.Accepted);
        // The list does not switch on what it can't read.
        Pages.Redirect(await Again(host, page).Controller.Assets(["USDT"], ["USDT"]), "Assets");
        Assert.Equal(0, page.Saved.Saves);
        var shown = Pages.Model<AssetViewModel>(await Again(host, page).Controller.EditAsset("USDT"));
        Assert.True(shown.Unreadable);
        Assert.Equal(AssetInput.Every, shown.Input.Scope);
        Assert.False(shown.Input.Accepted);

        Pages.Redirect(await Again(host, page).Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Every }), "EditAsset");

        Assert.Equal(1, page.Saved.Saves);
        Assert.Null(ExchangePayAssetConfig.Parse(Config(page.Store, "USDT")).Networks);
        row = Assert.Single(await RowsAsync(host, page));
        Assert.False(row.Unreadable);
        Assert.True(row.Accepted);
    }

    [Fact]
    public async Task An_empty_entry_counts_as_every_network_as_it_does_for_the_checkout()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDT"), JValue.CreateNull());

        var row = Assert.Single(await RowsAsync(host, Open(host, store)));

        Assert.True(row.Accepted);
        Assert.True(row.EveryNetwork);
        Assert.Equal([Ethereum, Tron], row.Networks);
    }

    // ---- What the pages say about an asset nobody can pay with --------------------------------------

    private static Task<RenderedView> RenderAsync(Page page, string action, IActionResult result) =>
        ViewRenderer.Default.RenderAsync(page.Controller, action, result);

    private static async Task<RenderedView> ListAsync(TestHost host, Page page)
    {
        var again = Again(host, page);
        return await RenderAsync(again, nameof(UIExchangePayAssetsController.Assets), await again.Controller.Assets());
    }

    private static async Task<RenderedView> AssetAsync(TestHost host, Page page, string asset)
    {
        var again = Again(host, page);
        return await RenderAsync(again, nameof(UIExchangePayAssetsController.EditAsset), await again.Controller.EditAsset(asset));
    }

    [Fact]
    public async Task The_pages_do_not_say_that_invoices_leave_out_an_asset_no_account_takes()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        Assert.True(StoreAssets.SetAccepted(store, "USDT", true));
        // Kept to a network the account does not take it on.
        Assert.True(StoreAssets.SetNetworks(store, "USDT", ["solana"]));
        var page = Open(host, store);

        var list = await ListAsync(host, page);

        // An invoice of this store has USDT all the same; what it lacks is an account to send the payer to.
        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        Assert.Equal("Not payable", list.TextOf("tr[data-asset='USDT'] .badge"));
        Assert.DoesNotContain("Not offered", list.Text);
        Assert.Equal("New invoices offer the asset while this is ticked. A payer who picks it gets an address only while an account that " +
                     "can receive takes it. Without the tick new invoices do not offer it; an invoice that already offers it can still be " +
                     "paid with it.", (await AssetAsync(host, page, "USDT")).TextOf("label[for='Accepted'] .form-text"));

        // No account can receive any more.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Enabled = false })).Ok);
        const string closed = "None of this store's accounts can receive right now: they are disabled, or their key does not work. Until " +
                              "one can, no new invoice can be paid through ExchangePay: a payer who picks one of its assets gets no address to pay to.";
        Assert.Equal(closed, (await ListAsync(host, page)).TextOf("#NoReceivingAccounts span"));
        Assert.Equal("No account of this store can receive right now, so a payer who picks this asset in a checkout gets no new address " +
                     "to pay to, whatever is chosen here.", (await AssetAsync(host, page, "USDT")).TextOf("#NoReceivingAccounts span"));

        // And none is connected.
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        var empty = await ListAsync(host, page);
        Assert.Equal("No exchange account is connected yet, so no payment can arrive through ExchangePay.", empty.TextOf("#NoAccounts span"));
        // USDT is still on new invoices.
        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        Assert.DoesNotContain("Invoices offer an asset", empty.Text);
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_are_said_to_leave_a_payer_without_an_address()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDT"), new JObject { ["networks"] = "tron" });
        var page = Open(host, store);

        // BTCPay Server puts a method with settings on a new invoice without reading them.
        Assert.Equal(["USDT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        Assert.Equal("A payer who picks this asset in a checkout gets no new address to pay to until its settings are saved again.",
            (await ListAsync(host, page)).TextOf("tr[data-asset='USDT'] td:nth-child(3) div"));
        Assert.Equal("The saved settings of USDT can't be read. Until they are saved again, a payer who picks USDT in a checkout gets no " +
                     "new address to pay to. Saving this page replaces them.", (await AssetAsync(host, page, "USDT")).TextOf("#UnreadableNote"));
    }

    // ---- Removing ---------------------------------------------------------------------------------

    [Fact]
    public async Task Removing_takes_the_settings_and_the_switch_away()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("BTC", "bitcoin"));
        var page = Open(host);
        await page.Controller.Assets(["USDT", "BTC"], ["USDT", "BTC"]);
        Assert.Contains("The assets were saved. New invoices can be paid with 2 assets through ExchangePay.", Pages.StatusText(page.Controller));
        await Again(host, page).Controller.Assets(["USDT", "BTC"], ["BTC"]);
        Assert.True(SwitchedOff(page.Store, "USDT"));

        var question = Assert.IsType<ViewResult>(Again(host, page).Controller.RemoveAsset("usdt"));
        Assert.Equal("Confirm", question.ViewName);
        var confirm = Assert.IsType<ConfirmModel>(question.Model);
        Assert.Equal("Remove USDT", confirm.Title);
        Assert.Contains("Payments to an address already shown are still counted", confirm.Description);
        Assert.Equal(2, page.Saved.Saves);

        var again = Again(host, page);
        Pages.Redirect(await again.Controller.RemoveAssetPost("usdt"), "Assets");

        Assert.Equal(3, page.Saved.Saves);
        Assert.Contains("USDT was removed", Pages.StatusText(again.Controller));
        Assert.Null(Config(page.Store, "USDT"));
        Assert.False(SwitchedOff(page.Store, "USDT"));
        Assert.Equal(["BTC-EXCHANGEPAY"], OnNewInvoices(page.Store));
        // Still offered by the account, so still on the list, as an asset the store does not accept.
        var rows = await RowsAsync(host, page);
        Assert.False(rows.Single(r => r.Code == "USDT").Accepted);

        // Removing what is not there writes nothing and does not claim to have removed anything.
        var twice = Again(host, page);
        Pages.Redirect(await twice.Controller.RemoveAssetPost("USDT"), "Assets");
        Assert.Equal(3, page.Saved.Saves);
        Assert.Contains("nothing to remove", Pages.StatusText(twice.Controller));
        Assert.DoesNotContain("was removed", Pages.StatusText(twice.Controller));
    }

    [Fact]
    public async Task Other_payment_methods_of_the_store_are_left_alone()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        var chain = new BTCPayServer.Payments.PaymentMethodId("BTC-CHAIN");
        var lightning = new BTCPayServer.Payments.PaymentMethodId("BTC-LN");
        store.SetPaymentMethodConfig(chain, new JObject { ["accountDerivation"] = "xpub" });
        store.SetPaymentMethodConfig(lightning, new JObject { ["internalNodeRef"] = "Internal Node" });
        var blob = store.GetStoreBlob();
        blob.SetExcluded(lightning, true);
        store.SetStoreBlob(blob);
        var page = Open(host, store);

        await page.Controller.Assets(["USDT"], ["USDT"]);
        await Again(host, page).Controller.Assets(["USDT"], []);
        await Again(host, page).Controller.EditAsset("USDT", new AssetInput { Accepted = true, Scope = AssetInput.Chosen, Networks = ["tron"] });
        await Again(host, page).Controller.RemoveAssetPost("USDT");

        Assert.Equal(4, page.Saved.Saves);
        Assert.Equal("xpub", store.GetPaymentMethodConfig(chain)!["accountDerivation"]!.Value<string>());
        Assert.Equal("Internal Node", store.GetPaymentMethodConfig(lightning)!["internalNodeRef"]!.Value<string>());
        Assert.True(store.GetStoreBlob().IsExcluded(lightning));
        Assert.False(store.GetStoreBlob().IsExcluded(chain));
        Assert.Equal(["BTC-CHAIN"], OnNewInvoices(store));
    }

    [Fact]
    public async Task An_asset_the_server_does_not_know_has_no_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var page = Open(host);

        Assert.IsType<NotFoundResult>(await page.Controller.EditAsset("NOPE"));
        Assert.IsType<NotFoundResult>(await page.Controller.EditAsset("NOPE", new AssetInput { Accepted = true, Scope = AssetInput.Every }));
        Assert.IsType<NotFoundResult>(page.Controller.RemoveAsset("NOPE"));
        Assert.IsType<NotFoundResult>(await page.Controller.RemoveAssetPost("NOPE"));
        Assert.Equal(0, page.Saved.Saves);
    }

    [Fact]
    public async Task An_asset_the_server_owner_added_can_be_accepted_like_a_built_in_one()
    {
        await using var host = await TestHost.CreateAsync(database, "ARKM:8:2:Arkham");
        await host.AddAccountAsync(Store, configure: e => e.Offer("ARKM", "ethereum").Offer("USDT", "tron"));
        var page = Open(host);

        Pages.Redirect(await page.Controller.Assets(["ARKM"], ["ARKM"]), "Assets");

        Assert.Equal(["ARKM-EXCHANGEPAY"], OnNewInvoices(page.Store));
        var rows = await RowsAsync(host, page);
        Assert.Equal("Arkham", rows.Single(r => r.Code == "ARKM").Name);
        // After the built-in assets.
        Assert.Equal(["USDT", "ARKM"], rows.Select(r => r.Code));
    }

    // ---- An asset that is not on the list ---------------------------------------------------------

    private static readonly string Polkadot = NetworkCatalog.DisplayName("polkadot");

    [Fact]
    public async Task Only_a_store_whose_list_can_be_incomplete_offers_to_ask_about_another_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        var page = Open(host);

        var complete = Pages.Model<AssetsViewModel>(await page.Controller.Assets());
        Assert.Empty(complete.AskedOneByOne);
        Assert.Empty(complete.OtherAssets);

        await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("BTC", "bitcoin").Offer("ADA", "cardano"));
        var model = Pages.Model<AssetsViewModel>(await Again(host, page).Controller.Assets());

        Assert.Equal(["Kraken"], model.AskedOneByOne);
        // What the list holds was asked about already.
        Assert.Equal(["USDT", "BTC", "DOT"], model.Assets.Select(a => a.Code));
        Assert.DoesNotContain(model.OtherAssets, a => a.Code is "USDT" or "BTC" or "DOT");
        Assert.Contains(model.OtherAssets, a => a is { Code: "ADA", Name: "Cardano" });
        Assert.Equal(host.Assets.All.Count - 3, model.OtherAssets.Count);
    }

    [Fact]
    public async Task An_account_that_cannot_receive_is_not_a_reason_to_ask()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store, "kraken", enabled: false, configure: e => e.Offer("DOT", "polkadot"));
        var page = Open(host);

        var model = Pages.Model<AssetsViewModel>(await page.Controller.Assets());
        Assert.Empty(model.AskedOneByOne);
        Assert.Empty(model.OtherAssets);

        Pages.Redirect(await Again(host, page).Controller.AskAboutAsset("DOT"), "Assets");
        Assert.Null(Config(page.Store, "DOT"));
        Assert.Equal(0, page.Saved.Saves);
    }

    [Fact]
    public async Task Asking_about_an_asset_an_account_takes_accepts_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        var page = Open(host);
        Assert.DoesNotContain(await RowsAsync(host, page), r => r.Code == "DOT");

        var asking = Again(host, page);
        Pages.Redirect(await asking.Controller.AskAboutAsset("dot"), "Assets");

        Assert.Equal("DOT is accepted now. Payers can choose: " + Polkadot + ".", Pages.StatusText(asking.Controller));
        Assert.Equal(["DOT"], kraken.Exchange.CatalogueReads[^1]);
        Assert.NotNull(Config(page.Store, "DOT"));
        Assert.Equal(["DOT-EXCHANGEPAY"], OnNewInvoices(page.Store));
        Assert.Equal(1, page.Saved.Saves);
        var row = (await RowsAsync(host, page)).Single(r => r.Code == "DOT");
        Assert.True(row.Accepted);
        Assert.Equal([Polkadot], row.Networks);

        // The store has settings for it now, so every later read of the account asks about it too.
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, kraken.Id));
        Assert.Contains((await RowsAsync(host, page)), r => r is { Code: "DOT", Accepted: true });
        Assert.DoesNotContain(Pages.Model<AssetsViewModel>(await Again(host, page).Controller.Assets()).OtherAssets, a => a.Code == "DOT");
    }

    [Fact]
    public async Task Asking_about_an_asset_no_account_takes_changes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron"));
        // An account whose list is complete is not asked: it would have reported the asset.
        var binance = await host.AddAccountAsync(Store);
        var binanceCalls = binance.Exchange.NetworkCalls;
        var page = Open(host);

        Pages.Redirect(await page.Controller.AskAboutAsset("ADA"), "Assets");

        Assert.Contains("No account that can receive takes ADA, so nothing was changed.", Pages.StatusText(page.Controller));
        Assert.Equal(["ADA"], kraken.Exchange.CatalogueReads[^1]);
        Assert.Equal(binanceCalls, binance.Exchange.NetworkCalls);
        Assert.Null(Config(page.Store, "ADA"));
        Assert.Equal(0, page.Saved.Saves);
        Assert.DoesNotContain(await RowsAsync(host, page), r => r.Code == "ADA");
    }

    [Fact]
    public async Task Asking_an_exchange_that_fails_says_so_and_changes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken", label: "Kraken main", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        kraken.Exchange.NetworksError = new HttpRequestException("raw body with a secret");
        var page = Open(host);

        Pages.Redirect(await page.Controller.AskAboutAsset("DOT"), "Assets");

        var status = Pages.StatusText(page.Controller);
        Assert.Contains("Nothing was changed for DOT.", status);
        Assert.Contains("Kraken main", status);
        Assert.Contains("could not be asked: The exchange could not be reached.", status);
        Assert.DoesNotContain("raw body", status);
        Assert.Null(Config(page.Store, "DOT"));
        Assert.Equal(0, page.Saved.Saves);
    }

    [Fact]
    public async Task One_account_that_fails_does_not_hide_another_that_takes_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        var broken = await host.AddAccountAsync(Store, "kraken", label: "Broken", configure: e => e.Offer("USDT", "tron"));
        await host.AddAccountAsync(Store, "kraken", label: "Working", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        broken.Exchange.NetworksError = new HttpRequestException("connection refused");
        var page = Open(host);

        Pages.Redirect(await page.Controller.AskAboutAsset("DOT"), "Assets");

        var status = Pages.StatusText(page.Controller);
        Assert.Contains("DOT is accepted now. Payers can choose: " + Polkadot + ".", status);
        Assert.Contains("Broken", status);
        Assert.Contains("could not be asked: The exchange could not be reached.", status);
        Assert.Equal(["DOT-EXCHANGEPAY"], OnNewInvoices(page.Store));
    }

    [Fact]
    public async Task An_exchange_that_takes_long_to_answer_is_not_waited_for_and_nothing_is_accepted_yet()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kraken.Exchange.BeforeNetworks = token => release.Task.WaitAsync(token);
        var page = Open(host);
        page.Controller.ExchangeTimeout = TimeSpan.FromMilliseconds(200);

        Pages.Redirect(await page.Controller.AskAboutAsset("DOT"), "Assets");

        Assert.Contains("The exchange is still being asked about DOT, and nothing was changed yet.", Pages.StatusText(page.Controller));
        Assert.Null(Config(page.Store, "DOT"));
        Assert.Equal(0, page.Saved.Saves);

        // The answer is stored when it comes, and the list then has a box for the asset.
        release.SetResult();
        for (var i = 0; i < 200 && !(await RowsAsync(host, page)).Any(r => r.Code == "DOT"); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        var row = (await RowsAsync(host, page)).Single(r => r.Code == "DOT");
        Assert.False(row.Accepted);
        Assert.Equal([Polkadot], row.Networks);
    }

    [Fact]
    public async Task An_asset_that_keeps_networks_nobody_offers_is_accepted_with_a_warning()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        StoreAssets.SetNetworks(store, "DOT", ["ethereum"]);
        StoreAssets.SetAccepted(store, "DOT", false);
        var page = Open(host, store);

        Pages.Redirect(await page.Controller.AskAboutAsset("DOT"), "Assets");

        var status = Pages.StatusText(page.Controller);
        Assert.Contains("DOT is accepted now.", status);
        Assert.Contains("No account that can receive takes DOT on a network you chose", status);
        Assert.False(SwitchedOff(page.Store, "DOT"));
    }

    [Fact]
    public async Task A_question_about_nothing_or_about_an_unknown_asset_asks_nobody()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken");
        var calls = kraken.Exchange.NetworkCalls;
        var page = Open(host);

        Pages.Redirect(await page.Controller.AskAboutAsset(" "), "Assets");
        Assert.Contains("Choose the asset to ask about.", Pages.StatusText(page.Controller));
        Assert.IsType<NotFoundResult>(await Again(host, page).Controller.AskAboutAsset("NOPE"));

        Assert.Equal(calls, kraken.Exchange.NetworkCalls);
        Assert.Equal(0, page.Saved.Saves);
    }
}
