using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.AspNetCore.Mvc;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a redeemed gift card held, on the pages of the deposits. Its row has an id the plugin gave, which
/// no exchange knows: the pages name the card and lead to its entry, and no exchange is asked about it.
/// </summary>
public sealed class GiftCardDepositPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-card-deposits";
    private const string Code = "WBcode-0004-ABCD";
    private const string Number = "6000100020004001";
    private const string NothingToAsk =
        "This is what a redeemed gift card held. The exchange reported no deposit for it, so there is nothing to ask the exchange about.";

    private static UIExchangePayDepositsController Deposits(TestHost host) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            host.Names, new PlainLocalizer()), Store);

    private static UIExchangePayGiftCardsController CardPages(TestHost host) =>
        Pages.Arm(new UIExchangePayGiftCardsController(host.Get<GiftCardPages>(), Cards(host), new PlainLocalizer()), Store);

    /// <summary>
    /// A card redeemed at the checkout of an invoice that takes USDT, and the row that stands for its
    /// money. A card that holds USDT is credited to the invoice; one that holds another asset stays with
    /// the store, and its row has no invoice.
    /// </summary>
    private static async Task<(GiftCardRedemptionData Card, DepositData Deposit)> RedeemAsync(TestHost host, TestAccount account, string exchange,
        string asset = "USDT")
    {
        host.OpenInvoice(Store, "inv-card");
        account.Exchange.GiftCards.Add(Code, asset, 25m, number: Number);
        var answer = await Cards(host).EnterAsync(Entry("inv-card", exchange, Code, Number, confirmAsset: asset, confirmAmount: 25m));
        Assert.Equal(asset == "USDT" ? GiftCardOutcome.Credited : GiftCardOutcome.Kept, answer.Outcome);
        var card = await RowAsync(host);
        var deposit = await host.DepositAsync(DepositService.GiftCardIdPrefix + card.Id);
        Assert.Equal(asset == "USDT" ? "inv-card" : null, deposit.InvoiceId);
        return (card, deposit);
    }

    /// <summary>
    /// A deposit the exchange reported, on an account no invoice waits on. Its amount is not the card's,
    /// so nothing takes it for the card's money once more.
    /// </summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id, string? networkId = "tron")
    {
        account.Exchange.Put(host.Deposit(id, 40m, networkId: networkId));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    private static async Task<(DepositViewModel Model, RenderedView View)> OpenAsync(TestHost host, string depositId)
    {
        var controller = Deposits(host);
        var result = await controller.Deposit(depositId);
        var view = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), result);
        Assert.Empty(view.DeadEnds);
        return (Pages.Model<DepositViewModel>(result), view);
    }

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    // ---- The rule ---------------------------------------------------------------------------------

    [Fact]
    public void Only_an_id_that_begins_with_the_plugin_s_own_word_is_a_card_s_and_what_follows_is_the_entry()
    {
        Assert.Equal("gift-card:", DepositService.GiftCardIdPrefix);
        Assert.Equal("0123abc", DepositService.GiftCardEntryId("gift-card:0123abc"));
        Assert.Equal("a:b", DepositService.GiftCardEntryId("gift-card:a:b"));
        Assert.Equal("", DepositService.GiftCardEntryId("gift-card:"));
        // An exchange's own id is no card's: the word elsewhere in it, in other letters, or cut short.
        Assert.Null(DepositService.GiftCardEntryId("dep-1"));
        Assert.Null(DepositService.GiftCardEntryId(""));
        Assert.Null(DepositService.GiftCardEntryId("xgift-card:0123"));
        Assert.Null(DepositService.GiftCardEntryId("Gift-Card:0123"));
        Assert.Null(DepositService.GiftCardEntryId("gift-card"));
        // What a read may keep is exactly what is no card's.
        Assert.False(DepositService.IsUsableId("gift-card:0123"));
        Assert.True(DepositService.IsUsableId("Gift-Card:0123"));
    }

    // ---- The page of one deposit ------------------------------------------------------------------

    [Theory]
    [InlineData(Listed)]
    [InlineData(ReadFirst)]
    public async Task The_page_of_what_a_card_held_names_the_card_and_leads_to_its_entry(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        var (card, deposit) = await RedeemAsync(host, account, exchange);

        var (model, page) = await OpenAsync(host, deposit.Id);

        Assert.True(model.Deposit.IsGiftCard);
        Assert.Equal(card.Id, model.Deposit.GiftCardEntryId);
        Assert.Equal(["Deposits", "Gift card"], page.TextsOf(".breadcrumb-item"));
        Assert.Equal("This is what a redeemed gift card held. The exchange reported no deposit for it, so it has no deposit id of the exchange. Open the card's entry",
            page.TextOf("#DepositGiftCard"));
        Assert.Equal($"/plugins/{Store}/exchangepay/gift-cards/{card.Id}", page.Attribute("#DepositGiftCardLink", "href"));
        // The id the plugin gave the row is shown nowhere, and nothing is called the exchange's id.
        Assert.DoesNotContain(DepositService.GiftCardIdPrefix, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("The exchange's deposit id", page.Text, StringComparison.Ordinal);
        Assert.Contains("None: a gift card is redeemed inside the exchange.", page.TextOf("#DepositFacts"), StringComparison.Ordinal);
        Assert.DoesNotContain("The exchange did not report it.", page.Text, StringComparison.Ordinal);
        Assert.Equal("The time the card was redeemed. No read of the account changes this deposit.", page.TextOf("#DepositNeverRead"));
        Assert.False(page.Has(".deposit-last-read-note"));

        // The link leads to the entry the money came from, and that entry leads back here.
        var entry = Pages.Model<GiftCardEntryViewModel>(await CardPages(host).GiftCard(model.Deposit.GiftCardEntryId!));
        Assert.Equal((card.Id, "inv-card", deposit.Id), (entry.Id, entry.InvoiceId, entry.DepositRowId));
    }

    [Theory]
    [InlineData("USDT")]
    [InlineData("BTC")]
    public async Task The_page_of_what_a_card_held_offers_no_read_of_the_exchange(string asset)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var (_, deposit) = await RedeemAsync(host, account, Listed, asset);
        var stray = await StrayAsync(host, account, "dep-1");

        var (card, cardPage) = await OpenAsync(host, deposit.Id);
        var (other, otherPage) = await OpenAsync(host, stray.Id);

        // The account can be read, and a deposit of it that no invoice owns is offered the read.
        Assert.True(other.CanRead);
        Assert.True(other.OffersRead);
        Assert.True(otherPage.Has("#ReadAgainSubmit"));
        Assert.Contains("Ask the exchange again", otherPage.Text, StringComparison.Ordinal);
        // The card's money is on the same account, with an invoice or without one, and is offered none.
        Assert.True(card.CanRead);
        Assert.Equal(asset == "USDT", card.Deposit.HasOwner);
        Assert.False(card.OffersRead);
        Assert.False(cardPage.Has("#ReadAgainSubmit"));
        Assert.False(cardPage.Has("form[action$='/read']"));
        Assert.DoesNotContain("Ask the exchange again", cardPage.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("USDT")]
    [InlineData("BTC")]
    public async Task A_posted_read_of_what_a_card_held_is_refused_and_asks_no_exchange(string asset)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var (_, deposit) = await RedeemAsync(host, account, Listed, asset);
        host.Advance(TimeSpan.FromMinutes(2));
        var reads = Reads(account);
        var clients = host.Exchanges.Created.Count;
        var controller = Deposits(host);

        var back = Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal(deposit.Id, back.RouteValues!["depositId"]);
        var message = controller.TempData.GetStatusMessageModel();
        Assert.NotNull(message);
        Assert.Equal((StatusMessageModel.StatusSeverity.Error, NothingToAsk), (message.Severity, message.Message));
        Assert.Equal(reads, Reads(account));
        Assert.Equal(clients, host.Exchanges.Created.Count);
        var now = await host.DepositAsync(deposit.DepositId);
        Assert.Equal((deposit.LastSeen, deposit.State, deposit.InvoiceId, deposit.PaymentId), (now.LastSeen, now.State, now.InvoiceId, now.PaymentId));
    }

    [Fact]
    public async Task The_page_of_a_deposit_an_exchange_reported_is_as_it_was()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await RedeemAsync(host, account, Listed);
        var stray = await StrayAsync(host, account, "dep-1", networkId: null);
        var reads = Reads(account);

        var (model, page) = await OpenAsync(host, stray.Id);

        Assert.False(model.Deposit.IsGiftCard);
        Assert.Null(model.Deposit.GiftCardEntryId);
        Assert.Equal(["Deposits", "dep-1"], page.TextsOf(".breadcrumb-item"));
        Assert.Contains("The exchange's deposit id dep-1", page.TextOf("#DepositFacts"), StringComparison.Ordinal);
        Assert.Contains("The exchange did not report it.", page.TextOf("#DepositFacts"), StringComparison.Ordinal);
        Assert.False(page.Has("#DepositGiftCard"));
        Assert.False(page.Has("#DepositGiftCardLink"));
        Assert.False(page.Has("#DepositNeverRead"));
        Assert.True(page.Has(".deposit-last-read-note"));
        // Nothing but the page's own menu, which has the list of the cards, speaks of a gift card.
        Assert.DoesNotContain("gift card", page.TextOf("#DepositFacts"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(page.Text, "gift card", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count);

        // And its read goes to the exchange as before.
        var controller = Deposits(host);
        Pages.Redirect(await controller.ReadAgain(stray.Id), "Deposit");
        Assert.Equal(reads + 1, Reads(account));
        Assert.NotEqual(NothingToAsk, Pages.StatusText(controller));
    }

    // ---- The list, and the page that credits by hand ----------------------------------------------

    [Fact]
    public async Task The_list_says_in_a_word_which_row_is_what_a_card_held()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        // The card holds an asset its invoice does not take, so its money waits in the list of what is to decide.
        var (_, deposit) = await RedeemAsync(host, account, Listed, "BTC");
        var onNetwork = await StrayAsync(host, account, "dep-1");
        var unnamed = await StrayAsync(host, account, "dep-2", networkId: null);
        var controller = Deposits(host);

        var result = await controller.Deposits();

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposits), result);
        Assert.Equal(3, Pages.Model<DepositsViewModel>(result).Deposits.Count);
        var row = page.Part($"tr[data-deposit-id='{deposit.Id}']");
        Assert.Equal("Gift card", row.TextOf("[data-gift-card]"));
        Assert.DoesNotContain("not reported", row.Text, StringComparison.Ordinal);
        Assert.Equal(1, page.Count("[data-gift-card]"));
        // The rows of what an exchange reported say what they said: the network, or that none was reported.
        Assert.False(page.Part($"tr[data-deposit-id='{onNetwork.Id}']").Has("[data-gift-card]"));
        Assert.DoesNotContain("Gift card", page.Part($"tr[data-deposit-id='{onNetwork.Id}']").Text, StringComparison.Ordinal);
        Assert.Contains("not reported", page.Part($"tr[data-deposit-id='{unnamed.Id}']").Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Gift card", page.Part($"tr[data-deposit-id='{unnamed.Id}']").Text, StringComparison.Ordinal);
        // The plugin's own id of the row is not on the list either.
        Assert.DoesNotContain(DepositService.GiftCardIdPrefix, page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_that_credits_by_hand_calls_what_a_card_held_a_gift_card()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var (_, deposit) = await RedeemAsync(host, account, Listed, "BTC");
        var stray = await StrayAsync(host, account, "dep-1");
        host.OpenInvoice(Store, "inv-other", "USDT", "BTC");

        async Task<RenderedView> AskAsync(string depositId)
        {
            var controller = Deposits(host);
            var result = await controller.Assign(depositId, "inv-other");
            Assert.Equal("/Views/ExchangePay/AssignDeposit.cshtml", Pages.ViewName(result));
            return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Assign), result);
        }

        var card = await AskAsync(deposit.Id);
        var other = await AskAsync(stray.Id);

        Assert.Equal(["Deposits", "Gift card", "Credit to an invoice"], card.TextsOf(".breadcrumb-item"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits/{deposit.Id}", card.Attribute(".breadcrumb-item:nth-child(2) a", "href"));
        Assert.DoesNotContain(DepositService.GiftCardIdPrefix, card.Text, StringComparison.Ordinal);
        Assert.Equal(["Deposits", "dep-1", "Credit to an invoice"], other.TextsOf(".breadcrumb-item"));
    }
}
