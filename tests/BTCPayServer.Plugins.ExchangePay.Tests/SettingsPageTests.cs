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

        var model = Pages.Model<StoreSettingsViewModel>(await Controller(host).Settings());

        Assert.Equal(["Binance"], model.NetworkLockExchanges);
        Assert.Equal(["Binance main"], model.NetworkLockAccounts);
        Assert.Equal(2, model.ReceivingAccounts);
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
}
