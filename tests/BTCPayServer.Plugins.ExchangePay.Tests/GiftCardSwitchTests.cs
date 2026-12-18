using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The switch that lets an account take gift cards. It is off until a person switches it on, and it is on
/// only for an account payers pay to, at an exchange whose API redeems gift cards.
/// </summary>
public sealed class GiftCardSwitchTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-switch";

    private static async Task<bool> StoredAsync(TestHost host, TestAccount account) => (await host.AccountRowAsync(account.Id)).TakeGiftCards;

    [Theory]
    [InlineData(Listed)]
    [InlineData(ReadFirst)]
    public async Task An_account_takes_gift_cards_only_after_a_person_switched_them_on(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange);
        Assert.False(account.View.TakeGiftCards);
        Assert.False(await StoredAsync(host, account));
        host.OpenInvoice(Store, "inv-1");
        account.Exchange.GiftCards.Add("CODE-0001-ABCD", "USDT", 25m, number: "6000100020003000");
        var entry = Entry("inv-1", exchange, "CODE-0001-ABCD", "6000100020003000", confirmAsset: "USDT", confirmAmount: 25m);
        Assert.Equal(GiftCardPayments.NotOfferedText, (await Cards(host).EnterAsync(entry)).Text.Template);

        var on = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { TakeGiftCards = true });

        Assert.True(on.Ok, string.Join(" ", on.Errors));
        Assert.True(on.Account!.TakeGiftCards);
        Assert.True(await StoredAsync(host, account));
        Assert.True((await host.Accounts.GetAsync(Store, account.Id))!.TakeGiftCards);
        // Switching it on asks the exchange nothing about gift cards: no call of its API tells whether a key may redeem.
        Assert.Empty(account.Exchange.GiftCards.Requests);
        Assert.Empty(account.Exchange.GiftCards.NumbersRead);
        Assert.Empty(account.Exchange.GiftCards.Lookups);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(entry)).Outcome);

        // An update that does not name the switch leaves it as it is, and a person can switch it off again.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "Renamed" })).Account!.TakeGiftCards);
        var off = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { TakeGiftCards = false });
        Assert.True(off.Ok, string.Join(" ", off.Errors));
        Assert.False(off.Account!.TakeGiftCards);
        Assert.False(await StoredAsync(host, account));
        host.OpenInvoice(Store, "inv-2");
        Assert.Equal(GiftCardPayments.NotOfferedText, (await Cards(host).EnterAsync(Entry("inv-2", exchange, "CODE-0002-ABCD"))).Text.Template);
    }

    [Fact]
    public async Task A_main_account_takes_no_gift_cards()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, Listed, role: AccountRole.Main);

        var refused = await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { TakeGiftCards = true });

        Assert.Equal([AccountService.MainTakesNoGiftCardsText], refused.Errors);
        Assert.False(await StoredAsync(host, main));

        // Nor does an account that becomes a main account with the same save.
        var receiving = await host.AddAccountAsync("store-switch-2", ReadFirst);
        refused = await host.Accounts.UpdateAsync("store-switch-2", receiving.Id, new AccountUpdate { Role = AccountRole.Main, TakeGiftCards = true });

        Assert.Equal([AccountService.MainTakesNoGiftCardsText], refused.Errors);
        var row = await host.AccountRowAsync(receiving.Id);
        Assert.Equal((AccountRole.Receive, false), (row.Role, row.TakeGiftCards));
    }

    [Fact]
    public async Task An_exchange_whose_API_redeems_no_gift_cards_has_no_switch_to_turn_on()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");
        var descriptor = ExchangeRegistry.Find("okx")!;
        Assert.Null(descriptor.GiftCards);

        var refused = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { TakeGiftCards = true });

        Assert.Equal([$"{descriptor.DisplayName} redeems no gift cards through its API."], refused.Errors);
        Assert.False(await StoredAsync(host, account));
        // Saying that it stays off is no error.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { TakeGiftCards = false })).Ok);
    }

    [Fact]
    public async Task Becoming_a_main_account_switches_gift_cards_off_for_good()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Assert.True(await StoredAsync(host, account));

        var becomes = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.True(becomes.Ok, string.Join(" ", becomes.Errors));
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal((AccountRole.Main, false), (row.Role, row.TakeGiftCards));
        // The switch does not come back by itself when the account receives payments again.
        var back = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Receive });
        Assert.True(back.Ok, string.Join(" ", back.Errors));
        row = await host.AccountRowAsync(account.Id);
        Assert.Equal((AccountRole.Receive, false), (row.Role, row.TakeGiftCards));
    }

    // ---- The switch on the account's form ----

    private const string EditAccount = nameof(UIExchangePayAccountsController.EditAccount);

    private static UIExchangePayAccountsController AccountPage(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    /// <summary>What a browser posts from the account's form, with the part about gift cards on it or not.</summary>
    private static AccountFormInput Posted(TestAccount account, bool takeGiftCards, bool shown = true) => new()
    {
        Label = account.View.Label, Enabled = true, GiftCardsShown = shown, TakeGiftCards = takeGiftCards
    };

    private static IEnumerable<string> FormErrors(Microsoft.AspNetCore.Mvc.Controller controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);

    private static async Task<(AccountFormViewModel Model, RenderedView Page)> FormAsync(TestHost host, TestAccount account)
    {
        var controller = AccountPage(host);
        var form = await controller.EditAccount(account.Id);
        return (Pages.Model<AccountFormViewModel>(form), await ViewRenderer.Default.RenderAsync(controller, EditAccount, form));
    }

    [Theory]
    [InlineData(Listed)]
    [InlineData(ReadFirst)]
    public async Task The_switch_on_the_account_s_form_is_what_lets_payers_pay_with_a_gift_card(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange);
        var support = ExchangeRegistry.Find(exchange)!.GiftCards!;

        var (model, page) = await FormAsync(host, account);

        Assert.NotNull(model.GiftCards);
        Assert.True(model.GiftCards!.CanTake);
        Assert.Null(model.GiftCards.WhyNot);
        Assert.False(model.GiftCards.TakeGiftCards);
        Assert.True(page.Has("#GiftCards input[name='GiftCardsShown'][value='true']"));
        Assert.True(page.Has("#GiftCards #TakeGiftCards[name='TakeGiftCards'][type='checkbox'][value='true']"));
        Assert.False(page.Has("#GiftCards #TakeGiftCards[checked]"));
        Assert.False(page.Has("#GiftCardsWhyNot"));
        // The page names the card and its code as the exchange does, and says what the exchange's own terms ask.
        Assert.Equal($"Payers may pay invoices with a {support.ProductName}", page.TextOf("#GiftCardsSwitchLabel"));
        Assert.Contains($"a payer types the card's {support.CodeLabel}.", page.TextOf("#GiftCards"));
        Assert.Contains("A card that holds more is credited whole, and the plugin gives nothing back.", page.TextOf("#GiftCards"));
        Assert.Contains("Switching this on asks the exchange nothing", page.TextOf("#GiftCards"));
        Assert.Contains("New: tested against simulated exchanges only.", page.TextOf("#GiftCardsExperimental"));
        Assert.NotEmpty(support.MerchantNotes);
        Assert.Equal(support.MerchantNotes, page.TextsOf("#GiftCardsNotes li"));
        Assert.NotEmpty(support.KeyHints);
        Assert.Equal(support.KeyHints, page.TextsOf("#GiftCardsKeyHints li"));
        // It leads to the page where the entered cards are listed.
        Assert.Equal(("Gift cards", $"/plugins/{Store}/exchangepay/gift-cards"),
            (page.TextOf("#GiftCardsPageHint a"), page.Attribute("#GiftCardsPageHint a", "href")));
        Assert.Empty(page.DeadEnds);

        Pages.Redirect(await AccountPage(host).EditAccount(account.Id, Posted(account, takeGiftCards: true)), EditAccount);

        Assert.True(await StoredAsync(host, account));
        Assert.Empty(account.Exchange.GiftCards.Requests);
        Assert.Empty(account.Exchange.GiftCards.NumbersRead);
        Assert.Empty(account.Exchange.GiftCards.Lookups);
        (model, page) = await FormAsync(host, account);
        Assert.True(model.GiftCards!.TakeGiftCards);
        Assert.True(page.Has("#GiftCards #TakeGiftCards[checked]"));
        host.OpenInvoice(Store, "inv-form");
        account.Exchange.GiftCards.Add("CODE-0009-FORM", "USDT", 25m, number: "6000100020003009");
        var entry = Entry("inv-form", exchange, "CODE-0009-FORM", "6000100020003009", confirmAsset: "USDT", confirmAmount: 25m);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(entry)).Outcome);

        // A form that left the part out changes nothing about it.
        Pages.Redirect(await AccountPage(host).EditAccount(account.Id, Posted(account, takeGiftCards: false, shown: false)), EditAccount);
        Assert.True(await StoredAsync(host, account));
        // The form with the box unticked switches it off.
        Pages.Redirect(await AccountPage(host).EditAccount(account.Id, Posted(account, takeGiftCards: false)), EditAccount);
        Assert.False(await StoredAsync(host, account));
        Assert.False((await FormAsync(host, account)).Page.Has("#GiftCards #TakeGiftCards[checked]"));
    }

    [Fact]
    public async Task The_form_of_an_exchange_that_redeems_no_gift_cards_has_no_part_about_them_and_a_request_for_them_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx");

        var (model, page) = await FormAsync(host, account);

        Assert.Null(model.GiftCards);
        Assert.False(page.Has("#GiftCards"));
        Assert.False(page.Has("input[name='GiftCardsShown']"));
        Assert.False(page.Has("#TakeGiftCards"));
        // A request that asks for it all the same is refused, and the form that comes back still has no such part.
        var controller = AccountPage(host);
        var refused = await controller.EditAccount(account.Id, Posted(account, takeGiftCards: true));
        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(refused));
        Assert.Contains("OKX redeems no gift cards through its API.", FormErrors(controller));
        Assert.Null(Pages.Model<AccountFormViewModel>(refused).GiftCards);
        Assert.False(await StoredAsync(host, account));
    }

    [Fact]
    public async Task The_form_of_a_main_account_shows_no_switch_for_gift_cards_and_says_why()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, Listed, role: AccountRole.Main);

        var (model, page) = await FormAsync(host, main);

        Assert.False(model.GiftCards!.CanTake);
        Assert.Equal(AccountService.MainTakesNoGiftCardsText, model.GiftCards.WhyNot);
        Assert.Equal(AccountService.MainTakesNoGiftCardsText, page.TextOf("#GiftCardsWhyNot"));
        Assert.False(page.Has("#TakeGiftCards"));
        Assert.False(page.Has("input[name='GiftCardsShown']"));
        Assert.False(page.Has("#GiftCardsNotes"));
        Assert.False(page.Has("#GiftCardsKeyHints"));
        Assert.False(page.Has("#GiftCardsExperimental"));
        Assert.False(page.Has("#GiftCardsPageHint"));
        var controller = AccountPage(host);
        await controller.EditAccount(main.Id, Posted(main, takeGiftCards: true));
        Assert.Contains(AccountService.MainTakesNoGiftCardsText, FormErrors(controller));
        Assert.False(await StoredAsync(host, main));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_form_that_makes_the_account_a_main_account_is_saved_with_gift_cards_off_whatever_its_box_says(bool wasOn)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = wasOn ? await AccountAsync(host, Store, Listed) : await host.AddAccountAsync(Store, Listed);
        Assert.Equal(wasOn, await StoredAsync(host, account));
        // The box is on the form the person saw before choosing the role: it is not a request the role refuses.
        var becomes = Posted(account, takeGiftCards: true);
        becomes.Role = AccountRole.Main;

        Pages.Redirect(await AccountPage(host).EditAccount(account.Id, becomes), EditAccount);

        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal((AccountRole.Main, false), (row.Role, row.TakeGiftCards));
    }

    [Fact]
    public async Task What_was_ticked_stays_on_the_form_when_the_save_is_refused_for_another_reason()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, ReadFirst);
        var typed = Posted(account, takeGiftCards: true);
        // Paying payouts needs "may withdraw", which this form does not give.
        typed.PayingShown = true;
        typed.PayPayouts = true;
        var controller = AccountPage(host);

        var refused = await controller.EditAccount(account.Id, typed);

        Assert.Equal("/Views/ExchangePay/EditAccount.cshtml", Pages.ViewName(refused));
        Assert.Contains(AccountService.PayingNeedsWithdrawingText, FormErrors(controller));
        Assert.False(await StoredAsync(host, account));
        Assert.True(Pages.Model<AccountFormViewModel>(refused).GiftCards!.TakeGiftCards);
        var page = await ViewRenderer.Default.RenderAsync(controller, EditAccount, refused);
        Assert.True(page.Has("#GiftCards #TakeGiftCards[checked]"));
        // A refused form that did not show the part shows what is saved.
        typed.GiftCardsShown = false;
        controller = AccountPage(host);
        Assert.False(Pages.Model<AccountFormViewModel>(await controller.EditAccount(account.Id, typed)).GiftCards!.TakeGiftCards);
    }

    [Fact]
    public async Task The_form_of_a_new_account_says_nothing_about_gift_cards()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = AccountPage(host);

        var form = controller.NewAccount(ReadFirst);

        Assert.Null(Pages.Model<AccountFormViewModel>(form).GiftCards);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), form);
        Assert.False(page.Has("#GiftCards"));
        Assert.False(page.Has("input[name='GiftCardsShown']"));
    }
}
