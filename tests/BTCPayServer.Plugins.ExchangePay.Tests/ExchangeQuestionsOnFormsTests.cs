using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the form of an account asks or says for one exchange only: the country of the account's holder,
/// and that a sale may wait for a second factor. Which exchange that is stands on the exchange's
/// descriptor. The pages read it there, for every exchange the same way.
/// </summary>
public sealed class ExchangeQuestionsOnFormsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-questions";
    private const string Secret = "S3CRET-api-secret-value";
    private const string Passphrase = "P4SS-phrase-value";

    public static TheoryData<string> Exchanges => [.. ExchangeRegistry.All.Select(descriptor => descriptor.Id)];

    private static UIExchangePayAccountsController Controller(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    private static string NewKey(TestHost host)
    {
        var key = "KEY-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(key, new FakeExchange { Uid = "uid-" + Guid.NewGuid().ToString("N")[..8] }.Offer("USDT", "tron", "TRX"));
        return key;
    }

    private static void Sells(FakeExchange fake)
    {
        fake.Offer("USDT", "tron", "TRX");
        fake.SupportsTrading = true;
        fake.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = false, IpRestricted = true };
    }

    [Fact]
    public void The_exchanges_the_forms_are_tried_with_are_all_the_plugin_knows()
    {
        Assert.Equal(ExchangeRegistry.All.Count, Exchanges.Count);
        Assert.Contains(ExchangeRegistry.All, descriptor => descriptor.WantsCountry);
        Assert.Contains(ExchangeRegistry.All, descriptor => !descriptor.WantsCountry);
        Assert.Contains(ExchangeRegistry.All, descriptor => descriptor.SecondFactorMayBeAsked);
        Assert.Contains(ExchangeRegistry.All, descriptor => !descriptor.SecondFactorMayBeAsked);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task The_form_of_a_new_account_asks_for_the_country_exactly_where_the_exchange_wants_it(string exchange)
    {
        var wanted = ExchangeRegistry.Find(exchange)!.WantsCountry;
        await using var host = await TestHost.CreateAsync(database);
        var controller = Controller(host);

        var opened = controller.NewAccount(exchange);
        Assert.Equal(wanted, Pages.Model<AccountFormViewModel>(opened).WantsCountry);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.NewAccount), opened);
        Assert.Equal(wanted, page.Has("input#Country[name='Country']"));
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_country_that_is_sent_is_kept_and_passed_on_exactly_where_the_exchange_wants_it(string exchange)
    {
        var descriptor = ExchangeRegistry.Find(exchange)!;
        var wanted = descriptor.WantsCountry;
        await using var host = await TestHost.CreateAsync(database);

        // The test of a key that is not saved yet.
        await Controller(host).TestKey(new AccountFormInput
        {
            Exchange = exchange, ApiKey = NewKey(host), ApiSecret = Secret, Passphrase = Passphrase, Country = "de"
        });
        Assert.NotEmpty(host.Exchanges.Created);
        Assert.All(host.Exchanges.Created, options => Assert.Equal(wanted ? "DE" : null, options.Country));

        // The new account.
        host.Exchanges.Created.Clear();
        Pages.Redirect(await Controller(host).NewAccount(new AccountFormInput
        {
            Exchange = exchange, Label = "Till 1", Enabled = true, ApiKey = NewKey(host), ApiSecret = Secret, Passphrase = Passphrase,
            Country = "de"
        }), descriptor.Webhook is null ? "Accounts" : "EditAccount");
        var added = Assert.Single(await host.Accounts.ListAsync(Store));
        Assert.Equal(wanted ? "DE" : null, added.Country);
        Assert.NotEmpty(host.Exchanges.Created);
        Assert.All(host.Exchanges.Created, options => Assert.Equal(wanted ? "DE" : null, options.Country));

        // Its form, opened again.
        var controller = Controller(host);
        var opened = await controller.EditAccount(added.Id);
        var form = Pages.Model<AccountFormViewModel>(opened);
        Assert.Equal(wanted, form.WantsCountry);
        Assert.Equal(wanted ? "DE" : null, form.Country);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), opened);
        Assert.Equal(wanted, page.Has("input#Country[name='Country'][value='DE']"));
        Assert.Equal(wanted, page.Has("#Country"));

        // And a change of it.
        Pages.Redirect(await Controller(host).EditAccount(added.Id, new AccountFormInput { Label = added.Label, Enabled = true, Country = "fr" }),
            "EditAccount");
        Assert.Equal(wanted ? "FR" : null, (await host.Accounts.GetAsync(Store, added.Id))!.Country);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task An_account_that_can_sell_is_told_of_a_second_factor_exactly_where_the_exchange_may_ask_for_one(string exchange)
    {
        var descriptor = ExchangeRegistry.Find(exchange)!;
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange, configure: Sells);
        var controller = Controller(host);

        var opened = await controller.EditAccount(account.Id);
        var selling = Pages.Model<AccountFormViewModel>(opened).Selling;
        Assert.NotNull(selling);
        Assert.True(selling.CanSell);
        Assert.Equal(descriptor.SecondFactorMayBeAsked, selling.SecondFactorMayBeAsked);

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), opened);
        Assert.True(page.Has("#MayTrade"));
        Assert.Equal(descriptor.SecondFactorMayBeAsked, page.Has("#SecondFactorNote"));
        if (!descriptor.SecondFactorMayBeAsked)
            return;

        // The note speaks of the exchange of this account, and of no other.
        var note = page.TextOf("#SecondFactorNote");
        Assert.Contains(descriptor.DisplayName, note);
        Assert.All(ExchangeRegistry.All.Where(other => other.Id != exchange), other => Assert.DoesNotContain(other.DisplayName, note));
    }

    [Fact]
    public async Task The_note_on_the_second_factor_takes_the_name_of_whichever_exchange_it_is_shown_for()
    {
        // The page is given a form that says the note is due for an exchange that does not ask today.
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: Sells);
        var controller = Controller(host);
        var opened = await controller.EditAccount(account.Id);
        var form = Pages.Model<AccountFormViewModel>(opened);
        Assert.False(form.Selling!.SecondFactorMayBeAsked);
        Assert.False((await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount), opened)).Has("#SecondFactorNote"));

        form.Selling = Told(form.Selling);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.EditAccount),
            "/Views/ExchangePay/EditAccount.cshtml", form);

        var note = page.TextOf("#SecondFactorNote");
        Assert.Contains(ExchangeRegistry.Find("okx")!.DisplayName, note);
        Assert.All(ExchangeRegistry.All.Where(other => other.Id != "okx"), other => Assert.DoesNotContain(other.DisplayName, note));
    }

    /// <summary>The same section of the form, with the note on the second factor due.</summary>
    private static SellingViewModel Told(SellingViewModel selling) => new()
    {
        CanSell = selling.CanSell,
        WhyNot = selling.WhyNot,
        MayTrade = selling.MayTrade,
        SettlementTarget = selling.SettlementTarget,
        StoreTarget = selling.StoreTarget,
        TargetFromExchange = selling.TargetFromExchange,
        Targets = selling.Targets,
        SecondFactorMayBeAsked = true,
        Hints = selling.Hints,
        KeyErrors = selling.KeyErrors
    };
}
