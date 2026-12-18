using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The "may sell" and "sell for" fields of an account.</summary>
public sealed class AccountSellingPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-selling";

    private static UIExchangePayAccountsController Controller(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    private static void Sells(FakeExchange fake, bool keyMayTrade = true)
    {
        fake.Offer("USDT", "tron", "TRX");
        fake.SupportsTrading = true;
        fake.Permissions = new() { CanRead = true, CanTrade = keyMayTrade, CanWithdraw = false, IpRestricted = true };
    }

    private static AccountFormInput Input(TestAccount account, bool shown = true, bool mayTrade = true, string? target = null) => new()
    {
        Label = account.View.Label, Enabled = true, SellingShown = shown, MayTrade = mayTrade, SettlementTarget = target
    };

    [Fact]
    public async Task An_account_whose_key_may_trade_can_be_allowed_to_sell_and_given_its_own_target()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Sells(f));

        var form = Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(account.Id));
        Assert.NotNull(form.Selling);
        Assert.True(form.Selling!.CanSell);
        Assert.Null(form.Selling.WhyNot);
        Assert.Equal(global::ExchangePay.Core.Exchanges.ExchangeRegistry.Get(ExchangeKind.Okx).SellingKeyHints, form.Selling.Hints);
        Assert.NotEmpty(form.Selling.Hints);
        Assert.False(form.Selling.MayTrade);
        Assert.Contains("USDT", form.Selling.Targets);

        Pages.Redirect(await Controller(host).EditAccount(account.Id, Input(account, target: "usdt")), "EditAccount");
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.True(saved.MayTrade);
        Assert.Equal("USDT", saved.SettlementTarget);

        // A form that left the selling fields out changes nothing about selling.
        Pages.Redirect(await Controller(host).EditAccount(account.Id, Input(account, shown: false, mayTrade: false)), "EditAccount");
        saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.True(saved.MayTrade);
        Assert.Equal("USDT", saved.SettlementTarget);

        // Switching it off needs no key test, and an empty target means the store's choice.
        Pages.Redirect(await Controller(host).EditAccount(account.Id, Input(account, mayTrade: false, target: "")), "EditAccount");
        saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayTrade);
        Assert.Null(saved.SettlementTarget);
    }

    [Fact]
    public async Task A_key_that_may_not_trade_is_refused_and_nothing_is_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Sells(f, keyMayTrade: false));
        var controller = Controller(host);

        var result = await controller.EditAccount(account.Id, Input(account, target: "USDT"));

        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(result));
        Assert.False(controller.ModelState.IsValid);
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayTrade);
        Assert.Null(saved.SettlementTarget);
        Assert.True(Pages.Model<AccountFormViewModel>(result).Selling!.MayTrade);
    }

    [Fact]
    public async Task An_exchange_that_does_not_sell_through_its_api_says_why_and_refuses_selling()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Sells(f);
            f.SupportsTrading = false;
        });

        var form = Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(account.Id));
        Assert.False(form.Selling!.CanSell);
        Assert.Equal(AccountService.NoTradingText("OKX"), form.Selling.WhyNot);
        Assert.Empty(form.Selling.Hints);

        var controller = Controller(host);
        await controller.EditAccount(account.Id, Input(account));
        Assert.False(controller.ModelState.IsValid);
        Assert.False((await host.Accounts.GetAsync(Store, account.Id))!.MayTrade);
    }

    [Fact]
    public async Task A_main_account_never_sells()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Sells(f), role: AccountRole.Main);

        var form = Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(account.Id));
        Assert.False(form.Selling!.CanSell);
        Assert.Equal(AccountService.MainDoesNotSellText, form.Selling.WhyNot);

        var controller = Controller(host);
        await controller.EditAccount(account.Id, Input(account));
        Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == AccountService.MainDoesNotSellText);
        Assert.False((await host.Accounts.GetAsync(Store, account.Id))!.MayTrade);
    }

    [Fact]
    public async Task A_target_this_server_does_not_know_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: f => Sells(f));
        var controller = Controller(host);

        await controller.EditAccount(account.Id, Input(account, target: "NOPE"));

        Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == AccountService.UnknownTargetText("NOPE"));
        var saved = (await host.Accounts.GetAsync(Store, account.Id))!;
        Assert.False(saved.MayTrade);
        Assert.Null(saved.SettlementTarget);
    }

    [Fact]
    public async Task Coinbase_says_that_it_may_ask_for_a_second_factor()
    {
        await using var host = await TestHost.CreateAsync(database);
        var coinbase = await host.AddAccountAsync(Store, "coinbase", configure: f => Sells(f));
        var okx = await host.AddAccountAsync(Store, "okx", configure: f => Sells(f));

        Assert.True(Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(coinbase.Id)).Selling!.SecondFactorMayBeAsked);
        Assert.False(Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(okx.Id)).Selling!.SecondFactorMayBeAsked);
    }
}
