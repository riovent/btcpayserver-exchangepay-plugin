using System.Security.Claims;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of the guide's part "Settings", of the page "Gift cards" and of the removal. Each scene is
/// a test: it fills the example store, opens a page of the plugin the way a merchant would, checks that the
/// page shows what the guide says about the picture, and hands the page to <see cref="GuidePictures"/>.
/// </summary>
public sealed class SettingsScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    // ---- The page "ExchangePay settings" ---------------------------------------------------------------

    // The parts of the Settings page a picture leaves out. A picture of one section drops the others, and
    // the page keeps its own columns, so the section is as wide as the page draws it.
    private const string Head = ".sticky-header | #SectionNav";
    private const string OwnValues = "h3:has(+ #OwnSettingsSection) | #OwnSettingsSection";
    private const string SettlementForm = "#SettlementForm";
    private const string Removal = "#RemovalSection";

    /// <summary>
    /// A section of the upper form with its heading, named by a field it holds. The parts of a picture are
    /// dropped one after the other, and the heading is found by the section under it, so it goes first.
    /// </summary>
    private static string Section(string field) => $"h3:has(+ .settings-section #{field}) | .settings-section:has(#{field})";

    private static readonly string TellingApart = Section("ModeReservedAddress");
    private static readonly string WhatAnInvoiceHolds = Section("LockScopeAsset");
    private static readonly string WhichAccount = Section("SlotOrderPriority");
    private static readonly string TimesAndLimits = Section("ReleaseGraceMinutes");

    private static string Parts(params string[] parts) => string.Join(" | ", parts);

    private static UIExchangePaySettingsController SettingsController(TestHost host) =>
        Pages.Arm(new UIExchangePaySettingsController(host.Settings, host.Accounts, host.Reservations, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), GuideStore.StoreId);

    private static Task<RenderedView> RenderAsync(UIExchangePaySettingsController controller, IActionResult result) =>
        ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettingsController.Settings), result);

    /// <summary>The Settings page of the example store, which never saved a setting: it shows what a new store has.</summary>
    private static async Task<(StoreSettingsViewModel Model, RenderedView Page)> NewStoresSettingsAsync(GuideStore store)
    {
        var controller = SettingsController(store.Host);
        var result = await controller.Settings();
        return (Pages.Model<StoreSettingsViewModel>(result), await RenderAsync(controller, result));
    }

    [Fact]
    public async Task Settings_store()
    {
        await using var store = await GuideStore.CreateAsync(database);

        var (model, page) = await NewStoresSettingsAsync(store);

        Assert.Equal("ExchangePay settings", page.TextOf("h2"));
        Assert.Equal("Save", page.TextOf("#page-primary"));
        Assert.Equal(["Telling payments apart", "What one invoice holds", "Which account a new invoice gets"], page.TextsOf("#SettingsForm h3").Take(3));
        // Each of the three has two choices, and a new store has the first one.
        Assert.Equal(("ReservedAddress", "Asset", "Priority"), (model.Input.Mode, model.Input.LockScope, model.Input.SlotOrder));
        Assert.Equal(["ModeReservedAddress", "LockScopeAsset", "SlotOrderPriority"],
            page.Parts("#SettingsForm input[type=radio][checked]").Select(choice => choice.Attribute("id")));
        Assert.Equal(6, page.Count("#SettingsForm input[type=radio]"));

        GuidePictures.Save("settings-store", page, drop: Parts(TimesAndLimits, OwnValues, SettlementForm, Removal), width: 1200);
    }

    [Fact]
    public async Task Settings_telling_apart()
    {
        await using var store = await GuideStore.CreateAsync(database);

        var (model, page) = await NewStoresSettingsAsync(store);

        Assert.Equal("Telling payments apart", page.TextsOf("#SettingsForm h3")[0]);
        Assert.Equal("ReservedAddress", model.Input.Mode);
        Assert.NotNull(page.Attribute("#ModeReservedAddress", "checked"));
        Assert.Null(page.Attribute("#ModeExactAmount", "checked"));
        Assert.StartsWith("One invoice per account (recommended) An invoice holds an account", page.TextOf("label[for=ModeReservedAddress]"));
        Assert.StartsWith("Many invoices per account, told apart by the amount Invoices that wait on the same account", page.TextOf("label[for=ModeExactAmount]"));

        GuidePictures.Save("settings-telling-apart", page,
            drop: Parts(WhatAnInvoiceHolds, WhichAccount, TimesAndLimits, OwnValues, SettlementForm, Removal), width: 1200);
    }

    [Fact]
    public async Task Settings_times_and_limits()
    {
        await using var store = await GuideStore.CreateAsync(database);

        var (_, page) = await NewStoresSettingsAsync(store);

        var section = page.Part(".settings-section:has(#ReleaseGraceMinutes)");
        // The nine fields in the order of the page, with the values a new store has.
        Assert.Equal(
            [
                ("ReleaseGraceMinutes", "10"), ("PaidCooldownMinutes", "2"), ("MaxReservationsPerInvoice", "3"), ("MaxAmountSlots", "50"),
                ("PollSeconds", "15"), ("PushedPollSeconds", "60"), ("LatePollSeconds", "180"), ("CatalogueMaxAgeMinutes", "30"),
                ("AddressMaxAgeMinutes", "360")
            ],
            section.Parts("input").Select(field => (field.Attribute("id")!, field.Attribute("value")!)));
        Assert.Equal(9, section.Count(".form-text"));
        Assert.Equal(["minutes", "minutes", "seconds", "seconds", "seconds", "minutes", "minutes"], section.TextsOf(".input-group-text"));

        GuidePictures.Save("settings-times-and-limits", page,
            drop: Parts(Head, TellingApart, WhatAnInvoiceHolds, WhichAccount, OwnValues, SettlementForm, Removal), width: 1300);
    }

    [Fact]
    public async Task Settings_settlement()
    {
        await using var store = await GuideStore.CreateAsync(database);

        var (model, page) = await NewStoresSettingsAsync(store);

        var input = model.Settlement.Input;
        Assert.Equal((false, false, "USDT", "OnCredit", false), (input.Enabled, input.Convert, input.TargetAsset, input.Trigger, input.Forward));
        Assert.Equal(("0", "1000", "10000", "2"), (input.MinSaleValue, input.MaxSaleValue, input.MaxSaleValuePerDay, input.MaxPriceGapPercent));
        Assert.True(string.IsNullOrEmpty(input.MainAccountId));
        var section = page.Part("#SettlementForm");
        Assert.StartsWith("New: tested against simulated exchanges only.", section.TextOf("#SettlementExperimental"));
        Assert.Equal("USDT", section.TextOf("#TargetAsset option[selected]"));
        // The example store has a main account, and a new store has chosen none.
        Assert.Equal("Choose the main account", section.TextOf("#MainAccountId option[selected]"));
        Assert.Equal("The ledger starts when you switch settlement on.", section.TextOf("#LedgerStarted"));
        Assert.Equal("Save settlement settings", section.TextOf("#SaveSettlement"));
        Assert.False(section.Has("#StartQuestion"));

        GuidePictures.Save("settings-settlement", page, drop: Parts("#SettingsForm", Removal), width: 1300);
    }

    [Fact]
    public async Task Settlement_start_question()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        // The merchant ticks "Settle automatically" on the form a new store shows, and saves the section.
        var typed = SettlementSettingsInput.From(new SettlementSettings());
        typed.Enabled = true;

        var controller = SettingsController(host);
        var result = await controller.Settlement(typed);

        var model = Pages.Model<StoreSettingsViewModel>(result);
        Assert.True(model.Settlement.AskToStart);
        // Nothing is switched on before the answer.
        Assert.False((await host.Settings.GetAsync(GuideStore.StoreId)).Settlement.Enabled);
        var page = await RenderAsync(controller, result);
        var question = page.Part("#StartQuestion");
        Assert.Equal("Start settling from now? Payments credited before now stay as they are.", question.TextOf("p"));
        Assert.Equal("Start settling from now", question.TextOf("#StartSettling"));
        Assert.Equal("Not now", question.TextOf("a"));
        Assert.NotNull(page.Attribute("#SettlementEnabled", "checked"));

        GuidePictures.Save("settlement-start-question", page,
            drop: Parts("#SettingsForm", Removal, "#SettlementForm .form-group:has(#SettlementEnabled) ~ *"), width: 1100);
    }

    // ---- Settings per exchange and account -------------------------------------------------------------

    private static UIExchangePayOwnSettingsController OwnSettingsController(TestHost host) =>
        Pages.Arm(new UIExchangePayOwnSettingsController(host.Settings, host.Accounts, host.Get<SettlementLedger>(), host.Assets, new PlainLocalizer()), GuideStore.StoreId);

    /// <summary>
    /// The values of their own that the pictures of the list and of an account's page share: the store's
    /// Binance accounts hold an asset on one network only and are read every 30 seconds while an invoice
    /// waits, and the account "Shop till" is kept for 20 minutes after an invoice expired.
    /// </summary>
    private static async Task GiveOwnValuesAsync(GuideStore store)
    {
        Assert.Empty(await store.Host.Settings.ChangeOverridesAsync(GuideStore.StoreId, own =>
        {
            own.Set(SettingLayer.Exchange, "binance", SettingCatalog.LockScope, "Network");
            own.Set(SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "30");
            own.Set(SettingLayer.Account, store.ShopTill.Id, SettingCatalog.ReleaseGraceMinutes, "20");
        }));
    }

    [Fact]
    public async Task Own_settings_list()
    {
        await using var store = await GuideStore.CreateAsync(database);
        await GiveOwnValuesAsync(store);

        var controller = OwnSettingsController(store.Host);
        var result = await controller.OwnSettings();

        var model = Pages.Model<OwnSettingsViewModel>(result);
        // A row for each of the eleven exchanges and for each of the five accounts, all on one page.
        Assert.Equal((16, 16, 5), (model.Rows.Count, model.All, model.Accounts));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOwnSettingsController.OwnSettings), result);
        Assert.Equal("Settings per exchange and account", page.TextOf("h2"));
        Assert.Equal(["Search", "Show", "Values of its own"], page.TextsOf("#OwnSettingsFilter label"));
        Assert.Equal(["What one invoice holds: The asset on one network", "Time between two reads of an account while an invoice waits: 30 seconds"],
            page.TextsOf($"#OwnSettingsRows tr[data-kind='{OwnSettingKinds.Exchanges}'][data-id=binance] [data-values] li"));
        Assert.Equal(["Keep the account after an invoice expired: 20 minutes"],
            page.TextsOf($"#OwnSettingsRows tr[data-id='{store.ShopTill.Id}'] [data-values] li"));
        Assert.Equal(14, page.Count("#OwnSettingsRows [data-no-values]"));
        Assert.All(page.Parts("#OwnSettingsRows tr"), row => Assert.Equal("Change", row.TextOf("td:last-child a")));

        GuidePictures.Save("own-settings-list", page, width: 1100);
    }

    [Fact]
    public async Task Own_settings_edit()
    {
        await using var store = await GuideStore.CreateAsync(database);
        await GiveOwnValuesAsync(store);

        var controller = OwnSettingsController(store.Host);
        var result = await controller.AccountSettings(store.ShopTill.Id);

        var model = Pages.Model<OwnSettingsEditViewModel>(result);
        Assert.Equal(["Taking payments", "Reading the account"], model.Groups.Take(2).Select(group => group.Title));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOwnSettingsController.AccountSettings), result);
        Assert.Equal("Settings of the account \"Shop till\"", page.TextOf("h2"));
        Assert.StartsWith("Binance has 2 value(s) of its own in this store.", page.TextOf("#ExchangeOwnNote"));
        var fields = page.Parts("#Group_Receiving [data-setting], #Group_Reading [data-setting]");
        Assert.Equal(9, fields.Count);
        // One number field holds a value of the account's own. The others are empty and show the value above.
        var own = page.Part($"[data-setting='{SettingCatalog.ReleaseGraceMinutes}']");
        Assert.Equal(("20", "10"), (own.Attribute("input:not([type=hidden])", "value"), own.Attribute("input:not([type=hidden])", "placeholder")));
        Assert.Equal("Without a value of its own: 10 minutes, the store's value.", own.TextOf("[data-above]"));
        Assert.Equal(7, fields.Count(field => field.Has("input:not([type=hidden])[value='']")));
        // Where the exchange has a value of its own, that one holds for the account, and the page says so.
        Assert.Equal("Without a value of its own: 30 seconds, the value of Binance accounts.",
            page.TextOf($"[data-setting='{SettingCatalog.PollSeconds}'] [data-above]"));
        Assert.All(fields, field => Assert.StartsWith("Without a value of its own: ", field.TextOf("[data-above]")));

        // The picture ends after the two groups: the groups for selling and for sending and the sections
        // under the form are left out.
        GuidePictures.Save("own-settings-edit", page, drop: "#Group_Reading ~ * | #OwnSettingsForm ~ .row", width: 1200);
    }

    // ---- Gift cards --------------------------------------------------------------------------------------

    private const string RedeemedInvoice = "Qf3ZtN6yUa1JwE5gVx8RkM";
    private const string TurnedDownInvoice = "Bd9LhS2pCu7YrG4eXn6TqA";
    private const string WaitingInvoice = "7mKp2XvR9cWqT4nLb8HsDy";

    private static UIExchangePayGiftCardsController GiftCardsController(TestHost host) =>
        Pages.Arm(new UIExchangePayGiftCardsController(host.Get<GiftCardPages>(), GiftCardScene.Cards(host), new PlainLocalizer()), GuideStore.StoreId);

    /// <summary>
    /// Three Binance Gift Cards entered at checkouts of the example store, all for the account "Shop till":
    /// one that Binance redeemed, one whose code Binance turned down, and one whose answer was lost, so
    /// that it waits for the merchant. Returns the entry that waits.
    /// </summary>
    private static async Task<GiftCardRedemptionData> EnterGiftCardsAsync(GuideStore store)
    {
        var host = store.Host;
        var till = store.ShopTill;
        var switched = await host.Accounts.UpdateAsync(GuideStore.StoreId, till.Id, new AccountUpdate { TakeGiftCards = true });
        Assert.True(switched.Ok, string.Join(" ", switched.Errors));
        var cards = GiftCardScene.Cards(host);
        var desk = till.Exchange.GiftCards;

        // A card of 50 USDT: the payer is told what it holds, says yes, and Binance redeems it.
        host.Advance(TimeSpan.FromMinutes(7));
        host.OpenInvoice(GuideStore.StoreId, RedeemedInvoice);
        desk.Add("R4KM9XTD2WPB6HJ3", "USDT", 50m, number: "0041770263915582");
        var told = await cards.EnterAsync(GiftCardScene.Entry(RedeemedInvoice, GiftCardScene.ReadFirst, "R4KM9XTD2WPB6HJ3", "0041770263915582"));
        Assert.Equal(GiftCardOutcome.Confirm, told.Outcome);
        host.Advance(TimeSpan.FromSeconds(20));
        var redeemed = await cards.EnterAsync(GiftCardScene.Entry(RedeemedInvoice, GiftCardScene.ReadFirst, "R4KM9XTD2WPB6HJ3", "0041770263915582",
            confirmAsset: told.Asset, confirmAmount: told.Amount));
        Assert.Equal(GiftCardOutcome.Credited, redeemed.Outcome);

        // A payer who types the right number and a wrong last character of the code: read by its number the
        // card is fine, and Binance turns the code down.
        host.Advance(TimeSpan.FromMinutes(41));
        host.OpenInvoice(GuideStore.StoreId, TurnedDownInvoice);
        desk.Add("L7CE2VNA9YSG5UD8", "USDT", 10m, number: "0041770288106437");
        told = await cards.EnterAsync(GiftCardScene.Entry(TurnedDownInvoice, GiftCardScene.ReadFirst, "L7CE2VNA9YSG5UD3", "0041770288106437"));
        Assert.Equal(GiftCardOutcome.Confirm, told.Outcome);
        host.Advance(TimeSpan.FromSeconds(25));
        var refused = await cards.EnterAsync(GiftCardScene.Entry(TurnedDownInvoice, GiftCardScene.ReadFirst, "L7CE2VNA9YSG5UD3", "0041770288106437",
            confirmAsset: told.Asset, confirmAmount: told.Amount));
        Assert.Equal(GiftCardOutcome.Refused, refused.Outcome);

        // A card of 25 USDT that Binance redeems while the connection breaks, so its answer is lost. A minute
        // later the exchange still cannot be reached and the first lookup fails. The next one reads the card
        // by its number: it can no longer be redeemed, and Binance does not say by whom, so the entry is
        // left to the merchant.
        host.Advance(TimeSpan.FromMinutes(38));
        host.OpenInvoice(GuideStore.StoreId, WaitingInvoice);
        await GiftCardScene.LoseAnswerAsync(host, till, GiftCardScene.ReadFirst, redeemed: true, WaitingInvoice, "W3ZP8FNH5DGA7QK2", "0041770312648095");
        desk.CheckError = new HttpRequestException("The connection was reset.");
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await cards.LookUpAsync());
        desk.CheckError = null;
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await cards.LookUpAsync());
        host.Advance(TimeSpan.FromMinutes(8));

        var rows = await GiftCardScene.RowsAsync(host);
        Assert.Equal([GiftCardRedemptionState.Redeemed, GiftCardRedemptionState.Refused, GiftCardRedemptionState.Undecided], rows.Select(row => row.State));
        return rows[2];
    }

    [Fact]
    public async Task Gift_cards_list()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var waiting = await EnterGiftCardsAsync(store);

        var controller = GiftCardsController(store.Host);
        var result = await controller.GiftCards(null, null, null, 0, 0);

        var model = Pages.Model<GiftCardPageViewModel>(result);
        Assert.Equal(waiting.Id, Assert.Single(model.Waiting).Id);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayGiftCardsController.GiftCards), result);
        Assert.Equal("Gift cards", page.TextOf("h2"));
        Assert.Equal($"A Binance Gift Card ending in 7QK2 was entered for invoice {WaitingInvoice} on Shop till. Whether it was redeemed is for you to say. Look at it",
            page.TextOf("#NeedsYou li"));
        Assert.Equal(["State", "Account", "Invoice id"], page.TextsOf("#GiftCardsFilter label"));
        Assert.Equal(["Invoice", "Account", "Card", "Holds", "State"], page.TextsOf("#GiftCardEntries thead th").Skip(1));
        // The newest entry first.
        Assert.Equal(["Waits for your decision", "Turned down", "Redeemed"], page.TextsOf("#GiftCardEntries tbody .badge"));
        Assert.Equal("Binance Gift Card …7QK2", page.Parts("#GiftCardEntries tbody tr")[0].TextOf("td:nth-child(4)"));

        GuidePictures.Save("gift-cards-list", page, width: 1100);
    }

    [Fact]
    public async Task Gift_card_entry()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var waiting = await EnterGiftCardsAsync(store);

        var controller = GiftCardsController(store.Host);
        var result = await controller.GiftCard(waiting.Id);

        var model = Pages.Model<GiftCardEntryViewModel>(result);
        Assert.True(model.Waits);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayGiftCardsController.GiftCard), result);
        Assert.Equal($"Binance Gift Card for invoice {WaitingInvoice}", page.TextOf("h2"));
        Assert.Equal("Waits for your decision", page.TextOf("#GiftCardState"));
        Assert.Equal(["Invoice", "Entered for", "Code", "Number of the card", "Holds", "Entered", "Code sent", "Times looked up"],
            page.TextsOf("#GiftCardFacts th"));
        Assert.Equal("ends in 7QK2 The code itself is not kept.", page.TextOf("#GiftCardCode"));
        Assert.Equal("25 USDT", page.TextOf("#GiftCardHolds"));
        Assert.Equal("Binance redeemed the code", page.TextOf("#SayRedeemed .card-title"));
        Assert.Equal("The exchange redeemed it", page.TextOf("#SubmitRedeemed"));
        Assert.Equal("Binance did not redeem the code", page.TextOf("#SayNotRedeemed .card-title"));
        Assert.Equal("The exchange did not redeem it", page.TextOf("#SubmitNotRedeemed"));
        Assert.True(page.Has("#SayNotRedeemed .text-danger"));

        // The trail above the title is left out: the picture's layout draws its divider over the first
        // character after it.
        GuidePictures.Save("gift-card-entry", page, drop: "nav[aria-label=breadcrumb]", width: 1100);
    }

    // ---- Removing the plugin -----------------------------------------------------------------------------

    private sealed record RemovalPage(ExchangePayRemovalController Controller, PluginRemoval Removal, FakeBTCPayRemoval BTCPay)
    {
        public async Task<RenderedView> ShowAsync() =>
            await ViewRenderer.Default.RenderAsync(Controller, nameof(ExchangePayRemovalController.Remove), await Controller.Remove());
    }

    /// <summary>
    /// The removal page as someone who runs the server opens it. It belongs to no store. The plugin's own
    /// tables are the database's; what a count of BTCPay Server's tables finds is what the scene says.
    /// </summary>
    private static RemovalPage OpenRemoval(TestDatabase database)
    {
        var btcpay = new FakeBTCPayRemoval();
        var removal = new PluginRemoval(new RemovalState(), [], btcpay, new FakePluginUninstall(), database.Factory, NullLogger<PluginRemoval>.Instance);
        var controller = new ExchangePayRemovalController(removal, new PlainLocalizer());
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Pages.UserId)], "Test"));
        controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData(), ActionDescriptor = new ControllerActionDescriptor() };
        controller.TempData = new TempDataDictionary(http, new MemoryTempData());
        return new RemovalPage(controller, removal, btcpay);
    }

    /// <summary>An invoice of the example store that is paid in full with one deposit on the account it was given.</summary>
    private static async Task PayAsync(GuideStore store, string invoiceId, decimal amount, string depositId, string transaction)
    {
        var host = store.Host;
        host.OpenInvoice(GuideStore.StoreId, invoiceId);
        var held = await host.ReserveAsync(GuideStore.StoreId, invoiceId, amount: amount);
        host.Advance(TimeSpan.FromSeconds(50));
        store.Accounts.Single(account => account.Id == held.AccountId).Exchange.Put(host.Deposit(depositId, amount, txId: transaction));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        Assert.Equal(invoiceId, (await host.DepositAsync(depositId)).InvoiceId);
    }

    [Fact]
    public async Task Remove_page()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        // The server of the picture has a second store that uses the plugin, with two accounts of its own.
        await host.AddAccountAsync("second-store", "binance");
        await host.AddAccountAsync("second-store", "okx");
        await PayAsync(store, "Hw5RbK9tNc3LpX7mQe2YvD", 25m, "4418802617395482624", "9f2c41d7a8e05b63c1f47d29e6a3b80c5d71e94f2a6c08b3d5e7f1a049c2b6d8");
        await PayAsync(store, "Tg8VnE4sJr6McZ2kWy9PfB", 250m, "17462903355", "3b7e09a4c6d1f85e2a90b4c7d3e6f1085a2c9d4b7e60f3a1c8d5b2e79f04a6c3");
        await PayAsync(store, "Kx3DqY7hUm9BsF5vNa2ZwE", 40m, "1893640275518", "c5d80e1f7a3b926d4c0e8f5a1b7d3c69e2f04a8b6d1c7e3f905a2b4d8c6e1f07");
        var page = OpenRemoval(database);
        // BTCPay Server's side of the same server: the three payments above, two invoices that still show a
        // payer an address, and payouts through the plugin.
        page.BTCPay.Traces = new BTCPayTraces(Stores: 2, StoresWithOwnScript: 0, TemplateNamesPlugin: false, Invoices: 9, OpenInvoices: 2,
            Payments: host.Payments.Added.Count, UnsettledPayments: 0, PayoutsWaiting: 2, PayoutsInProgress: 0, PayoutsCompleted: 4);

        var shown = await page.ShowAsync();

        Assert.Equal("Remove ExchangePay from this server", shown.TextOf("h2"));
        Assert.Equal(["What is removed", "What stays", "Still under way"], shown.TextsOf("h3"));
        Assert.Contains("7 exchange accounts with their API keys, 3 deposits", shown.TextOf("#RemovesTables"));
        Assert.Contains("settings of 2 stores", shown.TextOf("#RemovesStores"));
        Assert.StartsWith("3 payments that came in through the plugin", shown.TextOf("#KeepsPayments"));
        Assert.Equal(["WayOpenInvoices", "WayPayoutsWaiting"], shown.Parts("#RemovalInTheWay li").Select(line => line.Attribute("id")));
        Assert.Equal("Remove anyway, and cut off what is still under way", shown.TextOf("#RemovalForm label:has(#Anyway)"));
        Assert.Equal("Type REMOVE EXCHANGEPAY to say that you mean it", shown.TextOf("label[for=Phrase]"));
        Assert.Equal("Remove all ExchangePay data from this server", shown.TextOf("#RemoveEverything"));
        // Looking removes nothing.
        Assert.Equal(RemovalStage.NotStarted, page.Removal.Progress.Stage);

        GuidePictures.Save("remove-page", shown, width: 1200);
    }

    [Fact]
    public async Task Remove_progress()
    {
        // A database of the scene's own: a removal that runs to its end drops the plugin's tables.
        await using var own = new TestDatabase();
        await own.InitializeAsync();
        await using var store = await GuideStore.CreateAsync(own);
        var page = OpenRemoval(own);
        page.BTCPay.Stores = new StoresCleaned(2, Template: false);
        // The removal is held at its third step, so that the page can be looked at half way.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.BTCPay.OnStep = async step =>
        {
            if (step != FakeBTCPayRemoval.PayoutsStep)
                return;
            reached.TrySetResult();
            await release.Task;
        };

        Pages.Redirect(await page.Controller.Remove(new RemovalInput { Phrase = PluginRemoval.ConfirmationPhrase }), nameof(ExchangePayRemovalController.Remove));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = await page.ShowAsync();
        release.SetResult();
        await page.Removal.Run;

        Assert.Equal("Removing ExchangePay from this server", running.TextOf("h2"));
        Assert.StartsWith("The removal is running.", running.TextOf("#RemovalRunning"));
        Assert.Equal(["done", "done", "now", "waiting", "waiting", "waiting"], running.TextsOf("#RemovalSteps li .badge"));
        Assert.Equal("2 stores cleaned.", running.TextOf("#StoresCleaned"));
        Assert.Equal(RemovalStage.Done, page.Removal.Progress.Stage);

        GuidePictures.Save("remove-progress", running, width: 1200);
    }
}
