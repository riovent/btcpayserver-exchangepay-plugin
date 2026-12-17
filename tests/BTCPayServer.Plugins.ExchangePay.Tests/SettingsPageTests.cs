using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class SettingsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settings";
    private const string Other = "store-settings-other";

    private static UIExchangePaySettingsController Controller(TestHost host, string store = Store) =>
        Pages.Arm(new UIExchangePaySettingsController(host.Settings, host.Accounts, host.Reservations, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), store);

    private static StoreSettingsInput Valid(Action<StoreSettingsInput>? change = null)
    {
        var input = new StoreSettingsInput
        {
            Mode = "ExactAmount", LockScope = "Network", SlotOrder = "Rotate",
            ReleaseGraceMinutes = "30", PaidCooldownMinutes = "5", MaxReservationsPerInvoice = "4",
            MaxAmountSlots = "20", PollSeconds = "10"
        };
        change?.Invoke(input);
        return input;
    }

    [Fact]
    public async Task A_store_that_never_saved_sees_the_defaults()
    {
        await using var host = await TestHost.CreateAsync(database);

        var result = await Controller(host).Settings();

        Assert.Equal("/Views/ExchangePay/Settings.cshtml", Pages.ViewName(result));
        var model = Pages.Model<StoreSettingsViewModel>(result);
        Assert.Equal("ReservedAddress", model.Input.Mode);
        Assert.Equal("Asset", model.Input.LockScope);
        Assert.Equal("Priority", model.Input.SlotOrder);
        Assert.Equal("10", model.Input.ReleaseGraceMinutes);
        Assert.Equal("2", model.Input.PaidCooldownMinutes);
        Assert.Equal("3", model.Input.MaxReservationsPerInvoice);
        Assert.Equal("50", model.Input.MaxAmountSlots);
        Assert.Equal("15", model.Input.PollSeconds);
        Assert.Equal(0, model.WaitingInvoices);
    }

    [Fact]
    public async Task Saving_stores_every_value_for_this_store_only()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        Pages.Redirect(await controller.Settings(Valid()), "Settings");

        Assert.Contains("saved", Pages.StatusText(controller));
        var saved = await host.Settings.GetAsync(Store);
        Assert.Equal(MatchMode.ExactAmount, saved.Mode);
        Assert.Equal(LockScope.Network, saved.LockScope);
        Assert.Equal(SlotOrder.Rotate, saved.SlotOrder);
        Assert.Equal(30, saved.ReleaseGraceMinutes);
        Assert.Equal(5, saved.PaidCooldownMinutes);
        Assert.Equal(4, saved.MaxReservationsPerInvoice);
        Assert.Equal(20, saved.MaxAmountSlots);
        Assert.Equal(10, saved.PollSeconds);
        // The row itself, not only what the service remembers.
        host.Settings.Invalidate(Store);
        Assert.Equal(MatchMode.ExactAmount, (await host.Settings.GetAsync(Store)).Mode);
        Assert.Equal(MatchMode.ReservedAddress, (await host.Settings.GetAsync(Other)).Mode);

        var shown = Pages.Model<StoreSettingsViewModel>(await Controller(host).Settings());
        Assert.Equal("ExactAmount", shown.Input.Mode);
        Assert.Equal("30", shown.Input.ReleaseGraceMinutes);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("1.5")]
    [InlineData(" 1e2 ")]
    public async Task A_number_that_cannot_be_read_saves_nothing_and_says_which_field(string typed)
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = await controller.Settings(Valid(i => i.ReleaseGraceMinutes = typed));

        var model = Pages.Model<StoreSettingsViewModel>(result);
        // What was typed is shown again, so the merchant corrects it instead of starting over.
        Assert.Equal(typed, model.Input.ReleaseGraceMinutes);
        Assert.Equal("ExactAmount", model.Input.Mode);
        var error = Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage;
        Assert.Contains("whole number", error);
        Assert.Contains("after an invoice expired", error);
        Assert.Equal(MatchMode.ReservedAddress, (await host.Settings.GetAsync(Store)).Mode);
    }

    [Fact]
    public async Task Unreadable_and_out_of_range_values_are_reported_together()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        Pages.Model<StoreSettingsViewModel>(await controller.Settings(Valid(i =>
        {
            i.ReleaseGraceMinutes = "soon";
            i.PollSeconds = "1";
        })));

        var errors = controller.ModelState[string.Empty]!.Errors.Select(e => e.ErrorMessage).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, e => e.Contains("whole number"));
        Assert.Contains(errors, e => e.Contains("read interval"));
        Assert.Equal(15, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    [Fact]
    public async Task Values_out_of_range_save_nothing_and_every_one_is_named()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = await controller.Settings(Valid(i =>
        {
            i.ReleaseGraceMinutes = "-3";
            i.PaidCooldownMinutes = "99999";
            i.MaxReservationsPerInvoice = "0";
            i.MaxAmountSlots = "1001";
            i.PollSeconds = "4";
        }));

        Pages.Model<StoreSettingsViewModel>(result);
        var errors = controller.ModelState[string.Empty]!.Errors.Select(e => e.ErrorMessage).ToList();
        Assert.Equal(5, errors.Count);
        Assert.Contains(errors, e => e.Contains("grace time") && e.Contains("0 and 1440"));
        Assert.Contains(errors, e => e.Contains("read interval") && e.Contains("5") && e.Contains("600"));
        var saved = await host.Settings.GetAsync(Store);
        Assert.Equal(10, saved.ReleaseGraceMinutes);
        Assert.Equal(15, saved.PollSeconds);
        Assert.Equal(MatchMode.ReservedAddress, saved.Mode);
    }

    [Theory]
    [InlineData("Nonsense")]
    [InlineData("1")]
    [InlineData("exactamount")]
    [InlineData(null)]
    public async Task A_choice_the_form_does_not_offer_saves_nothing(string? mode)
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = await controller.Settings(Valid(i => i.Mode = mode));

        Pages.Model<StoreSettingsViewModel>(result);
        Assert.Contains("told apart", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
        Assert.Equal(MatchMode.ReservedAddress, (await host.Settings.GetAsync(Store)).Mode);
        Assert.Equal(10, (await host.Settings.GetAsync(Store)).ReleaseGraceMinutes);
    }

    [Fact]
    public async Task Saving_keeps_values_a_newer_version_wrote_into_the_row()
    {
        await using var host = await TestHost.CreateAsync(database);
        await using (var db = host.Database.CreateContext())
        {
            db.StoreSettings.Add(new Data.StoreSettingsData { StoreId = Store, Settings = """{"Mode":"ReservedAddress","SettleTo":"main","PollSeconds":20}""" });
            await db.SaveChangesAsync();
        }

        Pages.Redirect(await Controller(host).Settings(Valid()), "Settings");

        await using var check = host.Database.CreateContext();
        var row = JObject.Parse((await check.StoreSettings.AsNoTracking().SingleAsync(s => s.StoreId == Store)).Settings);
        Assert.Equal("main", row.Value<string>("SettleTo"));
        Assert.Equal("ExactAmount", row.Value<string>("Mode"));
        Assert.Equal(10, row.Value<int>("PollSeconds"));
    }

    [Fact]
    public async Task The_page_names_the_accounts_a_lock_per_network_applies_to()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, "binance", label: "Binance main");
        await host.AddAccountAsync(Store, "binance", label: "Binance off", enabled: false);
        await host.AddAccountAsync(Store, "okx", label: "OKX main");
        await host.AddAccountAsync(Other, "binance", label: "Foreign");

        var controller = Controller(host);
        var result = await controller.Settings();
        var model = Pages.Model<StoreSettingsViewModel>(result);

        Assert.Equal(["Binance"], model.NetworkLockExchanges);
        Assert.Equal(["Binance main"], model.NetworkLockAccounts);
        Assert.Equal(2, model.ReceivingAccounts);
        // Next to "one invoice per account" the page says how many invoices that is for this store today:
        // anybody can open an invoice of a store that sells to the public, and each one holds an account.
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), result);
        Assert.StartsWith("Accounts of this store that take payments right now: 2. No more invoices than that can wait for the same asset at the same time",
            page.TextOf("label[for=ModeReservedAddress] #Capacity"));
        Assert.EndsWith("The server's log says each time a payer found no free account.", page.TextOf("#Capacity"));
    }

    [Fact]
    public async Task The_page_says_how_many_invoices_hold_an_account_and_they_keep_their_mode()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, "binance");
        var before = await host.ReserveAsync(Store, "inv-before");

        var controller = Controller(host);
        Assert.Equal(1, Pages.Model<StoreSettingsViewModel>(await controller.Settings()).WaitingInvoices);
        Pages.Redirect(await controller.Settings(Valid(i => i.LockScope = "Asset")), "Settings");

        var kept = await host.Reservations.GetAsync(before.Id);
        Assert.NotNull(kept);
        Assert.True(kept.Active);
        Assert.Equal(MatchMode.ReservedAddress, kept.Mode);
        Assert.Equal(before.Address, kept.Address);
    }

    [Fact]
    public async Task The_number_of_waiting_invoices_counts_each_invoice_of_this_store_once_while_it_holds_a_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        await host.SaveSettingsAsync(Other, s => s.Mode = MatchMode.ExactAmount);
        await host.AddAccountAsync(Store, uid: "shared-settings", configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        await host.AddAccountAsync(Other, uid: "shared-settings");
        for (var i = 1; i <= 7; i++)
            await host.ReserveAsync(Store, $"inv-{i}", amount: 10m + i);
        // One invoice also holds a claim for a second asset, one gave its claim back, and two belong to another store.
        await host.ReserveAsync(Store, "inv-1", "USDC", amount: 5m);
        await host.Reservations.ReleaseAsync((await host.AllReservationsAsync()).Single(r => r.InvoiceId == "inv-7").Id);
        await host.ReserveAsync(Other, "inv-theirs-1", amount: 31m);
        await host.ReserveAsync(Other, "inv-theirs-2", amount: 32m);
        // Seven claims of six invoices.
        Assert.Equal(7, (await host.Reservations.ListActiveAsync(Store)).Count);

        Assert.Equal(6, await host.Reservations.CountWaitingInvoicesAsync(Store));
        Assert.Equal(2, await host.Reservations.CountWaitingInvoicesAsync(Other));
        Assert.Equal(0, await host.Reservations.CountWaitingInvoicesAsync("store-without-invoices"));
        var controller = Controller(host);
        var result = await controller.Settings();
        Assert.Equal(6, Pages.Model<StoreSettingsViewModel>(result).WaitingInvoices);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), result);
        Assert.Contains("6 invoice(s) hold an account right now.", page.Text);
        Assert.Equal(2, Pages.Model<StoreSettingsViewModel>(await Controller(host, Other).Settings()).WaitingInvoices);
    }

    // ---- The four times of reading that have a field of their own ---------------------------------

    private static async Task<RenderedView> RenderAsync(UIExchangePaySettingsController controller, IActionResult result)
    {
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), result);
        Assert.Empty(page.DeadEnds);
        return page;
    }

    private static (string?, string?, string?, string?) Times(StoreSettingsInput input) =>
        (input.PushedPollSeconds, input.LatePollSeconds, input.CatalogueMaxAgeMinutes, input.AddressMaxAgeMinutes);

    private static (int, int, int, int) Times(ExchangePayStoreSettings settings) =>
        (settings.PushedPollSeconds, settings.LatePollSeconds, settings.CatalogueMaxAgeMinutes, settings.AddressMaxAgeMinutes);

    [Fact]
    public async Task The_page_has_a_field_for_each_of_the_four_times_with_what_holds_now_and_its_limits()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = await controller.Settings();

        Assert.Equal(("60", "180", "30", "360"), Times(Pages.Model<StoreSettingsViewModel>(result).Input));
        var page = await RenderAsync(controller, result);
        foreach (var (field, value, unit, limits) in new[]
                 {
                     ("PushedPollSeconds", "60", "seconds", "15 to 3600."),
                     ("LatePollSeconds", "180", "seconds", "30 to 3600."),
                     ("CatalogueMaxAgeMinutes", "30", "minutes", "5 to 1440."),
                     ("AddressMaxAgeMinutes", "360", "minutes", "0 to 10080.")
                 })
        {
            var group = page.Part($"#SettingsForm .form-group:has(#{field})");
            Assert.Equal(value, group.Attribute($"input#{field}[name={field}]", "value"));
            Assert.Equal(field, group.Attribute("label", "for"));
            Assert.Equal(unit, group.TextOf(".input-group-text"));
            Assert.StartsWith(limits, group.TextOf(".form-text"));
        }
    }

    [Fact]
    public async Task Saving_stores_the_four_times_and_they_hold_for_the_store_s_accounts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");
        var controller = Controller(host);

        Pages.Redirect(await controller.Settings(Valid(i =>
        {
            i.PushedPollSeconds = " 90 ";
            i.LatePollSeconds = "600";
            i.CatalogueMaxAgeMinutes = "45";
            i.AddressMaxAgeMinutes = "0";
        })), "Settings");

        Assert.Equal((90, 600, 45, 0), Times(await host.Fork().Settings.GetAsync(Store)));
        Assert.Equal((90, 600, 45, 0), Times(await host.Settings.GetForAccountAsync(Store, "okx", account.Id)));
        Assert.Equal((60, 180, 30, 360), Times(await host.Settings.GetAsync(Other)));
        var result = await Controller(host).Settings();
        Assert.Equal(("90", "600", "45", "0"), Times(Pages.Model<StoreSettingsViewModel>(result).Input));
        var page = await RenderAsync(Controller(host), result);
        Assert.Equal("90", page.Attribute("#PushedPollSeconds", "value"));
        Assert.Equal("0", page.Attribute("#AddressMaxAgeMinutes", "value"));
    }

    [Theory]
    [InlineData("15", "30", "5", "0")]
    [InlineData("3600", "3600", "1440", "10080")]
    public async Task The_four_times_are_saved_at_the_ends_of_what_they_take(string pushed, string late, string catalogue, string address)
    {
        await using var host = await TestHost.CreateAsync(database);

        Pages.Redirect(await Controller(host).Settings(Valid(i =>
        {
            i.PushedPollSeconds = pushed;
            i.LatePollSeconds = late;
            i.CatalogueMaxAgeMinutes = catalogue;
            i.AddressMaxAgeMinutes = address;
        })), "Settings");

        Assert.Equal((int.Parse(pushed), int.Parse(late), int.Parse(catalogue), int.Parse(address)), Times(await host.Fork().Settings.GetAsync(Store)));
    }

    [Theory]
    [InlineData("PushedPollSeconds", "14", "The time between two reads while the exchange reports deposits by itself must be between 15 and 3600 seconds.")]
    [InlineData("PushedPollSeconds", "3601", "The time between two reads while the exchange reports deposits by itself must be between 15 and 3600 seconds.")]
    [InlineData("PushedPollSeconds", "", "Enter a whole number for the time between two reads while the exchange reports deposits by itself.")]
    [InlineData("LatePollSeconds", "29", "The time between two reads for late payments must be between 30 and 3600 seconds.")]
    [InlineData("LatePollSeconds", "3601", "The time between two reads for late payments must be between 30 and 3600 seconds.")]
    [InlineData("LatePollSeconds", "2.5", "Enter a whole number for the time between two reads for late payments.")]
    [InlineData("CatalogueMaxAgeMinutes", "4", "The time after which assets and networks are read again must be between 5 and 1440 minutes.")]
    [InlineData("CatalogueMaxAgeMinutes", "1441", "The time after which assets and networks are read again must be between 5 and 1440 minutes.")]
    [InlineData("CatalogueMaxAgeMinutes", "half an hour", "Enter a whole number for the time after which assets and networks are read again.")]
    [InlineData("AddressMaxAgeMinutes", "-1", "The time after which a deposit address is asked for again must be between 0 and 10080 minutes.")]
    [InlineData("AddressMaxAgeMinutes", "10081", "The time after which a deposit address is asked for again must be between 0 and 10080 minutes.")]
    [InlineData("AddressMaxAgeMinutes", "1e2", "Enter a whole number for the time after which a deposit address is asked for again.")]
    public async Task One_of_the_four_times_that_cannot_be_used_saves_nothing_and_is_named(string field, string typed, string error)
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var result = await controller.Settings(Valid(i => typeof(StoreSettingsInput).GetProperty(field)!.SetValue(i, typed)));

        var model = Pages.Model<StoreSettingsViewModel>(result);
        Assert.Equal(error, Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
        // What was typed is shown again, in its field and on top of the page.
        Assert.Equal(typed, typeof(StoreSettingsInput).GetProperty(field)!.GetValue(model.Input));
        var page = await RenderAsync(controller, result);
        Assert.Equal(typed, page.Attribute($"#{field}", "value"));
        Assert.Contains(error, page.Text);
        // Nothing of the form was stored, the good values neither.
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal((60, 180, 30, 360), Times(stored));
        Assert.Equal((MatchMode.ReservedAddress, 15), (stored.Mode, stored.PollSeconds));
    }

    [Fact]
    public async Task A_form_that_does_not_send_the_four_times_keeps_what_is_stored_for_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        Pages.Redirect(await Controller(host).Settings(Valid(i =>
        {
            i.PushedPollSeconds = "90";
            i.LatePollSeconds = "600";
            i.CatalogueMaxAgeMinutes = "45";
            i.AddressMaxAgeMinutes = "720";
        })), "Settings");

        // A page that was open before the fields came, or a form made by hand: it sends none of them, or one.
        Pages.Redirect(await Controller(host).Settings(Valid(i => i.PollSeconds = "25")), "Settings");
        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal((90, 600, 45, 720), Times(stored));
        Assert.Equal(25, stored.PollSeconds);
        Pages.Redirect(await Controller(host).Settings(Valid(i => i.LatePollSeconds = "300")), "Settings");
        Assert.Equal((90, 300, 45, 720), Times(await host.Fork().Settings.GetAsync(Store)));
    }

    // ---- What an exchange or an account has in place of the store's values --------------------------

    private static async Task OwnAsync(TestHost host, SettingLayer layer, string id, string key, string value, bool judged = true) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value), judged ? null : _ => []));

    [Fact]
    public async Task The_page_says_how_many_exchanges_and_accounts_have_values_of_their_own_and_leads_to_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "own-1", label: "Shop till");
        var spare = await host.AddAccountAsync(Store, "okx", "own-2", label: "Spare");
        var treasury = await host.AddAccountAsync(Store, "kraken", "own-3", role: Data.AccountRole.Main, label: "Treasury");
        var controller = Controller(host);

        var result = await controller.Settings();
        Assert.Equal((0, 0), (Pages.Model<StoreSettingsViewModel>(result).ExchangesWithOwnValues, Pages.Model<StoreSettingsViewModel>(result).AccountsWithOwnValues));
        var page = await RenderAsync(controller, result);
        Assert.Equal("No exchange and no account has a value of its own now.", page.TextOf("#OwnSettingsCount"));
        Assert.Contains("An exchange, and a single account, can have a value of its own for most of it", page.TextOf("#OwnSettingsSection"));
        Assert.Equal($"/plugins/{Store}/exchangepay/settings/own", ListAddresses.Of(page.Attribute("#OwnSettingsLink", "href")).Path);
        Assert.Empty(ListAddresses.Of(page.Attribute("#OwnSettingsLink", "href")).Query);

        // A value that does nothing for a main account is only kept, so it counts for nothing.
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.ReleaseGraceMinutes, "30");
        Assert.Equal("No exchange and no account has a value of its own now.",
            (await RenderAsync(controller, await controller.Settings())).TextOf("#OwnSettingsCount"));

        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.Convert, "true");
        // An exchange where the store has no account counts as well: its value waits for the accounts to come.
        await OwnAsync(host, SettingLayer.Exchange, "bitget", SettingCatalog.LatePollSeconds, "90");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, treasury.Id, SettingCatalog.CatalogueMaxAgeMinutes, "60");
        // Neither do a value that cannot be used and one of a setting this version does not know.
        await OwnAsync(host, SettingLayer.Exchange, "gate", SettingCatalog.PollSeconds, "often", judged: false);
        await OwnAsync(host, SettingLayer.Account, spare.Id, "SettingOfALaterVersion", "7", judged: false);

        result = await controller.Settings();
        Assert.Equal((2, 2), (Pages.Model<StoreSettingsViewModel>(result).ExchangesWithOwnValues, Pages.Model<StoreSettingsViewModel>(result).AccountsWithOwnValues));
        Assert.Equal("Values of their own now: 2 exchange(s), 2 account(s).", (await RenderAsync(controller, result)).TextOf("#OwnSettingsCount"));
        // Another store's page counts its own.
        Assert.Equal(0, Pages.Model<StoreSettingsViewModel>(await Controller(host, Other).Settings()).ExchangesWithOwnValues);
    }

    [Fact]
    public async Task Saving_the_store_s_settings_leaves_the_values_of_exchanges_and_accounts_as_they_are()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store, "binance", "own-4");
        await OwnAsync(host, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, SettingLayer.Account, till.Id, "SettingOfALaterVersion", "7", judged: false);

        Pages.Redirect(await Controller(host).Settings(Valid()), "Settings");

        var stored = await host.Fork().Settings.GetAsync(Store);
        Assert.Equal("20", stored.Overrides.Of(SettingLayer.Exchange, "binance")[SettingCatalog.PollSeconds]);
        Assert.Equal(new[] { SettingCatalog.ReleaseGraceMinutes, "SettingOfALaterVersion" }.Order(StringComparer.Ordinal),
            stored.Overrides.Of(SettingLayer.Account, till.Id).Keys.Order(StringComparer.Ordinal));
        // The store's new values hold where neither has its own, and theirs where they have.
        var effective = await host.Settings.GetForAccountAsync(Store, "binance", till.Id);
        Assert.Equal((20, 45, 5, LockScope.Network), (effective.PollSeconds, effective.ReleaseGraceMinutes, effective.PaidCooldownMinutes, effective.LockScope));
        Assert.Equal((10, 30), ((await host.Settings.GetAsync(Store)).PollSeconds, (await host.Settings.GetAsync(Store)).ReleaseGraceMinutes));
    }
}
