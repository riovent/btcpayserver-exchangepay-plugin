using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The pages for forwarding: an account's role, "may withdraw" and its
/// networks on the account form, and the part of the settings section that sends to the main account.
/// </summary>
public sealed class ForwardingPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-forward-pages";

    private static UIExchangePayAccountsController Accounts(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    private static UIExchangePaySettingsController Settings(TestHost host) =>
        Pages.Arm(new UIExchangePaySettingsController(host.Settings, host.Accounts, host.Reservations, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), Store);

    private static void Withdraws(FakeExchange fake, bool keyMayWithdraw = true, bool ipRestricted = true)
    {
        fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m);
        fake.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m);
        fake.SupportsWithdrawal = true;
        fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = keyMayWithdraw, IpRestricted = ipRestricted };
    }

    private static AccountFormInput Input(TestAccount account, bool shown = true, bool mayWithdraw = true, params string?[] networks) => new()
    {
        Label = account.View.Label, Enabled = true, ForwardingShown = shown, MayWithdraw = mayWithdraw, ForwardNetworks = [.. networks]
    };

    private static IEnumerable<string> Errors(Microsoft.AspNetCore.Mvc.Controller controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);

    [Fact]
    public async Task A_receiving_account_whose_key_may_withdraw_can_be_allowed_to_send_and_given_its_networks_in_order()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f));

        var form = Pages.Model<AccountFormViewModel>(await Accounts(host).EditAccount(account.Id));
        Assert.Equal(AccountRole.Receive, form.Role);
        Assert.NotNull(form.Forwarding);
        Assert.True(form.Forwarding!.CanWithdraw);
        Assert.Null(form.Forwarding.WhyNot);
        Assert.False(form.Forwarding.MayWithdraw);
        Assert.Equal(["ethereum", "tron"], form.Forwarding.Networks.Select(n => n.Id).Order());
        Assert.Equal(2, form.Forwarding.Slots);
        Assert.Equal(global::ExchangePay.Core.Exchanges.ExchangeRegistry.Get(ExchangeKind.Okx).SettlementKeyHints, form.Forwarding.Hints);

        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: ["TRON", " ", "ethereum", "tron"])), "EditAccount");
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.True(saved.MayWithdraw);
        Assert.Equal(["tron", "ethereum"], saved.ForwardNetworks);

        // A form that left the forwarding fields out changes nothing about them.
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, shown: false, mayWithdraw: false)), "EditAccount");
        saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.True(saved.MayWithdraw);
        Assert.Equal(["tron", "ethereum"], saved.ForwardNetworks);

        // Switching off needs no key test, and no network chosen means any network both accounts have.
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, mayWithdraw: false)), "EditAccount");
        saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayWithdraw);
        Assert.Empty(saved.ForwardNetworks);
    }

    [Fact]
    public async Task The_form_shows_the_role_choice_and_the_section_for_sending()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f));
        var controller = Accounts(host);

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), await controller.EditAccount(account.Id));

        Assert.True(page.Has("#RoleReceive[checked]"));
        Assert.True(page.Has("#RoleMain"));
        Assert.True(page.Has("#Forwarding #MayWithdraw"));
        Assert.Equal(2, page.Count("#ForwardNetworks select[name='ForwardNetworks']"));
        Assert.False(page.Has("#ForwardingWhyNot"));
        Assert.Empty(page.DeadEnds);
    }

    [Fact]
    public async Task A_key_that_may_not_withdraw_is_refused_and_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f, keyMayWithdraw: false));
        var controller = Accounts(host);

        var result = await controller.EditAccount(account.Id, Input(account, networks: "tron"));

        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(result));
        Assert.False(controller.ModelState.IsValid);
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayWithdraw);
        Assert.Empty(saved.ForwardNetworks);
        // What was typed stays on the form.
        Assert.True(Pages.Model<AccountFormViewModel>(result).Forwarding!.MayWithdraw);
    }

    [Fact]
    public async Task An_exchange_that_does_not_withdraw_through_its_api_says_why_and_refuses()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Withdraws(f);
            f.SupportsWithdrawal = false;
        });

        var form = Pages.Model<AccountFormViewModel>(await Accounts(host).EditAccount(account.Id));
        Assert.False(form.Forwarding!.CanWithdraw);
        Assert.Equal(AccountService.NoWithdrawalText("OKX"), form.Forwarding.WhyNot);

        var controller = Accounts(host);
        await controller.EditAccount(account.Id, Input(account));
        Assert.Contains(AccountService.NoWithdrawalText("OKX"), Errors(controller));
        Assert.False((await host.Accounts.GetAsync(Store, account.Id))!.MayWithdraw);
    }

    [Fact]
    public async Task A_network_the_account_does_not_have_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f));
        var controller = Accounts(host);

        await controller.EditAccount(account.Id, Input(account, networks: "solana"));

        Assert.Contains(AccountService.UnknownNetworkText("solana"), Errors(controller));
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayWithdraw);
        Assert.Empty(saved.ForwardNetworks);
    }

    [Fact]
    public async Task A_chosen_network_stays_on_the_form_while_its_withdrawals_are_off_or_the_exchange_does_not_list_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f));
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: "tron")), "EditAccount");

        // The exchange switches withdrawals on the chosen network off.
        account.Exchange.ClearNetworks();
        account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawEnabled: false);
        account.Exchange.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));

        var controller = Accounts(host);
        var opened = await controller.EditAccount(account.Id);
        var forwarding = Pages.Model<AccountFormViewModel>(opened).Forwarding!;
        Assert.Equal(["ethereum", "tron"], forwarding.Networks.Select(n => n.Id).Order());
        Assert.Contains("its withdrawals are off at the exchange now", forwarding.Networks.Single(n => n.Id == "tron").Name);
        Assert.DoesNotContain("now", forwarding.Networks.Single(n => n.Id == "ethereum").Name);
        Assert.Equal(["tron"], forwarding.Chosen);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), opened);
        Assert.True(page.Has("#ForwardNetwork0 option[value='tron'][selected]"));

        // The form posts what it showed, so saving any other field leaves the choice as it is. Without the
        // network among the choices the form would post none, and none means any network.
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: ["tron", ""])), "EditAccount");
        Assert.Equal(["tron"], (await host.Accounts.GetAsync(Store, account.Id))!.ForwardNetworks);

        // The exchange does not list the network any more.
        account.Exchange.ClearNetworks();
        account.Exchange.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));

        forwarding = Pages.Model<AccountFormViewModel>(await Accounts(host).EditAccount(account.Id)).Forwarding!;
        Assert.Equal(["ethereum", "tron"], forwarding.Networks.Select(n => n.Id).Order());
        Assert.Contains("the exchange does not list it now", forwarding.Networks.Single(n => n.Id == "tron").Name);
        Assert.Equal(2, forwarding.Slots);
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: ["tron", ""])), "EditAccount");
        Assert.Equal(["tron"], (await host.Accounts.GetAsync(Store, account.Id))!.ForwardNetworks);

        // Taken out of the choice by the owner, it is not offered again and cannot be chosen.
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: ["", ""])), "EditAccount");
        Assert.Empty((await host.Accounts.GetAsync(Store, account.Id))!.ForwardNetworks);
        forwarding = Pages.Model<AccountFormViewModel>(await Accounts(host).EditAccount(account.Id)).Forwarding!;
        Assert.Equal(["ethereum"], forwarding.Networks.Select(n => n.Id));
        controller = Accounts(host);
        await controller.EditAccount(account.Id, Input(account, networks: "tron"));
        Assert.Contains(AccountService.UnknownNetworkText("tron"), Errors(controller));
        Assert.Empty((await host.Accounts.GetAsync(Store, account.Id))!.ForwardNetworks);
    }

    [Fact]
    public async Task A_main_account_never_withdraws_and_becoming_one_switches_selling_and_sending_off()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f), role: AccountRole.Main);

        var form = Pages.Model<AccountFormViewModel>(await Accounts(host).EditAccount(main.Id));
        Assert.Equal(AccountRole.Main, form.Role);
        Assert.False(form.Forwarding!.CanWithdraw);
        Assert.Equal(AccountService.MainDoesNotWithdrawText, form.Forwarding.WhyNot);
        var controller = Accounts(host);
        await controller.EditAccount(main.Id, Input(main));
        Assert.Contains(AccountService.MainDoesNotWithdrawText, Errors(controller));

        var account = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Withdraws(f);
            f.SupportsTrading = true;
            f.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = true, IpRestricted = true };
        });
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, Input(account, networks: "tron")), "EditAccount");
        Assert.True((await host.Accounts.GetAsync(Store, account.Id))!.MayWithdraw);

        var becomes = Input(account, networks: "tron");
        becomes.Role = AccountRole.Main;
        Pages.Redirect(await Accounts(host).EditAccount(account.Id, becomes), "EditAccount");
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.Equal(AccountRole.Main, saved.Role);
        Assert.False(saved.MayWithdraw);
        Assert.False(saved.MayTrade);
    }

    // ---- The settings section ------------------------------------------------------------------

    private static SettlementSettingsInput SettingsInput(Action<SettlementSettingsInput>? change = null)
    {
        var input = SettlementSettingsInput.From(new SettlementSettings());
        input.Enabled = true;
        input.Convert = true;
        input.StartConfirmed = true;
        change?.Invoke(input);
        return input;
    }

    [Fact]
    public async Task The_settings_offer_the_main_accounts_and_save_the_forwarding_fields()
    {
        await using var host = await TestHost.CreateAsync(database);
        var noMain = Pages.Model<StoreSettingsViewModel>(await Settings(host).Settings());
        Assert.Empty(noMain.Settlement.MainAccounts);
        Assert.False(noMain.Settlement.Input.Forward);

        var main = await host.AddAccountAsync(Store, "binance", role: AccountRole.Main, configure: f => f.Offer("USDT", "tron", "TRX"));
        await host.AddAccountAsync(Store, "okx", configure: f => Withdraws(f));
        var model = Pages.Model<StoreSettingsViewModel>(await Settings(host).Settings());
        var option = Assert.Single(model.Settlement.MainAccounts);
        Assert.Equal(main.Id, option.Id);

        var controller = Settings(host);
        Pages.Redirect(await controller.Settlement(SettingsInput(i =>
        {
            i.Forward = true;
            i.MainAccountId = main.Id;
            i.ForwardMinAmount = "20";
            i.ForwardMaxFeePercent = "2.5";
            i.ForwardApproval = true;
            i.ForwardUnconverted = true;
        })), "Settings");
        var stored = (await host.Settings.GetAsync(Store)).Settlement;
        Assert.True(stored.Forward);
        Assert.Equal(main.Id, stored.MainAccountId);
        Assert.Equal(20m, stored.ForwardMinAmount);
        Assert.Equal(2.5m, stored.ForwardMaxFeePercent);
        Assert.Equal(ForwardApproval.Manual, stored.ForwardApproval);
        Assert.True(stored.ForwardUnconverted);
        // Left unticked, the main account's addresses are used as they were read.
        Assert.Equal(AddressConfirmation.Automatic, stored.ForwardAddressConfirmation);

        var again = Pages.Model<StoreSettingsViewModel>(await Settings(host).Settings()).Settlement.Input;
        Assert.True(again.Forward);
        Assert.Equal(main.Id, again.MainAccountId);
        Assert.True(again.ForwardApproval);
        Assert.False(again.ConfirmAddresses);

        // A form without the forwarding fields keeps them as stored.
        Pages.Redirect(await Settings(host).Settlement(SettingsInput(i => i.ForwardingShown = false)), "Settings");
        Assert.True((await host.Settings.GetAsync(Store)).Settlement.Forward);
    }

    [Fact]
    public async Task The_settings_save_whether_a_person_confirms_the_main_accounts_addresses()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, "binance", role: AccountRole.Main, configure: f => f.Offer("USDT", "tron", "TRX"));
        Assert.False(Pages.Model<StoreSettingsViewModel>(await Settings(host).Settings()).Settlement.Input.ConfirmAddresses);

        Pages.Redirect(await Settings(host).Settlement(SettingsInput(i =>
        {
            i.Forward = true;
            i.MainAccountId = main.Id;
            i.ConfirmAddresses = true;
        })), "Settings");
        Assert.Equal(AddressConfirmation.Manual, (await host.Settings.GetAsync(Store)).Settlement.ForwardAddressConfirmation);
        Assert.True(Pages.Model<StoreSettingsViewModel>(await Settings(host).Settings()).Settlement.Input.ConfirmAddresses);

        // A form without the forwarding fields keeps the choice; one with them and the box unticked ends it.
        Pages.Redirect(await Settings(host).Settlement(SettingsInput(i => i.ForwardingShown = false)), "Settings");
        Assert.Equal(AddressConfirmation.Manual, (await host.Settings.GetAsync(Store)).Settlement.ForwardAddressConfirmation);
        Pages.Redirect(await Settings(host).Settlement(SettingsInput(i =>
        {
            i.Forward = true;
            i.MainAccountId = main.Id;
        })), "Settings");
        Assert.Equal(AddressConfirmation.Automatic, (await host.Settings.GetAsync(Store)).Settlement.ForwardAddressConfirmation);
    }

    [Fact]
    public async Task An_amount_that_cannot_be_read_is_shown_at_its_field_and_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, "binance", role: AccountRole.Main, configure: f => f.Offer("USDT", "tron", "TRX"));
        var controller = Settings(host);

        var result = await controller.Settlement(SettingsInput(i =>
        {
            i.Forward = true;
            i.MainAccountId = main.Id;
            i.ForwardMinAmount = "lots";
        }));

        var model = Pages.Model<StoreSettingsViewModel>(result);
        Assert.NotEmpty(model.Settlement.ErrorsOf("ForwardMinAmount"));
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Forward);
        Assert.Equal("lots", model.Settlement.Input.ForwardMinAmount);
    }

    [Fact]
    public async Task The_settings_page_leads_to_the_removal_only_who_may_change_the_server_s_settings()
    {
        await using var host = await TestHost.CreateAsync(database);
        var admin = Settings(host);
        var owner = Settings(host);
        ViewRenderer.Refuse(owner.HttpContext, BTCPayServer.Client.Policies.CanModifyServerSettings);

        var forAdmin = await ViewRenderer.Default.RenderAsync(admin, nameof(UIExchangePaySettingsController.Settings), await admin.Settings());
        var forOwner = await ViewRenderer.Default.RenderAsync(owner, nameof(UIExchangePaySettingsController.Settings), await owner.Settings());

        Assert.Equal("/plugins/exchangepay/remove", forAdmin.Attribute("#RemovalSection #ToRemoval", "href"));
        Assert.False(forOwner.Has("#RemovalSection") || forOwner.Has("#ToRemoval"));
        Assert.True(forOwner.Has("#ForwardSection"));
    }

    [Fact]
    public async Task The_settings_page_shows_the_forwarding_fields()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Settings(host);
        var empty = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), await controller.Settings());
        Assert.True(empty.Has("#ForwardSection"));
        Assert.True(empty.Has("#NoMainAccount"));
        Assert.False(empty.Has("#MainAccountId"));

        await host.AddAccountAsync(Store, "binance", role: AccountRole.Main, configure: f => f.Offer("USDT", "tron", "TRX"));
        controller = Settings(host);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), await controller.Settings());
        Assert.True(page.Has("#MainAccountId"));
        Assert.True(page.Has("#ForwardMinAmount"));
        Assert.True(page.Has("#ForwardMaxFeePercent"));
        Assert.True(page.Has("#ForwardApproval"));
        Assert.True(page.Has("#ConfirmAddresses"));
        Assert.Null(page.Attribute("#ConfirmAddresses", "checked"));
        Assert.True(page.Has("#ForwardUnconverted"));
        Assert.Empty(page.DeadEnds);
    }
}
