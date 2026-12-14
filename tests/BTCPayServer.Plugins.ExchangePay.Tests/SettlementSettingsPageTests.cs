using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The section "Settlement" of the settings page.</summary>
public sealed class SettlementSettingsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settle-settings";

    private static UIExchangePaySettingsController Controller(TestHost host) =>
        Pages.Arm(new UIExchangePaySettingsController(host.Settings, host.Accounts, host.Reservations, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), Store);

    private static SettlementSettingsInput Input(Action<SettlementSettingsInput>? change = null)
    {
        var input = SettlementSettingsInput.From(new SettlementSettings());
        input.Enabled = true;
        input.Convert = true;
        change?.Invoke(input);
        return input;
    }

    [Fact]
    public async Task A_store_that_never_settled_sees_the_section_off_with_the_defaults()
    {
        await using var host = await TestHost.CreateAsync(database);

        var model = Pages.Model<StoreSettingsViewModel>(await Controller(host).Settings());

        Assert.False(model.Settlement.Input.Enabled);
        Assert.Equal("USDT", model.Settlement.Input.TargetAsset);
        Assert.Equal("OnCredit", model.Settlement.Input.Trigger);
        Assert.Equal("1000", model.Settlement.Input.MaxSaleValue);
        Assert.Null(model.Settlement.LedgerStartAt);
        Assert.False(model.Settlement.AskToStart);
        Assert.Contains("USDT", model.Settlement.Targets);
    }

    [Fact]
    public async Task Switching_on_asks_first_and_only_the_answer_yes_starts_the_ledger()
    {
        await using var host = await TestHost.CreateAsync(database);

        var asked = await Controller(host).Settlement(Input());
        var model = Pages.Model<StoreSettingsViewModel>(asked);
        Assert.True(model.Settlement.AskToStart);
        Assert.True(model.Settlement.Input.Enabled);
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);

        var controller = Controller(host);
        Pages.Redirect(await controller.Settlement(Input(i => i.StartConfirmed = true)), "Settings");
        Assert.Contains("Settlement is switched on", Pages.StatusText(controller));
        var stored = (await host.Settings.GetAsync(Store)).Settlement;
        Assert.True(stored.Enabled);
        Assert.NotNull(stored.LedgerStartAt);

        await using (var db = database.CreateContext())
        {
            var reset = await db.Decisions.AsNoTracking().SingleAsync(d => d.StoreId == Store && d.Action == "ResetLedger");
            Assert.Equal(Pages.UserId, reset.UserId);
        }

        // Saved again while on, nothing is asked and the ledger keeps its start.
        controller = Controller(host);
        Pages.Redirect(await controller.Settlement(Input(i => i.MaxSaleValue = "500")), "Settings");
        Assert.Equal("The settlement settings were saved.", Pages.StatusText(controller));
        var again = (await host.Settings.GetAsync(Store)).Settlement;
        Assert.Equal(500m, again.MaxSaleValue);
        Assert.Equal(stored.LedgerStartAt, again.LedgerStartAt);
        Assert.Equal(stored.LedgerStartAt, Pages.Model<StoreSettingsViewModel>(await Controller(host).Settings()).Settlement.LedgerStartAt);
    }

    [Fact]
    public async Task What_is_wrong_shows_next_to_its_field_before_any_question_and_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);

        var result = await Controller(host).Settlement(Input(i =>
        {
            i.IntervalMinutes = "2";
            i.MaxSaleValue = "many";
            i.MaxPriceGapPercent = "50";
        }));

        var section = Pages.Model<StoreSettingsViewModel>(result).Settlement;
        Assert.False(section.AskToStart);
        Assert.Contains(section.ErrorsOf(nameof(SettlementSettingsInput.IntervalMinutes)), e => e.Contains("interval"));
        Assert.Contains(section.ErrorsOf(nameof(SettlementSettingsInput.MaxSaleValue)), e => e.Contains("largest sale"));
        Assert.Contains(section.ErrorsOf(nameof(SettlementSettingsInput.MaxPriceGapPercent)), e => e.Contains("price gap"));
        Assert.Equal("many", section.Input.MaxSaleValue);
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);
    }

    [Fact]
    public async Task An_unknown_target_is_refused_after_the_yes_next_to_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);

        var result = await Controller(host).Settlement(Input(i =>
        {
            i.TargetAsset = "nope";
            i.StartConfirmed = true;
        }));

        var section = Pages.Model<StoreSettingsViewModel>(result).Settlement;
        Assert.Contains("NOPE is not an asset this server knows.", section.ErrorsOf(nameof(SettlementSettingsInput.TargetAsset)));
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);
    }

    [Fact]
    public async Task Switching_off_needs_no_question_and_keeps_the_other_settings()
    {
        await using var host = await TestHost.CreateAsync(database);
        Pages.Redirect(await Controller(host).Settlement(Input(i =>
        {
            i.StartConfirmed = true;
            i.Trigger = "Interval";
            i.IntervalMinutes = "30";
        })), "Settings");

        Pages.Redirect(await Controller(host).Settlement(Input(i =>
        {
            i.Enabled = false;
            i.Trigger = "Interval";
            i.IntervalMinutes = "30";
        })), "Settings");

        var stored = (await host.Settings.GetAsync(Store)).Settlement;
        Assert.False(stored.Enabled);
        Assert.Equal(SettlementTrigger.Interval, stored.Trigger);
        Assert.Equal(30, stored.IntervalMinutes);
    }

    [Fact]
    public async Task Without_a_signed_in_person_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);
        controller.ControllerContext.HttpContext.User = new System.Security.Claims.ClaimsPrincipal();

        Assert.IsType<Microsoft.AspNetCore.Mvc.ForbidResult>(await controller.Settlement(Input(i => i.StartConfirmed = true)));
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);
    }
}
