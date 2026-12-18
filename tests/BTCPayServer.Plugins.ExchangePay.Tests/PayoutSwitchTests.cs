using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Security;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The switch "This account may pay payouts" on the account
/// form. It is the only way a store comes to pay payouts from an exchange account, so every test here
/// goes through the form as a browser would send it.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private static UIExchangePayAccountsController AccountPage(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    /// <summary>A store whose one account could pay payouts, with both switches still off.</summary>
    private async Task<Setup> SetupOffAsync(string exchange = "okx", Action<FakeExchange>? configure = null)
    {
        var setup = await SetupAsync(exchange, configure: configure);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = false, \"MayWithdraw\" = false WHERE \"Id\" = '{setup.Account.Id}'");
        return setup;
    }

    private static AccountFormInput Switches(Setup setup, bool mayWithdraw, bool payPayouts, bool forwardingShown = true, bool payingShown = true) => new()
    {
        Label = setup.Account.View.Label, Enabled = true,
        ForwardingShown = forwardingShown, MayWithdraw = mayWithdraw,
        PayingShown = payingShown, PayPayouts = payPayouts
    };

    private static IEnumerable<string> FormErrors(Microsoft.AspNetCore.Mvc.Controller controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);

    private static async Task<AccountView> SavedAsync(Setup setup) => (await setup.Host.Accounts.GetAsync(Store, setup.Account.Id))!;

    [Fact]
    public async Task The_switch_on_the_account_form_is_what_makes_a_store_pay_payouts()
    {
        var setup = await SetupOffAsync();
        await using var host = setup.Host;
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        // Before anyone switched anything on, no account pays.
        var (before, _) = await SendPageAsync(setup, "p1");
        Assert.Equal(PayoutPages.NoAccountPaysText, Assert.Single(before.Payouts).Reason);

        var controller = AccountPage(host);
        var form = await controller.EditAccount(setup.Account.Id);
        var model = Pages.Model<AccountFormViewModel>(form);
        Assert.NotNull(model.Paying);
        Assert.True(model.Paying!.CanPay);
        Assert.Null(model.Paying.WhyNot);
        Assert.False(model.Paying.PayPayouts);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), form);
        Assert.True(page.Has("#Paying input[name='PayingShown'][value='true']"));
        Assert.True(page.Has("#Paying #PayPayouts[name='PayPayouts'][type='checkbox']"));
        Assert.False(page.Has("#Paying #PayPayouts[checked]"));
        Assert.False(page.Has("#PayingWhyNot"));
        Assert.Contains("New: tested against simulated exchanges only.", page.TextOf("#PayingExperimental"));
        Assert.Contains("This account may pay payouts", page.TextOf("#Paying"));
        Assert.Contains("The recipient receives exactly the payout's amount.", page.TextOf("#Paying"));
        Assert.Contains("The exchange's withdrawal fee is the store's", page.TextOf("#Paying"));
        Assert.Contains("nothing is paid automatically", page.TextOf("#Paying"));
        Assert.Empty(page.DeadEnds);

        // Both switches in one save: the key is asked once, for withdrawing.
        Pages.Redirect(await AccountPage(host).EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: true)), "EditAccount");
        var saved = await SavedAsync(setup);
        Assert.True(saved.MayWithdraw);
        Assert.True(saved.PayPayouts);

        controller = AccountPage(host);
        page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), await controller.EditAccount(setup.Account.Id));
        Assert.True(page.Has("#Paying #PayPayouts[checked]"));

        // Now the Send page offers the account, and a press pays from it.
        var (after, view) = await SendPageAsync(setup, "p1");
        var payout = Assert.Single(after.Payouts);
        Assert.True(payout.CanSend);
        Assert.Equal(setup.Account.Id, Assert.Single(payout.Offers).AccountId);
        Pages.Redirect(await PayoutPage(setup).SendPayouts(Posted(view)), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(setup.Account.Id, Assert.Single(await RowsAsync()).AccountId);

        // A form that left the switch out changes nothing about it.
        Pages.Redirect(await AccountPage(host).EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: false, payingShown: false)), "EditAccount");
        Assert.True((await SavedAsync(setup)).PayPayouts);

        // Switching it off needs no key test and leaves "may withdraw" alone.
        setup.Account.Exchange.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
        Pages.Redirect(await AccountPage(host).EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: false)), "EditAccount");
        saved = await SavedAsync(setup);
        Assert.False(saved.PayPayouts);
        Assert.True(saved.MayWithdraw);
        setup.Gateway.Put(Store, "p2", "USDT", 25m, Destination);
        var (off, _) = await SendPageAsync(setup, "p2");
        Assert.Equal(PayoutPages.NoAccountPaysText, Assert.Single(off.Payouts).Reason);
    }

    [Fact]
    public async Task The_switch_is_refused_without_may_withdraw_and_nothing_is_saved()
    {
        var setup = await SetupOffAsync();
        await using var host = setup.Host;
        var controller = AccountPage(host);

        var result = await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: false, payPayouts: true));

        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(result));
        Assert.Contains(AccountService.PayingNeedsWithdrawingText, FormErrors(controller));
        var saved = await SavedAsync(setup);
        Assert.False(saved.PayPayouts);
        Assert.False(saved.MayWithdraw);
        // What was typed stays on the form.
        Assert.True(Pages.Model<AccountFormViewModel>(result).Paying!.PayPayouts);

        // The same for a form that did not show "may withdraw" at all: what is saved decides.
        controller = AccountPage(host);
        await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: true, forwardingShown: false));
        Assert.Contains(AccountService.PayingNeedsWithdrawingText, FormErrors(controller));
        Assert.False((await SavedAsync(setup)).PayPayouts);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Switching_it_on_asks_the_exchange_what_the_key_may_do_and_a_key_that_fails_saves_nothing(bool keyMayWithdraw, bool ipRestricted)
    {
        var setup = await SetupOffAsync();
        await using var host = setup.Host;
        // The account may withdraw already; the key was changed at the exchange since.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = true WHERE \"Id\" = '{setup.Account.Id}'");
        setup.Account.Exchange.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = keyMayWithdraw, IpRestricted = ipRestricted };
        var controller = AccountPage(host);

        var result = await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: true));

        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(result));
        Assert.False(controller.ModelState.IsValid);
        // The key policy's own sentences are shown. A key that may withdraw from anywhere fails the test of
        // the key itself already; one that may not withdraw fails the check for the new use.
        var report = new KeyPermissionReport { CanRead = true, CanTrade = false, CanWithdraw = keyMayWithdraw, IpRestricted = ipRestricted };
        var expected = KeyPolicy.Check(report, keyMayWithdraw ? KeyUse.Receive : KeyUse.Withdraw);
        Assert.NotEmpty(expected.Errors);
        Assert.Equal(expected.Errors, FormErrors(controller));
        var saved = await SavedAsync(setup);
        Assert.False(saved.PayPayouts);
        Assert.True(saved.MayWithdraw);
    }

    [Fact]
    public async Task An_account_that_may_no_longer_withdraw_pays_no_payouts_and_the_page_says_so()
    {
        var setup = await SetupAsync();
        await using var host = setup.Host;
        Assert.True((await SavedAsync(setup)).PayPayouts);
        var controller = AccountPage(host);

        Pages.Redirect(await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: false, payPayouts: true)), "EditAccount");

        var saved = await SavedAsync(setup);
        Assert.False(saved.MayWithdraw);
        Assert.False(saved.PayPayouts);
        Assert.Contains(AccountService.StoppedPayingText, Pages.Warning(controller));

        // Allowing it to withdraw again does not bring paying back by itself.
        Pages.Redirect(await AccountPage(host).EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: false, payingShown: false)), "EditAccount");
        saved = await SavedAsync(setup);
        Assert.True(saved.MayWithdraw);
        Assert.False(saved.PayPayouts);
    }

    [Fact]
    public async Task Becoming_a_main_account_switches_paying_off_and_a_main_account_pays_no_payouts()
    {
        var setup = await SetupAsync();
        await using var host = setup.Host;
        Assert.True((await SavedAsync(setup)).PayPayouts);

        var becomes = Switches(setup, mayWithdraw: true, payPayouts: true);
        becomes.Role = AccountRole.Main;
        Pages.Redirect(await AccountPage(host).EditAccount(setup.Account.Id, becomes), "EditAccount");
        var saved = await SavedAsync(setup);
        Assert.Equal(AccountRole.Main, saved.Role);
        Assert.False(saved.PayPayouts);
        Assert.False(saved.MayWithdraw);

        var controller = AccountPage(host);
        var form = await controller.EditAccount(setup.Account.Id);
        var model = Pages.Model<AccountFormViewModel>(form);
        Assert.False(model.Paying!.CanPay);
        Assert.Equal(AccountService.MainDoesNotPayText, model.Paying.WhyNot);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), form);
        Assert.Equal(AccountService.MainDoesNotPayText, page.TextOf("#PayingWhyNot"));
        Assert.False(page.Has("#PayPayouts"));
        Assert.False(page.Has("#PayingExperimental"));
        var refused = await host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { PayPayouts = true });
        Assert.Equal([AccountService.MainDoesNotPayText], refused.Errors);
        Assert.False((await SavedAsync(setup)).PayPayouts);
    }

    [Fact]
    public async Task An_exchange_whose_way_of_taking_the_fee_is_not_known_shows_no_switch_and_says_why()
    {
        var setup = await SetupOffAsync("binance");
        await using var host = setup.Host;
        var why = string.Format(System.Globalization.CultureInfo.InvariantCulture, PayoutPlanner.FeeModeUnknownText, "Binance");

        var controller = AccountPage(host);
        var form = await controller.EditAccount(setup.Account.Id);
        var model = Pages.Model<AccountFormViewModel>(form);
        Assert.True(model.Forwarding!.CanWithdraw);
        Assert.False(model.Paying!.CanPay);
        Assert.Equal(why, model.Paying.WhyNot);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), form);
        Assert.Equal(why, page.TextOf("#PayingWhyNot"));
        Assert.False(page.Has("#PayPayouts"));
        Assert.False(page.Has("input[name='PayingShown']"));

        // A request that asks for it all the same is refused before the exchange is asked anything.
        controller = AccountPage(host);
        await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: true));
        Assert.Contains(why, FormErrors(controller));
        var saved = await SavedAsync(setup);
        Assert.False(saved.PayPayouts);
        Assert.False(saved.MayWithdraw);
    }

    [Fact]
    public async Task An_account_that_cannot_withdraw_through_the_api_shows_no_switch_and_says_why()
    {
        var setup = await SetupOffAsync(configure: f => f.SupportsWithdrawal = false);
        await using var host = setup.Host;

        var controller = AccountPage(host);
        var form = await controller.EditAccount(setup.Account.Id);
        var model = Pages.Model<AccountFormViewModel>(form);
        Assert.False(model.Paying!.CanPay);
        Assert.Equal("OKX does not let this account withdraw through its API, so it can't pay payouts.", model.Paying.WhyNot);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), form);
        Assert.False(page.Has("#PayPayouts"));
        Assert.Equal(model.Paying.WhyNot, page.TextOf("#PayingWhyNot"));

        controller = AccountPage(host);
        await controller.EditAccount(setup.Account.Id, Switches(setup, mayWithdraw: true, payPayouts: true));
        Assert.Contains(AccountService.NoWithdrawalText("OKX"), FormErrors(controller));
        Assert.False((await SavedAsync(setup)).PayPayouts);
    }

    [Fact]
    public async Task The_form_of_a_new_account_says_nothing_about_payouts()
    {
        var setup = await SetupOffAsync();
        await using var host = setup.Host;
        var controller = AccountPage(host);

        var form = controller.NewAccount("okx");

        Assert.Null(Pages.Model<AccountFormViewModel>(form).Paying);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), form);
        Assert.False(page.Has("#Paying"));
    }
}
